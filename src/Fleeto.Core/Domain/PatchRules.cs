using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>
/// The limits of patch deployments (0.4.0 step 3), shared by web, the workers and the tests.
///
/// A deployment is carried out by Action1, which Fleeto hands it to and follows, or (0.9.0) by the Fleeto agent with one signed
/// <see cref="Entities.JobType.PatchInstall"/> job per endpoint. The endpoint and update limits hold for a deployment a technician
/// starts with either engine; following a deployment by Fleeto lasts as long as its jobs are valid, not <see cref="FollowFor"/>.
/// </summary>
public static class PatchRules
{
    /// <summary>The name of an installation job by Fleeto, on the Jobs tab and in the audit log.</summary>
    public const string InstallJobName = "Install updates";

    /// <summary>
    /// The first agent that installs updates (0.9.0 step 3). The server writes no installation job for an older agent, and says why.
    /// </summary>
    public const string MinimumInstallAgentVersion = "0.9.0-alpha.1";

    /// <summary>How long an installation by Fleeto may run before it times out; the package manager is never killed at the timeout.</summary>
    public const int InstallTimeoutSeconds = 4 * 3600;

    /// <summary>The output an installation job may send: the output of apt, dnf or the Windows Update Agent is long.</summary>
    public const long InstallMaxOutputBytes = 1024 * 1024;

    /// <summary>The job of a deployment by Fleeto is valid this long: an endpoint that is off gets it when it comes back within a day.</summary>
    public static readonly TimeSpan InstallValidity = TimeSpan.FromHours(24);

    /// <summary>The prefix of the lines an installation job writes per update and for the restart (agent.proto, PatchInstallJob).</summary>
    public const string OutputPrefix = "fleeto-patch: ";

    /// <summary>Why an endpoint cannot get an installation job by Fleeto now; null when it can.</summary>
    public static string? InstallProblem(string? osPlatform, string? agentVersion) =>
        !PatchScanRules.PlatformScans(osPlatform)
            ? "Fleeto does not install updates on this operating system."
            : !SemanticVersion.TryParse(agentVersion, out _) || SemanticVersion.IsOlder(agentVersion, MinimumInstallAgentVersion)
                ? $"Update the agent to {MinimumInstallAgentVersion} or newer to install updates through Fleeto."
                : null;

    /// <summary>
    /// The most searches followed by an installation one job does on Windows (0.9.0, <c>PATCHING.md</c> §18.1): some updates only apply
    /// once the updates before them are installed. Only when the job installs everything missing.
    /// </summary>
    public const int MaxPasses = 3;

    /// <summary>
    /// Why the Fleeto agent may not install the chosen updates because of a feature update, a new version of Windows, among them
    /// (<c>PATCHING.md</c> §18.4); null when it may. Never on a server, also not one whose class was overridden to workstation; on a
    /// workstation only alone. Judged by web when the deployment starts and by fleeto-signer again.
    /// </summary>
    public static string? FeatureUpdateProblem(EndpointClass endpointClass, string? osName, int chosen, int featureUpdates) =>
        featureUpdates == 0
            ? null
            : endpointClass == EndpointClass.Server || osName?.Contains("Server", StringComparison.OrdinalIgnoreCase) == true
                ? "A new version of Windows is never installed on a server by Fleeto: it is another product version with its own license. Plan the upgrade by hand."
                : chosen > 1
                    ? "A new version of Windows is installed on its own. Deploy it without other updates."
                    : null;

    /// <summary>One line of an installation job about one update: its status, id and title.</summary>
    public sealed record InstallLine(string Status, string Id, string Title);

    /// <summary>
    /// One thing that happened to the restart notice of an installation by Fleeto (0.9.0, <c>PATCHING.md</c> §17), from the lines
    /// <c>fleeto-patch: restart postponed &lt;minutes&gt; &lt;due&gt; &lt;minutes left&gt;</c>, <c>restart now</c>, <c>restart no-answer</c> and
    /// <c>restart no-card &lt;reason&gt; [warning]</c>, and of the warning of a server (§17.8) <c>restart warning &lt;restart&gt;</c>. Never the
    /// name of the user who answered.
    /// </summary>
    /// <param name="Warning">The event belongs to the warning of a server, which nobody answers.</param>
    public sealed record RestartEvent(string Kind, int? Minutes = null, DateTime? DueAt = null, int? LeftMinutes = null, string? Reason = null,
        bool Warning = false);

