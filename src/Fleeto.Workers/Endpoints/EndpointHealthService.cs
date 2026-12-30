using System.Globalization;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Fleeto.Workers.Endpoints;

/// <summary>
/// Keeps endpoint online state honest and raises offline alerts, every 30 seconds.
/// <list type="bullet">
/// <item>The gateway writes an endpoint only when a session opens or ends, and proves with a heartbeat of its own that the endpoints it left
/// online are connected (0.9.0). When that heartbeat stops, every endpoint is marked offline (never lie about endpoint state), and central
/// outages hold the offline alerts of the endpoints they disconnected back (<see cref="CheckGatewayAsync"/>).</item>
/// <item>A managed endpoint whose agent and watchdog are both offline for longer than its policy's <c>OfflineAlertAfterMinutes</c> gets an
/// offline alert, resolved when the agent or the watchdog comes back, when it stops being managed or when the policy turns offline alerts
/// off. No offline alert opens while the endpoint is in maintenance; one still offline afterwards gets it on the next pass.</item>
/// <item>Watchdog (0.2.1): when the watchdog is online but the agent is not, the alert is "Agent service stopped" instead, with the state
/// of the agent service the watchdog reports; when the agent is online but a watchdog that connected before is not, the alert is
/// "Watchdog stopped". Same delay, maintenance and managed rules.</item>
/// </list>
/// </summary>
public sealed class EndpointHealthService : WorkerLoop
{
    public const string ResolvedReasonOnline = "The endpoint is online again";
    public const string ResolvedReasonDisabled = "Offline alerts are turned off in the policy of this site";
    public const string ResolvedReasonWatchdogOnline = "The watchdog of the endpoint is online; a stopped agent is reported as Agent service stopped";
    public const string ResolvedReasonAgentOnline = "The agent is online again";
    public const string ResolvedReasonWatchdogBack = "The watchdog is online again";
    public const string ResolvedReasonBothOffline = "The agent and the watchdog are both offline; the offline alert applies";

    /// <summary>
    /// The gateway stopped (0.9.0): every agent and watchdog it left online goes offline, last seen at the last sweep of its heartbeat, the
    /// latest moment it vouched for them.
    /// </summary>
    private const string MarkAllOfflineSql = """
        UPDATE "Endpoints" e SET
          "LastSeenAt" = CASE WHEN e."IsOnline" THEN GREATEST(e."LastSeenAt", @sweptAt) ELSE e."LastSeenAt" END,
          "WatchdogLastSeenAt" = CASE WHEN e."WatchdogOnline" THEN GREATEST(e."WatchdogLastSeenAt", @sweptAt) ELSE e."WatchdogLastSeenAt" END,
          "IsOnline" = false, "WatchdogOnline" = false, "UpdatedAt" = @now
        WHERE e."IsOnline" OR e."WatchdogOnline"
        RETURNING e."Id" AS "Value"
        """;

    /// <summary>
    /// A last seen from when the clock ran ahead would keep an endpoint that is gone from ever counting as offline. It becomes the last change
    /// of the row, or now when that time is just as wrong.
    /// </summary>
    private const string RepairLastSeenSql = """
        UPDATE "Endpoints" e SET
          "LastSeenAt" = CASE WHEN e."LastSeenAt" > @limit THEN LEAST(e."UpdatedAt", @now) ELSE e."LastSeenAt" END,
          "WatchdogLastSeenAt" = CASE WHEN e."WatchdogLastSeenAt" > @limit THEN LEAST(e."UpdatedAt", @now) ELSE e."WatchdogLastSeenAt" END
        WHERE e."LastSeenAt" > @limit OR e."WatchdogLastSeenAt" > @limit
        """;

