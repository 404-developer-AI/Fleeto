using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>What the Patches tab says about the scans of an endpoint (0.9.0, <c>PATCHING.md</c> §19.3).</summary>
public enum PatchScanProgressKind
{
    /// <summary>Nothing to say: the last scan speaks for itself.</summary>
    None,

    /// <summary>"Scan now" waits for the endpoint to come online.</summary>
    Waiting,

    /// <summary>The endpoint did not come online in time for "Scan now".</summary>
    Expired,

    /// <summary>The agent got the request and has not answered yet.</summary>
    Received,

    Running,

    /// <summary>A scan that runs for longer than <see cref="PatchScanProgress.LongAfter"/>.</summary>
    RunningLong,

    /// <summary>The endpoint went offline during a scan.</summary>
    RunningOffline,

    /// <summary>The endpoint stopped during a scan, which the agent repeats.</summary>
    Interrupted,

    Refused,

    /// <summary>The agent did not answer, or a scan it reported never ended.</summary>
    NoAnswer
}

/// <summary>The newest "Scan now" of an endpoint, as <see cref="PatchScanProgress"/> weighs it.</summary>
public sealed record PatchScanAsked(Guid Id, DateTime RequestedAt, DateTime ExpiresAt, DateTime? DeliveredAt, DateTime? CompletedAt);

/// <summary>
/// The one rule that turns the newest "Scan now", what the agent last said and the connection of the endpoint into what the Patches tab
/// shows (0.9.0, <c>PATCHING.md</c> §19). Pure, so every situation has a test. Nothing here waits for ever: whatever the agent last said,
/// a limit releases the button.
/// </summary>
/// <param name="Text">What is going on and what follows, in the words of the UI; empty for <see cref="PatchScanProgressKind.None"/>.</param>
/// <param name="StartedAt">When the running scan started; null when none runs.</param>
public sealed record PatchScanProgress(PatchScanProgressKind Kind, string Text, DateTime? StartedAt = null)
{
    /// <summary>The longest a scan may take; the agent stops it then.</summary>
    public static readonly TimeSpan ScanLimit = TimeSpan.FromHours(2);

    /// <summary>A scan that runs for longer takes unusually long.</summary>
    public static readonly TimeSpan LongAfter = TimeSpan.FromMinutes(60);

    /// <summary>A scan of an online endpoint that should have ended this long after <see cref="ScanLimit"/> is not believed any more.</summary>
    public static readonly TimeSpan EndGrace = TimeSpan.FromMinutes(15);

    /// <summary>An agent that said nothing this long after it got a request does not answer: an older one stops a scan after 15 minutes.</summary>
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromMinutes(20);

    /// <summary>How long the outcome of a request stays on the tab.</summary>
    public static readonly TimeSpan OutcomeShownFor = TimeSpan.FromHours(1);

    public static readonly PatchScanProgress None = new(PatchScanProgressKind.None, string.Empty);

    /// <summary>True while asking for another scan has no use.</summary>
    public bool IsBusy => Kind is PatchScanProgressKind.Waiting or PatchScanProgressKind.Received or PatchScanProgressKind.Running
        or PatchScanProgressKind.RunningLong or PatchScanProgressKind.RunningOffline;

    /// <summary>True while a scan runs as far as Fleeto knows, so the tab shows a moving bar.</summary>
    public bool IsRunning => Kind is PatchScanProgressKind.Running or PatchScanProgressKind.RunningLong;

    /// <summary>True for an outcome somebody should read.</summary>
    public bool IsProblem => Kind is PatchScanProgressKind.Expired or PatchScanProgressKind.Refused or PatchScanProgressKind.NoAnswer;

    public static PatchScanProgress For(PatchScanAsked? asked, EndpointPatchScanStatus? status, bool online, DateTime now)
    {
        if (status is { Phase: PatchScanPhase.Running, StartedAt: { } startedAt })
        {
            if (!online)
            {
                return new(PatchScanProgressKind.RunningOffline,
                    "The endpoint went offline during the scan. The result follows when it is online again.", startedAt);
            }

            var elapsed = now - startedAt;
            return elapsed > ScanLimit + EndGrace ? NotAnswered
                : elapsed > LongAfter
                    ? new(PatchScanProgressKind.RunningLong,
                        "The scan takes longer than usual, for example because of a slow connection or many updates. It is stopped after 2 hours. You can close this page.",
                        startedAt)
                    : new(PatchScanProgressKind.Running, "The agent is scanning for missing updates. The result appears here when it finishes.", startedAt);
        }

        if (asked is { CompletedAt: null } request)
        {
            if (request.DeliveredAt is not { } deliveredAt)
            {
                return request.ExpiresAt > now
                    ? new(PatchScanProgressKind.Waiting, "Fleeto asks the agent to scan as soon as the endpoint is online, within 15 minutes of the request.")
                    : now - request.ExpiresAt < OutcomeShownFor
                        ? new(PatchScanProgressKind.Expired,
                            "The endpoint was not online within 15 minutes of the scan request. Its next scheduled scan still runs; ask again when it is online.")
                        : Interrupted(status, now);
            }

            if (status is { Phase: PatchScanPhase.Refused, Refusal: { } refusal } && (status.RequestId == request.Id || status.UpdatedAt >= deliveredAt))
            {
                return now - status.UpdatedAt < OutcomeShownFor ? new(PatchScanProgressKind.Refused, Describe(refusal)) : None;
            }

            if (status is { Phase: PatchScanPhase.Interrupted } && status.UpdatedAt >= deliveredAt)
            {
                return Interrupted(status, now);
            }

            var waited = now - deliveredAt;
            return waited < AnswerWithin
                ? new(PatchScanProgressKind.Received, "The agent received the request. The result appears here when the scan finishes.")
                : waited < AnswerWithin + OutcomeShownFor ? NotAnswered : None;
        }

        return Interrupted(status, now);
    }

    private static PatchScanProgress NotAnswered => new(PatchScanProgressKind.NoAnswer,
        "The agent did not answer the last scan. Ask again; if this keeps happening, restart the agent with Recover agent or update it.");

    private static PatchScanProgress Interrupted(EndpointPatchScanStatus? status, DateTime now) =>
        status is { Phase: PatchScanPhase.Interrupted } && now - status.UpdatedAt < OutcomeShownFor
            ? new(PatchScanProgressKind.Interrupted, "The scan was interrupted because the agent or the endpoint stopped. The agent scans again within 15 minutes of its start.")
            : None;

    /// <summary>Why the agent did not scan, with what follows.</summary>
    public static string Describe(PatchScanRefusal refusal) => refusal switch
    {
        PatchScanRefusal.NotManaged => "The agent did not scan: it does not know yet that this endpoint is managed. Try again in a few minutes.",
        PatchScanRefusal.NotOn => "The agent did not scan: patch management by Fleeto is not on for this endpoint yet. Try again in a few minutes, after the agent applied its new configuration.",
        PatchScanRefusal.TooSoon => "The agent did not scan: its previous scan started less than 15 minutes ago. That result is shown below.",
        PatchScanRefusal.Installing => "The agent does not scan while updates are being installed. A scan follows when the installation ends.",
        _ => "The agent did not scan. Try again later."
    };
}
