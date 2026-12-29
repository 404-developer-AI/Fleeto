namespace Fleeto.Core.Domain;

/// <summary>
/// Rules for a time that was stored earlier and is compared with the clock now. The clock of the VPS can have run ahead when it was
/// stored, so a time in the future is never believed: it would hold back work until that date, without a word.
/// </summary>
public static class StoredTimes
{
    /// <summary>A stored time may be this much later than now without being wrong: small corrections of the clock are normal.</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <summary>True when the stored time cannot be right, because it lies in the future.</summary>
    public static bool IsInFuture(DateTimeOffset stored, DateTimeOffset now) => stored > now + Tolerance;

    /// <summary>Whether work is due again: it never ran, its interval passed, or the time of its last run cannot be right.</summary>
    public static bool IsDue(DateTimeOffset? last, TimeSpan interval, DateTimeOffset now) =>
        last is not { } at || IsInFuture(at, now) || now - at >= interval;
}