    /// <summary>Agents that disconnected within the window (their row changed then and their last message is recent) and agents online.</summary>
    private const string RecentDisconnectsSql = """
        SELECT count(*) FILTER (WHERE NOT e."IsOnline" AND e."UpdatedAt" >= @since AND e."LastSeenAt" >= @since - make_interval(secs => @tolerance))::int AS "Dropped",
               count(DISTINCT e."ClientId") FILTER (WHERE NOT e."IsOnline" AND e."UpdatedAt" >= @since AND e."LastSeenAt" >= @since - make_interval(secs => @tolerance))::int AS "Clients",
               min(e."UpdatedAt") FILTER (WHERE NOT e."IsOnline" AND e."UpdatedAt" >= @since AND e."LastSeenAt" >= @since - make_interval(secs => @tolerance)) AS "Since",
               count(*) FILTER (WHERE e."IsOnline")::int AS "Online"
        FROM "Endpoints" e
        WHERE e."Source" = 'Agent'
        """;

    private const string EffectivePolicyJoin = """
        CROSS JOIN LATERAL (
          SELECT p."OfflineAlertAfterMinutes", p."OfflineAlertSeverity"
          FROM "Policies" p
          WHERE p."Id" =
        """ + " " + EffectivePolicyRules.PolicyIdSql + " " + """
        ) pol
        """;

    private static readonly string OfflineCandidatesSql = """
        SELECT e."Id" AS "EndpointId", e."ClientId" AS "ClientId", e."Hostname" AS "Hostname",
               COALESCE(e."LastSeenAt", e."EnrolledAt") AS "OfflineSince", pol."OfflineAlertSeverity" AS "Severity"
        FROM "Endpoints" e
        """ + " " + EffectivePolicyJoin + " " + """
        WHERE NOT e."IsOnline" AND NOT e."WatchdogOnline" AND e."Source" = 'Agent' AND e."Tier" = 'Managed' AND @allowsManaged
          AND pol."OfflineAlertAfterMinutes" > 0
          AND COALESCE(e."LastSeenAt", e."EnrolledAt") < @now - make_interval(mins => pol."OfflineAlertAfterMinutes")
          AND NOT EXISTS (SELECT 1 FROM "Alerts" a WHERE a."EndpointId" = e."Id" AND a."Kind" = 'Offline' AND a."State" <> 'Resolved')
          AND NOT
        """ + " " + GatewayOutageRules.HoldsAlertSql("COALESCE(e.\"LastSeenAt\", e.\"EnrolledAt\")") + " AND NOT " + MaintenanceSql.EndpointInMaintenance + " " + """
        ORDER BY e."Id"
        LIMIT 2000
        """;

    private const string ResolveOnlineSql = """
        UPDATE "Alerts" a
        SET "State" = 'Resolved', "ResolvedAt" = @now, "UpdatedAt" = @now, "ResolvedReason" = @reason
        FROM "Endpoints" e
        WHERE e."Id" = a."EndpointId" AND a."Kind" = 'Offline' AND a."State" <> 'Resolved' AND e."IsOnline"
        RETURNING a."Id" AS "Value"
        """;

    private const string ResolveWatchdogOnlineSql = """
        UPDATE "Alerts" a
        SET "State" = 'Resolved', "ResolvedAt" = @now, "UpdatedAt" = @now, "ResolvedReason" = @reason
        FROM "Endpoints" e
        WHERE e."Id" = a."EndpointId" AND a."Kind" = 'Offline' AND a."State" <> 'Resolved' AND NOT e."IsOnline" AND e."WatchdogOnline"
        RETURNING a."Id" AS "Value"
        """;

    /// <summary>Resolves service alerts of kind @kind whose condition no longer holds; each statement below adds the condition.</summary>
    private const string ResolveServiceAlertSql = """
        UPDATE "Alerts" a
        SET "State" = 'Resolved', "ResolvedAt" = @now, "UpdatedAt" = @now, "ResolvedReason" = @reason
        FROM "Endpoints" e
        WHERE e."Id" = a."EndpointId" AND a."Kind" = @kind AND a."State" <> 'Resolved' AND
        """;

    private const string ReturningAlertIdSql = """
         RETURNING a."Id" AS "Value"
        """;

    private const string ResolveWhenAgentOnlineSql = ResolveServiceAlertSql + """ e."IsOnline" """ + ReturningAlertIdSql;

    private const string ResolveWhenWatchdogOnlineSql = ResolveServiceAlertSql + """ e."WatchdogOnline" """ + ReturningAlertIdSql;

