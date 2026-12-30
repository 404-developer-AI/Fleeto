using System.Globalization;
using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>
/// When the clock of the VPS is believed (0.9.1). The database keeps the latest time the instance has seen. A clock that is suddenly days
/// later is either right (the VPS was off) or wrong, and nothing on the VPS tells which. So work that cannot be undone waits a day: the
/// clock is not stored as seen, and retention and the automatic rejection of waiting endpoints do nothing.
/// </summary>
public static class ClockRules
{
    /// <summary>A step ahead up to this much is ordinary: the workers were stopped for a while.</summary>
    public static readonly TimeSpan MaxStep = TimeSpan.FromDays(2);

    /// <summary>A larger step is believed once the clock ran on normally for this long.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromHours(24);

    /// <summary>Whether <paramref name="now"/> is further ahead of the latest time seen than an ordinary stop explains.</summary>
    public static bool IsLargeStep(DateTimeOffset? latestSeen, DateTimeOffset now) => latestSeen is { } seen && now - seen > MaxStep;

    /// <summary>The problem to show about the clock, or null.</summary>
    /// <param name="held">The step is not believed yet.</param>
    public static HealthFinding? Finding(DateTimeOffset? latestSeen, DateTimeOffset now, bool held)
    {
        if (latestSeen is not { } seen)
        {
            return null;
        }

        if (held)
        {
            return new HealthFinding("clock", HealthComponent.Workers, AlertSeverity.Warning,
                $"The clock of the server is {Days(now - seen)} ahead of the last time this instance ran.",
                "This is normal after the server was off for days. Otherwise the clock is wrong: correct it and check the time synchronisation of the VPS. Until the clock has run on for a day, old data is not removed and waiting endpoints are not rejected.");
        }

        return seen - now > MaxStep
            ? new HealthFinding("clock", HealthComponent.Workers, AlertSeverity.Warning,
                $"The clock of the server was {Days(seen - now)} ahead earlier, and the license still counts with that time.",
                "Check the time synchronisation of the VPS. When the clock is right, load the license again in Settings, Licensing: the license then counts with the time of now.")
            : null;
    }

    private static string Days(TimeSpan span) => $"{Math.Floor(span.TotalDays).ToString(CultureInfo.InvariantCulture)} days";
}
