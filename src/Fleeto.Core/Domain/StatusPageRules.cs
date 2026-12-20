using System.Security.Cryptography;

namespace Fleeto.Core.Domain;

/// <summary>The status of a component of a status page (0.9.0). Not measured is no status: it is null everywhere.</summary>
public enum ServiceStatus
{
    Working,
    Degraded,
    Down,
    Maintenance,
}

/// <summary>When a component with several sources is down.</summary>
public enum ComponentDownRule
{
    /// <summary>One source that is down takes the component down.</summary>
    AnySource,

    /// <summary>The sources stand in for each other: down only when none of them works, degraded while one is down.</summary>
    AllSources,
}

/// <summary>What the alert pipeline says about one source of a component at one moment.</summary>
/// <param name="Managed">The effective tier is managed; an agent-only endpoint is never measured.</param>
/// <param name="InMaintenance">Maintenance mode, a maintenance window or planned maintenance.</param>
/// <param name="Measured">False during a central outage, or while the line of the whole site is down.</param>
/// <param name="Critical">An unresolved critical alert of the source, or its offline alert.</param>
/// <param name="Warning">An unresolved warning alert of the source.</param>
/// <param name="CouldNotRun">The check itself could not run, which says nothing about the service.</param>
public readonly record struct SourceSignal(bool Managed, bool InMaintenance, bool Measured, bool Critical, bool Warning, bool CouldNotRun);

/// <summary>A period in which a component had one status; <see cref="EndedAt"/> is null while it lasts. In UTC.</summary>
public readonly record struct StatusPeriodSpan(ServiceStatus Status, DateTime StartedAt, DateTime? EndedAt);

/// <summary>Seconds per status on one day in the time zone of the page. Time in none of them was not measured.</summary>
public sealed record StatusDay(DateOnly Day, int Working, int Degraded, int Down, int Maintenance);

/// <summary>
/// The rules of the public status pages (STATUS-PAGES.md). They never evaluate a measurement again: a status follows the alerts the pipeline
/// opened, with its delays and its rules against flapping.
/// </summary>
public static class StatusPageRules
{
    private const string SecretAlphabet = "abcdefghijklmnopqrstuvwxyz234567";

    /// <summary>26 characters of 5 bits: 130 bits.</summary>
    private const int SecretLength = 26;

    /// <summary>The status of one source, or null when it is not measured.</summary>
    public static ServiceStatus? StatusOf(SourceSignal signal) =>
        !signal.Managed ? null
        : signal.InMaintenance ? ServiceStatus.Maintenance
        : !signal.Measured ? null
        : signal.Critical ? ServiceStatus.Down
        : signal.CouldNotRun ? null
        : signal.Warning ? ServiceStatus.Degraded
        : ServiceStatus.Working;

    /// <summary>
    /// The status of a component from those of its sources. A source that is not measured never makes a component look better than is known:
    /// the result is then null, unless the others decide it.
    /// </summary>
    public static ServiceStatus? Combine(ComponentDownRule rule, IReadOnlyCollection<ServiceStatus?> sources)
    {
        if (sources.Count == 0)
        {
            return null;
        }

        var unknown = sources.Contains(null);
        var down = sources.Contains(ServiceStatus.Down);
        var degraded = sources.Contains(ServiceStatus.Degraded);
        var working = sources.Contains(ServiceStatus.Working);

        if (rule == ComponentDownRule.AnySource)
        {
            return down ? ServiceStatus.Down
                : degraded ? ServiceStatus.Degraded
                : unknown ? null
                : sources.Contains(ServiceStatus.Maintenance) ? ServiceStatus.Maintenance
                : ServiceStatus.Working;
        }

        if (down)
        {
            return working || degraded ? ServiceStatus.Degraded : unknown ? null : ServiceStatus.Down;
        }

        return degraded ? ServiceStatus.Degraded
            : working ? ServiceStatus.Working
            : unknown ? null
            : ServiceStatus.Maintenance;
    }

    /// <summary>A place that measured nothing for this long says nothing about now. Measurements come once a minute.</summary>
    public static readonly TimeSpan TargetStale = TimeSpan.FromMinutes(4);

    /// <summary>
    /// The longest time between two measurements that still belong together: a status host that cannot deliver keeps one in 5 minutes.
    /// </summary>
    public static readonly TimeSpan TargetGap = TimeSpan.FromMinutes(10);

    /// <summary>
    /// A target is down only when every place that measures it says so. <paramref name="places"/> holds one value per place that measured it
    /// at that moment; without any it is not measured.
    /// </summary>
    public static ServiceStatus? TargetStatus(IReadOnlyCollection<bool> places) =>
        places.Count == 0 ? null : places.Contains(true) ? ServiceStatus.Working : ServiceStatus.Down;

    /// <summary>
    /// Divides periods over the days of a time zone, oldest first. Only days with measured time are returned. Periods of one component never
    /// overlap. A day in which the clock changes has 23 or 25 hours.
    /// </summary>
    public static IReadOnlyList<StatusDay> PerDay(IEnumerable<StatusPeriodSpan> periods, TimeZoneInfo zone, DateTime now)
    {
        var days = new SortedDictionary<DateOnly, long[]>();
        foreach (var period in periods)
        {
            var end = period.EndedAt is { } ended && ended < now ? ended : now;
            var start = period.StartedAt;
            while (start < end)
            {
                var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start, zone));
                var next = StartOfDay(day.AddDays(1), zone);
                var until = next < end ? next : end;
                if (!days.TryGetValue(day, out var ticks))
                {
                    days[day] = ticks = new long[4];
                }

                ticks[(int)period.Status] += (until - start).Ticks;
                start = until;
            }
        }

        return [.. days.Select(d => new StatusDay(d.Key, Seconds(d.Value, ServiceStatus.Working), Seconds(d.Value, ServiceStatus.Degraded),
            Seconds(d.Value, ServiceStatus.Down), Seconds(d.Value, ServiceStatus.Maintenance)))];
    }

    /// <summary>
    /// Working and degraded time as a share of the time that counts, or null without any. Maintenance and time that was not measured count
    /// neither as up nor as down. Rounded down to two decimals, so 100.00% is never shown for a period with downtime in it, and Fleeto and the
    /// page show the same number.
    /// </summary>
    public static decimal? UptimePercent(IEnumerable<StatusDay> days)
    {
        long up = 0, down = 0;
        foreach (var day in days)
        {
            up += day.Working + day.Degraded;
            down += day.Down;
        }

        return up + down == 0 ? null : Math.Floor(10000m * up / (up + down)) / 100;
    }

    /// <summary>The first moment of a day in UTC. Where the clock jumps over midnight, the day starts at the first time that exists.</summary>
    public static DateTime StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(15);
        }

        // Midnight that occurs twice: the day starts at the first one, which has the larger offset.
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }

    /// <summary>The address of a client page: a readable name chosen by the user, made safe, and a secret that cannot be guessed.</summary>
    public static string NewPath(string name)
    {
        var readable = new string([.. name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        while (readable.Contains("--", StringComparison.Ordinal))
        {
            readable = readable.Replace("--", "-", StringComparison.Ordinal);
        }

        readable = readable.Trim('-');
        readable = readable.Length > 40 ? readable[..40].TrimEnd('-') : readable;
        return $"{(readable.Length == 0 ? "status" : readable)}-{RandomNumberGenerator.GetString(SecretAlphabet, SecretLength)}";
    }

    private static int Seconds(long[] ticks, ServiceStatus status) => (int)(ticks[(int)status] / TimeSpan.TicksPerSecond);
}
