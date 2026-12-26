package jobs

import (
	"crypto/sha256"
	"encoding"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf8"

	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/patch"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/restartnotice"
	"github.com/404-developer-AI/Fleeto/agent/internal/safego"
)

// A patch installation job (0.9.0 step 3, PATCHING.md section 5) installs updates with the tools of the operating system
// (internal/patch). The jobs package bounds it with the signed timeout and never stops the package manager: at the timeout the job
// is answered and its slot freed, while the installation runs on behind the guard of the patch package, which refuses another
// installation until it ended; a scan follows every installation. A restart the updates need is the restart of restart.go with
// the notice of the job, and the job completes after the endpoint started again.

const (
	errPatchTimedOut    = "The package manager was still working; the next scan shows what was installed."
	errPatchRunning     = "An earlier installation is still running; the next scan shows what it installed. Start this one again after it ended."
	errPatchInterrupted = "The agent stopped while updates were being installed. The job is not run again; the next scan shows what " +
		"was installed."
	errPatchEndpointRestarted = "The endpoint shut down or restarted while updates were being installed. This job is not run again; the next " +
		"scan shows what was installed."
	errPatchInternal       = "The installation failed inside the agent; the agent log has the details."
	errPatchRestartPending = "The endpoint waits for its restart after earlier updates; start this one again after the restart."

	// MaxNoticeSeconds is the longest notice before a restart for updates.
	MaxNoticeSeconds = patch.MaxRestartNotice
	// maxNoticeLen bounds the restart notice shown to a signed-in user.
	maxNoticeLen = 500
	// patchRestartGrace is how long after the notice the agent waits for the restart before it cancels it.
	patchRestartGrace = 30 * time.Minute
	// lineReserve is the part of the output limit kept for the lines of the agent, so the output of the package manager cannot cut
	// the lines the server reads.
	lineReserve = 1 << 20
	// repeatMargin is the time a job needs left to search again: less, and the pass would only make a job that succeeded time out.
	repeatMargin = 10 * time.Minute
	// bootFile keeps the boot time of the endpoint when an installation started, interruptedFile what it wrote until it was interrupted
	// (PATCHING.md section 20).
	bootFile        = "boot"
	interruptedFile = "interrupted.json"
	// scanAfterAckFile asks for a scan once the server knows that the endpoint went down during the installation.
	scanAfterAckFile = "scan-after-ack"
)

var (
	// stopGrace is how long an installation that failed waits for the agent to be stopped, before its failure is believed: when the
	// endpoint shuts down, the package manager often fails a moment before the agent gets its stop.
	stopGrace = 5 * time.Second
	// shutdownGrace is the same wait when Windows said that it shuts down. After it the shutdown was cancelled.
	shutdownGrace = 10 * time.Minute
)

// The patch package and the operating system are reached through these variables, so a test installs nothing.
var (
	patchInstall        = patch.Install
	beginPatchInstall   = patch.BeginInstall
	patchEngine         = patch.InstallEngine
	requestRestartAfter = osRequestRestartAfter
)

// patchRestart is what a patch job that restarts the endpoint keeps next to its restart record, to complete after the start.
type patchRestart struct {
	ExitCode  int32       `json:"exitCode"`
	Error     string      `json:"error,omitempty"`
	Truncated bool        `json:"truncated,omitempty"`
	Stdout    streamState `json:"stdout"`
	// Progress is set when the job searches again after the restart (PATCHING.md section 18.1).
	Progress *patch.Progress `json:"progress,omitempty"`
}

// newPatchRestart is what a job keeps over the restart its updates need.
func newPatchRestart(job *agentv1.PatchInstallJob, result patch.InstallResult, truncated bool, stdout streamState) *patchRestart {
	p := &patchRestart{ExitCode: result.ExitCode, Error: result.Error, Truncated: truncated, Stdout: stdout}
	if patch.SearchesAgain(job, result.Progress) {
		p.Progress = &result.Progress
	}
	return p
}

// streamState is a stream writer at a moment: its next chunk, its bytes and the state of its hash.
type streamState struct {
	Sequence uint64 `json:"sequence"`
	Bytes    uint64 `json:"bytes"`
	Hash     []byte `json:"hash"`
}

