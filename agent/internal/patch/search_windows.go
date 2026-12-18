//go:build windows

package patch

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"os"
	"os/exec"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

const (
	// maxSearchLogBytes bounds what the agent keeps of the log of a search process.
	maxSearchLogBytes = 16 << 10
	// searchPipeWait is how long the pipes of a search process may stay open after it ended.
	searchPipeWait = 10 * time.Second
)

// searchProcess is how the search process is started.
type searchProcess struct {
	path string
	args []string
	env  []string
}

// Scan reads the missing updates with the Windows Update Agent, in a process of its own: a search cannot be stopped from inside, and one
// that hangs must never hold on to the agent. When ctx ends first, the process is ended and Scan returns a report without updates; it
// returns only once the process is gone, so a next scan never runs beside it.
func Scan(ctx context.Context, requestID string, opts ScanOptions, logger *slog.Logger) *agentv1.PatchScanReport {
	path, err := os.Executable()
	if err != nil {
		logger.Error("the path of the agent cannot be read, so Windows Update was not searched", "error", err)
		return &agentv1.PatchScanReport{Engine: EngineWindowsUpdate, Problem: problemWUAInternal, RequestId: requestID}
	}
	args := []string{SearchCommand}
	if opts.Drivers {
		args = append(args, searchDriversFlag)
	}
	report := runSearch(ctx, searchProcess{path: path, args: args}, logger)
	report.RequestId = requestID
	return report
}

// runSearch runs a search process and reads its report.
func runSearch(ctx context.Context, p searchProcess, logger *slog.Logger) *agentv1.PatchScanReport {
	failed := &agentv1.PatchScanReport{Engine: EngineWindowsUpdate, Problem: problemWUAInternal}
	job, err := newKillJob(0)
	if err != nil {
		logger.Error("the Windows Update search could not be started", "error", err)
		return failed
	}
	// Closing the job ends every process in it, also when the agent itself ends.
	defer windows.CloseHandle(job)

	ctx, cancel := context.WithCancelCause(ctx)
	defer cancel(nil)
	stdout := &boundedBuffer{limit: maxOutputBytes, full: func() { cancel(errSearchOutput) }}
	stderr := &boundedBuffer{limit: maxSearchLogBytes}
	cmd := exec.CommandContext(ctx, p.path, p.args...) // #nosec G204 -- the agent's own binary with fixed arguments.
	if p.env != nil {
		cmd.Env = append(os.Environ(), p.env...)
	}
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true, CreationFlags: windows.CREATE_NO_WINDOW | windows.BELOW_NORMAL_PRIORITY_CLASS}
	cmd.Stdout, cmd.Stderr = stdout, stderr
	cmd.WaitDelay = searchPipeWait
	// The search ends itself when this pipe closes, which covers the moment before it is in the job.
	stdin, err := cmd.StdinPipe()
	if err != nil {
		logger.Error("the Windows Update search could not be started", "error", err)
		return failed
	}
	defer stdin.Close()
	if err := cmd.Start(); err != nil {
		logger.Error("the Windows Update search could not be started", "error", err)
		return failed
	}
	if err := assignToJob(job, cmd.Process.Pid); err != nil && ctx.Err() == nil {
		logger.Warn("the Windows Update search is not in a job object; it still ends with the agent", "error", err)
	}
	err = cmd.Wait()
	logSearch(logger, bytes.TrimSpace(stderr.data), ctx.Err() != nil && !errors.Is(context.Cause(ctx), errSearchOutput))
	if ctx.Err() != nil {
		if errors.Is(context.Cause(ctx), errSearchOutput) {
			logger.Error("the Windows Update search wrote too much and was ended", "limitBytes", maxOutputBytes)
			return failed
		}
		return &agentv1.PatchScanReport{Engine: EngineWindowsUpdate}
	}
	if err != nil {
		logger.Error("the Windows Update search ended without a result", "error", err)
		return failed
	}
	var r agentv1.PatchScanReport
	if err := proto.Unmarshal(stdout.data, &r); err != nil || r.GetEngine() != EngineWindowsUpdate {
		logger.Error("the result of the Windows Update search is unreadable", "bytes", len(stdout.data), "error", err)
		return failed
	}
	// Only what a search finds; the Manager adds the rest and bounds every value.
	return &agentv1.PatchScanReport{Engine: EngineWindowsUpdate, Problem: r.GetProblem(), RestartRequired: r.GetRestartRequired(),
		Updates: r.GetUpdates(), Source: r.GetSource(), SourceServer: r.GetSourceServer(), Truncated: r.GetTruncated()}
}