    /// <summary>What an installation job reported: its update lines in order, and its restart.</summary>
    /// <param name="Restart">The restart state, null when not reported.</param>
    /// <param name="RestartDueAt">While the notice waits (<c>waiting</c>, <c>postponed</c> or <c>warning</c> was the last restart line): when it restarts without an answer.</param>
    /// <param name="RestartLeftMinutes">With <paramref name="RestartDueAt"/>: the minutes the user can still postpone; null for the warning of a server, which nobody answers.</param>
    /// <param name="Postponed">The last restart line is <c>postponed</c>: the user postponed the restart and the job waits for it.</param>
    public sealed record InstallReport(IReadOnlyList<InstallLine> Updates, PatchTargetRestart? Restart, DateTime? RestartDueAt, int? RestartLeftMinutes,
        IReadOnlyList<RestartEvent> RestartEvents, bool Postponed = false);

    /// <summary>
    /// Reads the lines an installation job writes (<see cref="OutputPrefix"/>): one per update and one for the restart. Other output (of
    /// apt, dnf or the Windows Update Agent) is ignored. Returns the update lines in order and the restart state, null when not reported.
    /// </summary>
    public static (IReadOnlyList<InstallLine> Updates, PatchTargetRestart? Restart) ParseInstallOutput(string? stdout)
    {
        var report = ReadInstallOutput(stdout);
        return (report.Updates, report.Restart);
    }

    /// <summary>
    /// Reads every line an installation job writes (<see cref="OutputPrefix"/>), with what became of the restart notice (0.9.0 §17): the
    /// last restart line decides the state. <c>waiting</c> (the notice counts down), <c>postponed</c> and an answer that leads to the restart
    /// keep <see cref="PatchTargetRestart.Restarted"/>, as <c>restarting</c> does; <c>postponed</c> sets <see cref="InstallReport.Postponed"/>.
    /// </summary>
    public static InstallReport ReadInstallOutput(string? stdout)
    {
        var lines = new List<InstallLine>();
        var events = new List<RestartEvent>();
        PatchTargetRestart? restart = null;
        DateTime? dueAt = null;
        int? left = null;
        var postponed = false;
        var warned = false;
        foreach (var raw in (stdout ?? string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith(OutputPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = line[OutputPrefix.Length..];
            var parts = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0] == "restart")
            {
                var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var known = true;
                switch (words[1])
                {
                    case "not-required":
                        (restart, dueAt, left) = (PatchTargetRestart.NotRequired, null, null);
                        break;
                    case "required":
                        (restart, dueAt, left) = (PatchTargetRestart.Required, null, null);
                        break;
                    case "restarting":
                        (restart, dueAt, left) = (PatchTargetRestart.Restarted, null, null);
                        break;
                    case "waiting" when words.Length >= 4 && Due(words[2]) is { } waitingDue && Minutes(words[3]) is { } waitingLeft:
                        (restart, dueAt, left) = (PatchTargetRestart.Restarted, waitingDue, waitingLeft);
                        break;
                    case "warning" when words.Length >= 3 && Due(words[2]) is { } restartAt:
                        (restart, dueAt, left) = (PatchTargetRestart.Restarted, restartAt, null);
                        warned = true;
                        AddEvent(events, new RestartEvent("warning", DueAt: restartAt, Warning: true));
                        break;
                    case "postponed" when words.Length >= 5 && Minutes(words[2]) is { } minutes && Due(words[3]) is { } postponedDue &&
                                          Minutes(words[4]) is { } postponedLeft:
                        (restart, dueAt, left) = (PatchTargetRestart.Restarted, postponedDue, postponedLeft);
                        AddEvent(events, new RestartEvent("postponed", minutes, postponedDue, postponedLeft));
                        break;
                    case "now":
                        (restart, dueAt, left) = (PatchTargetRestart.Restarted, null, null);
                        AddEvent(events, new RestartEvent("now"));
                        break;
                    case "no-answer":
                        (restart, dueAt, left) = (PatchTargetRestart.Restarted, null, null);
                        AddEvent(events, new RestartEvent("no-answer", Warning: warned));
                        break;
                    case "no-card":
                        (restart, dueAt, left) = (PatchTargetRestart.Restarted, null, null);
                        AddEvent(events, new RestartEvent("no-card", Reason: words.Length >= 3 ? Cut(words[2], 40) : null,
                            Warning: words.Length >= 4 && words[3] == "warning"));
                        break;
                    default:
                        known = false;
                        break;
                }

                if (known)
                {
                    postponed = words[1] == "postponed";
                }
            }
            else if (parts.Length >= 2 && parts[0] is "installed" or "failed" or "not-missing" or "held" or "excluded" && lines.Count < 2000)
            {
                lines.Add(new InstallLine(parts[0], Cut(parts[1], 200), parts.Length == 3 ? Cut(parts[2], 300) : string.Empty));
            }
        }

        return new InstallReport(lines, restart, dueAt, left, events, postponed);
    }