func (w *streamWriter) state() (streamState, error) {
	w.mu.Lock()
	defer w.mu.Unlock()
	marshaler, ok := w.hash.(encoding.BinaryMarshaler)
	if !ok {
		return streamState{}, errors.New("the hash of the output cannot be stored")
	}
	data, err := marshaler.MarshalBinary()
	if err != nil {
		return streamState{}, err
	}
	return streamState{Sequence: w.sequence, Bytes: w.bytes, Hash: data}, nil
}

// resumeStream continues the stdout of a job after the agent started again, from a stored state.
func (m *Manager) resumeStream(id string, s streamState) (*streamWriter, error) {
	h := sha256.New()
	unmarshaler, ok := h.(encoding.BinaryUnmarshaler)
	if !ok {
		return nil, errors.New("the hash of the output cannot be restored")
	}
	if err := unmarshaler.UnmarshalBinary(s.Hash); err != nil {
		return nil, err
	}
	return &streamWriter{m: m, id: id, stream: agentv1.JobStream_JOB_STREAM_STDOUT, budget: &outputBudget{remaining: lineReserve},
		sequence: s.Sequence, bytes: s.Bytes, hash: h}, nil
}

// patchOutput is the stdout of a patch job: the package manager's own output within the limit minus a reserve, the lines of the
// agent within the reserve. Closed at the timeout, it drops what the installation still writes.
type patchOutput struct {
	mu       sync.Mutex
	w        *streamWriter
	closed   bool
	toolLeft int64
	toolCut  bool
}

type writerFunc func([]byte) (int, error)

func (f writerFunc) Write(p []byte) (int, error) { return f(p) }

func (o *patchOutput) tool() io.Writer {
	return writerFunc(func(p []byte) (int, error) {
		o.mu.Lock()
		defer o.mu.Unlock()
		if o.closed {
			return len(p), nil
		}
		allowed := int(min(int64(len(p)), max(o.toolLeft, 0)))
		o.toolLeft -= int64(allowed)
		if allowed < len(p) && !o.toolCut {
			o.toolCut = true
			_, _ = o.w.Write(p[:allowed])
			_, _ = o.w.Write([]byte("\n[The output of the package manager was cut here: it reached the output limit of the job.]\n"))
			return len(p), nil
		}
		_, _ = o.w.Write(p[:allowed])
		return len(p), nil
	})
}

func (o *patchOutput) lines() io.Writer {
	return writerFunc(func(p []byte) (int, error) {
		o.mu.Lock()
		defer o.mu.Unlock()
		if !o.closed {
			_, _ = o.w.Write(p)
		}
		return len(p), nil
	})
}

func (o *patchOutput) close() {
	o.mu.Lock()
	o.closed = true
	o.mu.Unlock()
}

func (o *patchOutput) truncated() bool {
	o.mu.Lock()
	defer o.mu.Unlock()
	return o.toolCut
}

// beforePatchInstall stops a running scan; it never fails the caller.
func (m *Manager) beforePatchInstall() {
	if m.opts.BeforePatchInstall == nil {
		return
	}
	_ = safego.Call(m.opts.Logger, "stop the scan before a patch installation", func() error {
		m.opts.BeforePatchInstall()
		return nil
	})
}

// afterPatchInstall asks for a scan; it never fails the caller.
func (m *Manager) afterPatchInstall() {
	if m.opts.AfterPatchInstall == nil {
		return
	}
	_ = safego.Call(m.opts.Logger, "scan after a patch installation", func() error {
		m.opts.AfterPatchInstall()
		return nil
	})
}

// runPatchInstall runs one verified patch installation job and stores its completion.
func (m *Manager) runPatchInstall(id string, payload *agentv1.JobPayload) {
	if m.pendingRestarts.Load() > 0 {
		m.opts.Logger.Warn("refused a patch installation: the restart for earlier updates still waits", "jobId", id)
		m.complete(id, &agentv1.JobCompletion{Result: agentv1.JobResult_JOB_RESULT_REFUSED, Error: errPatchRestartPending})
		return
	}
	release, ok := beginPatchInstall()
	if !ok {
		m.opts.Logger.Warn("refused a patch installation: an earlier one still runs", "jobId", id)
		m.complete(id, &agentv1.JobCompletion{Result: agentv1.JobResult_JOB_RESULT_REFUSED, Error: errPatchRunning})
		return
	}
	dir := m.dir(id)
	started := m.opts.Now().UTC()
	if err := platform.WriteFileAtomic(filepath.Join(dir, startedFile), []byte(started.Format(time.RFC3339Nano)), m.opts.Access); err != nil {
		release()
		m.complete(id, &agentv1.JobCompletion{Result: agentv1.JobResult_JOB_RESULT_FAILED_TO_START, Error: "could not record the start: " + err.Error()})
		return
	}
	m.recordBoot(id)
	m.signal()

	limit := OutputLimit(payload)
	budget := &outputBudget{remaining: limit}
	stdout := &streamWriter{m: m, id: id, stream: agentv1.JobStream_JOB_STREAM_STDOUT, budget: budget, hash: sha256.New()}
	out := &patchOutput{w: stdout, toolLeft: limit - min(limit/2, lineReserve)}
	m.installPatches(id, payload, release, started.Add(Timeout(payload)), out, stdout, budget, nil)
}