var errSearchOutput = errors.New("the search wrote too much")

// logSearch writes the log of a search process to the agent log: its steps, so a search that never ended tells where it stopped.
func logSearch(logger *slog.Logger, text []byte, ended bool) {
	switch {
	case ended && len(text) == 0:
		logger.Warn("the Windows Update search was ended before it reported, and logged no step")
	case ended:
		logger.Warn("the Windows Update search was ended before it reported; its last step is the last line of its log", "log", string(text))
	case bytes.Contains(text, []byte("level=WARN")) || bytes.Contains(text, []byte("level=ERROR")):
		logger.Warn("the Windows Update search logged a problem", "log", string(text))
	case len(text) > 0:
		logger.Info("the Windows Update search logged its steps", "log", string(text))
	}
}

// searchFunc is the search of the search process; a test replaces it.
var searchFunc = searchWUA

// SearchMain is the search process: it searches once, writes the report to stdout and ends. It ends at once when stdin closes, because
// the agent that started it is gone, and right after the report is written, without waiting until the session of the Windows Update
// Agent is closed (searchWUA).
func SearchMain(args []string, stdin io.Reader, stdout, stderr io.Writer) int {
	drivers := false
	for _, arg := range args {
		if arg != searchDriversFlag {
			fmt.Fprintf(stderr, "unknown argument %q\n", arg)
			return 2
		}
		drivers = true
	}
	go func() {
		_, _ = io.Copy(io.Discard, stdin)
		os.Exit(1)
	}()
	write := func(report *agentv1.PatchScanReport) int {
		Finalize(report)
		data, err := proto.Marshal(report)
		if err == nil {
			_, err = stdout.Write(data)
		}
		if err != nil {
			fmt.Fprintln(stderr, err)
			return 1
		}
		return 0
	}
	logger := slog.New(slog.NewTextHandler(stderr, &slog.HandlerOptions{Level: slog.LevelInfo}))
	// Only when the search ended before its report was ready (a panic) does searchFunc return without calling done.
	return write(searchFunc(drivers, logger, func(report *agentv1.PatchScanReport) { os.Exit(write(report)) }))
}

// newKillJob makes a job object that ends its processes when its handle closes, with extra limit flags.
func newKillJob(flags uint32) (windows.Handle, error) {
	job, err := windows.CreateJobObject(nil, nil)
	if err != nil {
		return 0, fmt.Errorf("create a job object: %w", err)
	}
	info := windows.JOBOBJECT_EXTENDED_LIMIT_INFORMATION{
		BasicLimitInformation: windows.JOBOBJECT_BASIC_LIMIT_INFORMATION{LimitFlags: windows.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | flags},
	}
	if _, err := windows.SetInformationJobObject(job, windows.JobObjectExtendedLimitInformation, uintptr(unsafe.Pointer(&info)),
		uint32(unsafe.Sizeof(info))); err != nil {
		_ = windows.CloseHandle(job)
		return 0, fmt.Errorf("configure the job object: %w", err)
	}
	return job, nil
}

func assignToJob(job windows.Handle, pid int) error {
	process, err := windows.OpenProcess(windows.PROCESS_SET_QUOTA|windows.PROCESS_TERMINATE, false, uint32(pid))
	if err != nil {
		return err
	}
	defer windows.CloseHandle(process)
	return windows.AssignProcessToJobObject(job, process)
}

// boundedBuffer keeps the first limit bytes and calls full once when more comes; the rest is dropped.
type boundedBuffer struct {
	data  []byte
	limit int
	full  func()
}

func (b *boundedBuffer) Write(p []byte) (int, error) {
	n := len(p)
	if room := b.limit - len(b.data); n > room {
		p = p[:room]
		if b.full != nil {
			b.full()
			b.full = nil
		}
	}
	b.data = append(b.data, p...)
	return n, nil
}
