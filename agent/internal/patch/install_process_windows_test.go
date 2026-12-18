//go:build windows

package patch

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"log/slog"
	"os"
	"strings"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// playInstall plays the installation process of the agent in the test binary (TestMain).
func playInstall(mode string) {
	switch mode {
	case "install-ok":
		// Closing the session of the Windows Update Agent would end the process or hang; the result is out before it.
		installFunc = func(_ context.Context, job *agentv1.PatchInstallJob, opts InstallOptions, tool, lines io.Writer, _ *slog.Logger,
			ready func(InstallResult)) InstallResult {
			_, _ = io.WriteString(tool, "tool output\n")
			out := newInstallOutput(tool, lines)
			out.say("job of %d updates, drivers %v", len(job.GetUpdates()), opts.Drivers)
			out.report([]Target{{ID: job.GetUpdates()[0].GetId(), Title: strings.Repeat("x", 100)}}, nil, nil)
			ready(InstallResult{ExitCode: 1, Installed: 2, RestartRequired: true, Error: "why", Progress: Progress{Passes: opts.Progress.Passes + 1, Tried: []string{"a:1"}}})
			panic("the session crashed while it closed")
		}
	case "install-stopped":
		installFunc = func(ctx context.Context, _ *agentv1.PatchInstallJob, _ InstallOptions, _, lines io.Writer, _ *slog.Logger,
			_ func(InstallResult)) InstallResult {
			_, _ = io.WriteString(lines, "waiting\n")
			<-ctx.Done()
			return InstallResult{ExitCode: 1, Error: "stopped"}
		}
	case "install-crash":
		_ = writeFrame(os.Stdout, frameLines, []byte("Installing 2 updates.\n"))
		panic("an installer broke the process")
	case "install-crash-after":
		_ = writeFrame(os.Stdout, frameResult, []byte(`{"ExitCode":0,"Installed":3}`))
		panic("crashed after the result")
	case "install-hang-after":
		_ = writeFrame(os.Stdout, frameResult, []byte(`{"ExitCode":0,"Installed":3}`))
		time.Sleep(time.Hour)
	case "install-nonsense":
		fmt.Print(strings.Repeat("\xff", 100_000))
		os.Exit(0)
	}
	os.Exit(InstallMain(nil, os.Stdin, os.Stdout, os.Stderr))
}

func specifiedJob() *agentv1.PatchInstallJob {
	return &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED,
		Updates: []*agentv1.PatchInstallUpdate{{Id: cuID + ":200", Title: "Cumulative Update"}}}
}

func playedInstall(t *testing.T, ctx context.Context, mode string) (result InstallResult, tool, lines, log string) {
	t.Helper()
	var toolBuf, linesBuf bytes.Buffer
	var logBuf syncBuffer
	result = runInstallProcess(ctx, fakeSearch(t, mode), specifiedJob(), InstallOptions{Drivers: true, Progress: Progress{Passes: 1}}, &toolBuf, &linesBuf,
		slog.New(slog.NewTextHandler(&logBuf, nil)))
	return result, toolBuf.String(), linesBuf.String(), logBuf.b.String()
}

func TestAnInstallationProcessGetsTheJobAndReturnsOutputAndResult(t *testing.T) {
	result, tool, lines, log := playedInstall(t, context.Background(), "install-ok")
	if result.ExitCode != 1 || result.Installed != 2 || !result.RestartRequired || result.Error != "why" || result.Progress.Passes != 2 || len(result.Progress.Tried) != 1 {
		t.Fatalf("result %+v, log %s", result, log)
	}
	if tool != "tool output\n" || !strings.HasPrefix(lines, "job of 1 updates, drivers true\nfleeto-patch: failed "+cuID+":200 ") {
		t.Fatalf("tool %q, lines %q", tool, lines)
	}
	if log != "" {
		t.Fatalf("the process ended before it closed its session, so nothing is logged: %s", log)
	}
}