// installPatches runs the passes of an installation job until deadline and completes the job or restarts the endpoint. earlier is what a
// job that continues after its restart already did, nil for a new one. It owns release, the installation guard.
func (m *Manager) installPatches(id string, payload *agentv1.JobPayload, release func(), deadline time.Time, out *patchOutput,
	stdout *streamWriter, budget *outputBudget, earlier *patchRestart) {
	job := payload.GetPatchInstall()
	timeout := max(deadline.Sub(m.opts.Now()), 0)
	logger := m.opts.Logger
	logger.Info("patch installation started", "jobId", id, "scope", job.GetScope().String(), "updates", len(job.GetUpdates()),
		"restart", job.GetRestart().String(), "timeout", timeout.String(), "initiatedBy", payload.GetInitiatedBy())

	installOpts := patch.InstallOptions{JobID: id, Drivers: m.opts.PatchIncludeDrivers(), OutputDir: m.dir(id), Deadline: deadline.Add(-repeatMargin)}
	if earlier != nil {
		installOpts.Progress = *earlier.Progress
	}
	done := make(chan patch.InstallResult, 1)
	// Not part of the manager's wait group: the installation may outlive the job and the agent's Close, and is never stopped.
	go func() {
		result := patch.InstallResult{ExitCode: 1, Error: errPatchInternal}
		defer func() {
			release()
			logger.Info("patch installation ended", "jobId", id, "exitCode", result.ExitCode, "installed", result.Installed,
				"restartRequired", result.RestartRequired)
			m.afterPatchInstall()
			done <- result
		}()
		defer safego.Recover(logger, "patch installation "+id)
		m.beforePatchInstall()
		result = patchInstall(m.ctx, job, installOpts, out.tool(), out.lines(), logger)
	}()

	flushDone := make(chan struct{})
	go func() {
		ticker := time.NewTicker(m.opts.FlushInterval)
		defer ticker.Stop()
		for {
			select {
			case <-ticker.C:
				stdout.flushPartial()
			case <-flushDone:
				return
			}
		}
	}()
	timer := time.NewTimer(timeout)
	defer timer.Stop()
	var result patch.InstallResult
	select {
	case result = <-done:
		if result.ExitCode != 0 && m.stopsWithin(id, result.ShuttingDown) {
			m.leaveInterrupted(id, out, stdout, budget, flushDone, earlier)
			return
		}
		close(flushDone)
	case <-timer.C:
		m.endPatchEarly(id, out, stdout, budget, flushDone, agentv1.JobResult_JOB_RESULT_TIMED_OUT, errPatchTimedOut)
		logger.Warn("a patch installation reached its timeout; the package manager is left to finish", "jobId", id, "timeout", timeout.String())
		return
	case <-m.ctx.Done():
		m.leaveInterrupted(id, out, stdout, budget, flushDone, earlier)
		return
	}
	stdout.flushPartial()
	if earlier != nil {
		result.ExitCode = max(result.ExitCode, earlier.ExitCode)
		if earlier.Error != "" {
			result.Error = earlier.Error
		}
	}
	m.finishPatchInstall(id, payload, result, stdout, earlier != nil, func() bool {
		return budget.truncated() || out.truncated() || (earlier != nil && earlier.Truncated)
	})
}

