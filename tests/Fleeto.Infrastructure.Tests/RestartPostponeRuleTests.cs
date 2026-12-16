using Fleeto.Core.Domain;
using Fleeto.Core.Entities;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Postponing the restart after updates by Fleeto (0.9.0, <c>PATCHING.md</c> §17): the validation of the policy (ranges, a day at most
/// together, Fleeto only, the texts), the restart notice a round and a deployment by hand get, and how the workers read the restart lines of
/// the agent into the state of an endpoint of a deployment and the steps of its history.
/// </summary>
public sealed class RestartPostponeRuleTests
{
    private static PatchPolicy Policy(Action<PatchPolicy>? configure = null)
    {
        var policy = new PatchPolicy
        {
            Name = "Workstations", Engine = PatchEngine.Fleeto, ScheduleKind = PatchScheduleKind.Weekly, WeekDays = WeekDays.Wednesday,
            StartMinute = 20 * 60, RetryHours = 24, AutoReboot = true, RebootTimeoutMinutes = 15, RebootMaxPostponeMinutes = 120
        };
        configure?.Invoke(policy);
        return policy;
    }

    [Fact]
    public void A_policy_postpones_within_a_day_and_only_when_Fleeto_patches()
    {
        Assert.Null(PatchPolicyRules.Validate(Policy()));
        Assert.Null(PatchPolicyRules.Validate(Policy(p => (p.RebootTimeoutMinutes, p.RebootMaxPostponeMinutes) = (60, 23 * 60))));
        Assert.Contains("24 hours together", PatchPolicyRules.Validate(Policy(p => (p.RebootTimeoutMinutes, p.RebootMaxPostponeMinutes) = (61, 23 * 60))));
        Assert.Contains("between 0 and 24 hours", PatchPolicyRules.Validate(Policy(p => p.RebootMaxPostponeMinutes = -1)));
        Assert.Contains("title", PatchPolicyRules.Validate(Policy(p => p.RebootTitle = new string('x', 61))));
        Assert.Contains("button label", PatchPolicyRules.Validate(Policy(p => p.RebootNowLabel = new string('x', 21))));
        Assert.Contains("different labels", PatchPolicyRules.Validate(Policy(p => (p.RebootPostponeLabel, p.RebootNowLabel) = ("Later", " later "))));

        Assert.Contains("only for patching by Fleeto", PatchPolicyRules.Validate(Policy(p => p.Engine = PatchEngine.Action1)));
        Assert.Contains("only for patching by Fleeto",
            PatchPolicyRules.Validate(Policy(p => (p.Engine, p.RebootMaxPostponeMinutes, p.RebootTitle) = (PatchEngine.Action1, 0, "Restart"))));
        Assert.Null(PatchPolicyRules.Validate(Policy(p => (p.Engine, p.RebootMaxPostponeMinutes) = (PatchEngine.Action1, 0))));
    }

    [Fact]
    public void A_round_gets_the_notice_of_its_policy_and_a_silent_server_cannot_postpone()
    {
        var notice = PatchRounds.RoundNotice(Policy(p => (p.RebootTitle, p.RebootPostponeLabel) = (" Herstart ", "Later")), EndpointClass.Workstation);
        Assert.Equal(new PatchRounds.RestartNotice(15 * 60, 120 * 60, PatchPolicyRules.DefaultRebootMessage, "Herstart", "Later", string.Empty), notice);

        var silent = PatchRounds.RoundNotice(Policy(p => p.RebootMessage = false), EndpointClass.Server);
        Assert.Equal((60, 0, string.Empty), (silent.NoticeSeconds, silent.PostponeSeconds, silent.Message));

        // A workstation keeps its notice and postponing when the message is off: the notice is never skipped there.
        var workstation = PatchRounds.RoundNotice(Policy(p => p.RebootMessage = false), EndpointClass.Workstation);
        Assert.Equal((15 * 60, 120 * 60), (workstation.NoticeSeconds, workstation.PostponeSeconds));

        // A database that holds more than a day together is cut, never trusted.
        var over = PatchRounds.RoundNotice(Policy(p => (p.RebootTimeoutMinutes, p.RebootMaxPostponeMinutes) = (600, 1440)), EndpointClass.Workstation);
        Assert.Equal(24 * 3600, over.NoticeSeconds + over.PostponeSeconds);
    }

    [Fact]
    public void A_deployment_by_hand_follows_a_Fleeto_policy_or_the_defaults_and_its_switch()
    {
        var none = PatchRounds.DeploymentNotice(null, allowPostpone: true);
        Assert.Equal((PatchRules.RestartAnswerMinutes * 60, PatchRules.RestartPostponeMinutes * 60, PatchRules.RebootMessage),
            (none.NoticeSeconds, none.PostponeSeconds, none.Message));
        Assert.Equal(0, PatchRounds.DeploymentNotice(null, allowPostpone: false).PostponeSeconds);

        // An Action1 policy says nothing about the notice of Fleeto.
        var action1 = PatchRounds.DeploymentNotice(Policy(p => (p.Engine, p.RebootTimeoutMinutes) = (PatchEngine.Action1, 45)), allowPostpone: true);
        Assert.Equal(none, action1);

        var policy = PatchRounds.DeploymentNotice(Policy(p => (p.RebootTimeoutMinutes, p.RebootMaxPostponeMinutes, p.RebootMessage, p.RebootMessageText) =
            (20, 30, false, "Eigen tekst")), allowPostpone: true);
        Assert.Equal((20 * 60, 30 * 60, "Eigen tekst"), (policy.NoticeSeconds, policy.PostponeSeconds, policy.Message));
        Assert.Equal(0, PatchRounds.DeploymentNotice(Policy(), allowPostpone: false).PostponeSeconds);
    }

    [Fact]
    public void The_durations_offered_are_fixed_and_the_shortest_comes_first() =>
        Assert.Equal([1, 5, 15, 30, 60], PatchRules.PostponeChoices);

    [Fact]
    public void The_last_restart_line_decides_the_state_and_a_postpone_carries_its_due_time()
    {
        const string waiting = """
            fleeto-patch: installed KB5031354 Cumulative Update
            fleeto-patch: restart restarting
            fleeto-patch: restart waiting 2026-11-30T14:15:00Z 105
            """;
        var counting = PatchRules.ReadInstallOutput(waiting);
        Assert.Equal(PatchTargetRestart.Restarted, counting.Restart);
        Assert.Equal((new DateTime(2026, 11, 30, 14, 15, 0, DateTimeKind.Utc), 105), (counting.RestartDueAt!.Value, counting.RestartLeftMinutes!.Value));
        Assert.Equal(DateTimeKind.Utc, counting.RestartDueAt!.Value.Kind);
        Assert.Empty(counting.RestartEvents);

        var postponed = PatchRules.ReadInstallOutput(waiting + "\nfleeto-patch: restart postponed 30 2026-11-30T14:45:00Z 75\n");
        Assert.Equal((PatchTargetRestart.Restarted, true), (postponed.Restart!.Value, postponed.Postponed));
        Assert.False(counting.Postponed);
        Assert.Equal(new DateTime(2026, 11, 30, 14, 45, 0, DateTimeKind.Utc), postponed.RestartDueAt);
        Assert.Equal(75, postponed.RestartLeftMinutes);
        Assert.Single(postponed.Updates);

        var ended = PatchRules.ReadInstallOutput(waiting + "\nfleeto-patch: restart postponed 30 2026-11-30T14:45:00Z 75\nfleeto-patch: restart no-answer\n");
        Assert.Equal(PatchTargetRestart.Restarted, ended.Restart);
        Assert.Null(ended.RestartDueAt);
        Assert.False(ended.Postponed);
        Assert.Equal(["postponed", "no-answer"], ended.RestartEvents.Select(e => e.Kind));

        // A user who stops the final minute: the agent reports the restart as required, which wins.
        var stopped = PatchRules.ReadInstallOutput(waiting + "\nfleeto-patch: restart now\nfleeto-patch: restart required\n");
        Assert.Equal(PatchTargetRestart.Required, stopped.Restart);

        // The old two-value reader keeps its shape.
        Assert.Equal(PatchTargetRestart.Restarted, PatchRules.ParseInstallOutput(waiting + "\nfleeto-patch: restart postponed 5 2026-11-30T14:20:00Z 100\n").Restart);
    }

    [Fact]
    public void A_malformed_restart_line_changes_nothing()
    {
        var report = PatchRules.ReadInstallOutput("""
            fleeto-patch: restart restarting
            fleeto-patch: restart postponed many 2026-11-30T14:45:00Z 75
            fleeto-patch: restart postponed 30 yesterday 75
            fleeto-patch: restart waiting 2026-11-30T14:45:00Z -5
            fleeto-patch: restart postponed 30 2026-11-30T14:45:00Z 99999
            """);
        Assert.Equal(PatchTargetRestart.Restarted, report.Restart);
        Assert.Null(report.RestartDueAt);
        Assert.Empty(report.RestartEvents);
    }

    [Fact]
    public void A_restart_event_reads_as_a_step_without_the_name_of_the_user()
    {
        var (status, details) = PatchRules.DescribeRestartEvent(new PatchRules.RestartEvent("postponed", 30, new DateTime(2026, 11, 30, 14, 30, 0, DateTimeKind.Utc), 90));
        Assert.Equal("Postponed", status);
        Assert.Equal("The user postponed the restart by 30 minutes; without another answer it restarts at 2026-11-30 14:30 UTC. 1 h 30 min left to postpone.", details);
        Assert.EndsWith("It can no longer be postponed.", PatchRules.DescribeRestartEvent(new PatchRules.RestartEvent("postponed", 60, DateTime.UtcNow, 0)).Details);
        Assert.Equal(("Restarting", "The user chose Restart now."), PatchRules.DescribeRestartEvent(new PatchRules.RestartEvent("now")));
        Assert.Contains("without an answer", PatchRules.DescribeRestartEvent(new PatchRules.RestartEvent("no-answer")).Details);
        Assert.Contains("nobody can see a window", PatchRules.DescribeRestartEvent(new PatchRules.RestartEvent("no-card", Reason: "no-display")).Details);

        Assert.Equal(["1 minute", "45 minutes", "1 hour", "2 hours", "1 h 30 min"], new[] { 1, 45, 60, 120, 90 }.Select(PatchRules.DescribeMinutes));
    }

    [Fact]
    public void A_server_is_warned_for_the_time_of_its_policy_or_restarts_after_the_final_minute()
    {
        // PATCHING.md section 17.8 (decided 2026-12-16): never postponing on a server, also when the policy allows it for workstations.
        var round = PatchRounds.RoundNotice(Policy(p => (p.ServerWarningMinutes, p.RebootTitle, p.RebootMessageText) = (30, "Herstart", "Server gaat herstarten")),
            EndpointClass.Server);
        Assert.Equal(new PatchRounds.RestartNotice(29 * 60, 0, "Server gaat herstarten", "Herstart", string.Empty, string.Empty, Warning: true), round);
        Assert.Equal(30, round.RestartMinutes);

        var off = PatchRounds.RoundNotice(Policy(p => p.RebootMessage = false), EndpointClass.Server);
        Assert.Equal((60, 0, false), (off.NoticeSeconds, off.PostponeSeconds, off.Warning));

        // A deployment by hand: the switch of the deployment decides, the time comes from a Fleeto policy, 15 minutes without one.
        var byHand = PatchRounds.DeploymentNotice(Policy(p => (p.ServerWarningMinutes, p.RebootMessage) = (45, false)), allowPostpone: true,
            EndpointClass.Server, warnServerUsers: true);
        Assert.Equal((44 * 60, 0, true, PatchRules.RebootMessage), (byHand.NoticeSeconds, byHand.PostponeSeconds, byHand.Warning, byHand.Message));
        Assert.Equal(15, PatchRounds.DeploymentNotice(null, allowPostpone: true, EndpointClass.Server).RestartMinutes);
        Assert.Equal(15, PatchRounds.DeploymentNotice(Policy(p => (p.Engine, p.ServerWarningMinutes) = (PatchEngine.Action1, 60)), allowPostpone: true,
            EndpointClass.Server).RestartMinutes);
        var quiet = PatchRounds.DeploymentNotice(Policy(), allowPostpone: true, EndpointClass.Server, warnServerUsers: false);
        Assert.Equal((60, 0, false), (quiet.NoticeSeconds, quiet.PostponeSeconds, quiet.Warning));

        // A workstation is not touched by the switch of servers.
        Assert.Equal((15 * 60, 120 * 60, false), PatchRounds.DeploymentNotice(Policy(), allowPostpone: true, EndpointClass.Workstation,
            warnServerUsers: false) is var w ? (w.NoticeSeconds, w.PostponeSeconds, w.Warning) : default);

        Assert.Null(PatchPolicyRules.Validate(Policy(p => p.ServerWarningMinutes = 240)));
        Assert.Contains("warning of a server", PatchPolicyRules.Validate(Policy(p => p.ServerWarningMinutes = 4)));
        Assert.Contains("warning of a server", PatchPolicyRules.Validate(Policy(p => p.ServerWarningMinutes = 241)));

        Assert.Contains("15 minutes before the restart, with an OK button that hides it; it shows again 10 and 5 minutes before the restart.",
            PatchRounds.DescribeServerWarning(15));
        Assert.Contains("it shows again 15, 10 and 5 minutes", PatchRounds.DescribeServerWarning(60));
        Assert.Contains("5 minutes before the restart, with an OK button that hides it. In the final minute", PatchRounds.DescribeServerWarning(5));
    }

    [Fact]
    public void The_warning_of_a_server_is_read_with_the_moment_of_the_restart_and_no_minutes_to_postpone()
    {
        var report = PatchRules.ReadInstallOutput("""
            fleeto-patch: restart restarting
            fleeto-patch: restart warning 2026-12-16T21:53:15Z
            """);
        Assert.Equal(PatchTargetRestart.Restarted, report.Restart);
        Assert.Equal(new DateTime(2026, 12, 16, 21, 53, 15, DateTimeKind.Utc), report.RestartDueAt);
        Assert.Null(report.RestartLeftMinutes);
        Assert.False(report.Postponed);
        var warned = Assert.Single(report.RestartEvents);
        Assert.Equal(("Info", "The signed-in users see the warning of Fleeto; the server restarts at 2026-12-16 21:53 UTC."),
            PatchRules.DescribeRestartEvent(warned));

        var ended = PatchRules.ReadInstallOutput("fleeto-patch: restart warning 2026-12-16T21:53:15Z\nfleeto-patch: restart no-answer\n");
        Assert.Null(ended.RestartDueAt);
        Assert.Equal(("Restarting", "Restarted when the warning of Fleeto ended."), PatchRules.DescribeRestartEvent(ended.RestartEvents[^1]));

        var nobody = PatchRules.ReadInstallOutput("fleeto-patch: restart no-card nobody-signed-in warning\n");
        Assert.Equal("The warning of Fleeto was not shown: nobody is signed in on this endpoint.",
            PatchRules.DescribeRestartEvent(Assert.Single(nobody.RestartEvents)).Details);
        Assert.StartsWith("Postponing was not possible",
            PatchRules.DescribeRestartEvent(Assert.Single(PatchRules.ReadInstallOutput("fleeto-patch: restart no-card nobody-signed-in\n").RestartEvents)).Details);
        Assert.Null(PatchRules.ReadInstallOutput("fleeto-patch: restart warning soon\n").RestartDueAt);
    }
}
