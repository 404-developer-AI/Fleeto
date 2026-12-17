package logging

import (
	"bytes"
	"log/slog"
	"os"
	"os/exec"
	"path/filepath"
	"runtime/debug"
	"strings"
	"testing"
)

// crashHelperEnv makes the test binary the process that crashes.
const crashHelperEnv = "FLEETO_TEST_CRASH_DIR"

func TestMain(m *testing.M) {
	if dir := os.Getenv(crashHelperEnv); dir != "" {
		CaptureCrashes(dir, AgentPrefix, Discard())
		done := make(chan struct{})
		// An unrecovered panic in a goroutine, as a service would meet it: the runtime ends the process.
		go func() { panic("fleeto test crash") }()
		<-done
	}
	os.Exit(m.Run())
}

func TestAFatalErrorIsWrittenToTheCrashFileAndReportedAtTheNextStart(t *testing.T) {
	dir := t.TempDir()
	// Registered after TempDir, so it runs first: the runtime lets go of the crash file before the directory is removed.
	t.Cleanup(func() { _ = debug.SetCrashOutput(nil, debug.CrashOptions{}) })
	cmd := exec.Command(os.Args[0], "-test.run=^$")
	cmd.Env = append(os.Environ(), crashHelperEnv+"="+dir)
	if err := cmd.Run(); err == nil {
		t.Fatal("the helper process did not crash")
	}
	data, err := os.ReadFile(CrashFile(dir, AgentPrefix))
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(data), "panic: fleeto test crash") || !strings.Contains(string(data), "goroutine") {
		t.Fatalf("the crash file holds no stack trace:\n%s", data)
	}

	var log bytes.Buffer
	CaptureCrashes(dir, AgentPrefix, slog.New(slog.NewTextHandler(&log, nil)))
	if !strings.Contains(log.String(), "the previous run ended with a fatal error") || !strings.Contains(log.String(), "fleeto test crash") {
		t.Fatalf("the next start did not report the crash:\n%s", log.String())
	}
	if kept, err := os.ReadFile(filepath.Join(dir, AgentPrefix+previousSuffix)); err != nil || !bytes.Equal(kept, data) {
		t.Fatalf("the report was not kept as the previous crash: %v", err)
	}

	// Reported once: a start after a clean run has nothing to say.
	log.Reset()
	CaptureCrashes(dir, AgentPrefix, slog.New(slog.NewTextHandler(&log, nil)))
	if strings.Contains(log.String(), "fatal error") {
		t.Fatalf("the crash was reported twice:\n%s", log.String())
	}
}

func TestACrashFileIsNoLogFileAndIsNeverPruned(t *testing.T) {
	if strings.HasSuffix(CrashFile("x", AgentPrefix), fileSuffix) || strings.HasSuffix(previousSuffix, fileSuffix) {
		t.Fatal("a crash file would be taken for a daily log file")
	}
}