// recordBoot keeps the boot time next to a running installation, so the next start knows whether the endpoint itself went down.
// Without it an interruption counts as a stop of the agent only.
func (m *Manager) recordBoot(id string) {
	path := filepath.Join(m.dir(id), bootFile)
	boot, err := readBootTime()
	if err == nil {
		err = platform.WriteFileAtomic(path, []byte(boot.UTC().Format(time.RFC3339Nano)), m.opts.Access)
	}
	if err != nil {
		_ = os.Remove(path)
		m.opts.Logger.Warn("the boot time could not be kept with a patch installation", "jobId", id, "error", err)
	}
}

// restartedSince reports whether the endpoint started again after an installation began.
func (m *Manager) restartedSince(id string) bool {
	data, err := os.ReadFile(filepath.Join(m.dir(id), bootFile))
	if err != nil {
		return false
	}
	before, err := time.Parse(time.RFC3339Nano, strings.TrimSpace(string(data)))
	if err != nil {
		return false
	}
	boot, err := readBootTime()
	return err == nil && boot.After(before.Add(bootTolerance))
}

// stopsWithin waits whether the agent is stopped right after an installation failed, which means that the failure was the shutdown.
func (m *Manager) stopsWithin(id string, shuttingDown bool) bool {
	grace := stopGrace
	if shuttingDown {
		grace = shutdownGrace
		m.opts.Logger.Warn("updates were not installed because the endpoint shuts down; the job is answered after the next start", "jobId", id)
	}
	timer := time.NewTimer(grace)
	defer timer.Stop()
	select {
	case <-m.ctx.Done():
		return true
	case <-timer.C:
		return false
	}
}

// interruptedPatch is what an installation wrote until the agent stopped.
type interruptedPatch struct {
	Truncated bool        `json:"truncated,omitempty"`
	Stdout    streamState `json:"stdout"`
}

// leaveInterrupted keeps an installation open when the agent stops: only the next start knows whether the endpoint went down as well.
func (m *Manager) leaveInterrupted(id string, out *patchOutput, stdout *streamWriter, budget *outputBudget, flushDone chan struct{},
	earlier *patchRestart) {
	out.close()
	close(flushDone)
	stdout.flushPartial()
	state, err := stdout.state()
	if err == nil {
		data, _ := json.Marshal(interruptedPatch{Truncated: budget.truncated() || out.truncated() || (earlier != nil && earlier.Truncated), Stdout: state})
		err = platform.WriteFileAtomic(filepath.Join(m.dir(id), interruptedFile), data, m.opts.Access)
	}
	if err != nil {
		m.opts.Logger.Warn("the output of an interrupted patch installation could not be kept", "jobId", id, "error", err)
	}
}

// completeInterruptedPatch answers an installation that ran when the agent stopped, and says whether the endpoint went down.
func (m *Manager) completeInterruptedPatch(id string) {
	interruption, message := agentv1.JobInterruption_JOB_INTERRUPTION_AGENT_STOPPED, errPatchInterrupted
	if m.restartedSince(id) {
		interruption, message = agentv1.JobInterruption_JOB_INTERRUPTION_ENDPOINT_RESTARTED, errPatchEndpointRestarted
	}
	completion := &agentv1.JobCompletion{}
	var kept interruptedPatch
	// After a power cut nothing was kept: the output that reached the disk is sent, without a summary.
	if data, err := os.ReadFile(filepath.Join(m.dir(id), interruptedFile)); err == nil && json.Unmarshal(data, &kept) == nil {
		completion = m.patchCompletion(id, &patchRestart{Truncated: kept.Truncated, Stdout: kept.Stdout},
			agentv1.JobResult_JOB_RESULT_INTERRUPTED, message, "")
	}
	completion.Result, completion.Error, completion.Interruption = agentv1.JobResult_JOB_RESULT_INTERRUPTED, message, interruption
	if interruption == agentv1.JobInterruption_JOB_INTERRUPTION_ENDPOINT_RESTARTED {
		if err := platform.WriteFileAtomic(filepath.Join(m.dir(id), scanAfterAckFile), nil, m.opts.Access); err == nil {
			m.complete(id, completion)
			return
		}
	}
	m.complete(id, completion)
	m.afterPatchInstall()
}

