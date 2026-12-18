//go:build windows

package patch

import (
	"bytes"
	"context"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"os"
	"os/exec"
	"syscall"
	"time"

	"golang.org/x/sys/windows"
	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// An installation runs in a process of its own (PATCHING.md section 21): the Windows Update Agent loads the installers of other products,
// and on Hercules and WS-BCK-00 the agent ended without a trace right after an installation, before its result was stored. The agent
// hands the job over on the standard input of the process and reads frames from its standard output: the output of the job while it
// runs, then the result. The agent never ends a process that installs.

const (
	problemInstallNotStarted = "The installation could not be started, so nothing was installed; the agent log has the details."
	problemInstallLost       = "The installation process ended before it reported a result. The next scan shows what was installed; the agent " +
		"log has what the process said."

	// The kinds of frames the installation process writes.
	frameTool   = 't'
	frameLines  = 'l'
	frameResult = 'r'

	// maxFrameBytes bounds one frame, maxInstallRequestBytes the job handed over.
	maxFrameBytes          = 1 << 20
	maxInstallRequestBytes = 16 << 20
	// maxInstallLogBytes bounds what the agent keeps of the log of an installation process, the trace of a crash included.
	maxInstallLogBytes = 32 << 10
)

// installExitWait is how long an installation process may take to end after it reported its result; a test shortens it.
var installExitWait = 10 * time.Second

// installRequest is what the agent hands to the installation process.
type installRequest struct {
	// Job is a PatchInstallJob the agent already verified.
	Job     []byte         `json:"job"`
	Options InstallOptions `json:"options"`
}

// Install installs updates with the Windows Update Agent in a process of its own. The caller holds the installation guard and stopped a
// running scan. It returns when the installation ended and is never stopped: ctx only keeps an installation from starting after the agent
// stops. The tool's own output goes to tool, the "fleeto-patch:" lines to lines.
func Install(ctx context.Context, job *agentv1.PatchInstallJob, opts InstallOptions, tool, lines io.Writer, logger *slog.Logger) InstallResult {
	path, err := os.Executable()
	if err != nil {
		logger.Error("the path of the agent cannot be read, so no update was installed", "error", err)
		return failAll(newInstallOutput(tool, lines), job, problemInstallNotStarted)
	}
	return runInstallProcess(ctx, searchProcess{path: path, args: []string{InstallCommand}}, job, opts, tool, lines, logger)
}

// runInstallProcess starts an installation process and follows it until it ended.
func runInstallProcess(ctx context.Context, p searchProcess, job *agentv1.PatchInstallJob, opts InstallOptions, tool, lines io.Writer,
	logger *slog.Logger) InstallResult {
	notStarted := func(err error) InstallResult {
		logger.Error("the Windows Update installation could not be started", "error", err)
		return failAll(newInstallOutput(tool, lines), job, problemInstallNotStarted)
	}
	data, err := proto.Marshal(job)
	if err != nil {
		return notStarted(err)
	}
	request, err := json.Marshal(installRequest{Job: data, Options: opts})
	if err != nil {
		return notStarted(err)
	}
	// The process ends with the agent, as an installation inside the agent did, so it never holds the binary during an agent update.
	// What it started itself, an installer for example, is left alone.
	killJob, err := newKillJob(windows.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK)
	if err != nil {
		return notStarted(err)
	}
	defer windows.CloseHandle(killJob)

	stderr := &boundedBuffer{limit: maxInstallLogBytes}
	cmd := exec.Command(p.path, p.args...) // #nosec G204 -- the agent's own binary with a fixed argument.
	if p.env != nil {
		cmd.Env = append(os.Environ(), p.env...)
	}
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true, CreationFlags: windows.CREATE_NO_WINDOW}
	cmd.Stderr = stderr
	cmd.WaitDelay = searchPipeWait
	stdin, err := cmd.StdinPipe()
	if err != nil {
		return notStarted(err)
	}
	defer stdin.Close()
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return notStarted(err)
	}
	if err := cmd.Start(); err != nil {
		return notStarted(err)
	}
	if err := assignToJob(killJob, cmd.Process.Pid); err != nil {
		logger.Warn("the Windows Update installation is not in a job object", "error", err)
	}
	if err := writeFrame(stdin, frameResult, request); err != nil {
		logger.Warn("the job could not be handed to the installation process", "error", err)
	}
	// A closed input tells the process that the agent stops: it then starts no installation, and finishes one that runs.
	stop := context.AfterFunc(ctx, func() { _ = stdin.Close() })
	defer stop()

	result, readErr := readInstall(stdout, tool, lines)
	if readErr != nil {
		// Never ended here: it may still be installing. Its pipe is kept empty, so it never waits for the agent.
		_, _ = io.Copy(io.Discard, stdout)
	} else {
		// The installation ended. A process that hangs while it closes must not keep the binary and the installation guard.
		timer := time.AfterFunc(installExitWait, func() { _ = cmd.Process.Kill() })
		defer timer.Stop()
	}
	waitErr := cmd.Wait()
	logInstall(logger, bytes.TrimSpace(stderr.data), readErr, waitErr)
	if readErr != nil {
		newInstallOutput(tool, lines).say("%s", problemInstallLost)
		return InstallResult{ExitCode: 1, Error: problemInstallLost, Progress: opts.Progress}
	}
	return result
}

