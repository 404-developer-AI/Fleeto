using System.Text.RegularExpressions;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Hosting;
using Fleeto.Infrastructure.Settings;
using Fleeto.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

// Every statement here is a constant of this test class, with values as parameters.
#pragma warning disable CA2100

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// What each container may write of the rows fleeto-signer decides on (<see cref="RoleWriteLimitSql"/>), acting as its database role with the
/// grants of production.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed partial class RoleWriteLimitTests
{
    private const string Web = DatabaseRoles.Web;
    private const string Gateway = DatabaseRoles.Gateway;
    private const string Signer = DatabaseRoles.Signer;
    private const string Workers = DatabaseRoles.Workers;

    private readonly TestDatabase _db;

    public RoleWriteLimitTests(DatabaseFixture fixture) => _db = fixture.Database;

    private DateTime Now => _db.Time.GetUtcNow().UtcDateTime;

    private async Task AllowedAsync(string role, string sql, params object[] values) =>
        Assert.Null(await SigningBindingTests.AsRoleAsync(_db, role, sql, values));

    private async Task RefusedAsync(string role, string sql, params object[] values) =>
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await SigningBindingTests.AsRoleAsync(_db, role, sql, values))?.SqlState);

    /// <summary>
    /// Every setting, and whether the workers write it. A new setting has to be added here, and to <see cref="RoleWriteLimitSql.Settings"/>
    /// when the workers write it.
    /// </summary>
    private static readonly Dictionary<string, SettingWriter> SettingWriters = new()
    {
        [SettingKeys.Smtp] = SettingWriter.Web,
        [SettingKeys.EmailProvider] = SettingWriter.Web,
        [SettingKeys.Graph] = SettingWriter.Web,
        [SettingKeys.CredentialWarningPrefix] = SettingWriter.Workers,
        [SettingKeys.EntraSignIn] = SettingWriter.Web,
        [SettingKeys.WebKeySince] = SettingWriter.WebOnce,
        [SettingKeys.Backup] = SettingWriter.Web,
        [SettingKeys.BackupRequestedAt] = SettingWriter.Web,
        [SettingKeys.LicenseLastState] = SettingWriter.Workers,
        [SettingKeys.SecurityMonitor] = SettingWriter.Web,
        [SettingKeys.CrowdSecFeed] = SettingWriter.Web,
        [SettingKeys.InstanceHealthQueries] = SettingWriter.Workers,
        [SettingKeys.RetentionCheckResultsDays] = SettingWriter.Web,
        [SettingKeys.RetentionEndedVulnerabilitiesMonths] = SettingWriter.Web,
        [SettingKeys.RetentionResolvedAlertsMonths] = SettingWriter.Web,
        [SettingKeys.EndOfLifeSchedule] = SettingWriter.WorkersDefault,
        [SettingKeys.EndOfLifePeriodMonths] = SettingWriter.Web,
        [SettingKeys.JobAdminNoticeAbove] = SettingWriter.Web,
        [SettingKeys.PatchManager] = SettingWriter.Web,
        [SettingKeys.StatusHost] = SettingWriter.Web,
        [SettingKeys.StatusPageLook] = SettingWriter.Web,
        [SettingKeys.StatusHostState] = SettingWriter.Workers,
        [SettingKeys.StatusUpdateAnnouncedAt] = SettingWriter.Workers,
        [SettingKeys.StatusKeyRenewalAskedAt] = SettingWriter.WorkersEmpty,
        [SettingKeys.StatusHostLeft] = SettingWriter.WorkersEmpty,
        [SettingKeys.StatusHostLeftPrefix] = SettingWriter.WorkersEmpty,
        ["license.latest-seen-time"] = SettingWriter.Workers,
        ["license.grace-email-sent-on"] = SettingWriter.Workers
    };

    private enum SettingWriter
    {
        Web,
        WebOnce,
        Workers,
        WorkersDefault,
        WorkersEmpty
    }

    [Fact]
    public async Task The_workers_write_only_the_settings_that_are_theirs()
    {
        var keys = typeof(SettingKeys).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.Empty(keys.Except(SettingWriters.Keys));

        const string insert = """INSERT INTO "Settings" ("Key", "Value", "IsEncrypted", "UpdatedAt") VALUES ($1, $2, false, now())""";
        const string update = """UPDATE "Settings" SET "Value" = $2 WHERE "Key" = $1""";
        foreach (var (name, writer) in SettingWriters)
        {
            // Its own row, so the settings of other tests stay as they are; a prefix stands for a key that starts with it.
            var key = name.EndsWith('.') || name.EndsWith(':') ? name + "test" : name;
            await using var db = _db.DbFactory.CreateSystem();
            var before = await db.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Key == key);
            await db.Settings.Where(s => s.Key == key).ExecuteDeleteAsync();

            var workersInsert = writer is SettingWriter.Workers or SettingWriter.WorkersDefault;
            await (workersInsert ? AllowedAsync(Workers, insert, key, "value") : RefusedAsync(Workers, insert, key, "value"));
            await AllowedAsync(Web, insert, key, "value");

            db.Settings.Add(new Setting { Key = key, Value = "value", UpdatedAt = Now });
            await db.SaveChangesAsync();
            await (writer == SettingWriter.Workers ? AllowedAsync(Workers, update, key, "other") : RefusedAsync(Workers, update, key, "other"));
            await (writer is SettingWriter.Workers or SettingWriter.WorkersEmpty ? AllowedAsync(Workers, update, key, "") : RefusedAsync(Workers, update, key, ""));
            await RefusedAsync(Workers, """UPDATE "Settings" SET "Key" = 'license.last-state-2' WHERE "Key" = $1""", key);
            await (writer == SettingWriter.WebOnce ? RefusedAsync(Web, update, key, "other") : AllowedAsync(Web, update, key, "other"));
            if (writer == SettingWriter.WebOnce)
            {
                await RefusedAsync(Web, """DELETE FROM "Settings" WHERE "Key" = $1""", key);
                await RefusedAsync(Web, """UPDATE "Settings" SET "Key" = 'something.else' WHERE "Key" = $1""", key);
            }

            await db.Settings.Where(s => s.Key == key).ExecuteDeleteAsync();
            if (before is not null)
            {
                db.ChangeTracker.Clear();
                db.Settings.Add(before);
                await db.SaveChangesAsync();
            }
        }

        await RefusedAsync(Workers, insert, "a.setting-of-later", "value");
    }

    private async Task<Endpoint> EndpointAsync()
    {
        var client = await _db.CreateClientAsync();
        return await _db.CreateEndpointAsync(await _db.CreateSiteAsync(client.Id), EndpointTier.Managed);
    }

    private async Task<Job> JobAsync(Endpoint endpoint, JobState state)
    {
        var user = await _db.CreateUserAsync(FleetoRoles.Technician);
        var (script, version) = await _db.CreateScriptAsync(endpoint.ClientId, user.Id);
        var signed = state != JobState.PendingSignature;
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = Guid.NewGuid(), ScriptId = script.Id,
            ScriptVersionId = version.Id, ScriptName = script.Name, ScriptVersionNumber = 1, Language = script.Language, ScriptSha256 = version.Sha256,
            TimeoutSeconds = 600, MaxOutputBytes = 1024, CreatedAt = Now, ValidUntil = Now.AddHours(1), InitiatedByUserId = user.Id,
            InitiatedByName = "Tess", State = state, Payload = signed ? [1] : null, Signature = signed ? new byte[64] : null,
            SigningKeyId = signed ? "key" : null, SignedAt = signed ? Now : null
        };
        await using var db = _db.DbFactory.CreateSystem();
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    [Fact]
    public async Task The_workers_change_only_the_online_state_of_an_endpoint()
    {
        var endpoint = await EndpointAsync();
        await AllowedAsync(Workers, """
            UPDATE "Endpoints" SET "IsOnline" = NOT "IsOnline", "LastSeenAt" = now(), "WatchdogOnline" = NOT "WatchdogOnline",
              "WatchdogLastSeenAt" = now(), "ApprovalNotifiedAt" = now(), "UpdatedAt" = now() WHERE "Id" = $1
            """, endpoint.Id);
        foreach (var change in new[]
                 {
                     """ "ClassOverride" = 'Server' """, """ "DetectedClass" = CASE "DetectedClass" WHEN 'Server' THEN 'Workstation' ELSE 'Server' END """,
                     """ "Hostname" = 'other' """, """ "AgentVersion" = '99.0.0' """, """ "OsName" = 'other' """, """ "ConfigVersion" = "ConfigVersion" + 1 """
                 })
        {
            await RefusedAsync(Workers, $"""UPDATE "Endpoints" SET {change} WHERE "Id" = $1""", endpoint.Id);
        }
    }

    [Fact]
    public async Task A_new_job_waits_for_its_signature_and_only_the_gateway_says_how_it_ran()
    {
        var endpoint = await EndpointAsync();
        var queued = (await JobAsync(endpoint, JobState.Queued)).Id;
        var ended = (await JobAsync(endpoint, JobState.Failed)).Id;

        await AllowedAsync(Gateway, """UPDATE "Jobs" SET "State" = 'Succeeded', "ExitCode" = 0, "Result" = 'Exited', "StartedAt" = now(), "CompletedAt" = now() WHERE "Id" = $1""", queued);
        foreach (var role in new[] { Web, Signer, Workers })
        {
            await RefusedAsync(role, """UPDATE "Jobs" SET "State" = 'Succeeded' WHERE "Id" = $1""", queued);
            await RefusedAsync(role, """UPDATE "Jobs" SET "ExitCode" = 0 WHERE "Id" = $1""", queued);
        }

        await AllowedAsync(Workers, """UPDATE "Jobs" SET "State" = 'Expired', "CompletedAt" = now() WHERE "Id" = $1""", queued);
        await RefusedAsync(Workers, """UPDATE "Jobs" SET "State" = 'Cancelled' WHERE "Id" = $1""", queued);
        await RefusedAsync(Workers, """UPDATE "Jobs" SET "State" = 'Lost' WHERE "Id" = $1""", ended);
        await RefusedAsync(Workers, """UPDATE "Jobs" SET "SignedAt" = NULL WHERE "Id" = $1""", ended);

        const string copy = """
            INSERT INTO "Jobs" SELECT (jsonb_populate_record(j, jsonb_build_object('Id', gen_random_uuid(), 'State', $2::text, 'Payload', NULL,
              'Signature', NULL, 'SigningKeyId', NULL, 'SignedAt', $3::text))).* FROM "Jobs" j WHERE "Id" = $1
            """;
        await AllowedAsync(Web, copy, queued, "PendingSignature", DBNull.Value);
        await RefusedAsync(Web, copy, queued, "Queued", DBNull.Value);
        await RefusedAsync(Web, copy, queued, "PendingSignature", "2026-01-01T00:00:00Z");
    }

    [Fact]
    public async Task A_revocation_is_final_and_web_changes_nothing_else_of_a_certificate()
    {
        var endpoint = await EndpointAsync();
        var (valid, revoked) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = _db.DbFactory.CreateSystem())
        {
            foreach (var id in new[] { valid, revoked })
            {
                db.AgentCertificates.Add(new AgentCertificate
                {
                    Id = id, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, SerialNumber = id.ToString("N"), Fingerprint = id.ToString("N") + id.ToString("N"),
                    PublicKeyFingerprint = id.ToString("N") + id.ToString("N"), IssuedAt = Now, ExpiresAt = Now.AddDays(90),
                    RevokedAt = id == revoked ? Now : null, RevokedReason = id == revoked ? "Stolen laptop" : null
                });
            }

            await db.SaveChangesAsync();
        }

        await AllowedAsync(Web, """UPDATE "AgentCertificates" SET "RevokedAt" = now(), "RevokedReason" = 'x' WHERE "Id" = $1""", valid);
        await RefusedAsync(Web, """UPDATE "AgentCertificates" SET "ExpiresAt" = now() WHERE "Id" = $1""", valid);
        foreach (var role in new[] { Web, Signer })
        {
            await RefusedAsync(role, """UPDATE "AgentCertificates" SET "RevokedAt" = NULL WHERE "Id" = $1""", revoked);
            await RefusedAsync(role, """UPDATE "AgentCertificates" SET "RevokedReason" = '' WHERE "Id" = $1""", revoked);
        }
    }

    [Fact]
    public async Task The_workers_never_change_what_a_user_asked_for_in_a_deployment_by_Fleeto()
    {
        var endpoint = await EndpointAsync();
        async Task<Guid> DeploymentAsync(PatchEngine engine)
        {
            var id = Guid.NewGuid();
            await using var db = _db.DbFactory.CreateSystem();
            db.PatchDeployments.Add(new PatchDeployment
            {
                Id = id, ClientId = endpoint.ClientId, BatchId = Guid.NewGuid(), Engine = engine, Scope = PatchDeploymentScope.Specified,
                State = PatchDeploymentState.Requested, RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tess", RequestedAt = Now,
                Updates = [new PatchDeploymentUpdate { Id = Guid.NewGuid(), ClientId = endpoint.ClientId, ExternalUpdateId = "u1", Name = "One" }]
            });
            await db.SaveChangesAsync();
            return id;
        }

        var fleeto = await DeploymentAsync(PatchEngine.Fleeto);
        var action1 = await DeploymentAsync(PatchEngine.Action1);
        await AllowedAsync(Workers, """UPDATE "PatchDeployments" SET "State" = 'Running' WHERE "Id" = $1""", fleeto);
        foreach (var change in new[] { """ "Scope" = 'AllMissing' """, """ "AutoReboot" = NOT "AutoReboot" """, """ "RequestedByUserId" = gen_random_uuid() """, """ "Engine" = 'Action1' """ })
        {
            await RefusedAsync(Workers, $"""UPDATE "PatchDeployments" SET {change} WHERE "Id" = $1""", fleeto);
        }

        await RefusedAsync(Workers, """UPDATE "PatchDeployments" SET "Engine" = 'Fleeto' WHERE "Id" = $1""", action1);
        await RefusedAsync(Workers, """UPDATE "PatchDeploymentUpdates" SET "ExternalUpdateId" = 'other' WHERE "DeploymentId" = $1""", fleeto);
        await RefusedAsync(Workers, """DELETE FROM "PatchDeploymentUpdates" WHERE "DeploymentId" = $1""", fleeto);
        // Retention removes the whole deployment, its updates with it.
        await AllowedAsync(Workers, """DELETE FROM "PatchDeployments" WHERE "Id" = $1""", fleeto);

        const string insert = """
            INSERT INTO "PatchDeployments" SELECT (jsonb_populate_record(d, jsonb_build_object('Id', gen_random_uuid(), 'RequestedByUserId', $2::uuid))).*
            FROM "PatchDeployments" d WHERE "Id" = $1
            """;
        await RefusedAsync(Workers, insert, fleeto, Guid.NewGuid());
    }

    [Fact]
    public async Task Only_the_workers_write_the_link_of_the_Action1_agent()
    {
        var client = await _db.CreateClientAsync();
        var integration = Guid.NewGuid();
        var made = false;
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        async Task<string> AsAsync(string role, string sql)
        {

            await using var command = new NpgsqlCommand($"SET LOCAL ROLE {role}; {sql}; RESET ROLE;", connection, transaction);

            command.Parameters.AddWithValue("client", client.Id);
            await command.ExecuteNonQueryAsync();
            await using var read = new NpgsqlCommand("""SELECT "AgentInstallerUrl" FROM "IntegrationMappings" WHERE "ClientId" = @client""", connection, transaction);
            read.Parameters.AddWithValue("client", client.Id);
            return (string)(await read.ExecuteScalarAsync())!;
        }

        await using (var setup = new NpgsqlCommand(string.Join('\n', DatabaseRoles.Application.Select(r =>
                         $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;")) +
                         DatabaseGrants.BuildSql(), connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        await using (var db = _db.DbFactory.CreateSystem())
        {
            integration = await db.Integrations.Where(i => i.Type == IntegrationType.Action1).Select(i => i.Id).FirstOrDefaultAsync();
            if (integration == Guid.Empty)
            {
                made = true;
                integration = Guid.NewGuid();
                db.Integrations.Add(new Integration { Id = integration, Type = IntegrationType.Action1, Region = Action1Region.Europe, EncryptedCredentials = "x", CreatedAt = Now, UpdatedAt = Now });
            }

            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), ClientId = client.Id, IntegrationId = integration, ExternalTenantId = "org-" + client.Code, CreatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal("", await AsAsync(Web, """UPDATE "IntegrationMappings" SET "AgentInstallerUrl" = 'https://web.example/a.msi' WHERE "ClientId" = @client"""));
        Assert.Equal("https://a.example/a.msi", await AsAsync(Workers, """UPDATE "IntegrationMappings" SET "AgentInstallerUrl" = 'https://a.example/a.msi' WHERE "ClientId" = @client"""));
        Assert.Equal("https://a.example/a.msi", await AsAsync(Web, """UPDATE "IntegrationMappings" SET "AgentInstallerUrl" = 'https://web.example/a.msi' WHERE "ClientId" = @client"""));
        Assert.Equal("", await AsAsync(Web, """UPDATE "IntegrationMappings" SET "ExternalTenantId" = 'org-other' WHERE "ClientId" = @client"""));

        await transaction.RollbackAsync();
        if (made)
        {
            // Other tests of this database make their own.
            await using var db = _db.DbFactory.CreateSystem();
            await db.Integrations.Where(i => i.Id == integration).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Only_web_confirms_an_installer_link_and_asks_for_the_removal_of_an_integration()
    {
        var client = await _db.CreateClientAsync();
        var integration = Guid.NewGuid();
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        async Task<string?> AsAsync(string role, string sql)
        {
            await using var command = new NpgsqlCommand($"SAVEPOINT step; SET LOCAL ROLE {role}; {sql}; RESET ROLE;", connection, transaction);
            command.Parameters.AddWithValue("id", integration);
            try
            {
                await command.ExecuteNonQueryAsync();
                return null;
            }
            catch (PostgresException ex)
            {
                await using var back = new NpgsqlCommand("ROLLBACK TO SAVEPOINT step", connection, transaction);
                await back.ExecuteNonQueryAsync();
                return ex.SqlState;
            }
        }

        await using (var setup = new NpgsqlCommand(string.Join('\n', DatabaseRoles.Application.Select(r =>
                         $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;")) +
                         DatabaseGrants.BuildSql(), connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        // In the transaction only, so the other tests of this database keep their own integration.
        await using (var seed = new NpgsqlCommand("""
            DELETE FROM "Integrations";
            INSERT INTO "Integrations" ("Id", "Type", "Region", "EncryptedCredentials", "CredentialName", "Status", "Enabled", "FollowClients", "CreatedAt", "UpdatedAt")
              VALUES (@id, 'Action1', 'Europe', 'x', 'key', 'Ok', true, false, now(), now());
            INSERT INTO "IntegrationMappings" ("Id", "IntegrationId", "ClientId", "ExternalTenantId", "ExternalTenantName", "AgentInstallerUrl", "SyncedName", "CreatedAt")
              VALUES (gen_random_uuid(), @id, @client, 'org', 'org', 'https://app.eu.action1.com/a.msi', '', now());
            """, connection, transaction))
        {
            seed.Parameters.AddWithValue("id", integration);
            seed.Parameters.AddWithValue("client", client.Id);
            await seed.ExecuteNonQueryAsync();
        }

        const string confirm = """UPDATE "IntegrationMappings" SET "AgentInstallerConfirmedSha256" = 'abc', "AgentInstallerConfirmedAt" = now() WHERE "IntegrationId" = @id""";
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsAsync(Workers, confirm));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsAsync("fleeto_signer", confirm));
        Assert.Null(await AsAsync(Web, confirm));
        // The workers still store a link, and a confirmation they did not write stays as it is.
        Assert.Null(await AsAsync(Workers, """UPDATE "IntegrationMappings" SET "AgentInstallerUrl" = 'https://app.eu.action1.com/b.msi' WHERE "IntegrationId" = @id"""));

        const string delete = """DELETE FROM "Integrations" WHERE "Id" = @id""";
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsAsync(Workers, delete));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await AsAsync(Workers, """UPDATE "Integrations" SET "RemovalRequestedAt" = now() WHERE "Id" = @id"""));
        Assert.Null(await AsAsync(Workers, """UPDATE "Integrations" SET "Status" = 'Failing' WHERE "Id" = @id"""));
        Assert.Null(await AsAsync(Web, """UPDATE "Integrations" SET "RemovalRequestedAt" = now() WHERE "Id" = @id"""));
        Assert.Null(await AsAsync(Workers, delete));
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task The_workers_and_the_signer_write_audit_entries_only_in_their_own_name()
    {
        const string insert = """
            INSERT INTO "AuditEntries" ("Time", "ActorType", "ActorId", "ActorName", "Action", "TargetType", "TargetId", "DetailsJson")
            VALUES (now() - interval '1 year', $1, $2, $3, 'job.signed', 'Job', 'x', '{}')
            """;
        await AllowedAsync(Workers, insert, "System", "fleeto-workers", "fleeto-workers");
        await AllowedAsync(Signer, insert, "System", "fleeto-signer", "fleeto-signer");
        await AllowedAsync(Signer, insert, "Agent", Guid.NewGuid().ToString(), "WS-1");
        foreach (var role in new[] { Workers, Signer })
        {
            await RefusedAsync(role, insert, "User", Guid.NewGuid().ToString(), "Tess");
            await RefusedAsync(role, insert, "System", "fleeto-gateway", "fleeto-gateway");
        }
    }

    [Fact]
    public async Task The_database_numbers_and_dates_audit_entries_and_signing_requests()
    {
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand("""
            DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'fleeto_workers') THEN CREATE ROLE fleeto_workers NOLOGIN; END IF; END $$;
            """ + DatabaseGrants.BuildSql() + """
            SET LOCAL ROLE fleeto_workers;
            INSERT INTO "AuditEntries" ("Id", "Time", "ActorType", "ActorId", "ActorName", "Action", "TargetType", "TargetId", "DetailsJson")
            OVERRIDING SYSTEM VALUE
            VALUES (9000000000000, now() + interval '1 year', 'System', 'fleeto-workers', 'fleeto-workers', 'job.created', 'Job', 'number-test', '{}');
            INSERT INTO "SigningRequests" ("Id", "Kind", "Payload", "RequestedBy", "State", "CreatedAt")
            VALUES (gen_random_uuid(), 'AgentConfig', '', 'number-test', 'Pending', now() - interval '1 year');
            RESET ROLE;
            """, connection, transaction))
        {
            await insert.ExecuteNonQueryAsync();
        }

        await using var read = new NpgsqlCommand("""
            SELECT (SELECT "Time" = now() AND "Id" < 9000000000000 FROM "AuditEntries" WHERE "TargetId" = 'number-test')
               AND (SELECT "CreatedAt" = now() FROM "SigningRequests" WHERE "RequestedBy" = 'number-test')
            """, connection, transaction);
        Assert.True((bool)(await read.ExecuteScalarAsync())!);
    }

    /// <summary>A name the workers start to use needs the same change in the trigger (fleeto_audit_gateway).</summary>
    [Fact]
    public void Every_name_the_workers_audit_with_is_known_to_the_database()
    {
        var directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "Fleeto.sln")) && !File.Exists(Path.Combine(directory, "Fleeto.slnx")))
        {
            directory = Path.GetDirectoryName(directory)!;
        }

        var found = Directory.EnumerateFiles(Path.Combine(directory, "src", "Fleeto.Workers"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => SystemActor().Matches(File.ReadAllText(f))).Select(m => (m.Groups[1].Value, m.Groups[2].Value)).Distinct().ToList();
        Assert.Contains(("fleeto-workers", "fleeto-workers"), found);
        Assert.All(found, name => Assert.Contains($"('{name.Item1}', '{name.Item2}')", RoleWriteLimitSql.Up, StringComparison.Ordinal));
    }

    [GeneratedRegex("""AuditActorType\.System,\s*"([^"]+)",\s*"([^"]+)""")]
    private static partial Regex SystemActor();

    [Fact]
    public async Task What_the_signer_signed_is_written_and_removed_by_the_signer_alone()
    {
        foreach (var table in new[] { "SignedTaskSteps", "SignedPatchRounds", "EnrolledKeys" })
        {
            foreach (var role in new[] { Web, Gateway, Workers })
            {
                await RefusedAsync(role, $"""DELETE FROM "{table}" """);
                await RefusedAsync(role, $"""INSERT INTO "{table}" DEFAULT VALUES""");
            }
        }
    }

    [Fact]
    public async Task A_planned_restart_names_a_job_only_when_it_starts()
    {
        var endpoint = await EndpointAsync();
        var job = (await JobAsync(endpoint, JobState.Queued)).Id;
        async Task<Guid> RestartAsync(EndpointRestartState state)
        {
            var id = Guid.NewGuid();
            await using var db = _db.DbFactory.CreateSystem();
            db.EndpointRestarts.Add(new EndpointRestart
            {
                Id = id, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, DueAt = Now, State = state, RequestedByUserId = Guid.NewGuid(),
                RequestedByName = "Tess", RequestedAt = Now, ClosedAt = state == EndpointRestartState.Completed ? Now : null
            });
            await db.SaveChangesAsync();
            return id;
        }

        await RefusedAsync(Workers, """UPDATE "EndpointRestarts" SET "JobId" = $2 WHERE "Id" = $1""", await RestartAsync(EndpointRestartState.Completed), job);
        var planned = await RestartAsync(EndpointRestartState.Planned);
        await RefusedAsync(Workers, """UPDATE "EndpointRestarts" SET "JobId" = $2 WHERE "Id" = $1""", planned, job);
        await AllowedAsync(Workers, """UPDATE "EndpointRestarts" SET "JobId" = $2, "State" = 'Started' WHERE "Id" = $1""", planned, job);
    }

    [Fact]
    public async Task Who_asked_for_an_uninstall_never_changes()
    {
        var id = Guid.NewGuid();
        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.AgentUninstalls.Add(new AgentUninstall
            {
                Id = id, ClientId = Guid.NewGuid(), ClientCode = "ACME", EndpointId = Guid.NewGuid(), Hostname = "WS-1", Fingerprints = [new string('a', 64)],
                RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tess", RequestedAt = Now, ExpiresAt = Now.AddDays(30)
            });
            await db.SaveChangesAsync();
        }

        foreach (var column in new[] { "RequestedByName", "Hostname", "ClientCode" })
        {
            await RefusedAsync(Signer, $"""UPDATE "AgentUninstalls" SET "{column}" = 'other' WHERE "Id" = $1""", id);
        }
    }

    /// <summary>A temporary table with the name of a real one must not answer the questions of a rule.</summary>
    [Fact]
    public async Task A_temporary_table_never_takes_the_place_of_a_real_one_in_a_rule()
    {
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var grants = new NpgsqlCommand(string.Join('\n', DatabaseRoles.Application.Select(r =>
                         $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;")) +
                         DatabaseGrants.BuildSql(), connection, transaction))
        {
            await grants.ExecuteNonQueryAsync();
        }

        await using var open = new NpgsqlCommand("""
            SELECT string_agg(p.proname, ', ') FROM pg_proc p WHERE p.pronamespace = 'public'::regnamespace AND p.proname LIKE 'fleeto\_%'
              AND p.prorettype = 'trigger'::regtype AND p.proconfig IS NULL
            """, connection, transaction);
        Assert.Equal(DBNull.Value, await open.ExecuteScalarAsync());

        await using var configured = new NpgsqlCommand("""
            SELECT bool_and(has.path LIKE '%pg_temp') FROM pg_proc p, unnest(p.proconfig) AS has(path)
            WHERE p.pronamespace = 'public'::regnamespace AND p.proname = 'fleeto_patch_deployment_updates' AND has.path LIKE 'search_path=%'
            """, connection, transaction);
        Assert.Equal(true, await configured.ExecuteScalarAsync());

        // Also of a function that reads no table: a temporary type would take the place of a built-in one in its casts.
        await using var type = new NpgsqlCommand("""
            CREATE DOMAIN pg_temp.text AS pg_catalog.varchar;
            SELECT bool_and(EXISTS (SELECT 1 FROM unnest(p.proconfig) AS has(path) WHERE has.path = 'search_path=pg_catalog, public, pg_temp'))
            FROM pg_proc p WHERE p.pronamespace = 'public'::regnamespace AND p.proname LIKE 'fleeto\_%' AND p.prorettype = 'trigger'::regtype
            """, connection, transaction);
        Assert.Equal(true, await type.ExecuteScalarAsync());
    }
}