// continuePatchInstall searches again after the restart a job's updates needed, because some updates only apply then. It returns false
// when the job is done instead: no pass is left, its time is up, or the stored job no longer verifies against the pinned key and the
// applied configuration (its expiry is judged at its start, which was in time).
func (m *Manager) continuePatchInstall(id string, p *patchRestart, line string) bool {
	if p.Progress == nil {
		return false
	}
	dir := m.dir(id)
	data, err := os.ReadFile(filepath.Join(dir, startedFile))
	if err != nil {
		return false
	}
	started, err := time.Parse(time.RFC3339Nano, strings.TrimSpace(string(data)))
	if err != nil {
		return false
	}
	var sj agentv1.SignedJob
	if data, err = os.ReadFile(filepath.Join(dir, jobFile)); err != nil || proto.Unmarshal(data, &sj) != nil {
		return false
	}
	payload, err := VerifyApplied(&sj, m.opts.Trust(), m.applied(), started)
	if err != nil {
		m.opts.Logger.Warn("a patch job does not search again after its restart", "jobId", id, "reason", err)
		return false
	}
	deadline := started.Add(Timeout(payload))
	if payload.GetType() != agentv1.JobType_JOB_TYPE_PATCH_INSTALL || !patch.SearchesAgain(payload.GetPatchInstall(), *p.Progress) ||
		!m.opts.Now().Before(deadline.Add(-repeatMargin)) {
		return false
	}
	stdout, err := m.resumeStream(id, p.Stdout)
	if err != nil {
		return false
	}
	release, ok := beginPatchInstall()
	if !ok {
		return false
	}
	// From here the job is a running installation again: when the agent stops now it is reported as interrupted, never run twice.
	if err := os.Remove(filepath.Join(dir, restartFile)); err != nil {
		release()
		m.opts.Logger.Warn("a patch job does not search again after its restart", "jobId", id, "error", err)
		return false
	}
	// The restart it continues after is its own; only a later one interrupts it.
	m.recordBoot(id)
	_, _ = stdout.Write([]byte(line))
	out := &patchOutput{w: stdout, toolLeft: lineReserve / 2}
	m.wg.Add(1)
	safego.Go(m.opts.Logger, "job "+id, func() {
		defer m.wg.Done()
		select {
		case m.sem <- struct{}{}:
		case <-m.ctx.Done():
			release()
			return
		}
		defer func() { <-m.sem }()
		m.installPatches(id, payload, release, deadline, out, stdout, stdout.budget, p)
	})
	return true
}

// endPatchEarly answers a job whose installation still runs: its output ends here, the installation goes on.
func (m *Manager) endPatchEarly(id string, out *patchOutput, stdout *streamWriter, budget *outputBudget, flushDone chan struct{},
	result agentv1.JobResult, message string) {
	out.close()
	close(flushDone)
	stdout.flushPartial()
	completion := &agentv1.JobCompletion{Result: result, Error: message, Stdout: stdout.summary(),
		OutputTruncated: budget.truncated() || out.truncated()}
	m.complete(id, completion)
}

// isProxmoxHost reports whether this endpoint is a Proxmox VE host, by a program of its package pve-manager. A variable for tests.
var isProxmoxHost = func() bool {
	if runtime.GOOS != "linux" {
		return false
	}
	_, err := os.Lstat("/usr/bin/pveproxy")
	return err == nil
}

// finishPatchInstall writes the restart line and completes the job, or restarts the endpoint first. restarted: the job restarted the
// endpoint already and needs no other restart, so its last restart line stays what is true.
func (m *Manager) finishPatchInstall(id string, payload *agentv1.JobPayload, result patch.InstallResult, stdout *streamWriter, restarted bool,
	truncated func() bool) {
	job := payload.GetPatchInstall()
	switch {
	case !result.RestartRequired && restarted:
	case !result.RestartRequired:
		_, _ = stdout.Write([]byte(patch.RestartLine(patch.RestartNotRequired)))
	case job.GetRestart() != agentv1.PatchRestart_PATCH_RESTART_IF_REQUIRED || result.Installed == 0 || (job.GetRound() && isProxmoxHost()):
		// Never, a round on a Proxmox VE host (whatever the server takes the endpoint for: the cluster could lose its quorum), or nothing was installed by this job: the restart is left to a technician or a later round.
		_, _ = stdout.Write([]byte(patch.RestartLine(patch.RestartRequired)))
	default:
		restarting, reason := m.restartAfterPatch(id, payload, result, stdout, truncated)
		if restarting {
			return
		}
		// Both matter: why an update failed, and why the endpoint was not restarted for the others.
		result.Error = strings.TrimSpace(result.Error + " " + reason)
	}
	stdout.flushPartial()
	completion := &agentv1.JobCompletion{Result: agentv1.JobResult_JOB_RESULT_EXITED, ExitCode: result.ExitCode, Error: result.Error,
		Stdout: stdout.summary(), OutputTruncated: truncated()}
	if stdout.err != nil && completion.Error == "" {
		completion.Error = "Some output could not be stored on the endpoint: " + stdout.err.Error()
	}
	m.complete(id, completion)
}