    private const string ResolveWhenBothOfflineSql = ResolveServiceAlertSql + """ NOT e."IsOnline" AND NOT e."WatchdogOnline" """ + ReturningAlertIdSql;

    private const string ResolveWhenAgentOfflineSql = ResolveServiceAlertSql + """ NOT e."IsOnline" """ + ReturningAlertIdSql;

    private const string ServiceCandidatesSelect = """
        SELECT e."Id" AS "EndpointId", e."ClientId" AS "ClientId", e."Hostname" AS "Hostname",
               COALESCE(cs."ServiceState", 'Unknown') AS "ServiceState", COALESCE(cs."ServiceDetail", '') AS "ServiceDetail",
               pol."OfflineAlertSeverity" AS "Severity",
        """;

    private static readonly string AgentStoppedCandidatesSql = ServiceCandidatesSelect + """
               COALESCE(e."LastSeenAt", e."EnrolledAt") AS "Since"
        FROM "Endpoints" e
        LEFT JOIN "EndpointComponentStates" cs ON cs."EndpointId" = e."Id" AND cs."Component" = 'Agent'
        """ + " " + EffectivePolicyJoin + " " + """
        WHERE NOT e."IsOnline" AND e."WatchdogOnline" AND e."Source" = 'Agent' AND e."Tier" = 'Managed' AND @allowsManaged
          AND pol."OfflineAlertAfterMinutes" > 0
          AND COALESCE(e."LastSeenAt", e."EnrolledAt") < @now - make_interval(mins => pol."OfflineAlertAfterMinutes")
          AND NOT EXISTS (SELECT 1 FROM "Alerts" a WHERE a."EndpointId" = e."Id" AND a."Kind" = 'AgentStopped' AND a."State" <> 'Resolved')
          AND NOT
        """ + " " + GatewayOutageRules.HoldsAlertSql("COALESCE(e.\"LastSeenAt\", e.\"EnrolledAt\")") + " AND NOT " + MaintenanceSql.EndpointInMaintenance + " " + """
        ORDER BY e."Id"
        LIMIT 2000
        """;

    private static readonly string WatchdogStoppedCandidatesSql = ServiceCandidatesSelect + """
               COALESCE(e."WatchdogLastSeenAt", e."EnrolledAt") AS "Since"
        FROM "Endpoints" e
        LEFT JOIN "EndpointComponentStates" cs ON cs."EndpointId" = e."Id" AND cs."Component" = 'Watchdog'
        """ + " " + EffectivePolicyJoin + " " + """
        WHERE e."IsOnline" AND NOT e."WatchdogOnline" AND e."WatchdogVersion" <> '' AND e."Source" = 'Agent' AND e."Tier" = 'Managed' AND @allowsManaged
          AND pol."OfflineAlertAfterMinutes" > 0
          AND COALESCE(e."WatchdogLastSeenAt", e."EnrolledAt") < @now - make_interval(mins => pol."OfflineAlertAfterMinutes")
          AND NOT EXISTS (SELECT 1 FROM "Alerts" a WHERE a."EndpointId" = e."Id" AND a."Kind" = 'WatchdogStopped' AND a."State" <> 'Resolved')
          AND NOT
        """ + " " + GatewayOutageRules.HoldsAlertSql("COALESCE(e.\"WatchdogLastSeenAt\", e.\"EnrolledAt\")") + " AND NOT " + MaintenanceSql.EndpointInMaintenance + " " + """
        ORDER BY e."Id"
        LIMIT 2000
        """;

    private const string ResolveDisabledSql = """
        UPDATE "Alerts" a
        SET "State" = 'Resolved', "ResolvedAt" = @now, "UpdatedAt" = @now, "ResolvedReason" = @reason
        FROM "Endpoints" e
        """ + " " + EffectivePolicyJoin + " " + """
        WHERE e."Id" = a."EndpointId" AND a."Kind" = @kind AND a."State" <> 'Resolved' AND pol."OfflineAlertAfterMinutes" <= 0
        RETURNING a."Id" AS "Value"
        """;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly LicenseService _licenses;
    private readonly AlertNotificationService _notifier;

