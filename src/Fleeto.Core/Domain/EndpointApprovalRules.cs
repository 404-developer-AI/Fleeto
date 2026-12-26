namespace Fleeto.Core.Domain;

/// <summary>
/// Deployment tokens and the approval of endpoints (0.9.0, MD-Files/fleeto-deployment-tokens.md). A deployment token is for a package
/// that installs the agent by itself, such as a Win32 app in Intune: it has no limit on uses and by default never expires, and every
/// endpoint that enrolls with it waits for approval by a person. A waiting (pending) endpoint is agent-only and cannot be switched to
/// managed, so it receives nothing that runs code; a rejected one is deleted with its certificates.
/// </summary>
public static class EndpointApprovalRules
{
    /// <summary>Waiting endpoints per deployment token at the same time, by default.</summary>
    public const int DefaultMaxPending = 25;

    public const int MinMaxPending = 1;
    public const int MaxMaxPending = 500;

    /// <summary>A pending endpoint older than this is rejected by the workers.</summary>
    public static readonly TimeSpan AutoRejectAfter = TimeSpan.FromDays(14);

    /// <summary>The expiry a deployment token can have instead of none.</summary>
    public static readonly TimeSpan DeploymentLifetime = TimeSpan.FromDays(365);

    /// <summary>
    /// How long a deployment token of the first format, which the agent sends to the gateway as it is, keeps working after the update that
    /// brought the second format (decided 2026-12-26). The Intune package is rebuilt once with a new token in that time.
    /// </summary>
    public static readonly TimeSpan FirstFormatLifetime = TimeSpan.FromDays(30);

    public const string PendingTierReason =
        "This endpoint waits for approval. Approve it first; it can be switched to managed in the same step.";

    public const string TooManyPendingReason =
        "Too many endpoints are waiting for approval for this deployment token. Approve or reject them in Fleeto first.";

    public static bool IsValidMaxPending(int value) => value is >= MinMaxPending and <= MaxMaxPending;
}