// readInstall copies the output of an installation process until its result.
func readInstall(r io.Reader, tool, lines io.Writer) (InstallResult, error) {
	for {
		kind, data, err := readFrame(r, maxFrameBytes)
		if err != nil {
			return InstallResult{}, err
		}
		switch kind {
		case frameTool:
			_, _ = tool.Write(data)
		case frameLines:
			_, _ = lines.Write(data)
		case frameResult:
			var result InstallResult
			if err := json.Unmarshal(data, &result); err != nil {
				return InstallResult{}, fmt.Errorf("the result is unreadable: %w", err)
			}
			return result, nil
		default:
			return InstallResult{}, fmt.Errorf("unknown output %q", kind)
		}
	}
}

// logInstall writes what an installation process logged to the agent log, the trace of a crash included.
func logInstall(logger *slog.Logger, text []byte, readErr, waitErr error) {
	switch {
	case readErr != nil:
		logger.Error("the Windows Update installation ended without a result", "error", readErr, "exit", waitErr, "log", string(text))
	case waitErr != nil:
		logger.Warn("the Windows Update installation reported its result and did not end normally", "exit", waitErr, "log", string(text))
	case len(text) > 0:
		logger.Warn("the Windows Update installation logged a problem", "log", string(text))
	}
}

// A frame is its kind (one byte), the length of its data (four bytes, big endian) and the data.
func writeFrame(w io.Writer, kind byte, data []byte) error {
	header := [5]byte{kind}
	binary.BigEndian.PutUint32(header[1:], uint32(len(data)))
	_, err := w.Write(append(header[:], data...))
	return err
}

func readFrame(r io.Reader, limit uint32) (byte, []byte, error) {
	var header [5]byte
	if _, err := io.ReadFull(r, header[:]); err != nil {
		return 0, nil, err
	}
	size := binary.BigEndian.Uint32(header[1:])
	if size > limit {
		return 0, nil, fmt.Errorf("a frame of %d bytes is over the limit", size)
	}
	data := make([]byte, size)
	if _, err := io.ReadFull(r, data); err != nil {
		return 0, nil, err
	}
	return header[0], data, nil
}

// frameWriter writes output as frames of one kind. installOutput writes one text at a time, so frames never mix.
type frameWriter struct {
	w    io.Writer
	kind byte
}

func (f frameWriter) Write(p []byte) (int, error) {
	for rest := p; len(rest) > 0; {
		n := min(len(rest), maxFrameBytes)
		if err := writeFrame(f.w, f.kind, rest[:n]); err != nil {
			return len(p) - len(rest), err
		}
		rest = rest[n:]
	}
	return len(p), nil
}

// installFunc is the installation of the installation process; a test replaces it.
var installFunc = installHere

// InstallMain is the installation process: it reads one job, installs and writes the output and the result. It ends right after the result
// is written, without closing the session of the Windows Update Agent first: what the installers left in the process may end it there.
func InstallMain(args []string, stdin io.Reader, stdout, stderr io.Writer) int {
	if len(args) > 0 {
		fmt.Fprintf(stderr, "unknown argument %q\n", args[0])
		return 2
	}
	_, data, err := readFrame(stdin, maxInstallRequestBytes)
	var request installRequest
	if err == nil {
		err = json.Unmarshal(data, &request)
	}
	job := &agentv1.PatchInstallJob{}
	if err == nil {
		err = proto.Unmarshal(request.Job, job)
	}
	if err == nil && len(request.Job) == 0 {
		err = errors.New("no job")
	}
	if err != nil {
		fmt.Fprintln(stderr, "the job is unreadable:", err)
		return 2
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	go func() {
		_, _ = io.Copy(io.Discard, stdin)
		cancel()
	}()
	write := func(result InstallResult) int {
		data, err := json.Marshal(result)
		if err == nil {
			err = writeFrame(stdout, frameResult, data)
		}
		if err != nil {
			fmt.Fprintln(stderr, err)
			return 1
		}
		return 0
	}
	logger := slog.New(slog.NewTextHandler(stderr, &slog.HandlerOptions{Level: slog.LevelInfo}))
	// Only when the installation ended before its result was ready (a panic) does installFunc return without calling done.
	return write(installFunc(ctx, job, request.Options, frameWriter{stdout, frameTool}, frameWriter{stdout, frameLines}, logger,
		func(result InstallResult) { os.Exit(write(result)) }))
}