    public EndpointHealthService(IFleetoDbContextFactory dbFactory, INotificationBus bus, LicenseService licenses,
        AlertNotificationService notifier, WorkerHeartbeat heartbeat, TimeProvider time, ILogger<EndpointHealthService> logger)
        : base("endpoint-health", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _licenses = licenses;
        _notifier = notifier;
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await RepairLastSeenAsync(cancellationToken);
        await CheckGatewayAsync(cancellationToken);
        var opened = await UpdateOfflineAlertsAsync(cancellationToken);
        var serviceAlerts = await UpdateServiceAlertsAsync(cancellationToken);
        return opened >= 2000 || serviceAlerts >= 2000;
    }

    /// <summary>Corrects a last seen that lies in the future. Returns the endpoints it corrected.</summary>
    public async Task<int> RepairLastSeenAsync(CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateSystem();
        var repaired = await db.Database.ExecuteSqlRawAsync(RepairLastSeenSql,
            [new NpgsqlParameter("now", now), new NpgsqlParameter("limit", now + StoredTimes.Tolerance)], cancellationToken);
        if (repaired > 0)
        {
            Logger.LogWarning("The last seen of {Count} endpoints was in the future, so the clock ran ahead before; it was corrected", repaired);
        }

        return repaired;
    }

    /// <summary>
    /// Watches the gateway instead of every endpoint (0.9.0, ARCHITECTURE.md §4, Online state and last seen) and records central outages:
    /// <list type="bullet">
    /// <item>A heartbeat whose sweep is older than <see cref="GatewayOutageRules.HeartbeatStaleAfter"/>: the gateway stopped or hangs. Every
    /// agent and watchdog it left online goes offline, last seen at that sweep, and an outage opens.</item>
    /// <item>A live heartbeat ends such an outage: when the gateway started again, at its start, otherwise now.</item>
    /// <item>A heartbeat of a new run whose restart no outage recorded yet (the workers did not notice it, or were down themselves): a
    /// restart, from the last sweep of the previous run to the start of this one.</item>
    /// <item>Many agents of several clients disconnecting within a minute while the gateway runs: a mass disconnect, ended once most are
    /// back or after at most 30 minutes.</item>
    /// </list>
    /// Without a heartbeat row (no gateway of this version ran yet) nothing is judged. Returns the endpoints it marked offline.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> CheckGatewayAsync(CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        List<Guid> marked = [];
        var changed = false;
        await using (var db = _dbFactory.CreateSystem())
        {
            var heartbeat = await db.GatewayHeartbeats.AsNoTracking().SingleOrDefaultAsync(h => h.Id == GatewayHeartbeat.SingletonId, cancellationToken);
            if (heartbeat is null)
            {
                return [];
            }

            var sweptAt = Utc(heartbeat.SweptAt);
            if (StoredTimes.IsInFuture(sweptAt, now))
            {
                // Swept while the clock ran ahead: the gateway did not sweep since it was set back, so nothing it left online is vouched for.
                sweptAt = now - GatewayOutageRules.HeartbeatStaleAfter - TimeSpan.FromSeconds(1);
            }

            var open = await db.GatewayOutages.Where(o => o.EndedAt == null).ToListAsync(cancellationToken);
            if (!GatewayOutageRules.IsAlive(sweptAt, now))
            {
                if (!open.Any(o => o.Cause == GatewayOutageCause.GatewayStopped && o.BootId == heartbeat.BootId))
                {
                    db.GatewayOutages.Add(new GatewayOutage
                    {
                        Cause = GatewayOutageCause.GatewayStopped,
                        StartedAt = sweptAt,
                        ConnectedBefore = heartbeat.Agents,
                        BootId = heartbeat.BootId
                    });
                    changed = true;
                    Logger.LogWarning("The gateway has not reported since {SweptAt:u}; marking every agent offline", sweptAt);
                }

                marked = await db.Database.SqlQueryRaw<Guid>(MarkAllOfflineSql,
                    new NpgsqlParameter("now", now), new NpgsqlParameter("sweptAt", sweptAt)).ToListAsync(cancellationToken);
            }
            else
            {
                foreach (var outage in open.Where(o => o.Cause == GatewayOutageCause.GatewayStopped))
                {
                    var restarted = outage.BootId != heartbeat.BootId;
                    var ended = restarted ? Utc(heartbeat.StartedAt) : now;
                    outage.EndedAt = ended < outage.StartedAt ? outage.StartedAt : ended;
                    outage.AlertsFrom = now > outage.EndedAt ? now + GatewayOutageRules.AlertMargin : outage.EndedAt + GatewayOutageRules.AlertMargin;
                    outage.EndedByBootId = restarted ? heartbeat.BootId : null;
                    changed = true;
                    Logger.LogInformation("The gateway reports again; offline alerts of the endpoints it disconnected wait until {AlertsFrom:u}", outage.AlertsFrom);
                }

                var startedAt = Utc(heartbeat.StartedAt);
                if (heartbeat.PreviousSweptAt is { } previous && now - startedAt < TimeSpan.FromDays(1)
                    && !open.Any(o => o.EndedByBootId == heartbeat.BootId)
                    && !await db.GatewayOutages.AnyAsync(o => o.EndedByBootId == heartbeat.BootId, cancellationToken))
                {
                    var from = Utc(previous);
                    db.GatewayOutages.Add(new GatewayOutage
                    {
                        Cause = GatewayOutageCause.GatewayRestarted,
                        StartedAt = from < startedAt ? from : startedAt,
                        EndedAt = startedAt,
                        AlertsFrom = startedAt + GatewayOutageRules.AlertMargin,
                        ConnectedBefore = heartbeat.PreviousAgents,
                        BootId = heartbeat.PreviousBootId,
                        EndedByBootId = heartbeat.BootId
                    });
                    changed = true;
                    Logger.LogInformation("The gateway restarted at {StartedAt:u}", startedAt);
                }

                // A restart recorded in this pass explains the disconnects of this minute; the next pass judges the rest.
                if (!changed)
                {
                    changed = await CheckMassDisconnectAsync(db, open, now, cancellationToken);
                }
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another pass recorded this restart first.
                Logger.LogInformation("A gateway outage was recorded by another pass; judging again on the next pass");
                changed = false;
            }
        }

