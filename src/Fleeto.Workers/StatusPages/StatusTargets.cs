using System.Collections.Concurrent;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Fleeto.StatusPages;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.StatusPages;

/// <summary>Adds measurements to the periods of their targets: an equal one extends a period, so a target takes a few rows per week.</summary>
public static class StatusTargetWriter
{
    /// <summary>
    /// Both places measure once a minute. Closer together a measurement is skipped: the status host is not trusted, and every change in its
    /// answer could become a row.
    /// </summary>
    internal static readonly TimeSpan MinDistance = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most periods the answers of the status host may start within a day, per target. When it changes its mind more often it is not
    /// followed until the day is over: that time counts as not measured by it, and the workers decide.
    /// </summary>
    internal const int MaxPeriodsPerDay = 100;

    /// <summary>Applies measurements of one place, oldest first. Older than the last stored one is skipped. The caller saves.</summary>
    public static async Task ApplyAsync(FleetoDbContext db, StatusTargetPlace place, IReadOnlyCollection<Measurement> measurements, DateTime now,
        CancellationToken cancellationToken)
    {
        var ids = measurements.Select(m => m.TargetId).Distinct().ToList();
        // Only targets of this instance; the status host could answer anything.
        var targets = await db.StatusTargets.AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);
        var known = targets.Keys.ToList();
        var lastIds = await db.StatusTargetPeriods.Where(p => known.Contains(p.StatusTargetId) && p.Place == place)
            .GroupBy(p => p.StatusTargetId).Select(g => g.OrderByDescending(p => p.StartedAt).First().Id).ToListAsync(cancellationToken);
        var last = await db.StatusTargetPeriods.Where(p => lastIds.Contains(p.Id)).ToDictionaryAsync(p => p.StatusTargetId, cancellationToken);

        // Only what may count, so an old time in an answer does not make the workers read a week of periods.
        var from = measurements.Where(m => IsRecent(m, now) && targets.ContainsKey(m.TargetId)
                && (!last.TryGetValue(m.TargetId, out var period) || m.MeasuredAt - period.LastMeasuredAt >= MinDistance))
            .Select(m => (DateTime?)m.MeasuredAt).Min();
        if (from is not { } first)
        {
            return;
        }

        var since = DateTime.SpecifyKind(first, DateTimeKind.Utc).AddDays(-1);
        var started = place != StatusTargetPlace.StatusHost ? [] : (await db.StatusTargetPeriods.Where(p => known.Contains(p.StatusTargetId) && p.Place == place && p.StartedAt > since)
                .Select(p => new { p.StatusTargetId, p.StartedAt }).ToListAsync(cancellationToken))
            .GroupBy(p => p.StatusTargetId).ToDictionary(g => g.Key, g => new Queue<DateTime>(g.Select(p => Utc(p.StartedAt)).Order()));

        foreach (var group in measurements.Where(m => targets.ContainsKey(m.TargetId)).GroupBy(m => m.TargetId))
        {
            last.TryGetValue(group.Key, out var period);
            var starts = started.GetValueOrDefault(group.Key) ?? new Queue<DateTime>();
            foreach (var measurement in group.OrderBy(m => m.MeasuredAt))
            {
                var at = DateTime.SpecifyKind(measurement.MeasuredAt, DateTimeKind.Utc);
                if (!IsRecent(measurement, now) || (period is not null && at - Utc(period.LastMeasuredAt) < MinDistance))
                {
                    continue;
                }

                while (starts.TryPeek(out var oldest) && at - oldest >= TimeSpan.FromDays(1))
                {
                    starts.Dequeue();
                }

                if (place == StatusTargetPlace.StatusHost && starts.Count >= MaxPeriodsPerDay)
                {
                    continue;
                }

                var next = Next(db, targets[group.Key], place, period, measurement, at);
                if (next != period)
                {
                    starts.Enqueue(Utc(next.StartedAt));
                }

                period = next;
                period.LastMeasuredAt = at;
                period.StatusCode = measurement.StatusCode is >= 100 and <= 999 ? measurement.StatusCode : null;
                period.ResponseMilliseconds = measurement.ResponseMilliseconds is >= 0 ? measurement.ResponseMilliseconds : null;
                period.CertificateExpiresAt = measurement.CertificateExpiresAt is { } expires ? DateTime.SpecifyKind(expires, DateTimeKind.Utc) : null;
            }
        }
    }

    private static StatusTargetPeriod Next(FleetoDbContext db, StatusTarget target, StatusTargetPlace place, StatusTargetPeriod? period,
        Measurement measurement, DateTime at)
    {
        var continues = period is not null && at - Utc(period.LastMeasuredAt) <= StatusPageRules.TargetGap;
        if (continues && period!.Up == measurement.Up)
        {
            period.FailedAt = null;
            return period;
        }

        var start = at;
        if (continues && period!.Up)
        {
            // One failed measurement is not downtime yet; the second one is, from the first on.
            if (period.FailedAt is not { } failed)
            {
                period.FailedAt = at;
                return period;
            }

            start = Utc(failed);
            period.LastMeasuredAt = start;
            period.FailedAt = null;
        }
        else if (continues)
        {
            // Down until the first measurement that worked again.
            period!.LastMeasuredAt = at;
        }

        var next = new StatusTargetPeriod
        {
            StatusTargetId = target.Id, ClientId = target.ClientId, Place = place, Up = measurement.Up, StartedAt = start, LastMeasuredAt = at
        };
        db.StatusTargetPeriods.Add(next);
        return next;
    }

    private static bool IsRecent(Measurement measurement, DateTime now) =>
        measurement.MeasuredAt <= now && measurement.MeasuredAt >= now - CheckHistoryRules.MaximumBufferAge;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

