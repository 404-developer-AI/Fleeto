using System.Linq.Expressions;
using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>
/// When a stored patch state says how an endpoint is doing now. A state of Action1 is only the last thing Action1 said: it stays when Action1
/// cannot be read, when the integration is switched off and when the endpoint stopped reporting, so on its own it proves nothing. A state of
/// Fleeto is the last scan that read the updates, and stays when the scans after it fail or stop. Only a state that is current may count as
/// up to date.
/// <para>
/// The rule exists twice, kept equal by a test: in C# with the reason in words, and as an expression for queries.
/// </para>
/// </summary>
public static class PatchStateRules
{
    /// <summary>After this long without contact, the patch state Action1 reports is too old to mean anything.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);

    /// <summary>What Action1 leaves out, or Fleeto cannot read, for longer than this opens the patch state alert.</summary>
    public static readonly TimeSpan UnknownAfter = TimeSpan.FromDays(7);

    /// <summary>A last contact further ahead than this is not a time to rely on. A day, because Action1 names no time zone.</summary>
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromDays(1);

    /// <summary>A failing read of the patch state of an organization is a problem of the instance after this long.</summary>
    public static readonly TimeSpan OrganizationUnreadAfter = TimeSpan.FromDays(2);

    /// <summary>A time of last contact that can be relied on: named, and not in the future.</summary>
    public static bool IsKnownContact(DateTime? seenAt, DateTime now) => seenAt is { } seen && seen <= now + FutureTolerance;

    /// <summary>
    /// Why the state does not say how the endpoint is doing now, in words for the UI; null when it does. An endpoint Action1 does not patch
    /// is not current either: Action1 no longer looks after it.
    /// </summary>
    /// <param name="action1Enabled">The Action1 integration exists and is switched on.</param>
    public static string? NotCurrentReason(EndpointPatchState state, bool action1Enabled, DateTime now)
    {
        if (state.Engine == PatchEngine.Fleeto)
        {
            return state.ProductLastSeenAt is null ? "No scan of the Fleeto agent read the updates of this endpoint yet."
                : state.ScanFailingSince is not null
                    ? "The last scan could not read the updates, so this is what an earlier scan found. " + (state.ScanProblem ?? string.Empty)
                : !IsKnownContact(state.ProductLastSeenAt, now) ? "The time of the last scan is not known, so this can be what an old scan found."
                : state.ProductLastSeenAt < now - PatchScanRules.StaleAfter
                    ? $"No scan read the updates for more than {(int)PatchScanRules.StaleAfter.TotalDays} days, so this is what an old scan found."
                    : null;
        }

        if (!action1Enabled)
        {
            return "The Action1 integration is switched off, so this is what Action1 reported before. An admin can switch it on in Settings, Integrations.";
        }

        if (state.ScanFailingSince is not null)
        {
            return state.ScanProblem ?? "Fleeto could not read everything Action1 reports about this endpoint.";
        }

        if (state.Coverage != PatchCoverage.Active)
        {
            return "Action1 does not patch this endpoint.";
        }

        if (!IsKnownContact(state.ProductLastSeenAt, now))
        {
            return "Action1 does not say when it last saw this endpoint.";
        }

        return state.ProductLastSeenAt < now - StaleAfter
            ? $"Action1 has not seen this endpoint for more than {(int)StaleAfter.TotalDays} days. Check the Action1 agent on it."
            : null;
    }

    public static bool IsCurrent(EndpointPatchState state, bool action1Enabled, DateTime now) => NotCurrentReason(state, action1Enabled, now) is null;

    /// <summary>True only when the endpoint misses nothing according to a state that is current.</summary>
    public static bool IsUpToDate(EndpointPatchState state, bool action1Enabled, DateTime now) =>
        state.IsCompliant && IsCurrent(state, action1Enabled, now);

    /// <summary><see cref="IsCurrent"/> for a query.</summary>
    public static Expression<Func<EndpointPatchState, bool>> Current(bool action1Enabled, DateTime now)
    {
        var oldest = now - StaleAfter;
        var oldestScan = now - PatchScanRules.StaleAfter;
        var newest = now + FutureTolerance;
        return s => s.Engine == PatchEngine.Fleeto
            ? s.ScanFailingSince == null && s.ProductLastSeenAt >= oldestScan && s.ProductLastSeenAt <= newest
            : action1Enabled && s.ScanFailingSince == null && s.Coverage == PatchCoverage.Active && s.ProductLastSeenAt >= oldest &&
              s.ProductLastSeenAt <= newest;
    }
}
