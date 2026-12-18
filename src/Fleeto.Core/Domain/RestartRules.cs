namespace Fleeto.Core.Domain;

/// <summary>
/// The restart step of a task (0.6.0, decided 2026-10-15): the agent restarts the endpoint with a fixed command and reports
/// success once it runs again with a newer boot time. Shared by web (the task editor), the workers (who can run it), fleeto-signer
/// (what it signs) and the tests.
/// </summary>
public static class RestartRules
{
    /// <summary>The first agent that restarts an endpoint for a task; an older one refuses the job type.</summary>
    public const string MinimumAgentVersion = "0.6.0-alpha.23";

    public const int MinWaitMinutes = 5;
    public const int MaxWaitMinutes = 240;
    public const int DefaultWaitMinutes = 30;

    /// <summary>The restart starts this long after the agent asked for it, so its start reaches the server and a user sees the notice.</summary>
    public static readonly TimeSpan Notice = TimeSpan.FromMinutes(1);

    /// <summary>The first agent that restarts at once for Restart now (0.9.0); an older one gives its minute of notice.</summary>
    public const string ImmediateAgentVersion = "0.9.0-alpha.28";

    /// <summary>Restart now that is not delivered within this time expires: nobody wants it hours later.</summary>
    public static readonly TimeSpan NowValidity = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long after its time a planned restart may still start: an endpoint that comes online in the middle of the next morning must not
    /// restart then. After it the restart counts as missed.
    /// </summary>
    public static readonly TimeSpan PlannedWindow = TimeSpan.FromMinutes(30);

    /// <summary>The furthest ahead a restart can be planned.</summary>
    public static readonly TimeSpan MaxPlanAhead = TimeSpan.FromDays(90);

    /// <summary>Output of a restart job: one line from the agent.</summary>
    public const long MaxOutputBytes = 64 * 1024;

    public const string JobName = "Restart";

    /// <summary>Fleeto restarts Windows and Linux endpoints.</summary>
    public static bool PlatformSupported(string? osPlatform) =>
        string.Equals(osPlatform, "windows", StringComparison.OrdinalIgnoreCase) || string.Equals(osPlatform, "linux", StringComparison.OrdinalIgnoreCase);

    public static bool AgentSupports(string? agentVersion) =>
        SemanticVersion.TryParse(agentVersion, out _) && !SemanticVersion.IsOlder(agentVersion, MinimumAgentVersion);

    public static bool AgentRestartsAtOnce(string? agentVersion) =>
        SemanticVersion.TryParse(agentVersion, out _) && !SemanticVersion.IsOlder(agentVersion, ImmediateAgentVersion);

    /// <summary>Why this endpoint cannot be restarted by Fleeto, or null.</summary>
    public static string? Problem(string? osPlatform, string? agentVersion) =>
        !PlatformSupported(osPlatform) ? "Fleeto restarts only Windows and Linux endpoints."
        : !AgentSupports(agentVersion) ? "This endpoint's agent cannot restart it yet. Wait until it runs Fleeto 0.6.0 or later."
        : null;

    /// <summary>The time the agent waits for the endpoint to come back, from the step's minutes held inside the bounds.</summary>
    public static int TimeoutSeconds(int? waitMinutes) => Math.Clamp(waitMinutes ?? DefaultWaitMinutes, MinWaitMinutes, MaxWaitMinutes) * 60;
}