/// <summary>
/// Measures the web sites, ports and addresses of the status pages once a minute from the instance (0.9.0). The status host does the same
/// from another place; a target is down only when both agree.
/// </summary>
public sealed class StatusTargetService : WorkerLoop
{
    private const int MaxParallel = 16;

    /// <summary>Without an answer of the status host for this long, nothing confirms that the instance itself is still online.</summary>
    private static readonly TimeSpan HostSilent = TimeSpan.FromMinutes(3);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly LicenseService _licenses;
    private readonly SettingsStore _settings;
    private readonly Func<MeasuringTarget, CancellationToken, Task<ProbeResult>> _measure;

    public StatusTargetService(IFleetoDbContextFactory dbFactory, LicenseService licenses, SettingsStore settings, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<StatusTargetService> logger, Func<MeasuringTarget, CancellationToken, Task<ProbeResult>>? measure = null)
        : base("status-targets", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _licenses = licenses;
        _settings = settings;
        _measure = measure ?? new TargetProbe(NetworkAddressPolicy.IsPublic, "status-monitor/1.0").MeasureAsync;
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await MeasureAsync(cancellationToken);
        return false;
    }

    public async Task MeasureAsync(CancellationToken cancellationToken)
    {
        if (!(await _licenses.GetStatusAsync(cancellationToken)).AllowsManaged)
        {
            return;
        }

        List<StatusTarget> targets;
        await using (var db = _dbFactory.CreateSystem())
        {
            targets = await Active(db, publishedOnly: false).Take(StatusProtocol.MaxTargets).ToListAsync(cancellationToken);
        }

        var results = new ConcurrentBag<Measurement>();
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = cancellationToken },
            async (target, token) =>
            {
                var at = Time.GetUtcNow().UtcDateTime;
                ProbeResult result;
                try
                {
                    result = await _measure(Measuring(target), token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // A fault of the workers, not an outage of the target: nothing is said about it, and every other target is still measured.
                    Logger.LogError(ex, "Measuring status page target {TargetId} failed", target.Id);
                    return;
                }

                if (result.Outcome != ProbeOutcome.Refused)
                {
                    results.Add(new Measurement
                    {
                        Id = 0, TargetId = target.Id, MeasuredAt = at, Up = result.Outcome == ProbeOutcome.Up, StatusCode = result.StatusCode,
                        ResponseMilliseconds = result.ResponseMilliseconds, CertificateExpiresAt = result.CertificateExpiresAt
                    });
                }
            });
        if (results.IsEmpty || (results.All(m => !m.Up) && await IsOfflineItselfAsync(cancellationToken)))
        {
            return;
        }

        await using (var db = _dbFactory.CreateSystem())
        {
            await StatusTargetWriter.ApplyAsync(db, StatusTargetPlace.Instance, results, Time.GetUtcNow().UtcDateTime, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Nothing answers and the status host does not either: it is the line of the instance that is gone, which says nothing about the targets.
    /// </summary>
    private async Task<bool> IsOfflineItselfAsync(CancellationToken cancellationToken)
    {
        if (await _settings.GetAsync<StatusHostSettings>(SettingKeys.StatusHost, cancellationToken) is not { IsComplete: true })
        {
            return false;
        }

        var state = await _settings.GetAsync<StatusHostState>(SettingKeys.StatusHostState, cancellationToken);
        return state?.LastSuccessAt is not { } last || Time.GetUtcNow().UtcDateTime - last > HostSilent;
    }

    /// <summary>The targets of components that are on a page, in a fixed order.</summary>
    public static IQueryable<StatusTarget> Active(FleetoDbContext db, bool publishedOnly) =>
        from target in db.StatusTargets.AsNoTracking()
        join component in db.StatusComponents on target.StatusComponentId equals component.Id
        join page in db.StatusPages on component.StatusPageId equals page.Id
        where component.RemovedAt == null && page.DeletedAt == null && (!publishedOnly || page.PublishedAt != null)
        orderby target.Id
        select target;

    public static MeasuringTarget Measuring(StatusTarget target) => new()
    {
        Id = target.Id,
        Kind = target.Kind switch
        {
            StatusTargetKind.Http => TargetKind.Http,
            StatusTargetKind.Tcp => TargetKind.Tcp,
            _ => TargetKind.Ping
        },
        Address = target.Address,
        Port = target.Port
    };
}
