//go:build windows

package patch

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"log/slog"
	"os"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"

	"golang.org/x/sys/windows"
	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

const fakeSearchEnv = "FLEETO_FAKE_SEARCH"

// TestMain lets the test binary play the search process of the agent, in the way the variable says.
func TestMain(m *testing.M) {
	switch mode := os.Getenv(fakeSearchEnv); mode {
	case "":
		os.Exit(m.Run())
	case "install-live", "install-ok", "install-stopped", "install-crash", "install-crash-after", "install-hang-after", "install-nonsense":
		playInstall(mode)
	case "live":
		var args []string
		if os.Getenv("FLEETO_WUA_DRIVERS") == "1" {
			args = []string{searchDriversFlag}
		}
		os.Exit(SearchMain(args, os.Stdin, os.Stdout, os.Stderr))
	case "ok":
		data, _ := proto.Marshal(&agentv1.PatchScanReport{Engine: EngineWindowsUpdate, Source: "windows_update", RequestId: "from the process",
			Updates: []*agentv1.PatchUpdate{{Id: "a:1", Name: "Update"}}})
		_, _ = os.Stdout.Write(data)
	case "close-hangs":
		// The search is done, but closing the session of the Windows Update Agent never ends.
		searchFunc = func(_ bool, logger *slog.Logger, done func(*agentv1.PatchScanReport)) *agentv1.PatchScanReport {
			logger.Info("the search answered", "updates", 1)
			done(&agentv1.PatchScanReport{Engine: EngineWindowsUpdate, Source: "windows_update", Updates: []*agentv1.PatchUpdate{{Id: "a:1", Name: "Update"}}})
			time.Sleep(time.Hour)
			return nil
		}
		os.Exit(SearchMain(nil, os.Stdin, os.Stdout, os.Stderr))
	case "early":
		searchFunc = func(bool, *slog.Logger, func(*agentv1.PatchScanReport)) *agentv1.PatchScanReport {
			return &agentv1.PatchScanReport{Engine: EngineWindowsUpdate, Problem: problemWUAInternal}
		}
		os.Exit(SearchMain(nil, os.Stdin, os.Stdout, os.Stderr))
	case "hang":
		fmt.Fprintf(os.Stderr, "time=x level=INFO msg=\"the search answered\" pid=%d\n", os.Getpid())
		time.Sleep(time.Hour)
	case "crash":
		panic("the search crashed")
	case "flood":
		block := bytes.Repeat([]byte{'x'}, 1<<20)
		for {
			if _, err := os.Stdout.Write(block); err != nil {
				os.Exit(1)
			}
		}
	case "nonsense":
		fmt.Print("\xff\xff\xff")
	case "other":
		data, _ := proto.Marshal(&agentv1.PatchScanReport{Engine: EngineApt})
		_, _ = os.Stdout.Write(data)
	}
	os.Exit(0)
}

func fakeSearch(t *testing.T, mode string) searchProcess {
	t.Helper()
	path, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	return searchProcess{path: path, args: []string{"-test.run=^$"}, env: []string{fakeSearchEnv + "=" + mode}}
}

type syncBuffer struct {
	mu sync.Mutex
	b  strings.Builder
}

func (s *syncBuffer) Write(p []byte) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.b.Write(p)
}

func TestASearchProcessReturnsItsReport(t *testing.T) {
	r := runSearch(context.Background(), fakeSearch(t, "ok"), slog.New(slog.DiscardHandler))
	if r.GetProblem() != "" || r.GetSource() != "windows_update" || len(r.GetUpdates()) != 1 || r.GetRequestId() != "" {
		t.Fatalf("report %+v", r)
	}
}

