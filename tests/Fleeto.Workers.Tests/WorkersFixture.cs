using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Hosting;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Settings;
using Fleeto.Testing;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Checks;
using Fleeto.Workers.Configuration;
using Fleeto.Infrastructure.Email;
using Fleeto.Workers.Email;
using Fleeto.Workers.Endpoints;
using Fleeto.Workers.Hosting;
using Fleeto.Workers.Licensing;
using Fleeto.Workers.Options;
using Fleeto.Workers.Retention;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Fleeto.Workers.Tests;

[CollectionDefinition(Name)]
public sealed class WorkersCollection : ICollectionFixture<WorkersFixture>
{
    public const string Name = "workers";
}

/// <summary>One migrated test database for every workers test, plus builders for the services under test.</summary>
public sealed class WorkersFixture : IAsyncLifetime
{
    private TestDatabase? _db;

    public TestDatabase Db => _db ?? throw new InvalidOperationException("The fixture is not initialised.");

    public async Task InitializeAsync() => _db = await TestDatabase.CreateAsync("workers");

    public async Task DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    public DateTime Now => Db.Time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// A data source whose sessions run as the workers role, with the grants of <see cref="DatabaseGrants"/> and the database privileges
    /// <c>10-fleeto-roles.sh</c> leaves: nothing for PUBLIC, so a privilege the workers lack fails the test as it fails on a VPS.
    /// <paramref name="withTemporary"/> false takes TEMPORARY from the workers too, as on an instance before the workers were given it.
    /// </summary>
    public async Task<NpgsqlDataSource> WorkersRoleAsync(bool withTemporary = true)
    {
        var roles = string.Join('\n', DatabaseRoles.Application.Select(r =>
            $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;"));
        var revoke = withTemporary ? "" : $"EXECUTE format('REVOKE TEMPORARY ON DATABASE %I FROM {DatabaseRoles.Workers}', current_database());";
        await using (var command = Db.DataSource.CreateCommand($"""
                         {roles}
                         {DatabaseGrants.BuildSql()}
                         DO $$ BEGIN EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', current_database()); {revoke} END $$;
                         """))
        {
            await command.ExecuteNonQueryAsync();
        }

        // The superuser connects and every session runs as the workers role.
        var builder = new NpgsqlConnectionStringBuilder(Db.ConnectionString) { Options = "-c role=" + DatabaseRoles.Workers };
        return new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
    }

    public SettingsStore Settings() => new(Db.DbFactory, Db.SecretProtector, Db.Time);

    public WorkerHeartbeat Heartbeat() => new(Db.Time);

    public ClockGuard Clock() => new(Db.DbFactory, Db.Time);

    public ConfigChangeFanoutService Fanout() =>
        new(Db.DbFactory, Db.Bus, Heartbeat(), Db.Time, NullLogger<ConfigChangeFanoutService>.Instance);

    public CheckEvaluationService CheckEvaluation(CheckEvaluationOptions? options = null) =>
        new(Db.DbFactory, Db.Bus, Db.Licenses, new AlertNotificationService(Db.Time), MsOptions.Create(options ?? new CheckEvaluationOptions()),
            Heartbeat(), Db.Time, NullLogger<CheckEvaluationService>.Instance);

    public CheckRunRequestService CheckRunRequests() =>
        new(Db.DbFactory, Db.Bus, Db.Licenses, new AlertNotificationService(Db.Time), Heartbeat(), Db.Time,
            NullLogger<CheckRunRequestService>.Instance);

    public StorageScanService StorageScans() =>
        new(Db.DbFactory, Db.Bus, Heartbeat(), Db.Time, NullLogger<StorageScanService>.Instance);

    public Integrations.FleetoDeploymentService FleetoDeployments() =>
        new(Db.DbFactory, Db.Bus, new AlertNotificationService(Db.Time), Heartbeat(), Db.Time, NullLogger<Integrations.FleetoDeploymentService>.Instance);

    public Integrations.PatchRoundService PatchRounds() =>
        new(Db.DbFactory, Db.Bus, Db.Licenses, Heartbeat(), Db.Time, NullLogger<Integrations.PatchRoundService>.Instance);

    public Integrations.PatchScanWriter PatchScans() =>
        new(Db.DbFactory, Db.Bus, new AlertNotificationService(Db.Time), Db.Licenses, Heartbeat(), Db.Time,
            NullLogger<Integrations.PatchScanWriter>.Instance);

    public Dashboards.DashboardCountService DashboardCounts() =>
        new(Db.DbFactory, Heartbeat(), Db.Time, NullLogger<Dashboards.DashboardCountService>.Instance);

    public AlertHoldService AlertHolds() =>
        new(Db.DbFactory, Db.Bus, new AlertNotificationService(Db.Time), Heartbeat(), Db.Time, NullLogger<AlertHoldService>.Instance);

    public EndpointHealthService EndpointHealth() =>
        new(Db.DbFactory, Db.Bus, Db.Licenses, new AlertNotificationService(Db.Time), Heartbeat(), Db.Time,
            NullLogger<EndpointHealthService>.Instance);

    public StatusPages.StatusPageService StatusPages() =>
        new(Db.DbFactory, Db.Licenses, Heartbeat(), Db.Time, NullLogger<StatusPages.StatusPageService>.Instance);

    public StatusPages.StatusTargetService StatusTargets(Fleeto.StatusPages.ProbeOutcome outcome) =>
        new(Db.DbFactory, Db.Licenses, Settings(), Heartbeat(), Db.Time, NullLogger<StatusPages.StatusTargetService>.Instance,
            (_, _) => Task.FromResult(new Fleeto.StatusPages.ProbeResult(outcome)));

    public StatusPages.StatusTargetService StatusTargets(Func<Fleeto.StatusPages.MeasuringTarget, Fleeto.StatusPages.ProbeResult> measure) =>
        new(Db.DbFactory, Db.Licenses, Settings(), Heartbeat(), Db.Time, NullLogger<StatusPages.StatusTargetService>.Instance,
            (target, _) => Task.FromResult(measure(target)));

    public StatusPages.UpdateAnnouncer UpdateAnnouncer(HttpMessageHandler handler) =>
        new(Db.DbFactory, Settings(), new StatusPages.StatusKeyStore(Db.DbFactory, Db.SecretProtector, Db.Time), new StatusPages.StatusHostClient(handler), Db.Time);

    public StatusPages.StatusPublishService StatusPublish(HttpMessageHandler handler) =>
        new(Db.DbFactory, Db.Licenses, Settings(), new StatusPages.StatusKeyStore(Db.DbFactory, Db.SecretProtector, Db.Time),
            new StatusPages.StatusHostClient(handler), Heartbeat(), Db.Time, NullLogger<StatusPages.StatusPublishService>.Instance);

    public MaintenanceExpiryService MaintenanceExpiry() =>
        new(Db.DbFactory, Db.Bus, Heartbeat(), Db.Time, NullLogger<MaintenanceExpiryService>.Instance);

    public EndpointEventService EndpointEvents() =>
        new(Db.DbFactory, Db.Bus, new AlertNotificationService(Db.Time), Heartbeat(), Db.Time, NullLogger<EndpointEventService>.Instance);

    public OutboxEmailService Outbox(IEmailTransportFactory transports, EmailOptions? options = null) =>
        new(Db.DbFactory, Db.Bus, transports, Bundler(), MsOptions.Create(options ?? new EmailOptions { CircuitBreakerFailures = 1000 }), Heartbeat(),
            Db.Time, NullLogger<OutboxEmailService>.Instance);

    public Fleeto.Workers.Alerts.NotificationBundler Bundler() => new(Db.DbFactory, Db.Time, NullLogger<Fleeto.Workers.Alerts.NotificationBundler>.Instance);

    public LicenseMonitorService LicenseMonitor() =>
        new(Db.DbFactory, Db.Licenses, Db.SecretProtector, Clock(), Heartbeat(), Db.Time, NullLogger<LicenseMonitorService>.Instance);

    public RetentionService Retention(int maxSecuritySignals = Fleeto.Core.Domain.SecurityMonitorRules.MaxSignals) =>
        new(Db.DbFactory, Settings(), Clock(), Heartbeat(), Db.Time, NullLogger<RetentionService>.Instance) { MaxSecuritySignals = maxSecuritySignals };

    public async Task<(Client Client, Site Site)> CreateClientAndSiteAsync(string siteName = "Monitoring")
    {
        var client = await Db.CreateClientAsync();
        var site = await Db.CreateSiteAsync(client.Id, siteName);
        return (client, site);
    }

    /// <summary>A global monitoring template with one check, linked to <paramref name="site"/> when given.</summary>
    public async Task<CheckDefinition> CreateCheckAsync(Site? site, CheckType type, double? warning, double? critical,
        int failuresBeforeAlert = 1, CheckAppliesTo appliesTo = CheckAppliesTo.All, string name = "Check", string parameters = "{}",
        int successesBeforeResolve = 1)
    {
        await using var db = Db.DbFactory.CreateSystem();
        var now = Now;
        var template = new MonitoringTemplate { Id = Guid.NewGuid(), Name = "Template " + Guid.NewGuid().ToString("N")[..10], CreatedAt = now, UpdatedAt = now };
        var definition = new CheckDefinition
        {
            Id = Guid.NewGuid(),
            MonitoringTemplateId = template.Id,
            Name = name,
            Type = type,
            WarningThreshold = warning,
            CriticalThreshold = critical,
            FailuresBeforeAlert = failuresBeforeAlert,
            SuccessesBeforeResolve = successesBeforeResolve,
            AppliesTo = appliesTo,
            ParametersJson = parameters,
            CreatedAt = now,
            UpdatedAt = now
        };
        template.Checks.Add(definition);
        db.MonitoringTemplates.Add(template);
        if (site is not null)
        {
            db.SiteMonitoringTemplates.Add(new SiteMonitoringTemplate
            {
                SiteId = site.Id, ClientId = site.ClientId, MonitoringTemplateId = template.Id, Source = LinkSource.Manual, CreatedAt = now
            });
        }

        await db.SaveChangesAsync();
        return definition;
    }

    public async Task<CheckResult> InsertResultAsync(Endpoint endpoint, CheckDefinition definition, double value, string error = "",
        string target = "", string detail = "", string? processesJson = null)
    {
        await using var db = Db.DbFactory.CreateSystem();
        var result = new CheckResult
        {
            Time = Now,
            ClientId = endpoint.ClientId,
            EndpointId = endpoint.Id,
            CheckDefinitionId = definition.Id,
            Target = target,
            AgentTime = Now,
            Value = value,
            Error = error,
            Detail = detail,
            ProcessesJson = processesJson,
            ConfigVersion = 1
        };
        db.CheckResults.Add(result);
        await db.SaveChangesAsync();
        return result;
    }

    /// <summary>Inserts a result with an explicit id, to simulate a transaction that commits after higher ids.</summary>
    public async Task InsertResultWithIdAsync(long id, Endpoint endpoint, CheckDefinition definition, double value)
    {
        await using var db = Db.DbFactory.CreateSystem();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "CheckResults" ("Id", "Time", "ClientId", "EndpointId", "CheckDefinitionId", "Target", "AgentTime", "Value", "Detail", "Error", "ConfigVersion")
            OVERRIDING SYSTEM VALUE
            VALUES (@id, @time, @clientId, @endpointId, @definitionId, '', @time, @value, '', '', 1)
            """,
            new NpgsqlParameter("id", id), new NpgsqlParameter("time", Now), new NpgsqlParameter("clientId", endpoint.ClientId),
            new NpgsqlParameter("endpointId", endpoint.Id), new NpgsqlParameter("definitionId", definition.Id), new NpgsqlParameter("value", value));
    }

    public async Task<long> MaxResultIdAsync()
    {
        await using var db = Db.DbFactory.CreateSystem();
        return await db.CheckResults.MaxAsync(r => (long?)r.Id) ?? 0;
    }

    public async Task<ApplicationUser> CreateAdminAsync()
    {
        await using var db = Db.DbFactory.CreateSystem();
        var role = await db.Roles.SingleAsync(r => r.NormalizedName == FleetoRoles.Admin.ToUpperInvariant());
        var name = "admin-" + Guid.NewGuid().ToString("N")[..8];
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = name,
            NormalizedUserName = name.ToUpperInvariant(),
            Email = name + "@test.example",
            NormalizedEmail = (name + "@test.example").ToUpperInvariant(),
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
            DisplayName = "Admin",
            CreatedAt = Now
        };
        db.Users.Add(user);
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = role.Id });
        await db.SaveChangesAsync();
        return user;
    }

    /// <summary>Marks every unsent email as sent, so a test only sees the emails it creates.</summary>
    public async Task ClearOutboxAsync()
    {
        await using var db = Db.DbFactory.CreateSystem();
        var now = Now;
        await db.OutboxEmails.Where(e => e.SentAt == null).ExecuteUpdateAsync(s => s.SetProperty(e => e.SentAt, now));
    }
}
