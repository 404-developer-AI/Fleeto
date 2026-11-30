using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

// Every statement here is a constant of this test class, with values as parameters.
#pragma warning disable CA2100

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Endpoints that wait for approval (0.9.0, deployment tokens): approving is all or none and leaves them agent-only, rejecting deletes
/// them with their certificates and keeps host name and serial number in the audit log, the workers reject only those that waited too
/// long, a waiting endpoint cannot be switched to managed, and the database lets only fleeto-signer create one, only web approve one and
/// the workers delete nothing else.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class EndpointApprovalTests
{
    private readonly TestDatabase _db;

    public EndpointApprovalTests(DatabaseFixture fixture) => _db = fixture.Database;

    private EndpointApprovalService Service => new(_db.DbFactory, _db.Bus, _db.Time);

    private static Actor Tester => new(Guid.NewGuid(), "Tess Tech", SystemClientScope.Instance, "198.51.100.5");

    private async Task<(Site Site, Endpoint Endpoint)> PendingAsync(string hostname, DateTime? enrolledAt = null, Site? site = null)
    {
        if (site is null)
        {
            var client = await _db.CreateClientAsync();
            site = await _db.CreateSiteAsync(client.Id);
        }

        var endpoint = await _db.CreateEndpointAsync(site, EndpointTier.AgentOnly, hostname);
        await using var db = _db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.ApprovalState, EndpointApprovalState.Pending)
            .SetProperty(e => e.EnrolledAt, enrolledAt ?? _db.Time.GetUtcNow().UtcDateTime));
        db.AgentCertificates.Add(new AgentCertificate
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Fingerprint = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            PublicKeyFingerprint = new string('a', 64), SerialNumber = Guid.NewGuid().ToString("N"), IssuedAt = _db.Time.GetUtcNow().UtcDateTime,
            ExpiresAt = _db.Time.GetUtcNow().UtcDateTime.AddDays(90)
        });
        db.InventorySnapshots.Add(new InventorySnapshot
        {
            EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ReceivedAt = _db.Time.GetUtcNow().UtcDateTime, Hash = "x",
            SerialNumber = "SN-" + hostname, Manufacturer = "Contoso", Model = "Laptop 7"
        });
        await db.SaveChangesAsync();
        return (site, endpoint);
    }

    [Fact]
    public async Task Approving_marks_the_endpoints_approved_and_leaves_them_agent_only()
    {
        var (site, first) = await PendingAsync("WS-APPROVE-1");
        var (_, second) = await PendingAsync("WS-APPROVE-2", site: site);

        var result = await Service.ApproveAsync([first.Id, second.Id], Tester);

        Assert.True(result.Success, result.Problem);
        Assert.Equal(2, result.Changed);
        await using var db = _db.DbFactory.CreateSystem();
        var endpoints = await db.Endpoints.AsNoTracking().Where(e => e.Id == first.Id || e.Id == second.Id).ToListAsync();
        Assert.All(endpoints, e =>
        {
            Assert.Equal(EndpointApprovalState.Approved, e.ApprovalState);
            Assert.Equal(EndpointTier.AgentOnly, e.Tier);
            Assert.Equal("Tess Tech", e.ApprovedByName);
            Assert.NotNull(e.ApprovedAt);
        });
        var audit = await db.AuditEntries.AsNoTracking().Where(a => a.Action == AuditActions.EndpointApproved && a.TargetId == first.Id.ToString()).SingleAsync();
        Assert.Contains("SN-WS-APPROVE-1", audit.DetailsJson, StringComparison.Ordinal);

        // Approving again fails as a whole: they no longer wait.
        var again = await Service.ApproveAsync([first.Id], Tester);
        Assert.False(again.Success);
    }

    [Fact]
    public async Task Approving_is_all_or_none()
    {
        var (site, pending) = await PendingAsync("WS-ALL-1");
        var approved = await _db.CreateEndpointAsync(site, EndpointTier.AgentOnly, "WS-ALL-2");

        var result = await Service.ApproveAsync([pending.Id, approved.Id], Tester);

        Assert.False(result.Success);
        await using var db = _db.DbFactory.CreateSystem();
        Assert.Equal(EndpointApprovalState.Pending, await db.Endpoints.Where(e => e.Id == pending.Id).Select(e => e.ApprovalState).SingleAsync());
    }

    [Fact]
    public async Task Rejecting_deletes_the_endpoint_with_its_certificates_and_keeps_what_identifies_it()
    {
        var (site, pending) = await PendingAsync("WS-REJECT");
        var approved = await _db.CreateEndpointAsync(site, EndpointTier.AgentOnly, "WS-KEEP");

        var rejected = await Service.RejectAsync([pending.Id, approved.Id], Tester, "Not ours");

        Assert.Equal(1, rejected);
        await using var db = _db.DbFactory.CreateSystem();
        Assert.False(await db.Endpoints.AnyAsync(e => e.Id == pending.Id));
        Assert.False(await db.AgentCertificates.AnyAsync(c => c.EndpointId == pending.Id));
        Assert.True(await db.Endpoints.AnyAsync(e => e.Id == approved.Id));
        var audit = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == AuditActions.EndpointRejected && a.TargetId == pending.Id.ToString());
        Assert.Equal(AuditActorType.User, audit.ActorType);
        Assert.Contains("WS-REJECT", audit.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("SN-WS-REJECT", audit.DetailsJson, StringComparison.Ordinal);
        Assert.Contains(pending.Id.ToString(), _db.Bus.PayloadsFor(NotificationChannels.Revocations));
    }

    [Fact]
    public async Task The_workers_reject_only_endpoints_that_waited_too_long()
    {
        var now = _db.Time.GetUtcNow().UtcDateTime;
        var (site, old) = await PendingAsync("WS-OLD", now - EndpointApprovalRules.AutoRejectAfter - TimeSpan.FromHours(1));
        var (_, recent) = await PendingAsync("WS-RECENT", now - EndpointApprovalRules.AutoRejectAfter + TimeSpan.FromHours(1), site);

        var rejected = await Service.RejectExpiredAsync();

        Assert.True(rejected >= 1);
        await using var db = _db.DbFactory.CreateSystem();
        Assert.False(await db.Endpoints.AnyAsync(e => e.Id == old.Id));
        Assert.True(await db.Endpoints.AnyAsync(e => e.Id == recent.Id));
        var audit = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == AuditActions.EndpointRejected && a.TargetId == old.Id.ToString());
        Assert.Equal(AuditActorType.System, audit.ActorType);
    }

    [Fact]
    public async Task A_waiting_endpoint_is_not_switched_to_managed()
    {
        await _db.LoadTestLicenseAsync(1000);
        var (_, pending) = await PendingAsync("WS-NOT-MANAGED");
        var tiers = new EndpointTierService(_db.DbFactory, _db.Licenses, _db.Bus, _db.Time);

        var result = await tiers.SetTierAsync([pending.Id], EndpointTier.Managed, Tester);

        Assert.False(result.Success);
        Assert.Equal(EndpointApprovalRules.PendingTierReason, result.Problem);
        await using var db = _db.DbFactory.CreateSystem();
        Assert.Equal(EndpointTier.AgentOnly, await db.Endpoints.Where(e => e.Id == pending.Id).Select(e => e.Tier).SingleAsync());
    }

    [Fact]
    public async Task Only_the_signer_creates_a_waiting_endpoint_only_web_approves_and_the_workers_delete_only_waiting_ones()
    {
        var (site, pending) = await PendingAsync("WS-ROLES-1");
        var approved = await _db.CreateEndpointAsync(site, EndpointTier.AgentOnly, "WS-ROLES-2");

        const string approve = """UPDATE "Endpoints" SET "ApprovalState" = 'Approved' WHERE "Id" = $1""";
        Assert.Null(await AsRoleAsync(Hosting.DatabaseRoles.Web, approve, pending.Id));
        foreach (var role in new[] { Hosting.DatabaseRoles.Gateway, Hosting.DatabaseRoles.Signer, Hosting.DatabaseRoles.Workers })
        {
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await AsRoleAsync(role, approve, pending.Id))?.SqlState);
        }

        // Nobody makes an approved endpoint wait again.
        const string unapprove = """UPDATE "Endpoints" SET "ApprovalState" = 'Pending' WHERE "Id" = $1""";
        foreach (var role in Hosting.DatabaseRoles.Application)
        {
            Assert.NotNull(await AsRoleAsync(role, unapprove, approved.Id));
        }

        const string delete = """DELETE FROM "Endpoints" WHERE "Id" = $1""";
        Assert.Null(await AsRoleAsync(Hosting.DatabaseRoles.Workers, delete, pending.Id));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await AsRoleAsync(Hosting.DatabaseRoles.Workers, delete, approved.Id))?.SqlState);

        const string insert = """
            INSERT INTO "Endpoints" ("Id", "ClientId", "SiteId", "Hostname", "DetectedClass", "Tier", "Source", "OsPlatform", "OsName", "OsVersion",
              "Architecture", "AgentVersion", "IsOnline", "WatchdogOnline", "EnrolledAt", "ConfigVersion", "AppliedConfigVersion", "CreatedAt", "UpdatedAt",
              "ApprovalState")
            VALUES (gen_random_uuid(), $1, $2, 'WS-FORGED', 'Workstation', 'AgentOnly', 'Agent', 'windows', '', '', '', '', false, false, now(), 0, 0,
              now(), now(), 'Pending')
            """;
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await AsRoleAsync(Hosting.DatabaseRoles.Web, insert, site.ClientId, site.Id))?.SqlState);
        Assert.Null(await AsRoleAsync(Hosting.DatabaseRoles.Signer, insert, site.ClientId, site.Id));
    }

    /// <summary>Runs one statement as a role with the grants of production, rolled back; returns the error, or null when it was allowed.</summary>
    private async Task<PostgresException?> AsRoleAsync(string databaseRole, string sql, params object[] values)
    {
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var roles = new NpgsqlCommand(string.Join('\n', Hosting.DatabaseRoles.Application.Select(r =>
                         $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;")),
                         connection, transaction))
        {
            await roles.ExecuteNonQueryAsync();
        }

        await using (var grants = new NpgsqlCommand(DatabaseGrants.BuildSql(), connection, transaction))
        {
            await grants.ExecuteNonQueryAsync();
        }

        await using (var role = new NpgsqlCommand("SET LOCAL ROLE " + databaseRole, connection, transaction))
        {
            await role.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        try
        {
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (PostgresException error)
        {
            return error;
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }
}