func TestASearchThatHangsIsGoneAfterTheLimit(t *testing.T) {
	var log syncBuffer
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	began := time.Now()
	r := runSearch(ctx, fakeSearch(t, "hang"), slog.New(slog.NewTextHandler(&log, nil)))
	if took := time.Since(began); took > 30*time.Second {
		t.Fatalf("ending it took %s", took)
	}
	if r.GetEngine() != EngineWindowsUpdate || r.GetProblem() != "" || len(r.GetUpdates()) != 0 {
		t.Fatalf("report %+v: the Manager adds the reason", r)
	}
	_, rest, found := strings.Cut(log.b.String(), "pid=")
	digits := rest[:max(strings.IndexFunc(rest, func(c rune) bool { return c < '0' || c > '9' }), 0)]
	pid, err := strconv.Atoi(digits)
	if !found || err != nil {
		t.Fatalf("no process id in %q", log.b.String())
	}
	if alive(uint32(pid)) {
		t.Fatal("the process still runs")
	}
	if !strings.Contains(log.b.String(), "ended before it reported; its last step") {
		t.Fatalf("the steps of the search are not in the log: %q", log.b.String())
	}
	// The next scan is not blocked by the one that hung.
	if next := runSearch(context.Background(), fakeSearch(t, "ok"), slog.New(slog.DiscardHandler)); len(next.GetUpdates()) != 1 {
		t.Fatalf("next report %+v", next)
	}
}

func alive(pid uint32) bool {
	process, err := windows.OpenProcess(windows.SYNCHRONIZE, false, pid)
	if err != nil {
		return false
	}
	defer windows.CloseHandle(process)
	event, err := windows.WaitForSingleObject(process, 0)
	return err == nil && event == uint32(windows.WAIT_TIMEOUT)
}

func TestAReportIsReturnedAlsoWhenClosingTheSessionHangs(t *testing.T) {
	var log syncBuffer
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	r := runSearch(ctx, fakeSearch(t, "close-hangs"), slog.New(slog.NewTextHandler(&log, nil)))
	if ctx.Err() != nil || r.GetProblem() != "" || len(r.GetUpdates()) != 1 {
		t.Fatalf("report %+v, context %v", r, ctx.Err())
	}
	if !strings.Contains(log.b.String(), "logged its steps") || !strings.Contains(log.b.String(), "the search answered") {
		t.Fatalf("log %q", log.b.String())
	}
}

func TestASearchThatEndedEarlyStillReportsItsFailure(t *testing.T) {
	r := runSearch(context.Background(), fakeSearch(t, "early"), slog.New(slog.DiscardHandler))
	if r.GetProblem() != problemWUAInternal || len(r.GetUpdates()) != 0 {
		t.Fatalf("report %+v", r)
	}
}

func TestTheLogOfASearchSaysWhereItStopped(t *testing.T) {
	cases := []struct {
		text  string
		ended bool
		want  string
	}{
		{"", true, `level=WARN msg="the Windows Update search was ended before it reported, and logged no step"`},
		{`level=INFO msg="the search answered"`, true, `level=WARN msg="the Windows Update search was ended before it reported; its last step`},
		{`level=WARN msg="COM could not be initialized"`, false, `level=WARN msg="the Windows Update search logged a problem"`},
		{`level=INFO msg="the search answered"`, false, `level=INFO msg="the Windows Update search logged its steps"`},
		{"", false, ""},
	}
	for _, c := range cases {
		var log strings.Builder
		logSearch(slog.New(slog.NewTextHandler(&log, nil)), []byte(c.text), c.ended)
		if c.want == "" && log.Len() != 0 || !strings.Contains(log.String(), c.want) {
			t.Fatalf("%q ended=%v: log %q", c.text, c.ended, log.String())
		}
	}
}

func TestABrokenSearchProcessIsAFailedScan(t *testing.T) {
	for _, mode := range []string{"crash", "flood", "nonsense", "other"} {
		t.Run(mode, func(t *testing.T) {
			r := runSearch(context.Background(), fakeSearch(t, mode), slog.New(slog.DiscardHandler))
			if r.GetEngine() != EngineWindowsUpdate || r.GetProblem() != problemWUAInternal || len(r.GetUpdates()) != 0 {
				t.Fatalf("report %+v", r)
			}
		})
	}
	missing := runSearch(context.Background(), searchProcess{path: `C:\does\not\exist.exe`}, slog.New(slog.DiscardHandler))
	if missing.GetProblem() != problemWUAInternal {
		t.Fatalf("report %+v", missing)
	}
}

func TestTheSearchCommandRefusesOtherArguments(t *testing.T) {
	if code := SearchMain([]string{"--install"}, strings.NewReader(""), io.Discard, io.Discard); code != 2 {
		t.Fatalf("exit code %d", code)
	}
}
