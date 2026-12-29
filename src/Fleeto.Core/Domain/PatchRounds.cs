using System.Globalization;
using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>
/// The rounds of a patch policy of engine Fleeto (0.9.0 step 4, <c>PATCHING.md</c> §7): when they happen, in which time zone, how an
/// endpoint's start is spread, until when its job may start, what it installs and whether it restarts. Shared by the workers (writing
/// rounds), fleeto-signer (checking and composing a round's job) and web (the next round on the tab and in the list), so the three agree.
/// <para>
/// A schedule is local time in the time zone of the round: the endpoint's own (<see cref="PatchPolicy.EndpointLocalTime"/>, from what the
/// agent reports, UTC when it reports nothing) or UTC. Daylight saving follows <see cref="MaintenanceWindows"/>: a start time the clock
/// jumps over starts at the first valid minute after the jump, one that occurs twice starts at its first occurrence.
/// </para>
/// </summary>
public static class PatchRounds
{
    /// <summary>The initiator of a round's job: no user, the same empty id as every job Fleeto starts by itself.</summary>
    public static readonly Guid AutomaticInitiator = Action1AgentInstall.AutomaticInitiator;

    public static string AutomaticInitiatorName(string policyName) => $"Fleeto (patch policy {policyName}, round)";

    /// <summary>Longest stretch the workers look back for an occurrence after a stop: a job older than the retry window cannot start anyway.</summary>
    public static readonly TimeSpan MaxLookback = TimeSpan.FromHours(PatchPolicyRules.MaxRetryHours);

    private const int MaxLookaheadDays = 400;

    // The states of Inventory.distribution_updates (0.9.0); the agent reports the same values.
    public const string DistributionTurnedOff = "turned_off";
    public const string DistributionKept = "kept";
    public const string DistributionNone = "none";
    public const string DistributionUntouched = "untouched";

    public const string NothingToInstallMessage = "Nothing to install: the last scan found no missing update this patch policy installs.";
    public const string PreviousOpenMessage = "Skipped: an earlier installation on this endpoint had not ended yet.";

    // A shutdown during an installation (PATCHING.md section 20).
    public const int MaxAttempts = 2;
    public const string Interrupted = "The endpoint restarted while updates were being installed.";
    public const string InterruptedWaitsMessage = Interrupted + " Fleeto tries once more after the next scan.";
    public const string InterruptedAgainMessage = Interrupted + " The second attempt was interrupted too. The next round installs the rest.";
    public const string InterruptedExpiredMessage = Interrupted + " The retry window of the round passed before a second attempt could start. The next round installs the rest.";
    public const string InterruptedByHandMessage = Interrupted + " Start the deployment again for what is still missing.";
    public const string InterruptedFeatureUpdateMessage = Interrupted + " The next scan shows whether this version of Windows was installed.";
    public const string SecondAttemptMessage = "Second attempt, because the endpoint restarted during the first.";
    public const string SecondAttemptDoneMessage = "Installed in a second attempt, because the endpoint restarted during the first.";
    public const string InterruptedNothingLeftMessage = Interrupted + " The scan after it found nothing left to install.";
    public const string NoReportYetMessage = "The endpoint did not report the end of its installation yet. The result follows when it is online again.";

    /// <summary>What the workers do with an endpoint whose installation in a round was interrupted by a shutdown.</summary>
    public enum SecondAttempt
    {
        /// <summary>No scan read the missing updates since the interruption.</summary>
        Wait,
        Start,
        /// <summary>The scan found nothing the policy installs: the first attempt, or somebody else, installed everything.</summary>
        NothingLeft,
        /// <summary>The retry window passed.</summary>
        Expired
    }

