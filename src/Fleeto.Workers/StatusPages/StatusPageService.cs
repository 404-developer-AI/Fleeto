using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Infrastructure.StatusPages;
using Fleeto.StatusPages;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Fleeto.Workers.StatusPages;

/// <summary>
/// The status of the components of the public status pages (0.9.0, STATUS-PAGES.md §4). It follows the alerts the pipeline opened and the
/// offline state, and never evaluates a measurement again. Keeps the periods of every component, the seconds per day made from them, and the
/// incidents Fleeto opens and closes by itself. What was not measured gets no period: not while the gateway was away, and not while this loop
/// did not run.
/// </summary>
public sealed class StatusPageService : WorkerLoop
{
    public const string WatermarkName = "status-pages";

    /// <summary>A longer gap between two passes means nobody looked: the time in between was not measured.</summary>
    internal static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(3);

    /// <summary>The days of a component are written when its status changes and at most this often otherwise.</summary>
    internal static readonly TimeSpan DayInterval = TimeSpan.FromMinutes(5);

    /// <summary>Periods are kept a day longer than buffered results may arrive late (<see cref="CheckHistoryRules"/>).</summary>
    internal static readonly TimeSpan PeriodRetention = TimeSpan.FromDays(8);

    /// <summary>
    /// The sources of every component on a page. An endpoint is offline while neither its agent nor its watchdog is connected. The line of a
    /// site is down when none of its endpoints is connected and another one went offline at the same time as this one; endpoints that were off
    /// for long say nothing about the line.
    /// </summary>
    private static readonly string SourcesSql = """
        SELECT s."StatusComponentId" AS "ComponentId",
               (e."Tier" = 'Managed' AND e."Source" = 'Agent' AND @allowsManaged) AS "Managed",
               (e."IsOnline" OR e."WatchdogOnline") AS "Online",
               COALESCE(e."LastSeenAt", e."EnrolledAt") AS "LastSeen",
               EXISTS (SELECT 1 FROM "Alerts" a WHERE a."EndpointId" = e."Id" AND a."Kind" = 'Offline' AND a."State" <> 'Resolved') AS "OfflineAlert",
               (NOT e."IsOnline" AND NOT e."WatchdogOnline"
                AND NOT EXISTS (SELECT 1 FROM "Endpoints" o WHERE o."SiteId" = e."SiteId" AND (o."IsOnline" OR o."WatchdogOnline"))
                AND EXISTS (SELECT 1 FROM "Endpoints" o WHERE o."SiteId" = e."SiteId" AND o."Id" <> e."Id" AND o."Source" = 'Agent'
                              AND o."LastSeenAt" BETWEEN e."LastSeenAt" - make_interval(secs => @tolerance)
                                                     AND e."LastSeenAt" + make_interval(secs => @tolerance))) AS "SiteDown",
               (s."CheckDefinitionId" IS NOT NULL) AS "IsCheck",
               EXISTS (SELECT 1 FROM "CheckStates" c WHERE c."EndpointId" = e."Id" AND c."CheckDefinitionId" = s."CheckDefinitionId"
                         AND (c."ResetAt" IS NULL OR c."ResetAt" <= c."LastResultAt")) AS "HasResult",
               EXISTS (SELECT 1 FROM "CheckStates" c WHERE c."EndpointId" = e."Id" AND c."CheckDefinitionId" = s."CheckDefinitionId"
                         AND c."Status" = 'Unknown') AS "CouldNotRun",
               EXISTS (SELECT 1 FROM "Alerts" a WHERE a."EndpointId" = e."Id" AND a."Kind" = 'Check' AND a."State" <> 'Resolved'
                         AND a."CheckDefinitionId" = s."CheckDefinitionId" AND a."Severity" = 'Critical') AS "Critical",
               EXISTS (SELECT 1 FROM "Alerts" a WHERE a."EndpointId" = e."Id" AND a."Kind" = 'Check' AND a."State" <> 'Resolved'
                         AND a."CheckDefinitionId" = s."CheckDefinitionId" AND a."Severity" = 'Warning') AS "Warning",
        """ + " " + GatewayOutageRules.HoldsAlertSql("COALESCE(e.\"LastSeenAt\", e.\"EnrolledAt\")") + " AS \"Held\", " +
        MaintenanceSql.EndpointInMaintenance + " " + """
               AS "InMaintenance"
        FROM "StatusComponentEndpoints" s
        JOIN "StatusComponents" k ON k."Id" = s."StatusComponentId" AND k."RemovedAt" IS NULL
        JOIN "StatusPages" p ON p."Id" = k."StatusPageId" AND p."DeletedAt" IS NULL
        JOIN "Endpoints" e ON e."Id" = s."EndpointId"
        """;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly LicenseService _licenses;

