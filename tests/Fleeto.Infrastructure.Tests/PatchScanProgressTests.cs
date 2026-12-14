using Fleeto.Core.Domain;
using Fleeto.Core.Entities;

namespace Fleeto.Infrastructure.Tests;

/// <summary>What the Patches tab says in every situation of PATCHING.md §19.3, and that nothing keeps "Scan now" off for ever.</summary>
public sealed class PatchScanProgressTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Request = Guid.NewGuid();

    private static PatchScanAsked Asked(int minutesAgo, int? deliveredMinutesAgo = null, bool completed = false)
    {
        var requestedAt = Now.AddMinutes(-minutesAgo);
        return new(Request, requestedAt, requestedAt.AddMinutes(15), deliveredMinutesAgo is { } d ? Now.AddMinutes(-d) : null, completed ? Now : null);
    }

    private static EndpointPatchScanStatus Status(PatchScanPhase phase, int updatedMinutesAgo, PatchScanRefusal? refusal = null, Guid? requestId = null) => new()
    {
        Phase = phase, Refusal = refusal, RequestId = requestId, UpdatedAt = Now.AddMinutes(-updatedMinutesAgo),
        StartedAt = phase == PatchScanPhase.Running ? Now.AddMinutes(-updatedMinutesAgo) : null
    };

    private static void Check(PatchScanProgressKind kind, bool busy, PatchScanProgress progress)
    {
        Assert.Equal(kind, progress.Kind);
        Assert.Equal(busy, progress.IsBusy);
        Assert.Equal(kind == PatchScanProgressKind.None, progress.Text.Length == 0);
        Assert.DoesNotContain("!", progress.Text);
    }

    [Fact]
    public void Nothing_is_said_when_nothing_was_asked_or_the_scan_arrived()
    {
        Check(PatchScanProgressKind.None, false, PatchScanProgress.For(null, null, true, Now));
        Check(PatchScanProgressKind.None, false, PatchScanProgress.For(Asked(5, 5, completed: true), Status(PatchScanPhase.Idle, 1), true, Now));
    }

    [Fact]
    public void A_request_waits_for_the_endpoint_and_expires()
    {
        Check(PatchScanProgressKind.Waiting, true, PatchScanProgress.For(Asked(14), null, false, Now));
        Check(PatchScanProgressKind.Expired, false, PatchScanProgress.For(Asked(16), null, false, Now));
        Check(PatchScanProgressKind.None, false, PatchScanProgress.For(Asked(80), null, false, Now));
    }

    [Theory]
    [InlineData(5, true, PatchScanProgressKind.Running, true)]
    [InlineData(61, true, PatchScanProgressKind.RunningLong, true)]
    [InlineData(134, true, PatchScanProgressKind.RunningLong, true)]
    [InlineData(136, true, PatchScanProgressKind.NoAnswer, false)]
    [InlineData(5, false, PatchScanProgressKind.RunningOffline, true)]
    [InlineData(600, false, PatchScanProgressKind.RunningOffline, true)]
    public void A_running_scan_is_shown_with_and_without_a_request_until_its_limit(int minutes, bool online, PatchScanProgressKind kind, bool busy)
    {
        var running = Status(PatchScanPhase.Running, minutes, requestId: Request);
        foreach (var asked in new[] { null, Asked(minutes + 1, minutes) })
        {
            var progress = PatchScanProgress.For(asked, running, online, Now);
            Check(kind, busy, progress);
            Assert.Equal(kind == PatchScanProgressKind.NoAnswer ? null : running.StartedAt, progress.StartedAt);
        }
    }

    [Fact]
    public void A_delivered_request_without_an_answer_ends_after_20_minutes()
    {
        Check(PatchScanProgressKind.Received, true, PatchScanProgress.For(Asked(19, 19), null, true, Now));
        // What the agent said before it got this request says nothing about it.
        Check(PatchScanProgressKind.Received, true, PatchScanProgress.For(Asked(5, 5), Status(PatchScanPhase.Refused, 60, PatchScanRefusal.TooSoon), true, Now));
        Check(PatchScanProgressKind.NoAnswer, false, PatchScanProgress.For(Asked(21, 21), null, true, Now));
        Check(PatchScanProgressKind.NoAnswer, false, PatchScanProgress.For(Asked(21, 21), null, false, Now));
        Check(PatchScanProgressKind.None, false, PatchScanProgress.For(Asked(600, 600), null, true, Now));
    }

    [Fact]
    public void A_refusal_names_its_reason_and_releases_the_button()
    {
        foreach (var refusal in Enum.GetValues<PatchScanRefusal>())
        {
            var progress = PatchScanProgress.For(Asked(5, 5), Status(PatchScanPhase.Refused, 5, refusal, Request), true, Now);
            Check(PatchScanProgressKind.Refused, false, progress);
            Assert.Equal(PatchScanProgress.Describe(refusal), progress.Text);
        }

        Check(PatchScanProgressKind.None, false, PatchScanProgress.For(Asked(70, 70), Status(PatchScanPhase.Refused, 70, PatchScanRefusal.TooSoon, Request), true, Now));
        // Without an open request there is nobody to tell.
        Check(PatchScanProgressKind.None, false, PatchScanProgress.For(null, Status(PatchScanPhase.Refused, 5, PatchScanRefusal.TooSoon), true, Now));
    }

    [Fact]
    public void An_interrupted_scan_says_it_is_repeated()
    {
        Check(PatchScanProgressKind.Interrupted, false, PatchScanProgress.For(null, Status(PatchScanPhase.Interrupted, 3), true, Now));
        Check(PatchScanProgressKind.Interrupted, false, PatchScanProgress.For(Asked(200, 195), Status(PatchScanPhase.Interrupted, 3), true, Now));
        Check(PatchScanProgressKind.None, false, PatchScanProgress.For(null, Status(PatchScanPhase.Interrupted, 90), true, Now));
    }
}
