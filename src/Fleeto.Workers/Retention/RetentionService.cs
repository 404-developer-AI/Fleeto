using Fleeto.Workers.Email;
using System.Globalization;
using Fleeto.Core.Domain;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Fleeto.Protocol;
using Fleeto.Workers.Checks;
using Fleeto.Infrastructure.Email;
using Fleeto.Workers.Webhooks;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Fleeto.Workers.Retention;

/// <summary>
/// Enforces retention every hour (CLAUDE.md, Performance and GDPR: the disk is finite and personal data is kept no longer
/// than needed). Every delete runs in batches of at most <see cref="BatchSize"/> rows, each its own statement, so no
/// giant transaction locks a table or bloats the WAL.
/// <list type="bullet">
/// <item>Check results older than the configured days, only when TimescaleDB is not installed (otherwise its retention
/// policy drops whole chunks).</item>
/// <item>Check results of deleted endpoints: found through their evaluation cursors (all ages, a day per statement, also in
/// compressed chunks) and by a scan of the last two days (results that were never evaluated).</item>
/// <item>Deployments of updates after the job retention, once they are no longer running (0.4.0).</item>
/// <item>Ingest batches after 7 days, finished signing requests and check run requests after 7 days, processed endpoint events after 30 days,
/// sent emails after 30 days and failed ones after 90 days, agent certificates and enrollment tokens 30 days after they
/// expired or were used up, and the evaluation cursors of deleted endpoints.</item>
/// </list>
/// </summary>
public sealed class RetentionService : WorkerLoop
{
    public const int BatchSize = 5000;
    public const int DefaultCheckResultsDays = 30;

    /// <summary>Job output is kept 90 days; the job history itself 13 months (0.2.0).</summary>
    public static readonly TimeSpan JobOutputRetention = TimeSpan.FromDays(90);

    public static readonly TimeSpan JobRetention = TimeSpan.FromDays(400);

    /// <summary>Upper bound of batches per statement per run, so one run never monopolizes the database.</summary>
    private const int MaxBatchesPerStatement = 200;

    private const int DeletedEndpointsPerRun = 200;

    /// <summary>Results of endpoints that are gone without an evaluation cursor are looked for only this far back, never in a compressed chunk.</summary>
    private static readonly TimeSpan OrphanedResultsWindow = TimeSpan.FromDays(2);

    private const string TimescaleInstalledSql = """SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'timescaledb') AS "Value" """;

    private const string DeleteOldCheckResultsSql = """
        DELETE FROM "CheckResults" WHERE ("Time", "Id") IN (
          SELECT "Time", "Id" FROM "CheckResults" WHERE "Time" < @cutoff LIMIT 5000)
        """;

    // No braces in raw SQL: EF Core treats them as format placeholders.
    private const string DeletedEndpointWatermarksSql = """
        SELECT w."Name" AS "Value"
        FROM "WorkerWatermarks" w
        WHERE w."Name" LIKE 'check-eval:%'
          AND NOT EXISTS (
            SELECT 1 FROM "Endpoints" e
            WHERE e."Id" = CASE WHEN length(w."Name") = 43 AND substr(w."Name", 12) ~ '^[0-9a-f]+$' THEN substr(w."Name", 12)::uuid END)
        LIMIT 200
        """;

    // CheckResults is compressed by TimescaleDB after 3 days (segment by "EndpointId"). A delete on a compressed chunk decompresses
    // every batch its filter cannot rule out, and TimescaleDB refuses a statement that decompresses more than
    // timescaledb.max_tuples_decompressed_per_dml_transaction rows (100,000). So the outer DELETE always carries the endpoint and a
    // time range itself: a bare ("Time", "Id") IN (...) reaches every chunk and failed every run on the first VPS (2026-12-04).
    private const string OldestEndpointCheckResultSql = """
        SELECT min("Time") AS "Value" FROM "CheckResults" WHERE "EndpointId" = @endpointId
        """;

    /// <summary>The results of one deleted endpoint in one window of a day: a few compressed batches at most.</summary>
    private const string DeleteEndpointCheckResultsSql = """
        DELETE FROM "CheckResults" WHERE "EndpointId" = @endpointId AND "Time" >= @from AND "Time" < @to
        """;

    private const string DecompressWithoutLimitSql = """
        SELECT set_config('timescaledb.max_tuples_decompressed_per_dml_transaction', '0', true)
        """;

