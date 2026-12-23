using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.StatusPages;
using Fleeto.StatusPages;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Workers.StatusPages;

/// <summary>
/// Settles the history of status pages with what arrived later (0.9.0, STATUS-PAGES.md §4): measurements the status host kept while the
/// instance was away fill the time that was not measured, and buffered results of an agent prove that an endpoint ran while it was offline.
/// Only the last 7 days change, and only closed time.
/// </summary>
public static class StatusSettlement
{
    public const string RanComment = "The endpoint kept running: its agent delivered results of this period later.";

    /// <summary>Two results this far apart still belong to one stretch in which the endpoint ran.</summary>
    private static readonly TimeSpan ResultGap = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Endpoints behind a component that delivered results more than 5 minutes after they were collected, in the last 15 minutes. The time of
    /// the agent is used as the check history does: at most 7 days back.
    /// </summary>
    private static readonly string LateResultsSql = $"""
        SELECT DISTINCT r."EndpointId" AS "EndpointId", {CheckHistoryRules.EffectiveTimeSql} AS "At"
        FROM "CheckResults" r
        WHERE r."Time" >= @since AND r."EndpointId" = ANY (@endpoints) AND {CheckHistoryRules.EffectiveTimeSql} < r."Time" - interval '5 minutes'
        """;

    /// <summary>Settles the components and returns, per changed component, the first moment that changed. The caller writes the days and commits.</summary>
    public static async Task<IReadOnlyDictionary<Guid, DateTime>> RunAsync(FleetoDbContext db,
        IReadOnlyDictionary<Guid, (StatusComponent Component, StatusPageLanguage Language)> components, DateTime now, CancellationToken cancellationToken)
    {
        var changed = new Dictionary<Guid, DateTime>();
        if (components.Count == 0)
        {
            return changed;
        }

        var ids = components.Keys.ToList();
        var endpoints = (await db.StatusComponentEndpoints.AsNoTracking().Where(s => ids.Contains(s.StatusComponentId)).ToListAsync(cancellationToken))
            .ToLookup(s => s.StatusComponentId);
        var targets = (await db.StatusTargets.AsNoTracking().Where(t => ids.Contains(t.StatusComponentId)).ToListAsync(cancellationToken))
            .ToLookup(t => t.StatusComponentId);

        await TargetsAsync(db, components, [.. ids.Where(id => targets[id].Any() && !endpoints[id].Any())], targets, now, changed, cancellationToken);
        await EndpointsAsync(db, [.. ids.Where(id => endpoints[id].Any() && !targets[id].Any())], endpoints, now, changed, cancellationToken);
        return changed;
    }

    /// <summary>A component of targets only: time without a period gets the status the places measured then.</summary>
    private static async Task TargetsAsync(FleetoDbContext db, IReadOnlyDictionary<Guid, (StatusComponent Component, StatusPageLanguage Language)> components,
        List<Guid> ids, ILookup<Guid, StatusTarget> targets, DateTime now, Dictionary<Guid, DateTime> changed, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return;
        }

        var limit = now - CheckHistoryRules.MaximumBufferAge;
        var targetIds = ids.SelectMany(id => targets[id]).Select(t => t.Id).ToList();
        var measured = (await db.StatusTargetPeriods.AsNoTracking().Where(p => targetIds.Contains(p.StatusTargetId) && p.LastMeasuredAt > limit)
            .ToListAsync(cancellationToken)).ToLookup(p => p.StatusTargetId);
        var periods = (await db.StatusPeriods.AsNoTracking().Where(p => ids.Contains(p.StatusComponentId) && (p.EndedAt == null || p.EndedAt > limit))
            .OrderBy(p => p.StartedAt).ToListAsync(cancellationToken)).ToLookup(p => p.StatusComponentId);
        var pages = ids.Select(id => components[id].Component.StatusPageId).Distinct().ToList();
        var maintenance = await db.StatusEvents.AsNoTracking()
            .Where(e => pages.Contains(e.StatusPageId) && e.Kind == StatusEventKind.Maintenance && e.EndsAt > limit && e.StartsAt < now)
            .ToListAsync(cancellationToken);