        if (marked.Count > 0)
        {
            Logger.LogWarning("Marked {Count} endpoint(s) offline because the gateway stopped reporting", marked.Count);
        }

        foreach (var id in marked)
        {
            await _bus.PublishAsync(NotificationChannels.EndpointStatus, id.ToString(), cancellationToken);
        }

        if (changed)
        {
            // Instance health states the outage at once rather than with its next sample.
            await _bus.PublishAsync(NotificationChannels.InstanceHealth, string.Empty, cancellationToken);
        }

        return marked;
    }

    /// <summary>Opens or ends a mass disconnect; returns whether it changed one. Only while the gateway runs and no outage of it lasts.</summary>
    private async Task<bool> CheckMassDisconnectAsync(FleetoDbContext db, List<GatewayOutage> open, DateTime now, CancellationToken cancellationToken)
    {
        var recent = await db.Database.SqlQueryRaw<RecentDisconnects>(RecentDisconnectsSql,
                new NpgsqlParameter("since", now - GatewayOutageRules.MassDisconnectWindow),
                new NpgsqlParameter("tolerance", (int)GatewayOutageRules.MatchTolerance.TotalSeconds))
            .SingleAsync(cancellationToken);

        if (open.FirstOrDefault(o => o.Cause == GatewayOutageCause.MassDisconnect) is { } mass)
        {
            if (!GatewayOutageRules.MassDisconnectEnded(State(mass), recent.Online, now))
            {
                return false;
            }

            mass.EndedAt = now;
            mass.AlertsFrom = now + GatewayOutageRules.AlertMargin;
            Logger.LogInformation("The mass disconnect of {StartedAt:u} ended; {Online} agents are connected", mass.StartedAt, recent.Online);
            return true;
        }

        if (!GatewayOutageRules.IsMassDisconnect(recent.Dropped, recent.Clients, recent.Online)
            || await db.GatewayOutages.AnyAsync(o => o.Cause != GatewayOutageCause.MassDisconnect && (o.EndedAt == null || o.AlertsFrom > now), cancellationToken))
        {
            return false;
        }

        db.GatewayOutages.Add(new GatewayOutage
        {
            Cause = GatewayOutageCause.MassDisconnect,
            StartedAt = recent.Since is { } since ? Utc(since) : now,
            ConnectedBefore = recent.Dropped + recent.Online,
            Endpoints = recent.Dropped,
            Clients = recent.Clients
        });
        Logger.LogWarning("{Count} endpoints of {Clients} clients disconnected within a minute; their offline alerts wait", recent.Dropped, recent.Clients);
        return true;
    }

    /// <summary>The outages that lasted or held alerts back within the last day, for instance health.</summary>
    public static async Task<IReadOnlyList<OutageState>> RecentOutagesAsync(FleetoDbContext db, DateTime now, CancellationToken cancellationToken)
    {
        var since = now - TimeSpan.FromDays(1);
        return (await db.GatewayOutages.AsNoTracking().Where(o => o.EndedAt == null || o.AlertsFrom > since).ToListAsync(cancellationToken))
            .Select(State).ToList();
    }

    private static OutageState State(GatewayOutage o) => new(o.Cause, Utc(o.StartedAt), o.EndedAt is { } e ? Utc(e) : null,
        o.AlertsFrom is { } a ? Utc(a) : null, o.ConnectedBefore, o.Endpoints, o.Clients);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>Row of <see cref="RecentDisconnectsSql"/>.</summary>
    public sealed class RecentDisconnects
    {
        public int Dropped { get; set; }
        public int Clients { get; set; }
        public DateTime? Since { get; set; }
        public int Online { get; set; }
    }

    /// <summary>Resolves offline alerts that no longer apply and opens new ones. Returns the number opened.</summary>
    public async Task<int> UpdateOfflineAlertsAsync(CancellationToken cancellationToken)
    {
        var license = await _licenses.GetStatusAsync(cancellationToken);
        var now = Time.GetUtcNow().UtcDateTime;
        var transitions = new List<AlertTransition>();

        await using (var db = _dbFactory.CreateSystem())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var resolved = await db.Database.SqlQueryRaw<Guid>(ResolveOnlineSql,
                new NpgsqlParameter("now", now), new NpgsqlParameter("reason", ResolvedReasonOnline)).ToListAsync(cancellationToken);
            resolved.AddRange(await db.Database.SqlQueryRaw<Guid>(ResolveWatchdogOnlineSql,
                new NpgsqlParameter("now", now), new NpgsqlParameter("reason", ResolvedReasonWatchdogOnline)).ToListAsync(cancellationToken));
            resolved.AddRange(await AlertCleanup.ResolveNotManagedAsync(db, AlertKind.Offline, license, now, cancellationToken));
            resolved.AddRange(await db.Database.SqlQueryRaw<Guid>(ResolveDisabledSql,
                new NpgsqlParameter("now", now), new NpgsqlParameter("reason", ResolvedReasonDisabled),
                new NpgsqlParameter("kind", nameof(AlertKind.Offline))).ToListAsync(cancellationToken));
            transitions.AddRange(resolved.Distinct().Select(id => new AlertTransition(id, NotificationEvent.Resolved)));

            var candidates = await db.Database.SqlQueryRaw<OfflineCandidate>(OfflineCandidatesSql,
                    new NpgsqlParameter("now", now), new NpgsqlParameter("allowsManaged", license.AllowsManaged))
                .ToListAsync(cancellationToken);

            foreach (var candidate in candidates)
            {
                var since = DateTime.SpecifyKind(candidate.OfflineSince, DateTimeKind.Utc);
                var alert = new Alert
                {
                    Id = Guid.NewGuid(),
                    ClientId = candidate.ClientId,
                    EndpointId = candidate.EndpointId,
                    Kind = AlertKind.Offline,
                    Target = string.Empty,
                    Severity = Enum.TryParse<AlertSeverity>(candidate.Severity, out var severity) ? severity : AlertSeverity.Critical,
                    State = AlertState.Open,
                    Title = OfflineTitle(candidate.Hostname, since),
                    Detail = string.Empty,
                    OpenedAt = now,
                    UpdatedAt = now
                };
                db.Alerts.Add(alert);
                transitions.Add(new AlertTransition(alert.Id, NotificationEvent.Opened));
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another process opened one of these alerts first. Nothing was committed; the next pass starts over.
                Logger.LogInformation("Offline alert conflict with another writer; retrying on the next pass");
                return 0;
            }

            await _notifier.AddNotificationsAsync(db, transitions, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            if (candidates.Count > 0)
            {
                Logger.LogInformation("Opened {Count} offline alert(s)", candidates.Count);
            }
        }

        await AlertCleanup.PublishAsync(_bus, transitions.Select(t => t.AlertId), cancellationToken);
        return transitions.Count(t => t.Kind == NotificationEvent.Opened);
    }

    /// <summary>
    /// Resolves and opens the "Agent service stopped" and "Watchdog stopped" alerts (0.2.1). Returns the number opened.
    /// </summary>
    public async Task<int> UpdateServiceAlertsAsync(CancellationToken cancellationToken)
    {
        var license = await _licenses.GetStatusAsync(cancellationToken);
        var now = Time.GetUtcNow().UtcDateTime;
        var transitions = new List<AlertTransition>();
        var openedCount = 0;

        await using (var db = _dbFactory.CreateSystem())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var resolved = new List<Guid>();
            foreach (var (kind, sql, reason) in new (AlertKind, string, string)[]
                     {
                         (AlertKind.AgentStopped, ResolveWhenAgentOnlineSql, ResolvedReasonAgentOnline),
                         (AlertKind.AgentStopped, ResolveWhenBothOfflineSql, ResolvedReasonBothOffline),
                         (AlertKind.WatchdogStopped, ResolveWhenWatchdogOnlineSql, ResolvedReasonWatchdogBack),
                         (AlertKind.WatchdogStopped, ResolveWhenAgentOfflineSql, ResolvedReasonBothOffline)
                     })
            {
                resolved.AddRange(await db.Database.SqlQueryRaw<Guid>(sql,
                    new NpgsqlParameter("now", now), new NpgsqlParameter("reason", reason), new NpgsqlParameter("kind", kind.ToString()))
                    .ToListAsync(cancellationToken));
            }

            foreach (var kind in new[] { AlertKind.AgentStopped, AlertKind.WatchdogStopped })
            {
                resolved.AddRange(await AlertCleanup.ResolveNotManagedAsync(db, kind, license, now, cancellationToken));
                resolved.AddRange(await db.Database.SqlQueryRaw<Guid>(ResolveDisabledSql,
                    new NpgsqlParameter("now", now), new NpgsqlParameter("reason", ResolvedReasonDisabled), new NpgsqlParameter("kind", kind.ToString()))
                    .ToListAsync(cancellationToken));
            }

            transitions.AddRange(resolved.Distinct().Select(id => new AlertTransition(id, NotificationEvent.Resolved)));

            foreach (var (kind, sql) in new[] { (AlertKind.AgentStopped, AgentStoppedCandidatesSql), (AlertKind.WatchdogStopped, WatchdogStoppedCandidatesSql) })
            {
                var candidates = await db.Database.SqlQueryRaw<ServiceCandidate>(sql,
                        new NpgsqlParameter("now", now), new NpgsqlParameter("allowsManaged", license.AllowsManaged))
                    .ToListAsync(cancellationToken);
                foreach (var candidate in candidates)
                {
                    var state = Enum.TryParse<ComponentServiceState>(candidate.ServiceState, out var parsed) ? parsed : ComponentServiceState.Unknown;
                    var since = DateTime.SpecifyKind(candidate.Since, DateTimeKind.Utc);
                    var alert = new Alert
                    {
                        Id = Guid.NewGuid(),
                        ClientId = candidate.ClientId,
                        EndpointId = candidate.EndpointId,
                        Kind = kind,
                        Target = string.Empty,
                        // A stopped agent means no monitoring: as severe as offline. A stopped watchdog leaves monitoring working.
                        Severity = kind == AlertKind.WatchdogStopped ? AlertSeverity.Warning
                            : Enum.TryParse<AlertSeverity>(candidate.Severity, out var severity) ? severity : AlertSeverity.Critical,
                        State = AlertState.Open,
                        Title = kind == AlertKind.AgentStopped ? AgentStoppedTitle(candidate.Hostname, state, since) : WatchdogStoppedTitle(candidate.Hostname, state, since),
                        Detail = SafeText.Cut(candidate.ServiceDetail, 2000),
                        OpenedAt = now,
                        UpdatedAt = now
                    };
                    db.Alerts.Add(alert);
                    transitions.Add(new AlertTransition(alert.Id, NotificationEvent.Opened));
                    openedCount++;
                }
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                Logger.LogInformation("Service alert conflict with another writer; retrying on the next pass");
                return 0;
            }

            await _notifier.AddNotificationsAsync(db, transitions, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (openedCount > 0)
            {
                Logger.LogInformation("Opened {Count} agent or watchdog service alert(s)", openedCount);
            }
        }

        await AlertCleanup.PublishAsync(_bus, transitions.Select(t => t.AlertId), cancellationToken);
        return openedCount;
    }

    /// <summary>Branding §8: cause and next step, from the state of the agent service the watchdog reports.</summary>
    public static string AgentStoppedTitle(string hostname, ComponentServiceState state, DateTime since) => state switch
    {
        ComponentServiceState.Stopped or ComponentServiceState.Stopping =>
            $"The Fleeto agent service on {hostname} is stopped and the watchdog cannot start it. Check the fleeto-agent service on the endpoint.",
        ComponentServiceState.Disabled =>
            $"The Fleeto agent service on {hostname} is disabled on the endpoint. Set its startup type to Automatic to resume monitoring.",
        ComponentServiceState.NotInstalled =>
            $"The Fleeto agent service on {hostname} is not installed, but its watchdog is. Install the agent again with the install command of the site.",
        _ =>
            $"The Fleeto agent on {hostname} has not connected since {since.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC while its watchdog is online. " +
            "Check the agent log on the endpoint."
    };

    /// <summary>Branding §8: cause and next step, from the state of the watchdog service the agent reports.</summary>
    public static string WatchdogStoppedTitle(string hostname, ComponentServiceState state, DateTime since) => state switch
    {
        ComponentServiceState.Stopped or ComponentServiceState.Stopping =>
            $"The Fleeto watchdog service on {hostname} is stopped and the agent cannot start it. Monitoring works, but agent updates and restarts do not; check the fleeto-watchdog service.",
        ComponentServiceState.Disabled =>
            $"The Fleeto watchdog service on {hostname} is disabled on the endpoint. Set its startup type to Automatic so the agent is kept running and updated.",
        ComponentServiceState.NotInstalled =>
            $"The Fleeto watchdog on {hostname} is no longer installed. The agent installs it again with the next update offer from this instance.",
        _ =>
            $"The Fleeto watchdog on {hostname} has not connected since {since.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC. Check the watchdog log on the endpoint."
    };

    /// <summary>Row of the service alert candidate queries.</summary>
    public sealed class ServiceCandidate
    {
        public Guid EndpointId { get; set; }
        public Guid ClientId { get; set; }
        public string Hostname { get; set; } = string.Empty;
        public string ServiceState { get; set; } = string.Empty;
        public string ServiceDetail { get; set; } = string.Empty;
        public string Severity { get; set; } = string.Empty;
        public DateTime Since { get; set; }
    }

    /// <summary>Branding §8: cause and next step.</summary>
    public static string OfflineTitle(string hostname, DateTime offlineSince) =>
        $"{hostname} has been offline since {offlineSince.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC. " +
        "Check that the endpoint is powered on and connected.";

    /// <summary>Row of <see cref="OfflineCandidatesSql"/>.</summary>
    public sealed class OfflineCandidate
    {
        public Guid EndpointId { get; set; }
        public Guid ClientId { get; set; }
        public string Hostname { get; set; } = string.Empty;
        public DateTime OfflineSince { get; set; }
        public string Severity { get; set; } = string.Empty;
    }
}
