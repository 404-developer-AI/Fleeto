package logging

import (
	"errors"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"runtime/debug"
	"strings"
)

// A fatal error of the Go runtime (an unrecovered panic, a concurrent map write) is written to stderr, which a Windows service does
// not have: without this the cause of a crash is lost (WS-BCK-00, 2026-12-17). CaptureCrashes sends it to a file next to the log
// instead, and the next start reports it in the log.

const (
	crashSuffix    = "crash.txt"
	previousSuffix = "crash-previous.txt"
	// maxCrashReport is how much of a crash report the next start copies into the log; the file keeps all of it.
	maxCrashReport = 32 << 10
)

// CrashFile is the file a fatal error of the process with this log prefix is written to.
func CrashFile(dir, prefix string) string { return filepath.Join(dir, prefix+crashSuffix) }

// AgentPrefix names the log files of the agent: fleeto-agent-YYYYMMDD.log.
const AgentPrefix = filePrefix

// CaptureCrashes reports a crash of the previous run in the log, keeps that report as <prefix>crash-previous.txt and sends a fatal
// error of this run to <prefix>crash.txt. It never fails the caller: without it the process works as before.
func CaptureCrashes(dir, prefix string, logger *slog.Logger) {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		logger.Warn("fatal errors cannot be recorded: the log directory cannot be created", "error", err)
		return
	}
	path := CrashFile(dir, prefix)
	reportPrevious(path, filepath.Join(dir, prefix+previousSuffix), logger)
	f, err := os.OpenFile(path, os.O_CREATE|os.O_TRUNC|os.O_WRONLY, 0o600)
	if err != nil {
		logger.Warn("fatal errors cannot be recorded", "file", path, "error", err)
		return
	}
	// The runtime keeps its own duplicate of the file, so this one is closed.
	defer f.Close()
	if err := debug.SetCrashOutput(f, debug.CrashOptions{}); err != nil {
		logger.Warn("fatal errors cannot be recorded", "file", path, "error", err)
	}
}

// reportPrevious logs a non-empty crash file of the previous run and moves it aside, so it is reported once.
func reportPrevious(path, previous string, logger *slog.Logger) {
	f, err := os.Open(path)
	if err != nil {
		if !errors.Is(err, os.ErrNotExist) {
			logger.Warn("the fatal error of the previous run cannot be read", "file", path, "error", err)
		}
		return
	}
	data, err := io.ReadAll(io.LimitReader(f, maxCrashReport+1))
	_ = f.Close()
	if err != nil {
		logger.Warn("the fatal error of the previous run cannot be read", "file", path, "error", err)
		return
	}
	report := strings.TrimSpace(string(data))
	if report == "" {
		return
	}
	truncated := len(data) > maxCrashReport
	if truncated {
		report = report[:maxCrashReport]
	}
	logger.Error("the previous run ended with a fatal error", "file", previous, "truncated", truncated, "report", report)
	_ = os.Remove(previous)
	if err := os.Rename(path, previous); err != nil {
		logger.Warn("the report of the fatal error cannot be kept", "file", previous, "error", err)
	}
}