    /// <summary>
    /// Whether the second attempt of a round can start (<c>PATCHING.md</c> §20): only after a scan that read the missing updates
    /// (<paramref name="lastGoodScanAt"/>) was received after the interruption, and within the retry window. Both moments are stamped by the gateway.
    /// </summary>
    public static SecondAttempt JudgeSecondAttempt(DateTime interruptedAt, DateTime? lastGoodScanAt, bool somethingToInstall, DateTime validUntil, DateTime nowUtc)
    {
        if (lastGoodScanAt is { } scan && scan > interruptedAt && !somethingToInstall)
        {
            return SecondAttempt.NothingLeft;
        }

        if (nowUtc + TimeSpan.FromMinutes(1) >= validUntil)
        {
            return SecondAttempt.Expired;
        }

        return lastGoodScanAt > interruptedAt ? SecondAttempt.Start : SecondAttempt.Wait;
    }

    /// <summary>
    /// The time zone an agent reports, as stored: at most 64 characters of the form of an IANA or Windows name ("Europe/Brussels",
    /// "Romance Standard Time", "Etc/GMT+1"), otherwise empty. Whether the zone exists is decided where it is used.
    /// </summary>
    public static string NormalizeTimeZone(string? name)
    {
        var value = name?.Trim() ?? string.Empty;
        return value.Length is > 0 and <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '+' or '-' or '/' or '.' or '(' or ')')
            ? value
            : string.Empty;
    }

    /// <summary>The state as stored: a value the agent may report, or empty.</summary>
    public static string NormalizeDistributionState(string? state) =>
        state is DistributionTurnedOff or DistributionKept or DistributionNone or DistributionUntouched ? state : string.Empty;

    /// <summary>The distribution's own automatic updates in words for the Patches tab; null when there is nothing to show.</summary>
    public static string? DescribeDistributionUpdates(bool requested, string? state) => (requested, NormalizeDistributionState(state)) switch
    {
        (_, DistributionTurnedOff) when !requested => "Fleeto turns them back on: the patch policy no longer asks for it.",
        (false, _) => null,
        (_, DistributionTurnedOff) => "Turned off by Fleeto. Only the rounds of the patch policy install updates.",
        (_, DistributionKept) => "Configured by somebody else, so Fleeto left them. Turn them off on the endpoint to let only the rounds install updates.",
        (_, DistributionNone) => "Neither unattended-upgrades nor dnf-automatic runs on this endpoint.",
        (_, DistributionUntouched) => "Not turned off yet. Fleeto does it with the next configuration of the agent.",
        _ => $"Not reported. The Fleeto agent turns them off from version {PatchRules.MinimumInstallAgentVersion}."
    };

    /// <summary>
    /// The time zone of an endpoint as its agent reports it: an IANA name (Linux) or a Windows name, converted to IANA where the platform
    /// knows it. Null when it is empty or unknown.
    /// </summary>
    public static TimeZoneInfo? FindEndpointZone(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64)
        {
            return null;
        }

        if (MaintenanceWindows.FindTimeZone(name) is { } zone)
        {
            return zone;
        }

        return TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana) ? MaintenanceWindows.FindTimeZone(iana) : null;
    }

    /// <summary>The time zone of a round of <paramref name="policy"/> on an endpoint: its own when the policy runs in endpoint time, else UTC.</summary>
    public static TimeZoneInfo ZoneOf(PatchPolicy policy, string? endpointTimeZone) =>
        policy.EndpointLocalTime ? FindEndpointZone(endpointTimeZone) ?? TimeZoneInfo.Utc : TimeZoneInfo.Utc;

    /// <summary>The occurrences of the schedule after <paramref name="fromUtc"/> up to and including <paramref name="toUtc"/>, oldest first.</summary>
    public static IReadOnlyList<DateTime> Occurrences(PatchPolicy policy, TimeZoneInfo zone, DateTime fromUtc, DateTime toUtc)
    {
        if (toUtc <= fromUtc)
        {
            return [];
        }

        if (toUtc - fromUtc > MaxLookback)
        {
            fromUtc = toUtc - MaxLookback;
        }

        var firstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(fromUtc, zone)).AddDays(-1);
        var lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(toUtc, zone)).AddDays(1);
        var result = new List<DateTime>();
        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            if (OccurrenceOn(policy, zone, day) is { } occurrence && occurrence > fromUtc && occurrence <= toUtc)
            {
                result.Add(occurrence);
            }
        }

        result.Sort();
        return result;
    }

    /// <summary>The first occurrence after <paramref name="afterUtc"/>, or null when there is none within a year.</summary>
    public static DateTime? Next(PatchPolicy policy, TimeZoneInfo zone, DateTime afterUtc)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(afterUtc, zone)).AddDays(-1);
        for (var i = 0; i < MaxLookaheadDays; i++, day = day.AddDays(1))
        {
            if (OccurrenceOn(policy, zone, day) is { } occurrence && occurrence > afterUtc)
            {
                return occurrence;
            }
        }

        return null;
    }

    /// <summary>True when <paramref name="occurrenceUtc"/> is exactly an occurrence of the schedule in <paramref name="zone"/> (the signer checks a round with it).</summary>
    public static bool IsOccurrence(PatchPolicy policy, TimeZoneInfo zone, DateTime occurrenceUtc)
    {
        var utc = DateTime.SpecifyKind(occurrenceUtc, DateTimeKind.Utc);
        return Occurrences(policy, zone, utc.AddMinutes(-1), utc).Contains(utc);
    }

    /// <summary>A text that changes whenever the schedule does, so the workers start counting again after an edit.</summary>
    public static string ScheduleHash(PatchPolicy policy) => string.Join('|', policy.ScheduleKind, (int)(policy.WeekDays & WeekDays.All), policy.MonthDay,
        policy.MonthWeek, policy.MonthWeekday, policy.StartMinute, policy.EndpointLocalTime);

    private static DateTime? OccurrenceOn(PatchPolicy policy, TimeZoneInfo zone, DateOnly day)
    {
        var runs = policy.ScheduleKind switch
        {
            PatchScheduleKind.Weekly => (policy.WeekDays & PatchPolicyRules.Flag(day.DayOfWeek)) != 0,
            // A month without this day skips it, as the dialog says.
            PatchScheduleKind.MonthlyDay => day.Day == policy.MonthDay,
            PatchScheduleKind.MonthlyWeekday => day.DayOfWeek == policy.MonthWeekday && (day.Day - 1) / 7 + 1 == policy.MonthWeek,
            _ => false
        };
        if (!runs || policy.StartMinute is < 0 or > 1439)
        {
            return null;
        }

        return MaintenanceWindows.ToUtc(day.ToDateTime(new TimeOnly(policy.StartMinute / 60, policy.StartMinute % 60)), zone);
    }

    /// <summary>
    /// When an endpoint of a round starts: the occurrence plus its share of the random delay, the same for the same round and endpoint.
    /// The delay never takes more than half of the retry window, so every endpoint keeps time to start.
    /// </summary>
    public static DateTime DueAt(PatchPolicy policy, Guid deploymentId, Guid endpointId, DateTime roundAt)
    {
        var minutes = Math.Clamp(policy.RandomDelayMinutes, 0, Math.Min(PatchPolicyRules.MaxRandomDelayMinutes, (int)(RetryWindow(policy).TotalMinutes / 2)));
        return roundAt + AutomationTasks.DelayFor(deploymentId, endpointId, minutes);
    }

    /// <summary>The retry window of a round: from its occurrence, the jobs of its endpoints may start for this long (at most 7 days).</summary>
    public static TimeSpan RetryWindow(PatchPolicy policy) =>
        TimeSpan.FromHours(Math.Clamp(policy.RetryHours, PatchPolicyRules.MinRetryHours, PatchPolicyRules.MaxRetryHours));

    /// <summary>Until when the job of a round may start.</summary>
    public static DateTime ValidUntil(PatchPolicy policy, DateTime roundAt) => roundAt + RetryWindow(policy);

    /// <summary>The timeout of the installation job of a round, in seconds.</summary>
    public static int TimeoutSeconds(PatchPolicy policy) =>
        Math.Clamp(policy.InstallTimeoutMinutes, PatchPolicyRules.MinInstallTimeoutMinutes, PatchPolicyRules.MaxInstallTimeoutMinutes) * 60;

    /// <summary>
    /// True when a round may restart the endpoint: the policy allows it, and the endpoint is not a Proxmox VE host (decided 2026-11-04: two
    /// nodes of a cluster restarting in the same round lose its quorum; a technician restarts a host).
    /// </summary>
    public static bool Restarts(PatchPolicy policy, string? osPlatform, string? osName) =>
        policy.AutoReboot && EndOfLife.ProductOf(osPlatform, osName) != EndOfLifeProduct.ProxmoxVe;

    /// <summary>
    /// The seconds between the notice and the restart. On a workstation the answer time of the policy: with a signed-in user the agent
    /// always shows the notice for this time (decided 2026-11-04). On a server (decided 2026-12-16) the warning time of the policy minus the
    /// final minute, or with the message off the final minute alone.
    /// </summary>
    public static int NoticeSeconds(PatchPolicy policy, EndpointClass endpointClass) =>
        endpointClass == EndpointClass.Server
            ? policy.RebootMessage ? ServerWarningSeconds(policy.ServerWarningMinutes) : FinalMinuteSeconds
            : Math.Clamp(policy.RebootTimeoutMinutes, PatchPolicyRules.MinRebootTimeoutMinutes, PatchPolicyRules.MaxRebootTimeoutMinutes) * 60;

    /// <summary>The minutes before the restart at which a hidden warning of a server shows again (decided 2026-12-16), as the agent has them.</summary>
    public static readonly IReadOnlyList<int> ServerWarningReminders = [15, 10, 5];

    /// <summary>What the signed-in users of a server see with a warning of <paramref name="minutes"/>, for the policy and deploy dialogs.</summary>
    public static string DescribeServerWarning(int minutes)
    {
        var again = ServerWarningReminders.Where(r => r < minutes).Select(r => r.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var when = again.Count switch
        {
            0 => string.Empty,
            1 => $"; it shows again {again[0]} minutes before the restart",
            _ => $"; it shows again {string.Join(", ", again[..^1])} and {again[^1]} minutes before the restart"
        };
        return $"Signed-in users see a warning of Fleeto {PatchRules.DescribeMinutes(minutes)} before the restart, with an OK button that hides it{when}. " +
               "In the final minute the operating system shows its own message. Nobody can postpone the restart.";
    }

    /// <summary>The final minute before a restart, the notice of the operating system that no card shows.</summary>
    public const int FinalMinuteSeconds = 60;

    /// <summary>
    /// The bar of the warning of a server (0.9.0, <c>PATCHING.md</c> §17.8): the warning time minus the final minute, so the server restarts
    /// exactly the warning time after its updates.
    /// </summary>
    public static int ServerWarningSeconds(int warningMinutes) =>
        (Math.Clamp(warningMinutes, PatchPolicyRules.MinServerWarningMinutes, PatchPolicyRules.MaxServerWarningMinutes) * 60) - FinalMinuteSeconds;

    /// <summary>The text of the notice; empty lets the agent use its own wording.</summary>
    public static string NoticeMessage(PatchPolicy policy) =>
        policy.RebootMessage ? (string.IsNullOrWhiteSpace(policy.RebootMessageText) ? PatchPolicyRules.DefaultRebootMessage : policy.RebootMessageText.Trim()) : string.Empty;

    /// <summary>
    /// The restart notice of an installation by Fleeto (0.9.0, <c>PATCHING.md</c> §17), as fleeto-signer puts it in the signed job: the
    /// answer time, how long the user can postpone in total (the two together at most a day), the message and the texts of the notice
    /// (empty for the English default of the agent).
    /// </summary>
    /// <param name="Warning">
    /// A server (decided 2026-12-16): the card only warns, with OK, and shows again 15, 10 and 5 minutes before the restart; nothing can be
    /// postponed and nobody can restart now. False for a workstation, and for a server that restarts after the final minute alone.
    /// </param>
    public sealed record RestartNotice(int NoticeSeconds, int PostponeSeconds, string Message, string Title, string PostponeLabel, string NowLabel,
        bool Warning = false)
    {
        /// <summary>The minutes from the updates until the restart without an answer: the bar plus, for a warning, the final minute.</summary>
        public int RestartMinutes => (NoticeSeconds + (Warning ? FinalMinuteSeconds : 0)) / 60;
    }

    /// <summary>
    /// The restart notice of a round, from its policy. A server gets the warning of the policy, or with the message off the final minute
    /// alone (<see cref="NoticeSeconds"/>), and never postpones; on a workstation the policy decides.
    /// </summary>
    public static RestartNotice RoundNotice(PatchPolicy policy, EndpointClass endpointClass)
    {
        if (endpointClass == EndpointClass.Server)
        {
            return ServerNotice(policy, policy.RebootMessage);
        }

        // A workstation always shows the notice (decided 2026-11-04), so its text counts whatever the message switch of servers says.
        var notice = NoticeSeconds(policy, endpointClass);
        return new RestartNotice(notice, PostponeSeconds(notice, policy.RebootMaxPostponeMinutes), MessageOf(policy),
            Text(policy.RebootTitle), Text(policy.RebootPostponeLabel), Text(policy.RebootNowLabel));
    }

    /// <summary>
    /// The restart of a server (0.9.0, <c>PATCHING.md</c> §17.8, decided 2026-12-16): with <paramref name="warn"/> the warning for the time
    /// of a Fleeto patch policy (15 minutes without one), with its message and title; otherwise the final minute of the operating system
    /// alone, signed-in users or not. Never postponing, never Restart now.
    /// </summary>
    public static RestartNotice ServerNotice(PatchPolicy? policy, bool warn)
    {
        if (!warn)
        {
            return new RestartNotice(FinalMinuteSeconds, 0, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        var fleeto = policy is { Engine: PatchEngine.Fleeto };
        var minutes = fleeto ? policy!.ServerWarningMinutes : PatchPolicyRules.DefaultServerWarningMinutes;
        var message = fleeto && !string.IsNullOrWhiteSpace(policy!.RebootMessageText) ? policy.RebootMessageText.Trim() : PatchRules.RebootMessage;
        return new RestartNotice(ServerWarningSeconds(minutes), 0, message, fleeto ? Text(policy!.RebootTitle) : string.Empty, string.Empty,
            string.Empty, Warning: true);
    }

    /// <summary>
    /// The restart notice of a deployment a technician started with the restart on: the answer time, postpone limit and texts of the
    /// endpoint's effective patch policy when it patches by Fleeto, otherwise <see cref="PatchRules.RestartAnswerMinutes"/> and
    /// <see cref="PatchRules.RestartPostponeMinutes"/> (decided 2026-11-30). The message is the policy's own text or the one of Fleeto, also
    /// when the policy switched its message off: the technician chose to restart. Without <paramref name="allowPostpone"/> nothing can be
    /// postponed. A server gets <see cref="ServerNotice"/>: the warning with <paramref name="warnServerUsers"/>, otherwise the final minute.
    /// </summary>
    public static RestartNotice DeploymentNotice(PatchPolicy? policy, bool allowPostpone, EndpointClass endpointClass = EndpointClass.Workstation,
        bool warnServerUsers = true)
    {
        if (endpointClass == EndpointClass.Server)
        {
            return ServerNotice(policy, warnServerUsers);
        }

        if (policy is not { Engine: PatchEngine.Fleeto })
        {
            return new RestartNotice(PatchRules.RestartAnswerMinutes * 60, allowPostpone ? PatchRules.RestartPostponeMinutes * 60 : 0,
                PatchRules.RebootMessage, string.Empty, string.Empty, string.Empty);
        }

        var notice = Math.Clamp(policy.RebootTimeoutMinutes, PatchPolicyRules.MinRebootTimeoutMinutes, PatchPolicyRules.MaxRebootTimeoutMinutes) * 60;
        var message = string.IsNullOrWhiteSpace(policy.RebootMessageText) ? PatchRules.RebootMessage : policy.RebootMessageText.Trim();
        return new RestartNotice(notice, allowPostpone ? PostponeSeconds(notice, policy.RebootMaxPostponeMinutes) : 0, message,
            Text(policy.RebootTitle), Text(policy.RebootPostponeLabel), Text(policy.RebootNowLabel));
    }

    /// <summary>The postpone limit in seconds, held so that the answer time and the limit together never pass a day.</summary>
    private static int PostponeSeconds(int noticeSeconds, int postponeMinutes) =>
        Math.Clamp(postponeMinutes * 60, 0, Math.Max(PatchPolicyRules.MaxRebootTimeoutMinutes * 60 - noticeSeconds, 0));

    /// <summary>The text of the restart notice of Fleeto: the policy's own, or the one of Fleeto.</summary>
    private static string MessageOf(PatchPolicy policy) =>
        string.IsNullOrWhiteSpace(policy.RebootMessageText) ? PatchRules.RebootMessage : policy.RebootMessageText.Trim();

    private static string Text(string? value) => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    /// <summary>
    /// True when the policy narrows what a round installs beyond what the agent can judge itself (filters, names with wildcards, severities
    /// on Linux, the wait after release): the signer then lists the updates the round may install (<see cref="Allows"/>), and the agent
    /// installs nothing else.
    /// </summary>
    public static bool Restricts(PatchPolicy policy) => policy.Scope == PatchUpdateScope.Filtered || policy.InstallDelayDays > 0;

    /// <summary>
    /// True when a round of <paramref name="policy"/> installs <paramref name="update"/>, missing on an endpoint whose platform is
    /// <paramref name="osPlatform"/>, at <paramref name="nowUtc"/>. Held updates, removals and feature updates never; drivers only with
    /// the option; on Linux with "Security updates only" only security updates; with filters an update must match every filter that is set;
    /// with a wait after release the update must be that old (<see cref="WaitsUntil"/>).
    /// </summary>
    public static bool Allows(PatchPolicy policy, EndpointMissingUpdate update, string? osPlatform, DateTime nowUtc)
    {
        if (update.Held || update.Removal || update.IsFeatureUpdate || (update.IsDriver && !policy.IncludeDrivers))
        {
            return false;
        }

        var linux = string.Equals(osPlatform, "linux", StringComparison.OrdinalIgnoreCase);
        if (linux && policy.LinuxSecurityOnly && update.UpdateType != "Security Updates")
        {
            return false;
        }

        if (policy.Scope == PatchUpdateScope.Filtered)
        {
            if (policy.UpdateTypes.Count > 0 && !policy.UpdateTypes.Contains(update.UpdateType, StringComparer.Ordinal))
            {
                return false;
            }

            if (policy.Severities.Count > 0 && !policy.Severities.Contains(update.Severity.ToString(), StringComparer.Ordinal))
            {
                return false;
            }

            if (policy.ExcludedNames.Any(pattern => Matches(pattern, update.Name)))
            {
                return false;
            }
        }

        if (policy.InstallDelayDays > 0)
        {
            if (WaitsUntil(policy, update, linux) > nowUtc)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// When the wait after release of <paramref name="policy"/> is over for an update. On Windows it counts from the release date or, without
    /// one, from the day Fleeto first saw it missing. On Linux an update is a package whose version changes, and every version waits by itself
    /// (<see cref="EndpointMissingUpdate.VersionSince"/>), so a new version never uses the wait of an older one; a package that gets new versions
    /// all the time waits at most twice the days of the policy after Fleeto first saw it missing.
    /// </summary>
    public static DateTime WaitsUntil(PatchPolicy policy, EndpointMissingUpdate update, bool linux)
    {
        var firstSeen = update.FirstSeenAt ?? update.UpdatedAt;
        if (!linux)
        {
            return (update.ReleaseDate?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) ?? firstSeen).AddDays(policy.InstallDelayDays);
        }

        var version = (update.VersionSince ?? update.UpdatedAt).AddDays(policy.InstallDelayDays);
        var latest = firstSeen.AddDays(2 * policy.InstallDelayDays);
        return version < latest ? version : latest;
    }

    /// <summary>
    /// The classifications of the Windows Update Agent the update types of a filtered policy stand for, for the searches after the first of
    /// a round (<c>PATCHING.md</c> §18.1), which the list of <see cref="Allows"/> cannot cover. Null when the policy filters on no type; empty
    /// when none of its types is a classification, and then a round must not search again: an empty filter would install everything.
    /// </summary>
    public static IReadOnlyList<string>? RepeatClassifications(PatchPolicy policy) =>
        policy.Scope != PatchUpdateScope.Filtered || policy.UpdateTypes.Count == 0
            ? null
            : [.. PatchScanRules.WindowsClassifications.Where(c => policy.UpdateTypes.Contains(PatchScanRules.WindowsUpdateType(c), StringComparer.Ordinal))];

    /// <summary>
    /// The update types of a filtered policy as the agent checks them in its own search: the classifications of
    /// <see cref="RepeatClassifications"/>, and "Unknown" for every other one when the policy selects it. Empty when it filters on no type.
    /// </summary>
    public static IReadOnlyList<string> LimitClassifications(PatchPolicy policy)
    {
        var unknown = PatchScanRules.WindowsUpdateType(null);
        return policy.UpdateTypes.Contains(unknown, StringComparer.Ordinal)
            ? [.. RepeatClassifications(policy) ?? [], unknown]
            : RepeatClassifications(policy) ?? [];
    }

    /// <summary>
    /// An update released before this moment is old enough for the wait after release of the policy, exactly as <see cref="Allows"/> judges a
    /// release date; null without a wait.
    /// </summary>
    public static DateTime? RepeatReleasedBefore(PatchPolicy policy, DateTime nowUtc) =>
        policy.InstallDelayDays > 0
            ? DateTime.SpecifyKind(nowUtc.AddDays(-policy.InstallDelayDays).Date.AddDays(1), DateTimeKind.Utc)
            : null;

    /// <summary>
    /// A name pattern of a policy, with * as a wildcard, against a name; case-insensitive and whole. No regular expression: the time it takes
    /// is at most the length of the pattern times that of the name, whatever a user typed.
    /// </summary>
    public static bool Matches(string pattern, string value)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var (wanted, text) = (pattern.Trim(), value ?? string.Empty);
        var (p, t, star, from) = (0, 0, -1, 0);
        while (t < text.Length)
        {
            if (p < wanted.Length && wanted[p] == '*')
            {
                // The wildcard takes nothing at first, and one character more each time what follows does not fit.
                (star, from) = (p++, t);
            }
            else if (p < wanted.Length && char.ToUpperInvariant(wanted[p]) == char.ToUpperInvariant(text[t]))
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++from;
            }
            else
            {
                return false;
            }
        }

        while (p < wanted.Length && wanted[p] == '*')
        {
            p++;
        }

        return p == wanted.Length;
    }

    /// <summary>"Wednesday 2026-11-11 20:00 (Europe/Brussels)", for the tab and the list.</summary>
    public static string DescribeRound(DateTime roundAtUtc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(roundAtUtc, DateTimeKind.Utc), zone);
        return $"{local.DayOfWeek} {local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} ({(zone == TimeZoneInfo.Utc ? "UTC" : zone.Id)})";
    }
}