// restartAfterPatch records the restart next to the job, asks the operating system to restart after the notice and waits for it.
// It returns false with the reason when the endpoint is not restarted; the job then completes with "restart required".
func (m *Manager) restartAfterPatch(id string, payload *agentv1.JobPayload, result patch.InstallResult, stdout *streamWriter,
	truncated func() bool) (bool, string) {
	job := payload.GetPatchInstall()
	notRestarted := func(reason string) (bool, string) {
		_, _ = stdout.Write([]byte(reason + "\n" + patch.RestartLine(patch.RestartRequired)))
		return false, reason
	}
	boot, err := readBootTime()
	if err != nil {
		return notRestarted("The boot time of the endpoint cannot be read, so a restart could not be confirmed and the endpoint is not restarted: " + err.Error())
	}
	if usesNoticeCard(job) {
		return m.restartWithNotice(id, job, boot, result, stdout, truncated, notRestarted)
	}
	notice := time.Duration(job.GetRestartNoticeSeconds()) * time.Second
	message := patchRestartNotice(job.GetRestartMessage(), job.GetRestartNoticeSeconds())
	_, _ = stdout.Write([]byte(fmt.Sprintf("The updates need a restart. The endpoint restarts in %s; signed-in users see: %s\n",
		noticeDuration(job.GetRestartNoticeSeconds()), message)))
	_, _ = stdout.Write([]byte(patch.RestartLine(patch.RestartRestarting)))
	stdout.flushPartial()
	state, err := stdout.state()
	if err != nil {
		return notRestarted("The restart could not be recorded, so the endpoint is not restarted: " + err.Error())
	}
	now := m.opts.Now().UTC()
	record := restartRecord{BootTime: boot.UTC(), RequestedAt: now, Deadline: now.Add(notice + patchRestartGrace),
		Patch: newPatchRestart(job, result, truncated(), state)}
	data, _ := json.Marshal(record)
	path := filepath.Join(m.dir(id), restartFile)
	if err := platform.WriteFileAtomic(path, data, m.opts.Access); err != nil {
		return notRestarted("The restart could not be recorded, so the endpoint is not restarted: " + err.Error())
	}
	if err := requestRestartAfter(m.ctx, notice, message); err != nil {
		_ = os.Remove(path)
		return notRestarted("The endpoint could not be restarted: " + err.Error())
	}
	m.opts.Logger.Info("asked the operating system to restart the endpoint for updates", "jobId", id, "notice", notice.String(),
		"deadline", record.Deadline.Format(time.RFC3339))
	m.waitForRestart(id, record)
	return true, ""
}

// restartWithNotice records the restart with the notice of Fleeto and starts its wait outside the job slot (PATCHING.md section 17).
func (m *Manager) restartWithNotice(id string, job *agentv1.PatchInstallJob, boot time.Time, result patch.InstallResult,
	stdout *streamWriter, truncated func() bool, notRestarted func(string) (bool, string)) (bool, string) {
	now := m.opts.Now().UTC()
	n := newNoticeRecord(job, now)
	line := "The updates need a restart. Signed-in users see the restart notice of Fleeto; without an answer the endpoint restarts after " +
		restartnotice.Duration(int(n.Plan.Answer/time.Minute))
	if n.Warning {
		line = fmt.Sprintf("The updates need a restart. Signed-in users see the warning of Fleeto; the server restarts after %s, at %s",
			restartnotice.Duration(int((n.Plan.Answer+restartnotice.FinalMinute)/time.Minute)), utc(n.restartAt()))
	}
	if n.Postponing {
		line += fmt.Sprintf(", and they can postpone it by %s at most, until %s",
			restartnotice.Duration(int((n.Plan.LatestAt.Sub(now)-n.Plan.Answer)/time.Minute)), utc(n.Plan.LatestAt))
	}
	_, _ = stdout.Write([]byte(line + ".\n"))
	_, _ = stdout.Write([]byte(patch.RestartLine(patch.RestartRestarting)))
	stdout.flushPartial()
	state, err := stdout.state()
	if err != nil {
		return notRestarted("The restart could not be recorded, so the endpoint is not restarted: " + err.Error())
	}
	record := restartRecord{BootTime: boot.UTC(), RequestedAt: now, Deadline: n.Plan.LatestAt.Add(patchRestartGrace),
		Patch: newPatchRestart(job, result, truncated(), state), Notice: n}
	if err := m.startNotice(id, record); err != nil {
		return notRestarted("The restart could not be recorded, so the endpoint is not restarted: " + err.Error())
	}
	m.opts.Logger.Info("showing the restart notice for updates", "jobId", id, "answer", n.Plan.Answer.String(),
		"latestAt", utc(n.Plan.LatestAt))
	return true, ""
}