    public StatusPageService(IFleetoDbContextFactory dbFactory, LicenseService licenses, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<StatusPageService> logger)
        : base("status-pages", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _licenses = licenses;
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await UpdateAsync(cancellationToken);
        return false;
    }

    /// <summary>
    /// One pass over every component, in one transaction with the time it was made. The history is settled after it, in a transaction of its own.
    /// </summary>
    public async Task UpdateAsync(CancellationToken cancellationToken)
    {
        var license = await _licenses.GetStatusAsync(cancellationToken);
        var now = Time.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var watermark = await db.WorkerWatermarks.SingleOrDefaultAsync(w => w.Name == WatermarkName, cancellationToken);
        if (watermark is null)
        {
            watermark = new WorkerWatermark { Name = WatermarkName, UpdatedAt = now };
            db.WorkerWatermarks.Add(watermark);
        }

        var previous = Utc(watermark.UpdatedAt);
        var writeDays = now - DateTime.UnixEpoch.AddTicks(watermark.Value) >= DayInterval;
        watermark.UpdatedAt = now;

        var components = await (from component in db.StatusComponents.AsNoTracking()
                                join page in db.StatusPages.AsNoTracking() on component.StatusPageId equals page.Id
                                where component.RemovedAt == null && page.DeletedAt == null
                                select new { Component = component, page.Language, page.TimeZone }).ToListAsync(cancellationToken);
        var active = components.ToDictionary(c => c.Component.Id);
        var sources = (await db.Database.SqlQueryRaw<SourceRow>(SourcesSql, new NpgsqlParameter("now", now),
                new NpgsqlParameter("allowsManaged", license.AllowsManaged),
                new NpgsqlParameter("tolerance", (int)GatewayOutageRules.MatchTolerance.TotalSeconds)).ToListAsync(cancellationToken))
            .ToLookup(s => s.ComponentId);
        var maintenance = await db.StatusEvents.AsNoTracking()
            .Where(e => e.Kind == StatusEventKind.Maintenance && e.StartsAt <= now && e.EndsAt > now)
            .Select(e => new { e.StatusPageId, e.StatusComponentId }).ToListAsync(cancellationToken);
        var open = await db.StatusPeriods.Where(p => p.EndedAt == null).ToDictionaryAsync(p => p.StatusComponentId, cancellationToken);
        var incidents = await db.StatusEvents
            .Where(e => e.Kind == StatusEventKind.Incident && e.EndsAt == null && e.CreatedByUserId == null && e.StatusComponentId != null)
            .ToDictionaryAsync(e => e.StatusComponentId!.Value, cancellationToken);

        // Nobody looked for a while: what lasted then ended when somebody last did.
        var changed = new HashSet<Guid>();
        if (now - previous > MaxGap)
        {
            foreach (var period in open.Values)
            {
                End(period, previous);
                changed.Add(period.StatusComponentId);
            }

            open.Clear();
        }

        // A component that was taken off its page stops here; its history stays.
        foreach (var period in open.Values.Where(p => !active.ContainsKey(p.StatusComponentId)).ToList())
        {
            End(period, now);
            open.Remove(period.StatusComponentId);
        }

        // Neither does the incident of a component without a source last: nothing would ever say that it is over. Asked by the sources that are
        // set and not by what they measure, so a license that ended closes nothing.
        var incidentIds = incidents.Keys.ToList();
        var withSource = (await db.StatusComponentEndpoints.Where(s => incidentIds.Contains(s.StatusComponentId)).Select(s => s.StatusComponentId)
            .Union(db.StatusTargets.Where(t => incidentIds.Contains(t.StatusComponentId)).Select(t => t.StatusComponentId))
            .ToListAsync(cancellationToken)).ToHashSet();
        foreach (var incident in incidents.Values.Where(i => !active.ContainsKey(i.StatusComponentId!.Value) || !withSource.Contains(i.StatusComponentId!.Value)))
        {
            incident.EndsAt = Later(now, Utc(incident.StartsAt));
        }

        var live = now - StatusPageRules.TargetStale;
        var targets = (await (from target in StatusTargetService.Active(db, publishedOnly: false)
                              from period in db.StatusTargetPeriods.Where(p => p.StatusTargetId == target.Id && p.LastMeasuredAt >= live).DefaultIfEmpty()
                              select new { target.StatusComponentId, target.Id, Period = period }).ToListAsync(cancellationToken))
            .GroupBy(t => (t.StatusComponentId, t.Id))
            .Select(g =>
            {
                // The last period per place: one that ended a minute ago is recent too.
                var places = license.AllowsManaged
                    ? g.Where(t => t.Period is not null).GroupBy(t => t.Period!.Place).Select(p => p.MaxBy(t => t.Period!.StartedAt)!.Period!).ToList() : [];
                return new TargetState(g.Key.StatusComponentId, StatusPageRules.TargetStatus([.. places.Select(p => p.Up)]),
                    places.Select(p => Utc(p.StartedAt)).DefaultIfEmpty(now).Max());
            }).ToLookup(t => t.ComponentId);

        var started = new List<StatusPeriod>();
        foreach (var (id, entry) in active)
        {
            var component = entry.Component;
            var planned = maintenance.Any(m => m.StatusPageId == component.StatusPageId
                && (m.StatusComponentId is null || m.StatusComponentId == id));
            var rows = sources[id].ToList();
            var status = StatusPageRules.Combine(component.DownRule, 
            [
                .. rows.Select(r => StatusPageRules.StatusOf(Signal(r, planned))),
                .. targets[id].Select(t => planned && license.AllowsManaged ? ServiceStatus.Maintenance : t.Status)
            ]);
            open.TryGetValue(id, out var current);
            if (current?.Status == status)
            {
                continue;
            }

            changed.Add(id);
            if (current is not null)
            {
                End(current, now);
            }

            if (status is { } value)
            {
                var start = now;
                var since = rows.Where(r => r.OfflineAlert && !r.Online).Select(r => Utc(r.LastSeen))
                    .Concat(targets[id].Where(t => t.Status == ServiceStatus.Down).Select(t => t.Since)).DefaultIfEmpty(now).Min();
                if (value == ServiceStatus.Down && since < now)
                {
                    // The alert opens minutes after the endpoint went away. The downtime began when it was last seen, as far as that time
                    // was not recorded as something else.
                    start = await StartAsync(db, component, current, since, now, cancellationToken);
                }

                started.Add(new StatusPeriod { StatusComponentId = id, ClientId = component.ClientId, Status = value, StartedAt = start });
                incidents.TryGetValue(id, out var incident);
                if (value == ServiceStatus.Down && incident is null)
                {
                    db.StatusEvents.Add(new StatusEvent
                    {
                        Id = Guid.NewGuid(),
                        StatusPageId = component.StatusPageId,
                        ClientId = component.ClientId,
                        StatusComponentId = id,
                        Kind = StatusEventKind.Incident,
                        Title = PageTexts.For(StatusPageContents.LanguageOf(entry.Language)).IncidentTitle(Fleeto.StatusPages.ComponentStatus.Down, component.Name),
                        StartsAt = start,
                        CreatedAt = now
                    });
                }
                else if (value != ServiceStatus.Down && incident is not null)
                {
                    incident.EndsAt = Later(now, Utc(incident.StartsAt));
                }
            }
        }

        if (writeDays)
        {
            watermark.Value = (now - DateTime.UnixEpoch).Ticks;
        }

        // First what ended, then what started: at most one period of a component may be open.
        await db.SaveChangesAsync(cancellationToken);
        db.StatusPeriods.AddRange(started);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var (id, entry) in active)
        {
            if (writeDays || changed.Contains(id))
            {
                await WriteDaysAsync(db, entry.Component, TimeZoneInfo.FindSystemTimeZoneById(entry.TimeZone), now, now, cancellationToken);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (!writeDays)
        {
            return;
        }

        // The status is stored before the history is settled: whatever goes wrong there never stops the pages of the instance. It is tried
        // again at the next interval, which the results of the last 15 minutes still cover.
        try
        {
            await SettleAsync(active.ToDictionary(a => a.Key, a => (a.Value.Component, a.Value.Language, a.Value.TimeZone)), now, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.LogError(ex, "Settling the history of the status pages failed; trying again in {Minutes} minutes", DayInterval.TotalMinutes);
        }
    }

    /// <summary>Measurements and results that arrived later change what was recorded before; periods past their retention are removed.</summary>
    private async Task SettleAsync(IReadOnlyDictionary<Guid, (StatusComponent Component, StatusPageLanguage Language, string TimeZone)> active, DateTime now,
        CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var endpoints = await StatusSettlement.EndpointsToSettleAsync(db, [.. active.Keys], cancellationToken);
        var late = await StatusSettlement.LateAsync(_dbFactory, endpoints, now, Logger, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settled = await StatusSettlement.RunAsync(db, active.ToDictionary(a => a.Key, a => (a.Value.Component, a.Value.Language)), late, now,
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var (id, since) in settled)
        {
            await WriteDaysAsync(db, active[id].Component, TimeZoneInfo.FindSystemTimeZoneById(active[id].TimeZone), since, now, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        var limit = now - PeriodRetention;
        await db.StatusPeriods.Where(p => p.EndedAt < limit).ExecuteDeleteAsync(cancellationToken);
        await db.StatusTargetPeriods.Where(p => p.LastMeasuredAt < limit).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>What the pipeline says about a source, in the terms of the rules.</summary>
    internal static SourceSignal Signal(SourceRow row, bool plannedMaintenance) => new(
        row.Managed,
        row.InMaintenance || plannedMaintenance,
        // Offline without an alert yet, held by a central outage or with the whole site: nobody knows how the service is.
        Measured: row.Online ? !row.IsCheck || row.HasResult : row.OfflineAlert && !row.Held && !row.SiteDown,
        Critical: (row.OfflineAlert && !row.Online) || (row.IsCheck && row.Critical),
        Warning: row.IsCheck && row.Warning,
        CouldNotRun: row.IsCheck && row.CouldNotRun);

    private static async Task<DateTime> StartAsync(FleetoDbContext db, StatusComponent component, StatusPeriod? current, DateTime since, DateTime now,
        CancellationToken cancellationToken)
    {
        var recorded = current is not null ? now
            : await db.StatusPeriods.Where(p => p.StatusComponentId == component.Id).MaxAsync(p => p.EndedAt, cancellationToken) is { } ended ? Utc(ended)
            : Utc(component.AddedAt);
        return Later(Later(since, recorded), Utc(component.AddedAt)) is var start && start < now ? start : now;
    }

    /// <summary>Writes yesterday and today again from the periods, and the days since <paramref name="since"/> when those were settled.</summary>
    private static async Task WriteDaysAsync(FleetoDbContext db, StatusComponent component, TimeZoneInfo zone, DateTime since, DateTime now,
        CancellationToken cancellationToken)
    {
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone)).AddDays(-1);
        var changed = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(since, zone));
        first = changed < first ? changed : first;
        var from = StatusPageRules.StartOfDay(first, zone);
        var periods = await db.StatusPeriods.AsNoTracking()
            .Where(p => p.StatusComponentId == component.Id && (p.EndedAt == null || p.EndedAt > from)).ToListAsync(cancellationToken);
        var days = StatusPageRules.PerDay(periods.Select(p =>
            new StatusPeriodSpan(p.Status, Later(Utc(p.StartedAt), from), p.EndedAt is { } ended ? Utc(ended) : null)), zone, now);
        var stored = await db.StatusComponentDays.Where(d => d.StatusComponentId == component.Id && d.Day >= first)
            .ToDictionaryAsync(d => d.Day, cancellationToken);
        // A settled day can lose all of its time.
        foreach (var row in stored.Values.Where(row => days.All(d => d.Day != row.Day)))
        {
            (row.Working, row.Degraded, row.Down, row.Maintenance) = (0, 0, 0, 0);
        }

        foreach (var day in days)
        {
            if (!stored.TryGetValue(day.Day, out var row))
            {
                row = new StatusComponentDay { StatusComponentId = component.Id, ClientId = component.ClientId, Day = day.Day };
                db.StatusComponentDays.Add(row);
            }

            (row.Working, row.Degraded, row.Down, row.Maintenance) = (day.Working, day.Degraded, day.Down, day.Maintenance);
        }
    }

    private static void End(StatusPeriod period, DateTime at) => period.EndedAt = Later(at, Utc(period.StartedAt));

    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>A target as both places see it; <see cref="Since"/> is when the last of them agreed.</summary>
    private sealed record TargetState(Guid ComponentId, ServiceStatus? Status, DateTime Since);

    /// <summary>Row of <see cref="SourcesSql"/>.</summary>
    public sealed class SourceRow
    {
        public Guid ComponentId { get; set; }
        public bool Managed { get; set; }
        public bool Online { get; set; }
        public DateTime LastSeen { get; set; }
        public bool OfflineAlert { get; set; }
        public bool SiteDown { get; set; }
        public bool IsCheck { get; set; }
        public bool HasResult { get; set; }
        public bool CouldNotRun { get; set; }
        public bool Critical { get; set; }
        public bool Warning { get; set; }
        public bool Held { get; set; }
        public bool InMaintenance { get; set; }
    }
}