// Hercules and WS-BCK-00, December 2026: the process ended right after the installation, and the result was lost with the agent.
func TestAResultSurvivesACrashOfTheInstallationProcess(t *testing.T) {
	result, _, _, log := playedInstall(t, context.Background(), "install-crash-after")
	if result.ExitCode != 0 || result.Installed != 3 {
		t.Fatalf("result %+v", result)
	}
	if !strings.Contains(log, "did not end normally") || !strings.Contains(log, "crashed after the result") {
		t.Fatalf("the agent log lacks the crash: %s", log)
	}
}

func TestAnInstallationProcessThatCrashesIsAFailureWithItsTrace(t *testing.T) {
	result, _, lines, log := playedInstall(t, context.Background(), "install-crash")
	if result.ExitCode != 1 || result.Error != problemInstallLost || result.Progress.Passes != 1 {
		t.Fatalf("result %+v", result)
	}
	if !strings.HasPrefix(lines, "Installing 2 updates.\n") || !strings.Contains(lines, problemInstallLost) {
		t.Fatalf("lines %q", lines)
	}
	if !strings.Contains(log, "an installer broke the process") {
		t.Fatalf("log %s", log)
	}
}

func TestAnInstallationProcessThatHangsAfterItsResultIsEnded(t *testing.T) {
	old := installExitWait
	installExitWait = 200 * time.Millisecond
	defer func() { installExitWait = old }()
	began := time.Now()
	result, _, _, _ := playedInstall(t, context.Background(), "install-hang-after")
	if result.Installed != 3 || time.Since(began) > 30*time.Second {
		t.Fatalf("result %+v after %s", result, time.Since(began))
	}
}

func TestAnInstallationProcessHearsThatTheAgentStops(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if result, _, lines, log := playedInstall(t, ctx, "install-stopped"); result.Error != "stopped" || lines != "waiting\n" {
		t.Fatalf("result %+v, lines %q, log %s", result, lines, log)
	}
}

func TestABrokenInstallationProcessInstalledNothingItCanProve(t *testing.T) {
	if result, _, _, _ := playedInstall(t, context.Background(), "install-nonsense"); result.ExitCode != 1 || result.Error != problemInstallLost {
		t.Fatalf("result %+v", result)
	}
	var out bytes.Buffer
	missing := runInstallProcess(context.Background(), searchProcess{path: `C:\does\not\exist.exe`}, specifiedJob(), InstallOptions{}, &out, &out, slog.New(slog.DiscardHandler))
	if missing.ExitCode != 1 || missing.Error != problemInstallNotStarted || !strings.Contains(out.String(), "fleeto-patch: failed "+cuID) {
		t.Fatalf("result %+v, output %q", missing, out.String())
	}
}

func TestTheInstallCommandRefusesArgumentsAndUnreadableJobs(t *testing.T) {
	if code := InstallMain([]string{"--all"}, strings.NewReader(""), io.Discard, io.Discard); code != 2 {
		t.Fatalf("exit code %d", code)
	}
	for _, input := range []string{"", "r\x00\x00\x00\x02{}", "r\xff\xff\xff\xff", "r\x00\x00\x00\x03abc"} {
		if code := InstallMain(nil, strings.NewReader(input), io.Discard, io.Discard); code != 2 {
			t.Fatalf("%q: exit code %d", input, code)
		}
	}
}

// The real Windows Update Agent in an installation process, with a job for an update that does not exist: it searches and installs nothing.
// Only with FLEETO_WUA_LIVE=1.
func TestLiveAnInstallationProcessSearchesAndInstallsNothing(t *testing.T) {
	if os.Getenv("FLEETO_WUA_LIVE") != "1" {
		t.Skip("set FLEETO_WUA_LIVE=1 to search the Windows Update Agent of this machine")
	}
	var out bytes.Buffer
	var log syncBuffer
	job := &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED,
		Updates: []*agentv1.PatchInstallUpdate{{Id: "00000000-0000-4000-8000-000000000000:1", Title: "Does not exist"}}}
	result := runInstallProcess(context.Background(), fakeSearch(t, "install-live"), job, InstallOptions{}, &out, &out, slog.New(slog.NewTextHandler(&log, nil)))
	t.Logf("result %+v\n%s\nlog %s", result, out.String(), log.b.String())
	if result.Installed != 0 || result.Error != "" || !strings.Contains(out.String(), "Nothing to install") {
		t.Fatal("the process did not report a search that found nothing to install")
	}
}