    /// <summary>At most this many restart events reach the history: 1,440 postpones of a minute would otherwise fill it.</summary>
    private const int MaxRestartEvents = 200;

    private static void AddEvent(List<RestartEvent> events, RestartEvent e)
    {
        if (events.Count < MaxRestartEvents)
        {
            events.Add(e);
        }
    }

    private static DateTime? Due(string value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var due)
            ? DateTime.SpecifyKind(due, DateTimeKind.Utc)
            : null;

    private static int? Minutes(string value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) &&
        minutes <= 24 * 60
            ? minutes
            : null;

    /// <summary>One event of the restart notice as a step of the deployment history (0.9.0 §17): status and details, never a user name.</summary>
    public static (string Status, string Details) DescribeRestartEvent(RestartEvent e) => e.Kind switch
    {
        "postponed" => ("Postponed",
            $"The user postponed the restart by {DescribeMinutes(e.Minutes ?? 0)}; without another answer it restarts at " +
            $"{e.DueAt?.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC. " +
            (e.LeftMinutes is > 0 ? $"{DescribeMinutes(e.LeftMinutes.Value)} left to postpone." : "It can no longer be postponed.")),
        "now" => ("Restarting", "The user chose Restart now."),
        "warning" => ("Info",
            $"The signed-in users see the warning of Fleeto; the server restarts at " +
            $"{e.DueAt?.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC."),
        "no-answer" when e.Warning => ("Restarting", "Restarted when the warning of Fleeto ended."),
        "no-answer" => ("Restarting", "Restarted when the countdown of the restart notice ended without an answer."),
        "no-card" => ("Info", (e.Warning ? "The warning of Fleeto was not shown: " : "Postponing was not possible: ") + (e.Reason switch
        {
            "nobody-signed-in" => "nobody is signed in on this endpoint.",
            "no-display" => "nobody can see a window on this endpoint.",
            _ => "the restart notice of Fleeto could not be shown; the operating system showed its own message."
        })),
        _ => ("Info", e.Kind)
    };

    /// <summary>Minutes as people read them: "45 minutes", "1 h 30 min", "2 hours".</summary>
    public static string DescribeMinutes(int minutes) => minutes switch
    {
        1 => "1 minute",
        < 60 => $"{minutes} minutes",
        60 => "1 hour",
        _ when minutes % 60 == 0 => $"{minutes / 60} hours",
        _ => $"{minutes / 60} h {minutes % 60} min"
    };

    /// <summary>The status of an update line in the words of the deployment history.</summary>
    public static string StatusWord(string status) => status switch
    {
        "installed" => "Succeeded",
        "failed" => "Failed",
        "not-missing" => "Already installed",
        "held" => "Held",
        "excluded" => "Excluded",
        _ => status
    };

    /// <summary>The status word of an update the Fleeto agent installed, as <see cref="StatusWord"/> writes it in the history.</summary>
    public const string SucceededStep = "Succeeded";

