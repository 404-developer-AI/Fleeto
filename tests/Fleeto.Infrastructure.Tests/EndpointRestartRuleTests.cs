using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Testing;
using Npgsql;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// The database rules of Restart now and Restart later (0.9.0) with the production grants: web writes a restart only for a user and plans one
/// only for a user; the workers write a restart without a task only while a planned one is due; what was planned never changes, web only
/// cancels, and a closed one stays closed.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class EndpointRestartRuleTests
{
    private const string Web = Hosting.DatabaseRoles.Web;
    private const string Workers = Hosting.DatabaseRoles.Workers;
    private const string InsertJob = """
        INSERT INTO "Jobs" ("Id","ClientId","EndpointId","BatchId","Type","ScriptName","ScriptVersionNumber","Language","ScriptSha256","TimeoutSeconds",
          "MaxOutputBytes","RunAs","CreatedAt","ValidUntil","InitiatedByUserId","InitiatedByName","State","OutputState","ReceivedOutputBytes","OutputTruncated")
        VALUES (gen_random_uuid(), $1, $2, gen_random_uuid(), 'Restart', 'Restart', 0, 'PowerShell', '', 1800, 1024, 'Service', now(), now() + interval '5 minutes',
          $3, 'Tess', 'PendingSignature', 'None', 0, false)
        """;

    private readonly TestDatabase _db;

    public EndpointRestartRuleTests(DatabaseFixture fixture) => _db = fixture.Database;

    private async Task<Endpoint> EndpointAsync(EndpointRestartState? state = null, int dueInMinutes = -1)
    {
        var client = await _db.CreateClientAsync();
        var endpoint = await _db.CreateEndpointAsync(await _db.CreateSiteAsync(client.Id), EndpointTier.Managed, "SRV-RULE");
        if (state is { } value)
        {
            await using var db = _db.DbFactory.CreateSystem();
            db.EndpointRestarts.Add(new EndpointRestart
            {
                Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, DueAt = DateTime.UtcNow.AddMinutes(dueInMinutes), State = value,
                RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tess", RequestedAt = DateTime.UtcNow,
                ClosedAt = value is EndpointRestartState.Cancelled or EndpointRestartState.Completed ? DateTime.UtcNow : null
            });
            await db.SaveChangesAsync();
        }

        return endpoint;
    }

    [Fact]
    public async Task Web_restarts_only_for_a_user_and_the_workers_only_what_is_planned_and_due()
    {
        var none = await EndpointAsync();
        var due = await EndpointAsync(EndpointRestartState.Planned);
        var later = await EndpointAsync(EndpointRestartState.Planned, 60);
        var cancelled = await EndpointAsync(EndpointRestartState.Cancelled);

        Assert.Null(await AsRoleAsync(Web, InsertJob, none.ClientId, none.Id, Guid.NewGuid()));
        Assert.Null(await AsRoleAsync(Workers, InsertJob, due.ClientId, due.Id, Guid.Empty));
        AssertRefused(await AsRoleAsync(Web, InsertJob, due.ClientId, due.Id, Guid.Empty));
        AssertRefused(await AsRoleAsync(Workers, InsertJob, due.ClientId, due.Id, Guid.NewGuid()));
        AssertRefused(await AsRoleAsync(Workers, InsertJob, none.ClientId, none.Id, Guid.Empty));
        AssertRefused(await AsRoleAsync(Workers, InsertJob, later.ClientId, later.Id, Guid.Empty));
        AssertRefused(await AsRoleAsync(Workers, InsertJob, cancelled.ClientId, cancelled.Id, Guid.Empty));
    }

    [Fact]
    public async Task Only_web_plans_a_restart_for_a_user()
    {
        const string insert = """
            INSERT INTO "EndpointRestarts" ("Id","ClientId","EndpointId","DueAt","RequestedByUserId","RequestedByName","RequestedAt","State")
            VALUES (gen_random_uuid(), $1, $2, now() + interval '1 hour', $3, 'Tess', now(), 'Planned')
            """;
        var endpoint = await EndpointAsync();

        Assert.Null(await AsRoleAsync(Web, insert, endpoint.ClientId, endpoint.Id, Guid.NewGuid()));
        AssertRefused(await AsRoleAsync(Web, insert, endpoint.ClientId, endpoint.Id, Guid.Empty));
        AssertRefused(await AsRoleAsync(Workers, insert, endpoint.ClientId, endpoint.Id, Guid.NewGuid()));
        AssertRefused(await AsRoleAsync(Hosting.DatabaseRoles.Gateway, insert, endpoint.ClientId, endpoint.Id, Guid.NewGuid()));
    }

    [Fact]
    public async Task What_was_planned_never_changes_web_only_cancels_and_a_closed_one_stays_closed()
    {
        const string cancel = """UPDATE "EndpointRestarts" SET "State" = 'Cancelled', "ClosedAt" = now() WHERE "EndpointId" = $1""";
        const string start = """UPDATE "EndpointRestarts" SET "State" = 'Started' WHERE "EndpointId" = $1""";
        const string move = """UPDATE "EndpointRestarts" SET "DueAt" = now() WHERE "EndpointId" = $1""";
        const string reopen = """UPDATE "EndpointRestarts" SET "State" = 'Planned', "ClosedAt" = NULL WHERE "EndpointId" = $1""";
        var planned = await EndpointAsync(EndpointRestartState.Planned, 60);
        var started = await EndpointAsync(EndpointRestartState.Started);
        var closed = await EndpointAsync(EndpointRestartState.Cancelled);

        Assert.Null(await AsRoleAsync(Web, cancel, planned.Id));
        Assert.Null(await AsRoleAsync(Workers, start, planned.Id));
        AssertRefused(await AsRoleAsync(Web, start, planned.Id));
        AssertRefused(await AsRoleAsync(Workers, cancel, planned.Id));
        AssertRefused(await AsRoleAsync(Web, cancel, started.Id));
        foreach (var role in new[] { Web, Workers })
        {
            AssertRefused(await AsRoleAsync(role, move, planned.Id));
            AssertRefused(await AsRoleAsync(role, reopen, closed.Id));
        }
    }

    private static void AssertRefused(PostgresException? error) => Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error?.SqlState);

#pragma warning disable CA2100 // the statements and roles are constants
    private async Task<PostgresException?> AsRoleAsync(string role, string sql, params object[] values)
    {
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var setup = string.Join('\n', Hosting.DatabaseRoles.Application.Select(r =>
            $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;")) +
            DatabaseGrants.BuildSql() + $"\nSET LOCAL ROLE {role};";
        await using (var prepare = new NpgsqlCommand(setup, connection, transaction))
        {
            await prepare.ExecuteNonQueryAsync();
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
        catch (PostgresException ex)
        {
            return ex;
        }
    }
#pragma warning restore CA2100
}
