using System.Reflection;
using System.Text.RegularExpressions;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// What the gateway may write besides its own state (migration GatewayWriteLimits), acting as its database role with the grants of
/// production: audit entries only of the actions it performs, in the name of the gateway or of a technician of that remote session, with
/// the time of the database; and of a request to run a check only that it was delivered.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed partial class GatewayWriteLimitTests
{
    private const string Gateway = Hosting.DatabaseRoles.Gateway;

    private const string InsertSql = """
        INSERT INTO "AuditEntries" ("Time", "ClientId", "ActorType", "ActorId", "ActorName", "Action", "TargetType", "TargetId", "DetailsJson")
        VALUES (now(), $1, $2, $3, $4, $5, $6, $7, '{}')
        """;

    private readonly TestDatabase _db;

    public GatewayWriteLimitTests(DatabaseFixture fixture) => _db = fixture.Database;

    private async Task<(Guid ClientId, Guid SessionId, string UserId)> SessionAsync()
    {
        var client = await _db.CreateClientAsync();
        var endpoint = await _db.CreateEndpointAsync(await _db.CreateSiteAsync(client.Id), EndpointTier.Managed);
        var user = await _db.CreateUserAsync(FleetoRoles.Technician);
        var now = _db.Time.GetUtcNow().UtcDateTime;
        var sessionId = Guid.NewGuid();
        await using var db = _db.DbFactory.CreateSystem();
        db.RemoteSessions.Add(new RemoteSession
        {
            Id = sessionId, ClientId = client.Id, EndpointId = endpoint.Id, Kind = RemoteSessionKind.RemoteBackground, Component = AgentComponent.Watchdog,
            StartedByUserId = user.Id, StartedByName = "Tess", CreatedAt = now
        });
        db.RemoteSessionParticipants.Add(new RemoteSessionParticipant
        {
            Id = Guid.NewGuid(), SessionId = sessionId, ClientId = client.Id, EndpointId = endpoint.Id, UserId = user.Id, UserName = "Tess",
            BrowserPublicKey = new byte[32], State = RemoteParticipantState.Requested, CreatedAt = now
        });
        await db.SaveChangesAsync();
        return (client.Id, sessionId, user.Id.ToString());
    }

    [Fact]
    public async Task The_gateway_writes_only_the_audit_actions_it_performs()
    {
        var (clientId, sessionId, userId) = await SessionAsync();
        var performed = PerformedByTheGateway();
        Assert.Contains(AuditActions.RemoteSessionJoined, performed);
        Assert.Contains(AuditActions.AgentReleaseInstalled, performed);

        foreach (var action in typeof(AuditActions).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (string)f.GetRawConstantValue()!))
        {
            var asTechnician = await SigningBindingTests.AsRoleAsync(_db, Gateway, InsertSql, clientId, "User", userId, "Tess", action, "RemoteSession",
                sessionId.ToString());
            var asGateway = await SigningBindingTests.AsRoleAsync(_db, Gateway, InsertSql, clientId, "System", "fleeto-gateway", "fleeto-gateway", action,
                "Endpoint", Guid.NewGuid().ToString());
            Assert.All(new[] { asTechnician, asGateway }.OfType<PostgresException>(), e => Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState));

            // An action the gateway starts or stops performing needs the same change in the trigger (fleeto_audit_gateway).
            Assert.True(performed.Contains(action) == (asTechnician is null || asGateway is null), $"{action}: performed by the gateway {performed.Contains(action)}");
        }

        // The other containers write their own actions as before.
        foreach (var role in new[] { Hosting.DatabaseRoles.Web, Hosting.DatabaseRoles.Signer, Hosting.DatabaseRoles.Workers })
        {
            Assert.Null(await SigningBindingTests.AsRoleAsync(_db, role, InsertSql, clientId, "User", userId, "Tess", AuditActions.ApiKeyCreated, "ApiKey", "x"));
        }
    }

    [Fact]
    public async Task The_gateway_names_only_a_technician_of_that_session()
    {
        var (clientId, sessionId, userId) = await SessionAsync();
        var other = await SessionAsync();
        Task<PostgresException?> Join(Guid client, string user, string name, string type, string target) =>
            SigningBindingTests.AsRoleAsync(_db, Gateway, InsertSql, client, "User", user, name, AuditActions.RemoteSessionJoined, type, target);

        Assert.Null(await Join(clientId, userId, "Tess", "RemoteSession", sessionId.ToString()));
        foreach (var refused in new[]
                 {
                     await Join(clientId, other.UserId, "Tess", "RemoteSession", sessionId.ToString()),
                     await Join(clientId, userId, "Sam", "RemoteSession", sessionId.ToString()),
                     await Join(other.ClientId, userId, "Tess", "RemoteSession", sessionId.ToString()),
                     await Join(clientId, userId, "Tess", "Endpoint", sessionId.ToString()),
                     await Join(clientId, userId, "Tess", "RemoteSession", other.SessionId.ToString())
                 })
        {
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused?.SqlState);
        }

        Assert.NotNull(await Join(clientId, userId, "Tess", "RemoteSession", "no session"));
    }

    [Fact]
    public async Task The_database_sets_the_time_of_an_audit_entry_of_the_gateway()
    {
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand("""
            DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'fleeto_gateway') THEN CREATE ROLE fleeto_gateway NOLOGIN; END IF; END $$;
            GRANT INSERT ON "AuditEntries" TO fleeto_gateway;
            SET LOCAL ROLE fleeto_gateway;
            INSERT INTO "AuditEntries" ("Time", "ActorType", "ActorId", "ActorName", "Action", "TargetType", "TargetId", "DetailsJson")
            VALUES (now() + interval '1 year', 'System', 'fleeto-gateway', 'fleeto-gateway', 'agent_release.installed', 'AgentRelease', 'time-test', '{}');
            RESET ROLE;
            """, connection, transaction))
        {
            await insert.ExecuteNonQueryAsync();
        }

        await using var read = new NpgsqlCommand("""SELECT "Time" = now() FROM "AuditEntries" WHERE "TargetId" = 'time-test'""", connection, transaction);
        Assert.True((bool)(await read.ExecuteScalarAsync())!);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task The_gateway_changes_only_the_delivery_of_a_request_to_run_a_check()
    {
        var client = await _db.CreateClientAsync();
        var endpoint = await _db.CreateEndpointAsync(await _db.CreateSiteAsync(client.Id), EndpointTier.Managed);
        var now = DateTime.UtcNow;
        var template = new MonitoringTemplate { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Runs " + Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        var check = new CheckDefinition
        {
            Id = Guid.NewGuid(), ClientId = client.Id, MonitoringTemplateId = template.Id, Name = "A", Type = CheckType.CpuUsage, WarningThreshold = 80,
            CreatedAt = now, UpdatedAt = now
        };
        template.Checks.Add(check);
        var request = new CheckRunRequest
        {
            Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, CheckDefinitionId = check.Id, RequestedByUserId = Guid.NewGuid(),
            RequestedByName = "Tess", RequestedAt = now, ExpiresAt = now.AddMinutes(10)
        };
        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.MonitoringTemplates.Add(template);
            await db.SaveChangesAsync();
            db.CheckRunRequests.Add(request);
            await db.SaveChangesAsync();
        }

        await using var context = _db.DbFactory.CreateSystem();
        foreach (var column in context.Model.FindEntityType(typeof(CheckRunRequest))!.GetProperties().Select(p => p.GetColumnName()))
        {
            var error = await SigningBindingTests.AsRoleAsync(_db, Gateway, $"""UPDATE "CheckRunRequests" SET "{column}" = "{column}" WHERE "Id" = $1""", request.Id);
            Assert.Equal(column == nameof(CheckRunRequest.DeliveredAt) ? null : PostgresErrorCodes.InsufficientPrivilege, error?.SqlState);
        }

        // The statement of the gateway itself (GatewayStore.MarkRunRequestDeliveredAsync), and the reset of the workers.
        Assert.Null(await SigningBindingTests.AsRoleAsync(_db, Gateway, """
            UPDATE "CheckRunRequests" SET "DeliveredAt" = now() WHERE "Id" = $1 AND "DeliveredAt" IS NULL AND "Outcome" IS NULL RETURNING 1
            """, request.Id));
        Assert.Null(await SigningBindingTests.AsRoleAsync(_db, Hosting.DatabaseRoles.Workers,
            """UPDATE "CheckRunRequests" SET "ResetAppliedAt" = now(), "Outcome" = 'Expired' WHERE "Id" = $1""", request.Id));
    }

    /// <summary>The audit actions in the source of the gateway, by their constant or their text.</summary>
    private static HashSet<string> PerformedByTheGateway()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src", "Fleeto.Gateway")))
        {
            directory = directory.Parent;
        }

        var source = string.Join('\n', Directory.EnumerateFiles(Path.Combine(directory!.FullName, "src", "Fleeto.Gateway"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)).Select(File.ReadAllText));
        var used = ActionName().Matches(source).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        return typeof(AuditActions).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => used.Contains(f.Name) || source.Contains($"'{f.GetRawConstantValue()}'", StringComparison.Ordinal))
            .Select(f => (string)f.GetRawConstantValue()!).ToHashSet(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"\bAuditActions\.(\w+)")]
    private static partial Regex ActionName();
}