    /// <summary>
    /// True when an installation by Fleeto failed on an endpoint but installed some of its updates (decided 2026-11-30): the UI says
    /// "Partly installed" as a warning instead of "Failed". Derived from the history, never stored as a state of its own, so an older
    /// release still reads every row. The history of Action1 has other operations that succeed, so it never counts.
    /// </summary>
    public static bool IsPartlyInstalled(PatchEngine engine, PatchDeploymentTargetState state, IEnumerable<string> stepStatuses) =>
        engine == PatchEngine.Fleeto && state == PatchDeploymentTargetState.Failed && stepStatuses.Contains(SucceededStep);

    /// <summary>
    /// What an endpoint whose installation failed says (decided 2026-11-30): how many of its updates failed when the job reported them, with
    /// the cause the agent names (2026-12-18), otherwise the error of the job.
    /// </summary>
    public static string FailureMessage(IReadOnlyList<InstallLine> updates, string? jobError)
    {
        var failed = updates.Count(u => u.Status == "failed");
        return failed > 0
            ? $"{failed} of {updates.Count} {(updates.Count == 1 ? "update" : "updates")} could not be installed. {(string.IsNullOrWhiteSpace(jobError) ? "The output of the job says why." : jobError)}"
            : jobError ?? "An update could not be installed. The output of the job says why.";
    }

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>Endpoints one deployment may target. A larger selection is refused rather than silently cut.</summary>
    public const int MaxEndpointsPerDeployment = 200;

    /// <summary>Updates a technician may choose in one deployment; beyond it, deploying everything missing is the answer.</summary>
    public const int MaxUpdatesPerDeployment = 100;

    /// <summary>How often a running deployment is asked about. Action1 has no webhooks, so following it means polling.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long Fleeto follows a deployment. After this the deployment is abandoned: an endpoint that was offline the whole
    /// time never reports, and a row that stays open forever would poll forever.
    /// </summary>
    public static readonly TimeSpan FollowFor = TimeSpan.FromHours(24);

    /// <summary>
    /// How long the product keeps retrying an endpoint that it could not reach, in minutes. It matches
    /// <see cref="FollowFor"/>, so the product gives up at the same time Fleeto stops looking.
    /// </summary>
    public const int RetryMinutes = 1440;

    /// <summary>
    /// The message the product shows on a workstation before it restarts by itself. Fleeto sends its own wording so the
    /// text follows the tone of the rest of the product (branding §8).
    /// </summary>
    public const string RebootMessage =
        "Updates have been installed and this computer needs to restart to finish them. Save your work; it restarts automatically when the time is up.";

    /// <summary>
    /// Minutes the user gets before the product restarts the endpoint by itself. Action1 reads <c>timeout</c> in minutes
    /// (its OpenAPI document, RebootOptions); 0.4.0 sent seconds, which made a restart wait 30 hours.
    /// </summary>
    public const int RebootTimeoutMinutes = 30;

    /// <summary>
    /// Engine Fleeto (0.9.0, <c>PATCHING.md</c> §17, decided 2026-11-30): the answer time of the restart notice, how long its countdown
    /// runs before the endpoint restarts without an answer, for a new patch policy and for a deployment by hand on an endpoint without a
    /// Fleeto patch policy.
    /// </summary>
    public const int RestartAnswerMinutes = 15;

    /// <summary>Engine Fleeto: how long the user can postpone the restart in total, with the same use as <see cref="RestartAnswerMinutes"/>.</summary>
    public const int RestartPostponeMinutes = 120;

    /// <summary>
    /// The durations the restart notice offers to postpone by, in minutes (decided 2026-11-30); fixed in code, the same list in the agent,
    /// the shortest chosen first.
    /// </summary>
    public static readonly IReadOnlyList<int> PostponeChoices = [1, 5, 15, 30, 60];

    /// <summary>
    /// How much longer Fleeto follows an installation that may restart: the answer time and the postpone limit (at most a day together),
    /// the final minute and the grace the agent gives the restart (30 minutes), rounded up.
    /// </summary>
    public static readonly TimeSpan RestartWaitAllowance = TimeSpan.FromHours(25);
}