    private const string DeleteOrphanedRecentCheckResultsSql = """
        DELETE FROM "CheckResults" WHERE "Time" >= @since AND ("Time", "Id") IN (
          SELECT r."Time", r."Id" FROM "CheckResults" r
          WHERE r."Time" >= @since AND NOT EXISTS (SELECT 1 FROM "Endpoints" e WHERE e."Id" = r."EndpointId")
          LIMIT 5000)
        """;

    private const string DeleteHourlyRollupsSql = """
        DELETE FROM "CheckResultsHourly" WHERE ("EndpointId", "CheckDefinitionId", "Target", "Bucket") IN (
          SELECT "EndpointId", "CheckDefinitionId", "Target", "Bucket" FROM "CheckResultsHourly" WHERE "Bucket" < @cutoff LIMIT 5000)
        """;

    private const string DeleteDailyRollupsSql = """
        DELETE FROM "CheckResultsDaily" WHERE ("EndpointId", "CheckDefinitionId", "Target", "Bucket") IN (
          SELECT "EndpointId", "CheckDefinitionId", "Target", "Bucket" FROM "CheckResultsDaily" WHERE "Bucket" < @cutoff LIMIT 5000)
        """;

    private const string DeleteIngestBatchesSql = """
        DELETE FROM "IngestBatches" WHERE ("EndpointId", "Sequence") IN (
          SELECT "EndpointId", "Sequence" FROM "IngestBatches" WHERE "ReceivedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteSigningRequestsSql = """
        DELETE FROM "SigningRequests" WHERE "Id" IN (
          SELECT "Id" FROM "SigningRequests" WHERE "State" <> 'Pending' AND "CreatedAt" < @cutoff
            AND NOT ("Kind" = 'AgentRecovery' AND "State" = 'Completed' AND "CreatedAt" >= @recovered) LIMIT 5000)
        """;

    private const string DeleteCheckRunRequestsSql = """
        DELETE FROM "CheckRunRequests" WHERE "Id" IN (
          SELECT "Id" FROM "CheckRunRequests" WHERE "RequestedAt" < @cutoff LIMIT 5000)
        """;

    // Storage scans (0.6.0): every scan for 30 days, then the first scan of each week per endpoint and volume for 13 months.
    private const string DeleteStorageScansSql = """
        DELETE FROM "StorageScans" WHERE "Id" IN (
          SELECT "Id" FROM (
            SELECT "Id", "ReceivedAt",
                   row_number() OVER (PARTITION BY "EndpointId", "Volume", date_trunc('week', "ReceivedAt") ORDER BY "ReceivedAt") AS "Rank"
            FROM "StorageScans" WHERE "ReceivedAt" < @daily) AS old
          WHERE old."ReceivedAt" < @weekly OR old."Rank" > 1
          LIMIT 5000)
        """;

    private const string DeleteStorageScanRequestsSql = """
        DELETE FROM "StorageScanRequests" WHERE "Id" IN (
          SELECT "Id" FROM "StorageScanRequests" WHERE "RequestedAt" < @cutoff LIMIT 5000)
        """;

    // Uninstalls of deleted endpoints (0.6.0): nobody waits after the expiry, and an accepted one stays a week in the list of Settings.
    private const string DeleteAgentUninstallsSql = """
        DELETE FROM "AgentUninstalls" WHERE "Id" IN (
          SELECT "Id" FROM "AgentUninstalls" WHERE "ExpiresAt" < @now OR "AcceptedAt" < @accepted LIMIT 5000)
        """;

    // Roll-outs again of an agent release (0.9.0): the gateway offers one for a day; the audit log keeps who asked.
    private const string DeleteAgentUpdateRetriesSql = """
        DELETE FROM "AgentUpdateRetries" WHERE "Id" IN (
          SELECT "Id" FROM "AgentUpdateRetries" WHERE "ValidUntil" < @cutoff LIMIT 5000)
        """;

    private const string DeletePatchRequestsSql = """
        DELETE FROM "PatchRequests" WHERE "Id" IN (
          SELECT "Id" FROM "PatchRequests" WHERE "RequestedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteEndpointEventsSql = """
        DELETE FROM "EndpointEvents" WHERE "Id" IN (
          SELECT "Id" FROM "EndpointEvents" WHERE "ProcessedAt" IS NOT NULL AND "Time" < @cutoff LIMIT 5000)
        """;

    /// <summary>Maintenance periods that ended (by hand, or at their end time) before the cutoff; open-ended ones stay.</summary>
    private const string DeleteMaintenanceRecordsSql = """
        DELETE FROM "MaintenanceRecords" WHERE "Id" IN (
          SELECT "Id" FROM "MaintenanceRecords" WHERE COALESCE("EndedAt", "EndsAt") < @cutoff LIMIT 5000)
        """;

    private const string DeleteHealthSamplesSql = """
        DELETE FROM "InstanceHealthSamples" WHERE "Id" IN (
          SELECT "Id" FROM "InstanceHealthSamples" WHERE "Time" < @cutoff LIMIT 5000)
        """;

    private const string DeleteHealthIssuesSql = """
        DELETE FROM "InstanceHealthIssues" WHERE "Id" IN (
          SELECT "Id" FROM "InstanceHealthIssues" WHERE "ResolvedAt" < @cutoff LIMIT 5000)
        """;

    // The security monitor (0.7.0): signals per minute (a hypertable, so deleted by its key), blocks that ended long enough ago,
    // and networks a user has not signed in from for over a year.
    private const string DeleteSecuritySignalsSql = """
        DELETE FROM "SecuritySignals" WHERE ("Minute", "Id") IN (SELECT "Minute", "Id" FROM "SecuritySignals" WHERE "Minute" < @cutoff LIMIT 5000)
        """;

    private const string OldestKeptSignalSql = """
        SELECT (SELECT "Minute" FROM "SecuritySignals" ORDER BY "Minute" DESC OFFSET @skip LIMIT 1) AS "Value"
        """;

    private const string DropSecuritySignalsSql = "SELECT fleeto_drop_old_chunks('SecuritySignals', @cutoff)";

    private const string DropCheckResultsSql = "SELECT fleeto_drop_old_chunks('CheckResults', @cutoff)";

    private const string DeleteEndedIpBlocksSql = """
        DELETE FROM "IpBlocks" WHERE "Id" IN (
          SELECT "Id" FROM "IpBlocks" WHERE "ExpiresAt" IS NOT NULL AND "ExpiresAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteSignInNetworksSql = """
        DELETE FROM "UserSignInNetworks" WHERE ("UserId", "Network") IN (
          SELECT "UserId", "Network" FROM "UserSignInNetworks" WHERE "LastSeen" < @cutoff LIMIT 5000)
        """;

    private const string DeleteSecurityIncidentsSql = """
        DELETE FROM "SecurityIncidents" WHERE "Id" IN (
          SELECT "Id" FROM "SecurityIncidents" WHERE "ResolvedAt" < @cutoff LIMIT 5000)
        """;

    // Ended vulnerability findings (0.8.0): kept 13 months for the history; open ones are current state.
    private const string DeleteEndedVulnerabilitiesSql = """
        DELETE FROM "EndpointVulnerabilities" WHERE "Id" IN (
          SELECT "Id" FROM "EndpointVulnerabilities" WHERE "EndedAt" < @cutoff LIMIT 5000)
        """;

    // Security advisories (0.8.0): kept 13 months after their publication; their handling goes with them by cascade.
    // End-of-life reports (0.8.0): a report takes its counts and rows with it (cascade), so a batch is a few reports.
    private const string DeleteEndOfLifeReportsSql = """
        DELETE FROM "EndOfLifeReports" WHERE "Id" IN (
          SELECT "Id" FROM "EndOfLifeReports" WHERE "CreatedAt" < @cutoff ORDER BY "CreatedAt" LIMIT 5)
        """;

    private const string DeleteEndOfLifeRequestsSql = """
        DELETE FROM "EndOfLifeRefreshRequests" WHERE "Id" IN (
          SELECT "Id" FROM "EndOfLifeRefreshRequests" WHERE "RequestedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteAdvisoriesSql = """
        DELETE FROM "Advisories" WHERE "Id" IN (
          SELECT "Id" FROM "Advisories" WHERE "PublishedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteSentEmailsSql = """
        DELETE FROM "OutboxEmails" WHERE "Id" IN (
          SELECT "Id" FROM "OutboxEmails" WHERE "SentAt" IS NOT NULL AND "SentAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteFailedEmailsSql = """
        DELETE FROM "OutboxEmails" WHERE "Id" IN (
          SELECT "Id" FROM "OutboxEmails" WHERE "SentAt" IS NULL AND "Attempts" >= @maxAttempts AND "CreatedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteSentWebhooksSql = """
        DELETE FROM "OutboxWebhooks" WHERE "Id" IN (
          SELECT "Id" FROM "OutboxWebhooks" WHERE "SentAt" IS NOT NULL AND "SentAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteFailedWebhooksSql = """
        DELETE FROM "OutboxWebhooks" WHERE "Id" IN (
          SELECT "Id" FROM "OutboxWebhooks" WHERE "SentAt" IS NULL AND "Attempts" >= @maxAttempts AND "CreatedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteJobOutputSql = """
        DELETE FROM "JobOutputChunks" WHERE ("JobId", "Stream", "Sequence") IN (
          SELECT "JobId", "Stream", "Sequence" FROM "JobOutputChunks" WHERE "ReceivedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteJobsSql = """
        DELETE FROM "Jobs" WHERE "Id" IN (
          SELECT "Id" FROM "Jobs" WHERE "CreatedAt" < @cutoff AND "State" NOT IN ('PendingSignature', 'Queued', 'Running') LIMIT 5000)
        """;

    // Targets go with their run (foreign key cascade). A run is part of the job history of its endpoints, so it follows the job
    // retention (0.6.0); one with a target still waiting for its turn is never removed.
    private const string DeleteTaskRunsSql = """
        DELETE FROM "AutomationTaskRuns" WHERE "Id" IN (
          SELECT r."Id" FROM "AutomationTaskRuns" r WHERE r."CreatedAt" < @cutoff
            AND NOT EXISTS (SELECT 1 FROM "AutomationTaskRunTargets" t WHERE t."RunId" = r."Id" AND t."State" = 'Pending') LIMIT 5000)
        """;

    // Targets and chosen updates go with their deployment (foreign key cascade). One still running is never removed
    // (0.4.0 step 3); a deployment is part of the patch history of its endpoints, so it follows the job retention.
    private const string DeletePatchDeploymentsSql = """
        DELETE FROM "PatchDeployments" WHERE "Id" IN (
          SELECT "Id" FROM "PatchDeployments" WHERE "RequestedAt" < @cutoff AND "State" NOT IN ('Requested', 'Running') LIMIT 5000)
        """;

    // Participants and actions go with their session (foreign key cascade). A session still open is never removed.
    private const string DeleteRemoteSessionsSql = """
        DELETE FROM "RemoteSessions" WHERE "Id" IN (
          SELECT "Id" FROM "RemoteSessions" WHERE "CreatedAt" < @cutoff AND "EndedAt" IS NOT NULL LIMIT 5000)
        """;

    // Never an alert that is not resolved. An alert opened before it resolved, so the index on OpenedAt narrows the search.
    private const string DeleteResolvedAlertsSql = """
        DELETE FROM "Alerts" WHERE "Id" IN (
          SELECT "Id" FROM "Alerts" WHERE "State" = 'Resolved' AND "ResolvedAt" < @cutoff AND "OpenedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteAgentCertificatesSql = """
        DELETE FROM "AgentCertificates" WHERE "Id" IN (
          SELECT c."Id" FROM "AgentCertificates" c
          WHERE c."ExpiresAt" < @cutoff
            -- The newest certificate of a service of an endpoint: an agent that was off for months gets a new one with it.
            AND (c."ExpiresAt" < @recovery OR EXISTS (
              SELECT 1 FROM "AgentCertificates" n
              WHERE n."EndpointId" = c."EndpointId" AND n."Role" = c."Role" AND (n."IssuedAt", n."Id") > (c."IssuedAt", c."Id")))
          LIMIT 5000)
        """;

    // EnrollmentTokens has no "used at" column: a used-up token counts from its creation, which is never later than its last use.
    // Central outages (0.9.0) are kept 90 days after they ended; one that lasts is never deleted.
    private const string DeleteGatewayOutagesSql = """
        DELETE FROM "GatewayOutages" WHERE "Id" IN (
          SELECT "Id" FROM "GatewayOutages" WHERE "EndedAt" < @cutoff LIMIT 5000)
        """;

    private const string DeleteEnrollmentTokensSql = """
        DELETE FROM "EnrollmentTokens" WHERE "Id" IN (
          SELECT "Id" FROM "EnrollmentTokens"
          WHERE "ExpiresAt" < @cutoff
             OR ("RevokedAt" IS NOT NULL AND "RevokedAt" < @cutoff)
             OR ("MaxUses" IS NOT NULL AND "UseCount" >= "MaxUses" AND "CreatedAt" < @cutoff)
          LIMIT 5000)
        """;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly SettingsStore _settings;
    private readonly ClockGuard _clock;

    public RetentionService(IFleetoDbContextFactory dbFactory, SettingsStore settings, ClockGuard clock, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<RetentionService> logger)
        : base("retention", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _clock = clock;
    }

    /// <summary>The most security signals kept; a test sets a small number.</summary>
    internal int MaxSecuritySignals { get; init; } = SecurityMonitorRules.MaxSignals;

    protected override TimeSpan Interval => TimeSpan.FromHours(1);

    protected override TimeSpan MaxRunDuration => TimeSpan.FromHours(1);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await RunAsync(cancellationToken);
        return false;
    }

    /// <summary>
    /// One retention run. Returns the number of deleted rows per data type. Every data type is its own step: one that fails is
    /// logged and the others still run; the run then fails as a whole, naming the steps, so the loop retries and the performance
    /// monitor shows it.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, int>> RunAsync(CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        var deleted = new Dictionary<string, int>();
        if (await _clock.CheckAsync(cancellationToken) is { Trusted: false } clock)
        {
            Logger.LogWarning("The clock says {Now}, much later than the latest time this instance has seen ({LatestSeen}). Nothing is removed until the clock has run on for a day",
                now, clock.LatestSeen);
            return deleted;
        }

        var failed = new List<string>();

        bool timescale;
        await using (var db = _dbFactory.CreateSystem())
        {
            timescale = await db.Database.SqlQueryRaw<bool>(TimescaleInstalledSql).SingleAsync(cancellationToken);
        }

        var days = await CheckResultsDaysAsync(cancellationToken);
        if (timescale)
        {
            // Whole days: deleting rows out of compressed days would take far longer than dropping them.
            await StepAsync("CheckResults (days)", failed, async () =>
            {
                await using var db = _dbFactory.CreateSystem();
                db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
                await db.Database.ExecuteSqlRawAsync(DropCheckResultsSql, [new NpgsqlParameter("cutoff", now.AddDays(-days))], cancellationToken);
                return 0;
            });
        }
        else
        {
            deleted["CheckResults (age)"] = await StepAsync("CheckResults (age)", failed, () => DeleteInBatchesAsync(DeleteOldCheckResultsSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-days))], cancellationToken));
        }

        deleted["CheckResults (deleted endpoints)"] = await StepAsync("CheckResults (deleted endpoints)", failed,
            () => PurgeDeletedEndpointResultsAsync(now, timescale, cancellationToken));
        deleted["CheckResults (orphaned)"] = await StepAsync("CheckResults (orphaned)", failed,
            () => DeleteInBatchesAsync(DeleteOrphanedRecentCheckResultsSql, () => [new NpgsqlParameter("since", now - OrphanedResultsWindow)], cancellationToken));
        var rollupCutoff = now - CheckHistoryRules.RollupRetention;
        deleted["CheckResultsHourly"] = await StepAsync("CheckResultsHourly", failed, () => DeleteInBatchesAsync(DeleteHourlyRollupsSql, () => [new NpgsqlParameter("cutoff", rollupCutoff)], cancellationToken));
        deleted["CheckResultsDaily"] = await StepAsync("CheckResultsDaily", failed, () => DeleteInBatchesAsync(DeleteDailyRollupsSql, () => [new NpgsqlParameter("cutoff", rollupCutoff)], cancellationToken));
        deleted["IngestBatches"] = await StepAsync("IngestBatches", failed, () => DeleteInBatchesAsync(DeleteIngestBatchesSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-7))], cancellationToken));
        deleted["SigningRequests"] = await StepAsync("SigningRequests", failed, () => DeleteInBatchesAsync(DeleteSigningRequestsSql,
            // The certificate of a recovery can be asked for again as long as it is valid, when its answer got lost.
            () => [new NpgsqlParameter("cutoff", now.AddDays(-7)), new NpgsqlParameter("recovered", now - InternalCertificateAuthority.AgentCertificateLifetime)], cancellationToken));
        deleted["CheckRunRequests"] = await StepAsync("CheckRunRequests", failed, () => DeleteInBatchesAsync(DeleteCheckRunRequestsSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-7))], cancellationToken));
        deleted["StorageScans"] = await StepAsync("StorageScans", failed, () => DeleteInBatchesAsync(DeleteStorageScansSql,
            () => [new NpgsqlParameter("daily", now - StorageRules.DailyRetention), new NpgsqlParameter("weekly", now - StorageRules.WeeklyRetention)],
            cancellationToken));
        deleted["StorageScanRequests"] = await StepAsync("StorageScanRequests", failed, () => DeleteInBatchesAsync(DeleteStorageScanRequestsSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-7))], cancellationToken));
        deleted["EndpointEvents"] = await StepAsync("EndpointEvents", failed, () => DeleteInBatchesAsync(DeleteEndpointEventsSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-30))], cancellationToken));
        deleted["MaintenanceRecords"] = await StepAsync("MaintenanceRecords", failed, () => DeleteInBatchesAsync(DeleteMaintenanceRecordsSql,
            () => [new NpgsqlParameter("cutoff", now - MaintenanceRules.RecordRetention)], cancellationToken));
        deleted["OutboxEmails (sent)"] = await StepAsync("OutboxEmails (sent)", failed, () => DeleteInBatchesAsync(DeleteSentEmailsSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-30))], cancellationToken));
        deleted["OutboxEmails (failed)"] = await StepAsync("OutboxEmails (failed)", failed, () => DeleteInBatchesAsync(DeleteFailedEmailsSql,
            () => [new NpgsqlParameter("cutoff", now.AddDays(-90)), new NpgsqlParameter("maxAttempts", OutboxEmailService.MaxAttempts)], cancellationToken));
        deleted["OutboxWebhooks (sent)"] = await StepAsync("OutboxWebhooks (sent)", failed, () => DeleteInBatchesAsync(DeleteSentWebhooksSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-30))], cancellationToken));
        deleted["OutboxWebhooks (failed)"] = await StepAsync("OutboxWebhooks (failed)", failed, () => DeleteInBatchesAsync(DeleteFailedWebhooksSql,
            () => [new NpgsqlParameter("cutoff", now.AddDays(-90)), new NpgsqlParameter("maxAttempts", OutboxWebhookService.MaxAttempts)], cancellationToken));
        deleted["JobOutputChunks"] = await StepAsync("JobOutputChunks", failed, () => DeleteInBatchesAsync(DeleteJobOutputSql, () => [new NpgsqlParameter("cutoff", now - JobOutputRetention)], cancellationToken));
        deleted["Jobs"] = await StepAsync("Jobs", failed, () => DeleteInBatchesAsync(DeleteJobsSql, () => [new NpgsqlParameter("cutoff", now - JobRetention)], cancellationToken));
        deleted["AutomationTaskRuns"] = await StepAsync("AutomationTaskRuns", failed, () => DeleteInBatchesAsync(DeleteTaskRunsSql, () => [new NpgsqlParameter("cutoff", now - JobRetention)], cancellationToken));
        deleted["PatchDeployments"] = await StepAsync("PatchDeployments", failed, () => DeleteInBatchesAsync(DeletePatchDeploymentsSql,
            () => [new NpgsqlParameter("cutoff", now - JobRetention)], cancellationToken));
        deleted["AgentUpdateRetries"] = await StepAsync("AgentUpdateRetries", failed, () => DeleteInBatchesAsync(DeleteAgentUpdateRetriesSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-30))], cancellationToken));
        deleted["PatchRequests"] = await StepAsync("PatchRequests", failed, () => DeleteInBatchesAsync(DeletePatchRequestsSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-7))], cancellationToken));
        deleted["AgentUninstalls"] = await StepAsync("AgentUninstalls", failed, () => DeleteInBatchesAsync(DeleteAgentUninstallsSql,
            () => [new NpgsqlParameter("now", now), new NpgsqlParameter("accepted", now - Fleeto.Core.Entities.AgentUninstallRules.KeptAfterAccepted)], cancellationToken));
        deleted["RemoteSessions"] = await StepAsync("RemoteSessions", failed, () => DeleteInBatchesAsync(DeleteRemoteSessionsSql,
            () => [new NpgsqlParameter("cutoff", now - RemoteSessionRules.HistoryRetention)], cancellationToken));
        deleted["InstanceHealthSamples"] = await StepAsync("InstanceHealthSamples", failed, () => DeleteInBatchesAsync(DeleteHealthSamplesSql,
            () => [new NpgsqlParameter("cutoff", now - InstanceHealthRules.SampleRetention)], cancellationToken));
        deleted["InstanceHealthIssues"] = await StepAsync("InstanceHealthIssues", failed, () => DeleteInBatchesAsync(DeleteHealthIssuesSql,
            () => [new NpgsqlParameter("cutoff", now - InstanceHealthRules.ResolvedRetention)], cancellationToken));
        deleted["SecuritySignals"] = await StepAsync("SecuritySignals", failed, () => PurgeSecuritySignalsAsync(now, cancellationToken));
        deleted["IpBlocks"] = await StepAsync("IpBlocks", failed, () => DeleteInBatchesAsync(DeleteEndedIpBlocksSql,
            () => [new NpgsqlParameter("cutoff", now - SecurityMonitorRules.EndedBlockRetention)], cancellationToken));
        deleted["SecurityIncidents"] = await StepAsync("SecurityIncidents", failed, () => DeleteInBatchesAsync(DeleteSecurityIncidentsSql,
            () => [new NpgsqlParameter("cutoff", now - Security.SecurityMonitorService.ResolvedRetention)], cancellationToken));
        deleted["Advisories"] = await StepAsync("Advisories", failed, () => DeleteInBatchesAsync(DeleteAdvisoriesSql, () => [new NpgsqlParameter("cutoff", now - AdvisorySources.Retention)], cancellationToken));
        deleted["EndOfLifeReports"] = await StepAsync("EndOfLifeReports", failed, () => DeleteInBatchesAsync(DeleteEndOfLifeReportsSql,
            () => [new NpgsqlParameter("cutoff", now.AddMonths(-EndOfLife.ReportRetentionMonths))], cancellationToken));
        deleted["EndOfLifeRefreshRequests"] = await StepAsync("EndOfLifeRefreshRequests", failed, () => DeleteInBatchesAsync(DeleteEndOfLifeRequestsSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-30))],
            cancellationToken));
        var vulnerabilityMonths = Vulnerabilities.EndedRetentionMonths(
            await _settings.GetStringAsync(SettingKeys.RetentionEndedVulnerabilitiesMonths, cancellationToken));
        deleted["EndpointVulnerabilities (ended)"] = await StepAsync("EndpointVulnerabilities (ended)", failed, () => DeleteInBatchesAsync(DeleteEndedVulnerabilitiesSql,
            () => [new NpgsqlParameter("cutoff", now.AddMonths(-vulnerabilityMonths))], cancellationToken));
        var alertMonths = AlertRetention.Months(await _settings.GetStringAsync(SettingKeys.RetentionResolvedAlertsMonths, cancellationToken));
        deleted["Alerts (resolved)"] = await StepAsync("Alerts (resolved)", failed, () => DeleteInBatchesAsync(DeleteResolvedAlertsSql,
            () => [new NpgsqlParameter("cutoff", now.AddMonths(-alertMonths))], cancellationToken));
        deleted["UserSignInNetworks"] = await StepAsync("UserSignInNetworks", failed, () => DeleteInBatchesAsync(DeleteSignInNetworksSql,
            () => [new NpgsqlParameter("cutoff", now - SecurityMonitorRules.SignInNetworkRetention)], cancellationToken));
        deleted["AgentCertificates"] = await StepAsync("AgentCertificates", failed, () => DeleteInBatchesAsync(DeleteAgentCertificatesSql,
            () => [new NpgsqlParameter("cutoff", now.AddDays(-30)), new NpgsqlParameter("recovery", now - ProtocolLimits.RecoveryGrace)], cancellationToken));
        deleted["EnrollmentTokens"] = await StepAsync("EnrollmentTokens", failed, () => DeleteInBatchesAsync(DeleteEnrollmentTokensSql, () => [new NpgsqlParameter("cutoff", now.AddDays(-30))], cancellationToken));
        deleted["GatewayOutages"] = await StepAsync("GatewayOutages", failed, () => DeleteInBatchesAsync(DeleteGatewayOutagesSql,
            () => [new NpgsqlParameter("cutoff", now - GatewayOutageRules.Retention)], cancellationToken));

        var total = deleted.Values.Sum();
        if (total > 0)
        {
            Logger.LogInformation("Retention removed {Total} row(s): {Details}", total,
                string.Join(", ", deleted.Where(d => d.Value > 0).Select(d => $"{d.Key} {d.Value}")));
        }

        if (failed.Count > 0)
        {
            throw new InvalidOperationException($"Retention failed for {string.Join(", ", failed)}; every other data type was handled.");
        }

        return deleted;
    }

    /// <summary>Runs one step of retention; a failure is logged with the step and counted, never stops the other steps.</summary>
    private async Task<int> StepAsync(string name, List<string> failed, Func<Task<int>> step)
    {
        try
        {
            return await step();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Logger.LogError(exception, "Retention of {Step} failed; the other data types still run", name);
            failed.Add(name);
            return 0;
        }
    }

    /// <summary>
    /// Security signals after their retention, or earlier when there are more than <see cref="MaxSecuritySignals"/>. On TimescaleDB whole
    /// days go first, which gives the disk back at once; the rest is deleted by row.
    /// </summary>
    private async Task<int> PurgeSecuritySignalsAsync(DateTime now, CancellationToken cancellationToken)
    {
        var cutoff = now - SecurityMonitorRules.SignalRetention;
        await using (var db = _dbFactory.CreateSystem())
        {
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            var oldestKept = await db.Database.SqlQueryRaw<DateTime?>(OldestKeptSignalSql, new NpgsqlParameter("skip", MaxSecuritySignals - 1))
                .SingleAsync(cancellationToken);
            if (oldestKept > cutoff)
            {
                Logger.LogWarning("More than {Max} security signals: those before {Cutoff:u} are removed before their retention ends",
                    MaxSecuritySignals, oldestKept);
                cutoff = oldestKept.Value;
            }

            await db.Database.ExecuteSqlRawAsync(DropSecuritySignalsSql, [new NpgsqlParameter("cutoff", cutoff)], cancellationToken);
        }

        return await DeleteInBatchesAsync(DeleteSecuritySignalsSql, () => [new NpgsqlParameter("cutoff", cutoff)], cancellationToken);
    }

    private async Task<int> CheckResultsDaysAsync(CancellationToken cancellationToken)
    {
        var text = await _settings.GetStringAsync(SettingKeys.RetentionCheckResultsDays, cancellationToken);
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) ? Math.Clamp(days, 1, 3650) : DefaultCheckResultsDays;
    }

    /// <summary>
    /// Every check result of the deleted endpoints that still have an evaluation cursor, one window of a day per statement and
    /// transaction (the chunks of CheckResults are a day). On TimescaleDB the window may lie in a compressed chunk, so the
    /// transaction lifts the decompression limit for itself: one endpoint and one day is a bounded number of rows. The cursor goes
    /// only once every window is done, so an endpoint that fails halfway is picked up again by the next run.
    /// </summary>
    private async Task<int> PurgeDeletedEndpointResultsAsync(DateTime now, bool timescale, CancellationToken cancellationToken)
    {
        List<string> watermarks;
        await using (var db = _dbFactory.CreateSystem())
        {
            watermarks = await db.Database.SqlQueryRaw<string>(DeletedEndpointWatermarksSql).ToListAsync(cancellationToken);
        }

        var total = 0;
        foreach (var name in watermarks.Take(DeletedEndpointsPerRun))
        {
            if (!Guid.TryParseExact(name[CheckEvaluationService.WatermarkPrefix.Length..], "N", out var endpointId))
            {
                continue;
            }

            DateTime? oldest;
            await using (var db = _dbFactory.CreateSystem())
            {
                oldest = await db.Database.SqlQueryRaw<DateTime?>(OldestEndpointCheckResultSql, new NpgsqlParameter("endpointId", endpointId))
                    .SingleAsync(cancellationToken);
            }

            if (oldest is { } first)
            {
                // Results never lie far in the future (stamped on ingest), but a margin of a day costs one empty statement.
                var end = now.AddDays(1);
                for (var start = first; start < end; start = start.AddDays(1))
                {
                    total += await DeleteEndpointWindowAsync(endpointId, start, start.AddDays(1), timescale, cancellationToken);
                }
            }

            await using (var db = _dbFactory.CreateSystem())
            {
                await db.WorkerWatermarks.Where(w => w.Name == name).ExecuteDeleteAsync(cancellationToken);
            }
        }

        return total;
    }

    private async Task<int> DeleteEndpointWindowAsync(Guid endpointId, DateTime from, DateTime to, bool timescale, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (timescale)
        {
            await db.Database.ExecuteSqlRawAsync(DecompressWithoutLimitSql, cancellationToken);
        }

        var count = await db.Database.ExecuteSqlRawAsync(DeleteEndpointCheckResultsSql,
            [new NpgsqlParameter("endpointId", endpointId), new NpgsqlParameter("from", from), new NpgsqlParameter("to", to)], cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return count;
    }

    private async Task<int> DeleteInBatchesAsync(string sql, Func<object[]> parameters, CancellationToken cancellationToken) =>
        (await DeleteInBatchesWithStatusAsync(sql, parameters, cancellationToken)).Deleted;

    /// <summary>Repeats a LIMIT 5000 delete until it deletes fewer rows. Parameters are created per statement (Npgsql parameters cannot be shared).</summary>
    private async Task<(int Deleted, bool Complete)> DeleteInBatchesWithStatusAsync(string sql, Func<object[]> parameters,
        CancellationToken cancellationToken)
    {
        var total = 0;
        for (var batch = 0; batch < MaxBatchesPerStatement; batch++)
        {
            int count;
            await using (var db = _dbFactory.CreateSystem())
            {
                db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
                count = await db.Database.ExecuteSqlRawAsync(sql, parameters(), cancellationToken);
            }

            total += count;
            if (count < BatchSize)
            {
                return (total, true);
            }

            // Give concurrent writers room between batches.
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }

        return (total, false);
    }
}