        foreach (var id in ids)
        {
            var (component, language) = components[id];
            var from = Later(limit, Utc(component.AddedAt));
            foreach (var (start, end) in Gaps(periods[id], from, now))
            {
                var planned = maintenance.Where(e => e.StatusPageId == component.StatusPageId && (e.StatusComponentId is null || e.StatusComponentId == id)).ToList();
                foreach (var span in Timeline(component.DownRule, [.. targets[id].Select(t => measured[t.Id].ToList())], planned, start, end))
                {
                    db.StatusPeriods.Add(new StatusPeriod
                    {
                        StatusComponentId = id, ClientId = component.ClientId, Status = span.Status, StartedAt = span.StartedAt, EndedAt = span.EndedAt
                    });
                    Mark(changed, id, span.StartedAt);
                    if (span.Status == ServiceStatus.Down)
                    {
                        db.StatusEvents.Add(new StatusEvent
                        {
                            Id = Guid.NewGuid(),
                            StatusPageId = component.StatusPageId,
                            ClientId = component.ClientId,
                            StatusComponentId = id,
                            Kind = StatusEventKind.Incident,
                            Title = PageTexts.For(StatusPageContents.LanguageOf(language)).IncidentTitle(Fleeto.StatusPages.ComponentStatus.Down, component.Name),
                            StartsAt = span.StartedAt,
                            EndsAt = span.EndedAt,
                            CreatedAt = now
                        });
                    }
                }
            }
        }
    }

    /// <summary>The status between two moments from the periods of each target, cut where one of them changes. Equal neighbours become one.</summary>
    internal static IReadOnlyList<StatusPeriodSpan> Timeline(ComponentDownRule rule, IReadOnlyList<List<StatusTargetPeriod>> targets,
        IReadOnlyCollection<StatusEvent> maintenance, DateTime start, DateTime end)
    {
        var cuts = targets.SelectMany(t => t).SelectMany(p => new[] { Utc(p.StartedAt), Utc(p.LastMeasuredAt) })
            .Concat(maintenance.SelectMany(m => new[] { Utc(m.StartsAt), Utc(m.EndsAt!.Value) }))
            .Where(t => t > start && t < end).Append(start).Append(end).Distinct().Order().ToList();
        // Periods of one place never overlap, so walking along with the cuts finds the one that covers a span without reading them all again.
        var walks = targets.Select(t => t.GroupBy(p => p.Place).Select(g => new Walk([.. g.OrderBy(p => p.StartedAt)])).ToList()).ToList();
        var result = new List<StatusPeriodSpan>();
        for (var i = 0; i + 1 < cuts.Count; i++)
        {
            var (from, to) = (cuts[i], cuts[i + 1]);
            var planned = maintenance.Any(m => Utc(m.StartsAt) <= from && Utc(m.EndsAt!.Value) >= to);
            var status = StatusPageRules.Combine(rule,
            [
                .. walks.Select(places => StatusPageRules.TargetStatus([.. places.Select(w => w.Covering(from, to)).Where(p => p is not null).Select(p => p!.Up)])
                    is { } known ? planned ? ServiceStatus.Maintenance : known : (ServiceStatus?)null)
            ]);
            if (status is not { } value)
            {
                continue;
            }

            if (result.Count > 0 && result[^1].Status == value && result[^1].EndedAt == from)
            {
                result[^1] = result[^1] with { EndedAt = to };
            }
            else
            {
                result.Add(new StatusPeriodSpan(value, from, to));
            }
        }

        return result;
    }

    private sealed class Walk(List<StatusTargetPeriod> periods)
    {
        private int _next;

        /// <summary>The period that covers the whole span, or null. The spans are asked in order.</summary>
        public StatusTargetPeriod? Covering(DateTime from, DateTime to)
        {
            while (_next < periods.Count && Utc(periods[_next].LastMeasuredAt) < to)
            {
                _next++;
            }

            return _next < periods.Count && Utc(periods[_next].StartedAt) <= from ? periods[_next] : null;
        }
    }

    /// <summary>
    /// A component of endpoints only: while every endpoint behind it delivers results, being offline was not downtime. An endpoint as a whole
    /// then worked; of a check nobody judged those results as alerts, so that time is not measured.
    /// </summary>
    private static async Task EndpointsAsync(FleetoDbContext db, List<Guid> ids, ILookup<Guid, StatusComponentEndpoint> endpoints, DateTime now,
        Dictionary<Guid, DateTime> changed, CancellationToken cancellationToken)
    {
        var endpointIds = ids.SelectMany(id => endpoints[id]).Select(s => s.EndpointId).Distinct().ToArray();
        if (endpointIds.Length == 0)
        {
            return;
        }

        var late = (await db.Database.SqlQueryRaw<LateResult>(LateResultsSql, new NpgsqlParameter("since", now.AddMinutes(-15)),
                new NpgsqlParameter("endpoints", endpointIds)).ToListAsync(cancellationToken))
            .GroupBy(r => r.EndpointId).ToDictionary(g => g.Key, g => Stretches(g.Select(r => Utc(r.At))));
        foreach (var id in ids.Where(id => endpoints[id].All(s => late.ContainsKey(s.EndpointId))))
        {
            var ran = endpoints[id].Select(s => s.EndpointId).Distinct().Select(e => late[e]).Aggregate(Intersect);
            var whole = endpoints[id].All(s => s.CheckDefinitionId is null);
            foreach (var (start, end) in ran)
            {
                // Without a critical alert of a check behind it, downtime of these components is being offline.
                var down = await db.StatusPeriods.Where(p => p.StatusComponentId == id && p.Status == ServiceStatus.Down && p.EndedAt != null
                    && p.EndedAt > start && p.StartedAt < end).ToListAsync(cancellationToken);
                foreach (var period in down)
                {
                    var (first, last) = (Utc(period.StartedAt), Utc(period.EndedAt!.Value));
                    if (!whole && await HadCriticalAlertAsync(db, endpoints[id], first, last, cancellationToken))
                    {
                        continue;
                    }

                    var (from, to) = (Later(first, start), last < end ? last : end);
                    // The first result after the agent came back may be a few minutes later than the moment it connected.
                    from = from - first <= ResultGap ? first : from;
                    to = last - to <= ResultGap ? last : to;
                    db.StatusPeriods.Remove(period);
                    Add(db, period, ServiceStatus.Down, first, from);
                    Add(db, period, ServiceStatus.Down, to, last);
                    if (whole)
                    {
                        Add(db, period, ServiceStatus.Working, from, to);
                    }

                    Mark(changed, id, from);
                    if (from == first && to == last)
                    {
                        await db.StatusEvents.Where(e => e.StatusComponentId == id && e.Kind == StatusEventKind.Incident && e.CreatedByUserId == null
                                && e.CorrectedAt == null && e.EndsAt != null && e.StartsAt >= first && e.EndsAt <= last)
                            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CorrectedAt, now).SetProperty(e => e.CorrectionComment, RanComment), cancellationToken);
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
                if (whole)
                {
                    await FillAsync(db, id, start, end, changed, cancellationToken);
                }
            }
        }
    }

    /// <summary>Time without a period in which the endpoints ran, such as a central outage, was working.</summary>
    private static async Task FillAsync(FleetoDbContext db, Guid id, DateTime start, DateTime end, Dictionary<Guid, DateTime> changed, CancellationToken cancellationToken)
    {
        var component = await db.StatusComponents.AsNoTracking().SingleAsync(c => c.Id == id, cancellationToken);
        var periods = await db.StatusPeriods.AsNoTracking().Where(p => p.StatusComponentId == id && (p.EndedAt == null || p.EndedAt > start))
            .OrderBy(p => p.StartedAt).ToListAsync(cancellationToken);
        foreach (var (from, to) in Gaps(periods, Later(start, Utc(component.AddedAt)), end))
        {
            db.StatusPeriods.Add(new StatusPeriod
            {
                StatusComponentId = id, ClientId = component.ClientId, Status = ServiceStatus.Working, StartedAt = from, EndedAt = to
            });
            Mark(changed, id, from);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task<bool> HadCriticalAlertAsync(FleetoDbContext db, IEnumerable<StatusComponentEndpoint> sources, DateTime from, DateTime to,
        CancellationToken cancellationToken)
    {
        foreach (var source in sources.Where(s => s.CheckDefinitionId is not null))
        {
            if (await db.Alerts.AnyAsync(a => a.EndpointId == source.EndpointId && a.CheckDefinitionId == source.CheckDefinitionId
                && a.Severity == AlertSeverity.Critical && a.OpenedAt < to && (a.ResolvedAt == null || a.ResolvedAt > from), cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static void Add(FleetoDbContext db, StatusPeriod like, ServiceStatus status, DateTime from, DateTime to)
    {
        if (from < to)
        {
            db.StatusPeriods.Add(new StatusPeriod
            {
                StatusComponentId = like.StatusComponentId, ClientId = like.ClientId, Status = status, StartedAt = from, EndedAt = to
            });
        }
    }

    /// <summary>The time between two moments that no period covers. The periods are in order.</summary>
    internal static List<(DateTime Start, DateTime End)> Gaps(IEnumerable<StatusPeriod> periods, DateTime from, DateTime to)
    {
        var gaps = new List<(DateTime, DateTime)>();
        foreach (var period in periods)
        {
            var start = Utc(period.StartedAt);
            if (start > from)
            {
                gaps.Add((from, start < to ? start : to));
            }

            from = Later(from, period.EndedAt is { } ended ? Utc(ended) : to);
            if (from >= to)
            {
                return gaps;
            }
        }

        if (from < to)
        {
            gaps.Add((from, to));
        }

        return gaps;
    }

    internal static List<(DateTime Start, DateTime End)> Stretches(IEnumerable<DateTime> moments)
    {
        var result = new List<(DateTime Start, DateTime End)>();
        foreach (var at in moments.Order())
        {
            if (result.Count > 0 && at - result[^1].End <= ResultGap)
            {
                result[^1] = (result[^1].Start, at);
            }
            else
            {
                result.Add((at, at));
            }
        }

        return [.. result.Where(r => r.End > r.Start)];
    }

    private static List<(DateTime Start, DateTime End)> Intersect(List<(DateTime Start, DateTime End)> a, List<(DateTime Start, DateTime End)> b) =>
        [.. from x in a from y in b let start = Later(x.Start, y.Start) let end = x.End < y.End ? x.End : y.End where start < end select (start, end)];

    private static void Mark(Dictionary<Guid, DateTime> changed, Guid id, DateTime at) =>
        changed[id] = changed.TryGetValue(id, out var known) && known < at ? known : at;

    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>Row of <see cref="LateResultsSql"/>.</summary>
    public sealed class LateResult
    {
        public Guid EndpointId { get; set; }
        public DateTime At { get; set; }
    }
}
