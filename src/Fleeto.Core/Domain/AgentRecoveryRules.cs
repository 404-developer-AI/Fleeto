using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>
/// Recover agent (0.9.0, decided 2026-11-30): a user restarts the Fleeto agent or the Fleeto watchdog of a managed endpoint, and the other
/// service does it. Shared by web (the dialog and the request), fleeto-signer (what it signs) and the tests.
/// </summary>
public static class AgentRecoveryRules
{
    /// <summary>The first agent and watchdog that run a recovery; an older one refuses the job type, so web offers none to it.</summary>
    public const string MinimumVersion = "0.9.0-alpha.14";

    /// <summary>At most this many recoveries per endpoint in <see cref="RateWindow"/> (decided by the developer), counted by web and the signer.</summary>
    public const int MaxPerWindow = 3;

    public static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

    /// <summary>A recovery that is not delivered within this time expires: a restart a technician asked for is not wanted hours later.</summary>
    public static readonly TimeSpan Validity = TimeSpan.FromMinutes(10);

    /// <summary>Stop (30 seconds), end the process (30 seconds), start and wait until it connected (2 minutes), with room to spare.</summary>
    public const int TimeoutSeconds = 300;

    /// <summary>A recovery writes a few lines.</summary>
    public const long MaxOutputBytes = 16 * 1024;

    public static bool IsRecovery(JobType type) => type is JobType.RecoverAgent or JobType.RecoverWatchdog;

    /// <summary>The job type that restarts a component.</summary>
    public static JobType JobTypeFor(AgentComponent restarted) =>
        restarted == AgentComponent.Agent ? JobType.RecoverAgent : JobType.RecoverWatchdog;

    /// <summary>The name of the job, as the Jobs tab shows it.</summary>
    public static string JobName(JobType type) => type == JobType.RecoverAgent ? "Recover agent" : "Recover watchdog";

    public static bool Supports(string? version) =>
        SemanticVersion.TryParse(version, out _) && !SemanticVersion.IsOlder(version, MinimumVersion);

    /// <summary>
    /// Why the component cannot be restarted now, or null. The other service does it, so that one has to be online and new enough: the
    /// watchdog for the agent, the agent for the watchdog.
    /// </summary>
    public static string? Problem(AgentComponent restarted, bool agentOnline, string? agentVersion, bool watchdogOnline, string? watchdogVersion,
        bool watchdogInstalled)
    {
        if (restarted == AgentComponent.Agent)
        {
            return !watchdogInstalled ? "This endpoint has no Fleeto watchdog, which restarts the agent."
                : !watchdogOnline ? "The Fleeto watchdog of this endpoint is offline, and it is the one that restarts the agent."
                : !Supports(watchdogVersion) ? "The Fleeto watchdog of this endpoint is too old to restart the agent. It can once it runs Fleeto 0.9.0."
                : null;
        }

        return !agentOnline ? "The Fleeto agent of this endpoint is offline, and it is the one that restarts the watchdog."
            : !Supports(agentVersion) ? "The Fleeto agent of this endpoint is too old to restart the watchdog. It can once it runs Fleeto 0.9.0."
            : !watchdogInstalled ? "This endpoint has no Fleeto watchdog to restart."
            : null;
    }
}
