using System.Globalization;

namespace Fleeto.Core.Domain;

/// <summary>
/// What the alerts of checks may take of the disk every client shares (0.9.1). Results are the word of the agent: an endpoint whose results
/// change all the time would open and resolve an alert, with its notifications, for every few of them.
/// </summary>
public static class CheckAlertLimits
{
    /// <summary>
    /// The alerts checks open or escalate on one endpoint in <see cref="Window"/> before repeats are held together: far more than an endpoint
    /// with real problems has.
    /// </summary>
    public const int MaxPerEndpoint = 250;

    /// <summary>From so many alerts of the same check and target in <see cref="Window"/> on, the last one is a repeat that can stay open.</summary>
    public const int Repeats = 2;

    public static readonly TimeSpan Window = TimeSpan.FromDays(1);

    /// <summary>What the alert says when it stays open although its check is OK.</summary>
    public const string KeptOpenNote =
        "The checks of this endpoint opened so many alerts in a day that Fleeto keeps this one open instead of opening it again and again. It " +
        "resolves once that calms down and the check is OK. Raise the failures before an alert or the successes before it resolves if the value is normal here.";

    /// <summary>
    /// Whether an alert whose check is OK stays open: the endpoint is over its limit and the alert is a repeat. The first alert of a check is
    /// never touched, so an endpoint over its limit still shows every new problem, and that it is over.
    /// </summary>
    public static bool KeepsOpen(int ofEndpoint, int ofCheckAndTarget) => ofEndpoint >= MaxPerEndpoint && ofCheckAndTarget >= Repeats;
}

/// <summary>How long resolved alerts are kept (0.9.1). An alert that is not resolved is never removed.</summary>
public static class AlertRetention
{
    public const int DefaultMonths = 13;
    public const int MinMonths = 1;
    public const int MaxMonths = 60;

    /// <summary>The retention from its setting: the default when it is missing or unreadable, within the bounds otherwise.</summary>
    public static int Months(string? setting) =>
        int.TryParse(setting, NumberStyles.Integer, CultureInfo.InvariantCulture, out var months) ? Math.Clamp(months, MinMonths, MaxMonths) : DefaultMonths;
}
