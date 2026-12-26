using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Gateway.Data;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Hosting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Gateway.Tests;

/// <summary>
/// The statements of the gateway that write an audit entry or a delivery, run as the database role of the gateway with the grants of
/// production: what the database refuses that role (migration GatewayWriteLimits) never stops what the gateway does itself.
/// </summary>
[Collection(GatewayCollection.Name)]
public sealed class GatewayRoleTests
{
    private readonly GatewayFixture _fixture;

    public GatewayRoleTests(GatewayFixture fixture) => _fixture = fixture;

    private async Task<NpgsqlDataSource> AsGatewayAsync()
    {
        await using (var roles = _fixture.Database.DataSource.CreateCommand(string.Join('\n', DatabaseRoles.Application.Select(r =>
                         $"DO $$ BEGIN CREATE ROLE {r} NOLOGIN; EXCEPTION WHEN duplicate_object OR unique_violation THEN NULL; END $$;")) +
                         DatabaseGrants.BuildSql()))
        {
            await roles.ExecuteNonQueryAsync();
        }

        return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_fixture.Database.ConnectionString) { Options = "-c role=" + DatabaseRoles.Gateway });
    }

    [Fact]
    public async Task Every_audit_entry_of_the_gateway_is_accepted_from_its_database_role()
    {
        await using var source = await AsGatewayAsync();
        var store = new GatewayStore(source);
        await using (var who = source.CreateCommand("SELECT current_user"))
        {
            Assert.Equal(DatabaseRoles.Gateway, await who.ExecuteScalarAsync());
        }

        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        var first = await ParticipantAsync(endpoint, now);
        var refused = await ParticipantAsync(endpoint, now);
        var interrupted = await ParticipantAsync(endpoint, now);
        var uninstall = new AgentUninstall
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = Guid.NewGuid(), Hostname = "WS-GONE", Fingerprints = [new string('d', 64)],
            RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tess", RequestedAt = now, ExpiresAt = now.AddDays(30)
        };
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.AgentUninstalls.Add(uninstall);
            await db.SaveChangesAsync();
        }

        var claimed = await store.ClaimParticipantAsync(first.Id, [1], "203.0.113.5", now, CancellationToken.None);
        await store.MarkParticipantConnectedAsync(claimed!, "203.0.113.5", now, CancellationToken.None);
        await store.EndParticipantAsync(claimed!, connected: true, "Closed.", "203.0.113.5", now, CancellationToken.None);
        var second = await store.ClaimParticipantAsync(refused.Id, [1], null, now, CancellationToken.None);
        await store.EndParticipantAsync(second!, connected: false, "Refused.", null, now, CancellationToken.None);
        var third = await store.ClaimParticipantAsync(interrupted.Id, [1], null, now, CancellationToken.None);
        await store.MarkParticipantConnectedAsync(third!, null, now, CancellationToken.None);
        await store.ResetRemoteParticipantsAsync(now, CancellationToken.None);
        await store.RecordStorageLimitAsync(endpoint.Id, endpoint.ClientId, "results", 1, now, CancellationToken.None);
        Assert.True(await store.RecordUninstallAcceptedAsync(uninstall.Id, AgentComponent.Agent, now, "203.0.113.5", CancellationToken.None));

        await using var read = _fixture.Database.DbFactory.CreateSystem();
        async Task<List<string>> ActionsAsync(Guid target) =>
            await read.AuditEntries.Where(a => a.TargetId == target.ToString()).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync();
        Assert.Equal([AuditActions.RemoteSessionStarted, AuditActions.RemoteSessionJoined, AuditActions.RemoteSessionLeft, AuditActions.RemoteSessionEnded],
            await ActionsAsync(first.SessionId));
        Assert.Equal([AuditActions.RemoteSessionRefused], await ActionsAsync(refused.SessionId));
        Assert.Equal([AuditActions.RemoteSessionStarted, AuditActions.RemoteSessionJoined, AuditActions.RemoteSessionEnded], await ActionsAsync(interrupted.SessionId));
        Assert.Equal([AuditActions.EndpointStorageLimit], await ActionsAsync(endpoint.Id));
        Assert.Equal([AuditActions.AgentUninstallAccepted], await ActionsAsync(uninstall.EndpointId));
    }

    [Fact]
    public async Task A_new_release_and_the_delivery_of_a_check_run_are_accepted_from_the_database_role_of_the_gateway()
    {
        await using var source = await AsGatewayAsync();
        var store = new GatewayStore(source);
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        var request = new CheckRunRequest
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tess",
            RequestedAt = now, ExpiresAt = now.AddMinutes(10)
        };
        string? current;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var template = new MonitoringTemplate { Id = Guid.NewGuid(), ClientId = endpoint.ClientId, Name = "Role", CreatedAt = now, UpdatedAt = now };
            var check = new CheckDefinition
            {
                Id = Guid.NewGuid(), ClientId = endpoint.ClientId, MonitoringTemplateId = template.Id, Name = "CPU", Type = CheckType.CpuUsage,
                WarningThreshold = 80, CreatedAt = now, UpdatedAt = now
            };
            template.Checks.Add(check);
            db.MonitoringTemplates.Add(template);
            await db.SaveChangesAsync();
            request.CheckDefinitionId = check.Id;
            db.CheckRunRequests.Add(request);
            await db.SaveChangesAsync();
            current = await db.AgentReleases.Where(r => r.IsCurrent).Select(r => r.Version).SingleOrDefaultAsync();
        }

        Assert.True(await store.MarkRunRequestDeliveredAsync(request.Id, now, CancellationToken.None));
        Assert.False(await store.MarkRunRequestDeliveredAsync(request.Id, now, CancellationToken.None));

        const string version = "0.0.77";
        await store.RecordCurrentReleaseAsync(version, new string('a', 64), now, CancellationToken.None);
        await using var read = _fixture.Database.DbFactory.CreateSystem();
        Assert.True(await read.AuditEntries.AnyAsync(a => a.Action == AuditActions.AgentReleaseInstalled && a.TargetId == version));

        // The release the other tests of this collection work with stays the current one.
        await read.AgentReleases.Where(r => r.Version == version).ExecuteDeleteAsync();
        if (current is not null)
        {
            await read.AgentReleases.Where(r => r.Version == current).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsCurrent, true));
        }
    }

    private async Task<RemoteSessionParticipant> ParticipantAsync(Endpoint endpoint, DateTime now)
    {
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, displayName: "Tess Tech");
        var session = new RemoteSession
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Kind = RemoteSessionKind.RemoteBackground,
            Component = AgentComponent.Watchdog, StartedByUserId = user.Id, StartedByName = "Tess Tech", CreatedAt = now
        };
        var participant = new RemoteSessionParticipant
        {
            Id = Guid.NewGuid(), SessionId = session.Id, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, UserId = user.Id, UserName = "Tess Tech",
            BrowserPublicKey = new byte[32], State = RemoteParticipantState.Signed, TokenPayload = [1], TokenSignature = new byte[64], SigningKeyId = "k",
            SignedAt = now, ValidUntil = now.AddMinutes(1), CreatedAt = now
        };
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        db.RemoteSessions.Add(session);
        db.RemoteSessionParticipants.Add(participant);
        await db.SaveChangesAsync();
        return participant;
    }
}
