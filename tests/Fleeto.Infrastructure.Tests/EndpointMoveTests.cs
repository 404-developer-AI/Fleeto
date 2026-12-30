using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Moving an endpoint to another client (0.9.0, <see cref="EndpointMoveSql"/>) is the one exception to "ClientId never changes". These
/// tests prove that no row of the endpoint stays with the old client, that nothing done for the old client becomes readable for the new
/// one, that only web can start a move and only through the function, and that every table with a client and an endpoint has a decision.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class EndpointMoveTests
{
    private readonly TestDatabase _db;

    public EndpointMoveTests(DatabaseFixture fixture) => _db = fixture.Database;

    private DateTime Now => _db.Time.GetUtcNow().UtcDateTime;

    private sealed record Setup(Client From, Client To, Site Source, Site Target, Endpoint Endpoint);

    private async Task<Setup> SetupAsync()
    {
        var from = await _db.CreateClientAsync();
        var to = await _db.CreateClientAsync();
        var source = await _db.CreateSiteAsync(from.Id);
        var target = await _db.CreateSiteAsync(to.Id);
        return new Setup(from, to, source, target, await _db.CreateEndpointAsync(source, EndpointTier.Managed, "MOVE-" + Guid.NewGuid().ToString("N")[..6]));
    }

    private async Task<string?> MoveAsync(Setup setup, bool keepNotes = false)
    {
        await using var command = _db.DataSource.CreateCommand("SELECT fleeto_move_endpoint($1, $2, $3, $4)");
        command.Parameters.AddWithValue(setup.Endpoint.Id);
        command.Parameters.AddWithValue(setup.Target.Id);
        command.Parameters.AddWithValue(keepNotes);
        command.Parameters.AddWithValue(Now);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<Job> JobAsync(Setup setup, JobState state)
    {
        var user = await _db.CreateUserAsync(FleetoRoles.Technician);
        var (script, version) = await _db.CreateScriptAsync(setup.From.Id, user.Id);
        return new Job
        {
            Id = Guid.NewGuid(), ClientId = setup.From.Id, EndpointId = setup.Endpoint.Id, BatchId = Guid.NewGuid(), ScriptId = script.Id,
            ScriptVersionId = version.Id, ScriptName = script.Name, ScriptVersionNumber = 1, Language = script.Language, ScriptSha256 = version.Sha256,
            TimeoutSeconds = 600, MaxOutputBytes = 1024, CreatedAt = Now, ValidUntil = Now.AddHours(1), InitiatedByUserId = user.Id,
            InitiatedByName = "Tess", State = state, Payload = [1], Signature = new byte[64], SigningKeyId = "key", SignedAt = Now
        };
    }

    private async Task<(RemoteSession Session, RemoteSessionParticipant Participant)> SessionAsync(Setup setup, bool ended)
    {
        var user = await _db.CreateUserAsync(FleetoRoles.Technician);
        var session = new RemoteSession
        {
            Id = Guid.NewGuid(), ClientId = setup.From.Id, EndpointId = setup.Endpoint.Id, Kind = RemoteSessionKind.RemoteBackground,
            Component = AgentComponent.Watchdog, StartedByUserId = user.Id, StartedByName = "Tess", CreatedAt = Now, EndedAt = ended ? Now : null
        };
        return (session, new RemoteSessionParticipant
        {
            Id = Guid.NewGuid(), SessionId = session.Id, ClientId = setup.From.Id, EndpointId = setup.Endpoint.Id, UserId = user.Id, UserName = "Tess",
            BrowserPublicKey = new byte[32], State = ended ? RemoteParticipantState.Ended : RemoteParticipantState.Connected, CreatedAt = Now,
            ConnectedAt = Now, EndedAt = ended ? Now : null
        });
    }

    /// <summary>Tables that hold a client and an endpoint but are no part of a move, with the reason.</summary>
    private static readonly Dictionary<string, string> Outside = new()
    {
        ["CheckResults"] = "a hypertable without foreign keys; the workers move its rows",
        ["AgentUninstalls"] = "only for endpoints that no longer exist",
        ["UserGroupRules"] = "a rule names a client or an endpoint, never both; includes are deleted by the function"
    };

    [Fact]
    public async Task Every_table_with_a_client_and_an_endpoint_has_a_decision_and_a_deferrable_key()
    {
        var tables = new List<string>();
        await using (var command = _db.DataSource.CreateCommand("""
            SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p')
              AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'ClientId' AND NOT a.attisdropped)
              AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'EndpointId' AND NOT a.attisdropped)
            """))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        // A new table: decide in EndpointMoveSql whether its rows go along or are deleted, and create the function again in a migration.
        Assert.Equal(tables.Order(StringComparer.Ordinal),
            EndpointMoveSql.MovedTables.Concat(EndpointMoveSql.DeletedTables).Concat(Outside.Keys).Order(StringComparer.Ordinal));

        await using var fixedKeys = _db.DataSource.CreateCommand("""
            SELECT count(*) FROM pg_constraint
            WHERE contype = 'f' AND confrelid = '"Endpoints"'::regclass AND array_length(conkey, 1) = 2 AND NOT condeferrable
            """);
        Assert.Equal(0L, await fixedKeys.ExecuteScalarAsync());
    }

    [Fact]
    public async Task The_endpoint_keeps_its_identity_and_measurements_and_leaves_the_work_of_the_old_client_behind()
    {
        var setup = await SetupAsync();
        var (from, to, id) = (setup.From.Id, setup.To.Id, setup.Endpoint.Id);
        var old = await _db.CreateMonitoringTemplateAsync(from);
        var global = await _db.CreateMonitoringTemplateAsync();
        var author = await _db.CreateUserAsync(FleetoRoles.Technician);
        var (script, _) = await _db.CreateScriptAsync(from, author.Id);
        var member = await _db.CreateUserAsync(FleetoRoles.Technician, allClients: false);
        var includeGroup = await _db.CreateGroupAsync(member.Id, endpointId: id);
        var excludeGroup = await _db.CreateGroupAsync(member.Id, allClients: true);

        CheckDefinition Check(string name, Guid? template, Guid? client, CheckType type = CheckType.CpuUsage, string parameters = "{}") => new()
        {
            Id = Guid.NewGuid(), Name = name, Type = type, MonitoringTemplateId = template, EndpointId = template is null ? id : null, ClientId = client,
            IntervalSeconds = 60, FailuresBeforeAlert = 1, ParametersJson = parameters, Enabled = true, CreatedAt = Now, UpdatedAt = Now
        };
        var own = Check("Own", null, from);
        var ownScript = Check("Own script", null, from, CheckType.Script, $$"""{"script":"{{script.Id}}"}""");
        var oldCheck = Check("Old client", old.Id, from);
        var globalCheck = Check("Global", global.Id, null);
        var alert = new Alert
        {
            Id = Guid.NewGuid(), ClientId = from, EndpointId = id, Kind = AlertKind.Offline, Title = "Offline", Severity = AlertSeverity.Critical,
            State = AlertState.Open, OpenedAt = Now, UpdatedAt = Now
        };
        var job = await JobAsync(setup, JobState.Succeeded);
        var (session, participant) = await SessionAsync(setup, ended: true);
        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.CheckDefinitions.AddRange(own, ownScript, oldCheck, globalCheck);
            db.EndpointMonitoringTemplates.AddRange(
                new EndpointMonitoringTemplate { EndpointId = id, ClientId = from, MonitoringTemplateId = old.Id, CreatedAt = Now },
                new EndpointMonitoringTemplate { EndpointId = id, ClientId = from, MonitoringTemplateId = global.Id, CreatedAt = Now });
            db.EndpointCheckOverrides.AddRange(new[] { oldCheck, globalCheck }.Select(c => new EndpointCheckOverride
            {
                EndpointId = id, ClientId = from, CheckDefinitionId = c.Id, Disabled = true, CreatedAt = Now, UpdatedAt = Now
            }));
            foreach (var check in new[] { own, ownScript, oldCheck, globalCheck })
            {
                db.CheckStates.Add(new CheckState { EndpointId = id, ClientId = from, CheckDefinitionId = check.Id, Target = "", UpdatedAt = Now });
                db.CheckResultsHourly.Add(new CheckResultHourly { EndpointId = id, ClientId = from, CheckDefinitionId = check.Id, Bucket = Now.Date });
                db.CheckResultsDaily.Add(new CheckResultDaily { EndpointId = id, ClientId = from, CheckDefinitionId = check.Id, Bucket = Now.Date });
            }

            db.AgentCertificates.Add(new AgentCertificate
            {
                Id = Guid.NewGuid(), ClientId = from, EndpointId = id, Fingerprint = Guid.NewGuid().ToString("N"),
                PublicKeyFingerprint = Guid.NewGuid().ToString("N"), SerialNumber = Guid.NewGuid().ToString("N"), IssuedAt = Now, ExpiresAt = Now.AddDays(90)
            });
            db.InventorySnapshots.Add(new InventorySnapshot { EndpointId = id, ClientId = from, ReceivedAt = Now, Hash = "h" });
            db.EndpointEvents.Add(new EndpointEvent { ClientId = from, EndpointId = id, Kind = EndpointEventKind.Connected, Time = Now });
            db.StorageScans.Add(new StorageScan
            {
                Id = Guid.NewGuid(), ClientId = from, EndpointId = id, AgentScanId = Guid.NewGuid(), Volume = "C:", ReceivedAt = Now
            });
            db.Notes.Add(new Note { Id = Guid.NewGuid(), ClientId = from, EndpointId = id, AuthorUserId = author.Id, AuthorName = "Tess", Body = "Old client", CreatedAt = Now, UpdatedAt = Now });
            db.MaintenanceRecords.AddRange(
                new MaintenanceRecord { ClientId = from, EndpointId = id, StartedAt = Now.AddDays(-2), EndedAt = Now.AddDays(-1), Reason = "Old client" },
                new MaintenanceRecord { ClientId = from, EndpointId = id, StartedAt = Now });
            db.Alerts.Add(alert);
            db.Jobs.Add(job);
            db.RemoteSessions.Add(session);
            db.RemoteSessionParticipants.Add(participant);
            db.UserGroupRules.Add(new UserGroupRule { Id = Guid.NewGuid(), GroupId = excludeGroup, Kind = UserGroupRuleKind.Exclude, EndpointId = id });
            await db.SaveChangesAsync();
            db.AlertActivities.Add(new AlertActivity { ClientId = from, EndpointId = id, AlertId = alert.Id, Kind = AlertActivityKind.Acknowledged, Comment = "Old client", Time = Now });
            db.JobOutputChunks.Add(new JobOutputChunk { JobId = job.Id, ClientId = from, Stream = JobStream.Stdout, Sequence = 0, Data = [1], ReceivedAt = Now });
            await db.SaveChangesAsync();
        }

        Assert.Null(await MoveAsync(setup));

        await using var read = _db.DbFactory.CreateSystem();
        var endpoint = await read.Endpoints.AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.Equal((to, setup.Target.Id, from, EndpointTier.Managed),
            (endpoint.ClientId, endpoint.SiteId, endpoint.MovedFromClientId!.Value, endpoint.Tier));

        // Whatever the table: nothing of the endpoint is left under the old client.
        foreach (var table in EndpointMoveSql.MovedTables.Concat(EndpointMoveSql.DeletedTables))
        {
#pragma warning disable CA2100 // table names are constants
            await using var left = _db.DataSource.CreateCommand($"SELECT count(*) FROM \"{table}\" WHERE \"EndpointId\" = $1 AND \"ClientId\" <> $2");
#pragma warning restore CA2100
            left.Parameters.AddWithValue(id);
            left.Parameters.AddWithValue(to);
            Assert.True((long)(await left.ExecuteScalarAsync())! == 0, table);
        }

        // Read as a user of the new client alone.
        await using var scoped = _db.DbFactory.Create(new RestrictedClientScope([to]));
        Assert.Equal(1, await scoped.AgentCertificates.CountAsync(c => c.EndpointId == id && c.RevokedAt == null));
        Assert.Equal(1, await scoped.InventorySnapshots.CountAsync(i => i.EndpointId == id));
        Assert.Equal(1, await scoped.EndpointEvents.CountAsync(e => e.EndpointId == id));
        Assert.Equal(1, await scoped.StorageScans.CountAsync(s => s.EndpointId == id));
        Guid[] kept = [own.Id, globalCheck.Id];
        Assert.Equal(kept.Order(), (await scoped.CheckStates.Where(s => s.EndpointId == id).Select(s => s.CheckDefinitionId).ToListAsync()).Order());
        Assert.Equal(kept.Order(), (await scoped.CheckResultsHourly.Where(s => s.EndpointId == id).Select(s => s.CheckDefinitionId).ToListAsync()).Order());
        Assert.Equal(kept.Order(), (await scoped.CheckResultsDaily.Where(s => s.EndpointId == id).Select(s => s.CheckDefinitionId).ToListAsync()).Order());
        Assert.Equal(own.Id, await read.CheckDefinitions.Where(c => c.EndpointId == id).Select(c => c.Id).SingleAsync());
        Assert.Equal(global.Id, await read.EndpointMonitoringTemplates.Where(t => t.EndpointId == id).Select(t => t.MonitoringTemplateId).SingleAsync());
        Assert.Equal(globalCheck.Id, await read.EndpointCheckOverrides.Where(o => o.EndpointId == id).Select(o => o.CheckDefinitionId).SingleAsync());
        Assert.Null((await read.MaintenanceRecords.SingleAsync(m => m.EndpointId == id)).EndedAt);

        Assert.False(await read.Alerts.AnyAsync(a => a.EndpointId == id));
        Assert.False(await read.Jobs.AnyAsync(j => j.EndpointId == id));
        Assert.False(await read.JobOutputChunks.AnyAsync(c => c.JobId == job.Id));
        Assert.False(await read.RemoteSessions.AnyAsync(s => s.EndpointId == id));
        Assert.False(await read.Notes.AnyAsync(n => n.EndpointId == id));

        // The include gave a machine of the old client; without the exclude a group would see more than before.
        Assert.False(await read.UserGroupRules.AnyAsync(r => r.GroupId == includeGroup));
        Assert.True(await read.UserGroupRules.AnyAsync(r => r.GroupId == excludeGroup && r.EndpointId == id));
        Assert.True(await read.WorkerWatermarks.AnyAsync(w => w.Name == EndpointMoveSql.ResultsWatermarkPrefix + id.ToString("N")));

        // The exception ended with the move.
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            read.Database.ExecuteSqlAsync($"""UPDATE "Endpoints" SET "ClientId" = {from}, "SiteId" = {setup.Source.Id} WHERE "Id" = {id}"""));
        Assert.Contains("cannot change", error.MessageText);
    }

    [Fact]
    public async Task Notes_go_along_only_when_asked()
    {
        var setup = await SetupAsync();
        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.Notes.Add(new Note { Id = Guid.NewGuid(), ClientId = setup.From.Id, EndpointId = setup.Endpoint.Id, AuthorName = "Tess", Body = "Keep", CreatedAt = Now, UpdatedAt = Now });
            await db.SaveChangesAsync();
        }

        Assert.Null(await MoveAsync(setup, keepNotes: true));
        await using var read = _db.DbFactory.CreateSystem();
        Assert.Equal(setup.To.Id, (await read.Notes.SingleAsync(n => n.EndpointId == setup.Endpoint.Id)).ClientId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_maintenance_period_goes_along_only_while_it_runs(bool ranOut)
    {
        var setup = await SetupAsync();
        var (start, end) = ranOut ? (Now.AddHours(-3), Now.AddHours(-1)) : (Now.AddHours(-3), Now.AddHours(1));
        await using (var db = _db.DbFactory.CreateSystem())
        {
            // A trigger writes the record of the period.
            await db.Endpoints.Where(e => e.Id == setup.Endpoint.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.MaintenanceStartedAt, start).SetProperty(e => e.MaintenanceEndsAt, end)
                .SetProperty(e => e.MaintenanceStartedByName, "Tess").SetProperty(e => e.MaintenanceReason, "Work for the old client"));
        }

        Assert.Null(await MoveAsync(setup));
        await using var read = _db.DbFactory.CreateSystem();
        var endpoint = await read.Endpoints.AsNoTracking().SingleAsync(e => e.Id == setup.Endpoint.Id);
        Assert.Equal(ranOut ? 0 : 1, await read.MaintenanceRecords.CountAsync(m => m.EndpointId == setup.Endpoint.Id));
        Assert.Equal(ranOut ? null : "Work for the old client", endpoint.MaintenanceReason);
        Assert.Equal(ranOut, endpoint.MaintenanceStartedAt is null && endpoint.MaintenanceEndsAt is null && endpoint.MaintenanceStartedByName is null);
    }

    [Theory]
    [InlineData("job")]
    [InlineData("session")]
    [InlineData("same_client")]
    public async Task A_move_is_refused_and_changes_nothing(string reason)
    {
        var setup = await SetupAsync();
        await using (var db = _db.DbFactory.CreateSystem())
        {
            if (reason == "job")
            {
                db.Jobs.Add(await JobAsync(setup, JobState.Queued));
            }
            else if (reason == "session")
            {
                var (session, participant) = await SessionAsync(setup, ended: false);
                db.RemoteSessions.Add(session);
                db.RemoteSessionParticipants.Add(participant);
            }
            else
            {
                setup = setup with { Target = await _db.CreateSiteAsync(setup.From.Id, "Other") };
            }

            await db.SaveChangesAsync();
        }

        Assert.Equal(reason, await MoveAsync(setup));
        await using var read = _db.DbFactory.CreateSystem();
        Assert.Equal((setup.From.Id, setup.Source.Id), await read.Endpoints.Where(e => e.Id == setup.Endpoint.Id)
            .Select(e => new ValueTuple<Guid, Guid>(e.ClientId, e.SiteId)).SingleAsync());
    }

    [Theory]
    [InlineData("fleeto_web", true)]
    [InlineData("fleeto_gateway", false)]
    [InlineData("fleeto_signer", false)]
    [InlineData("fleeto_workers", false)]
    public async Task Only_web_moves_an_endpoint_and_only_through_the_function(string role, bool allowed)
    {
        var setup = await SetupAsync();
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        async Task<PostgresException?> TryAsync(string sql)
        {
#pragma warning disable CA2100 // test-only statements built from constants and generated ids
            await using var command = new NpgsqlCommand("SAVEPOINT s; " + sql, connection, transaction);
#pragma warning restore CA2100
            try
            {
                await command.ExecuteNonQueryAsync();
                return null;
            }
            catch (PostgresException error)
            {
                await using var back = new NpgsqlCommand("ROLLBACK TO SAVEPOINT s", connection, transaction);
                await back.ExecuteNonQueryAsync();
                return error;
            }
        }

        foreach (var name in Hosting.DatabaseRoles.Application)
        {
            Assert.Null(await TryAsync($"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{name}') THEN CREATE ROLE {name} NOLOGIN; END IF; END $$;"));
        }

        Assert.Null(await TryAsync(DatabaseGrants.BuildSql()));
        Assert.Null(await TryAsync($"SET LOCAL ROLE {role}"));

        // Pretending to be the function does not help an application role.
        Assert.NotNull(await TryAsync($"""
            SELECT set_config('fleeto.moving_endpoint', '{setup.Endpoint.Id}', true);
            UPDATE "Endpoints" SET "ClientId" = '{setup.To.Id}', "SiteId" = '{setup.Target.Id}' WHERE "Id" = '{setup.Endpoint.Id}'
            """));

        Assert.NotNull(await TryAsync($"""UPDATE "Endpoints" SET "MovedFromClientId" = '{setup.To.Id}' WHERE "Id" = '{setup.Endpoint.Id}' """));

        var moved = await TryAsync($"SELECT fleeto_move_endpoint('{setup.Endpoint.Id}', '{setup.Target.Id}', false, now())");
        Assert.Equal(allowed, moved is null);
        Assert.Null(await TryAsync("RESET ROLE"));
#pragma warning disable CA2100 // generated ids
        await using var count = new NpgsqlCommand($"""SELECT count(*) FROM "Endpoints" WHERE "Id" = '{setup.Endpoint.Id}' AND "ClientId" = '{setup.To.Id}' """,
            connection, transaction);
#pragma warning restore CA2100
        Assert.Equal(allowed ? 1L : 0L, await count.ExecuteScalarAsync());
    }
}
