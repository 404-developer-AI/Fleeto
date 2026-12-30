using Fleeto.Workers.Health;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Backups;
using Fleeto.Workers.Checks;
using Fleeto.Workers.Configuration;
using Fleeto.Infrastructure.Email;
using Fleeto.Workers.Email;
using Fleeto.Workers.Endpoints;
using Fleeto.Workers.Hosting;
using Fleeto.Workers.Integrations;
using Fleeto.Workers.Jobs;
using Fleeto.Workers.Licensing;
using Fleeto.Workers.Options;
using Fleeto.Workers.Performance;
using Fleeto.Workers.Remote;
using Fleeto.Workers.Retention;
using Fleeto.Workers.SignIn;
using Fleeto.Workers.Webhooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers;

public static class WorkersServiceCollectionExtensions
{
    /// <summary>Registers the workers loops and their helpers. Call after <c>AddFleetoInfrastructure(..., Workers)</c>.</summary>
    public static IServiceCollection AddFleetoWorkers(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.SectionName));
        services.Configure<BackupOptions>(configuration.GetSection(BackupOptions.SectionName));
        services.Configure<CheckEvaluationOptions>(configuration.GetSection(CheckEvaluationOptions.SectionName));
        services.Configure<WebhookOptions>(configuration.GetSection(WebhookOptions.SectionName));

        // Why: a failing loop must never stop the host; WorkerLoop catches everything, this is the second line.
        services.Configure<HostOptions>(options =>
        {
            options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
            options.ShutdownTimeout = TimeSpan.FromSeconds(30);
        });

        services.AddSingleton<WorkerHeartbeat>();
        services.AddSingleton<ClockGuard>();
        services.AddSingleton<AlertNotificationService>();
        services.AddSingleton<NotificationBundler>();
        services.AddSingleton<IEmailTransportFactory, EmailTransportFactory>();
        services.AddSingleton<IWebhookSender, HttpWebhookSender>();
        services.AddSingleton<IPgDumpTargetProvider, PgDumpTargetProvider>();
        services.AddSingleton<PgDumpRunner>();
        services.AddSingleton<BackupDestinations>();
        // Integrations (0.4.0): the workers are the only containers with outbound access, so every call to an external
        // product is made here, with the whole request budget of the instance.
        services.AddSingleton(sp => new Action1ClientFactory(sp.GetRequiredService<ISecretProtector>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>(), IntegrationBudgets.WorkerRequestsPerMinute));

        // Sign-in with Entra ID (0.5.0): the metadata and signing keys of the tenant are cached here, so they are read
        // once rather than per sign-in.
        services.AddSingleton(sp => new EntraSignInClientFactory(sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton(sp => new MicrosoftGraphClient(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<MicrosoftGraphClient>>()));

        services.AddHostedService<HeartbeatFileService>();
        services.AddHostedService<ConfigChangeFanoutService>();
        services.AddHostedService<ConfigReconcileService>();
        services.AddHostedService<CheckEvaluationService>();
        services.AddHostedService<CheckRunRequestService>();
        services.AddHostedService<StorageScanService>();
        services.AddHostedService<PatchScanWriter>();
        services.AddHostedService<FleetoDeploymentService>();
        services.AddHostedService<PatchRoundService>();
        services.AddHostedService<JobMaintenanceService>();
        services.AddHostedService<AutomationTaskService>();
        services.AddHostedService<PlannedRestartService>();
        services.AddHostedService<RemoteSessionMaintenanceService>();
        services.AddHostedService<AlertHoldService>();
        services.AddHostedService<Dashboards.DashboardCountService>();
        services.AddHostedService<EndpointHealthService>();
        services.AddHostedService<EndpointEventService>();
        // The status of the components of the public status pages (0.9.0), from the alerts and the offline state.
        services.AddHostedService<StatusPages.StatusPageService>();
        // Measuring web sites and lines from the instance, and sending the pages to the status host.
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<StatusPages.StatusTargetService>(sp));
        services.AddSingleton<StatusPages.StatusKeyStore>();
        services.AddSingleton(_ => new StatusPages.StatusHostClient());
        services.AddHostedService<StatusPages.StatusPublishService>();
        services.AddSingleton<StatusPages.UpdateAnnouncer>();
        services.AddHostedService<MaintenanceExpiryService>();
        services.AddHostedService<EndpointMoveService>();
        // Endpoints that wait for approval (0.9.0): rejected after 14 days, announced to the channels that chose it.
        services.AddHostedService<EndpointApprovalLoop>();
        services.AddHostedService<MaintenanceWindowService>();
        services.AddHostedService<OutboxEmailService>();
        services.AddHostedService<OutboxWebhookService>();
        services.AddHostedService<LicenseMonitorService>();
        services.AddHostedService<CredentialExpiryService>();
        services.AddHostedService<BackupService>();
        services.AddHostedService<RetentionService>();
        services.AddSingleton<HostMetricsReader>();
        services.AddHostedService<InstanceHealthService>();
        // The security monitor (0.7.0): incidents and automatic blocks from the signals of web and the gateway.
        services.AddSingleton<Security.SecurityMonitorService>();
        services.AddHostedService(sp => sp.GetRequiredService<Security.SecurityMonitorService>());
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Security.IpFeedService>(sp));
        services.AddHostedService(sp => sp.GetRequiredService<Security.IpFeedService>());
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Security.AdvisoryFeedService>(sp));
        services.AddHostedService(sp => sp.GetRequiredService<Security.AdvisoryFeedService>());
        // Vulnerabilities on Linux endpoints (0.8.0): the feeds, and matching the endpoints against them.
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<VulnerabilityReporting.VulnerabilityFeedService>(sp));
        services.AddHostedService(sp => sp.GetRequiredService<VulnerabilityReporting.VulnerabilityFeedService>());
        // End of life (0.8.0 step 4): the dates of endoflife.date and the report.
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<VulnerabilityReporting.EndOfLifeService>(sp));
        services.AddHostedService(sp => sp.GetRequiredService<VulnerabilityReporting.EndOfLifeService>());
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<VulnerabilityReporting.ExploitFeedService>(sp));
        services.AddHostedService(sp => sp.GetRequiredService<VulnerabilityReporting.ExploitFeedService>());
        services.AddSingleton<VulnerabilityReporting.VulnerabilityMatchService>();
        services.AddHostedService(sp => sp.GetRequiredService<VulnerabilityReporting.VulnerabilityMatchService>());
        // The performance monitor (0.7.0): the VPS every minute, the database statistics, and rollup and retention.
        services.AddSingleton<PerfHostReader>();
        services.AddHostedService<PerfHostService>();
        services.AddHostedService<PerfSnapshotService>();
        services.AddHostedService<PerfMaintenanceService>();
        services.AddHostedService<PerfProbeService>();
        services.AddHostedService<IntegrationSyncService>();
        services.AddHostedService<IntegrationFollowService>();
        services.AddHostedService<PatchAutomationService>();
        services.AddHostedService<PatchSyncService>();
        services.AddHostedService<PatchDeploymentService>();
        services.AddHostedService<PatchRequestService>();
        services.AddHostedService<Action1AgentInstallService>();
        services.AddHostedService<SignInExchangeService>();
        services.AddHostedService<MicrosoftRequestService>();

        return services;
    }
}