// patchCompletion completes a patch job from its restart record, with line appended to its stdout.
func (m *Manager) patchCompletion(id string, p *patchRestart, result agentv1.JobResult, message, line string) *agentv1.JobCompletion {
	completion := &agentv1.JobCompletion{Result: result, Error: message, OutputTruncated: p.Truncated}
	if result == agentv1.JobResult_JOB_RESULT_EXITED {
		completion.ExitCode = p.ExitCode
		if completion.Error == "" {
			completion.Error = p.Error
		}
	}
	w, err := m.resumeStream(id, p.Stdout)
	if err != nil {
		// The earlier output is on its way or delivered; only its summary is lost.
		m.opts.Logger.Warn("the output of a patch job could not be continued after the restart", "jobId", id, "error", err)
		empty := sha256.Sum256(nil)
		completion.Stdout = &agentv1.JobStreamSummary{Chunks: p.Stdout.Sequence, Bytes: p.Stdout.Bytes, Sha256: hex.EncodeToString(empty[:])}
		if completion.Error == "" {
			completion.Error = "The summary of the output could not be restored after the restart: " + err.Error()
		}
		return completion
	}
	if line != "" {
		_, _ = w.Write([]byte(line))
		w.flushPartial()
	}
	completion.Stdout = w.summary()
	if w.err != nil && completion.Error == "" {
		completion.Error = "Some output could not be stored on the endpoint: " + w.err.Error()
	}
	return completion
}

// isPatchJob reads the type of a stored job, only to decide whether to scan after it; nothing runs on it.
func (m *Manager) isPatchJob(id string) bool {
	data, err := os.ReadFile(filepath.Join(m.dir(id), jobFile))
	if err != nil {
		return false
	}
	var sj agentv1.SignedJob
	if proto.Unmarshal(data, &sj) != nil {
		return false
	}
	var payload agentv1.JobPayload
	if (proto.UnmarshalOptions{DiscardUnknown: true}).Unmarshal(sj.GetPayload(), &payload) != nil {
		return false
	}
	return payload.GetType() == agentv1.JobType_JOB_TYPE_PATCH_INSTALL
}

// patchRestartNotice is the text a signed-in user sees: the message of the job, or the agent's own. Control characters become
// spaces, a leading dash goes (shutdown on Linux would read it as an option), and it is cut to maxNoticeLen bytes.
func patchRestartNotice(custom string, seconds uint32) string {
	msg := sanitizeNotice(custom)
	if msg == "" {
		msg = fmt.Sprintf("Updates were installed and this computer restarts in %s to finish them. Save your work.", noticeDuration(seconds))
	}
	return msg
}

func sanitizeNotice(s string) string {
	s = strings.ToValidUTF8(s, "")
	s = strings.Map(func(r rune) rune {
		if unicode.IsControl(r) {
			return ' '
		}
		return r
	}, s)
	s = strings.Join(strings.Fields(s), " ")
	s = strings.TrimLeft(s, "- ")
	if len(s) > maxNoticeLen {
		end := maxNoticeLen
		for end > 0 && !utf8.RuneStart(s[end]) {
			end--
		}
		s = strings.TrimSpace(s[:end])
	}
	return s
}

// noticeMinutes is the notice in whole minutes, rounded up, as shutdown on Linux takes it.
func noticeMinutes(seconds uint32) uint32 { return max((seconds+59)/60, 1) }

func noticeDuration(seconds uint32) string {
	if n := noticeMinutes(seconds); n != 1 {
		return fmt.Sprintf("%d minutes", n)
	}
	return "1 minute"
}
