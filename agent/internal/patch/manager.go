package patch

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"math"
	"math/rand/v2"
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"sort"
	"strings"
	"sync"
	"time"

	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/safego"
)

const (
	// RequestGap is how long after the start of a scan a PatchScanRequest is refused.
	RequestGap = 15 * time.Minute
	// ScanTimeout bounds one scan, the refresh of the package lists included. A scan that reaches it is stopped for good: being
	// connected proves that the agent lives, not that the package manager makes progress.
	ScanTimeout = 2 * time.Hour
	// hardStopLimit is how many scans in a row must be stopped at the timeout before scheduled scans run once a day.
	hardStopLimit = 2
	// hardStopInterval is the time between scheduled scans then.
	hardStopInterval = 24 * time.Hour
	// An interrupted scan is repeated once, this long after the agent started.
	repeatDelayMin = 5 * time.Minute
	repeatDelayMax = 15 * time.Minute
	// stopForInstallWait bounds how long an installation waits for the scan it stopped to end.
	stopForInstallWait = time.Minute
	// DefaultMaxSpooled bounds the reports waiting for their acknowledgement; the oldest are dropped.
	DefaultMaxSpooled = 10
	// spoolKeepFor drops reports the gateway never acknowledged.
	spoolKeepFor = 7 * 24 * time.Hour
	spoolSuffix  = ".pb"

	problemTimeout     = "The scan took longer than 2 hours and was stopped."
	problemNoAnswerWUA = "Windows Update does not answer on this endpoint: the last scans were stopped after 2 hours each. Fleeto now " +
		"tries once a day. Restart the endpoint; if this keeps happening, restart the Windows Update service (wuauserv) and check its " +
		"connection to Windows Update or WSUS."
	problemNoAnswer = "The package manager does not answer on this endpoint: the last scans were stopped after 2 hours each. Fleeto now " +
		"tries once a day. Check on the endpoint whether apt or dnf hangs, and its connection to the repositories."
	problemInterrupted = "The scan was interrupted twice, because the agent or the endpoint stopped while it ran. The next scheduled scan " +
		"runs as usual."
)

// errInstalling is why an installation stops a scan.
var errInstalling = errors.New("an installation of updates starts")

// ScanState is what the agent remembers of its scans over a restart.
type ScanState struct {
	// StartedAt is the start of the last scan.
	StartedAt time.Time
	// Unfinished: that scan has not ended. At the start of the agent it says the scan was interrupted.
	Unfinished bool
	// Repeat: that scan was itself the repeat of an interrupted one.
	Repeat bool
	// HardStops counts the scans in a row that were stopped at the timeout.
	HardStops int
}

// scanIDPattern is the form of a scan id this agent creates. An acknowledgement names a spool file by it, so anything else is
// ignored rather than used as a file name.
var scanIDPattern = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`)

// ScanOptions is what the applied configuration says about a scan.
type ScanOptions struct {
	// Drivers: the Windows scan also searches the missing drivers (AgentConfig.patch_include_drivers). Ignored on Linux.
	Drivers bool
}

// Options configures a Manager.
type Options struct {
	// Dir is the spool directory, inside the protected state directory.
	Dir    string
	Access platform.Access
	Logger *slog.Logger
	Now    func() time.Time
	// Managed reports whether the applied configuration is managed; nothing is scanned otherwise.
	Managed func() bool
	// IntervalHours is patch_scan_interval_hours of the applied configuration; 0 means patch management by Fleeto is off: no
	// scheduled scans and no scans on request.
	IntervalHours func() uint32
	// LoadState and SaveState keep the state of the last scan in the state file, so a restart does not scan again and an interrupted
	// scan is repeated once.
	LoadState func() ScanState
	SaveState func(ScanState) error
	// IncludeDrivers is patch_include_drivers of the applied configuration (Windows): the default Scan also searches drivers.
	IncludeDrivers func() bool
	// Scan reads the missing updates; default Scan. It returns nil on a platform without a supported package manager. It runs on
	// a thread with the lowest priority, which the commands it starts inherit.
	Scan func(ctx context.Context, requestID string) *agentv1.PatchScanReport
	// MaxSpooled defaults to DefaultMaxSpooled.
	MaxSpooled int
	// FirstDelayMax is the longest wait for a first scheduled scan; default one hour.
	FirstDelayMax time.Duration
	// CheckInterval is how often the schedule is looked at; default one minute.
	CheckInterval time.Duration
	// Timeout bounds one scan; default ScanTimeout.
	Timeout time.Duration
}

// Manager runs patch scans on the schedule of the configuration and on request, one at a time, and keeps their reports on disk
// until the gateway acknowledges them.
type Manager struct {
	opts   Options
	ctx    context.Context
	cancel context.CancelFunc
	notify chan struct{}
	wg     sync.WaitGroup

	mu      sync.Mutex
	running bool
	// again starts another scan when the running one ends: an installation ended while it ran.
	again bool
	// state is the state of the last scan; repeatAt is when an interrupted one is repeated, zero for none.
	state    ScanState
	repeatAt time.Time
	// requestID is the request the running scan answers, empty for a scheduled scan. stop ends the running scan and ended is closed
	// when it did.
	requestID string
	stop      context.CancelCauseFunc
	ended     chan struct{}
	// refused is the answer to the last request when no scan followed it; nil once a scan starts.
	refused  *agentv1.PatchScanStatus
	started  time.Time
	firstDue time.Time
	// spooled holds the ids of the reports on disk, oldest first.
	spooled []string
}

// NewManager opens the spool.
func NewManager(opts Options) (*Manager, error) {
	if opts.Now == nil {
		opts.Now = time.Now
	}
	if opts.Logger == nil {
		opts.Logger = slog.Default()
	}
	if opts.IncludeDrivers == nil {
		opts.IncludeDrivers = func() bool { return false }
	}
	if opts.Scan == nil {
		logger, drivers := opts.Logger, opts.IncludeDrivers
		opts.Scan = func(ctx context.Context, requestID string) *agentv1.PatchScanReport {
			return Scan(ctx, requestID, ScanOptions{Drivers: drivers()}, logger)
		}
	}
	if opts.MaxSpooled <= 0 {
		opts.MaxSpooled = DefaultMaxSpooled
	}
	if opts.FirstDelayMax <= 0 {
		opts.FirstDelayMax = time.Hour
	}
	if opts.CheckInterval <= 0 {
		opts.CheckInterval = time.Minute
	}
	if opts.Timeout <= 0 {
		opts.Timeout = ScanTimeout
	}
	if opts.Managed == nil {
		opts.Managed = func() bool { return false }
	}
	if opts.IntervalHours == nil {
		opts.IntervalHours = func() uint32 { return 0 }
	}
	if err := platform.EnsureProtectedDir(opts.Dir, opts.Access); err != nil {
		return nil, err
	}
	ctx, cancel := context.WithCancel(context.Background())
	m := &Manager{opts: opts, ctx: ctx, cancel: cancel, notify: make(chan struct{}, 1)}
	now := opts.Now()
	if opts.LoadState != nil {
		m.state = opts.LoadState()
	}
	m.started = now
	m.firstDue = now.Add(time.Duration(rand.Int64N(int64(opts.FirstDelayMax) + 1)))
	m.loadSpool(now)
	m.recoverInterrupted(now)
	return m, nil
}

// recoverInterrupted looks at a scan that did not end before the agent stopped. The first time it is repeated; when the repeat was
// interrupted too, it is reported as failed and the normal schedule applies again, so an endpoint never scans in a loop.
func (m *Manager) recoverInterrupted(now time.Time) {
	if !m.state.Unfinished {
		return
	}
	if !m.state.Repeat {
		m.repeatAt = now.Add(repeatDelayMin + time.Duration(rand.Int64N(int64(repeatDelayMax-repeatDelayMin)+1)))
		m.opts.Logger.Info("the last patch scan was interrupted; it is repeated", "at", m.repeatAt)
		return
	}
	started := m.state.StartedAt
	m.state.Unfinished, m.state.Repeat = false, false
	m.saveState(m.state)
	if engine := InstallEngine(); engine != "" {
		report := &agentv1.PatchScanReport{Engine: engine, Problem: problemInterrupted, StartedAt: timestamppb.New(started)}
		Finalize(report)
		if err := m.store(report); err != nil {
			m.opts.Logger.Error("a patch scan report could not be stored and is lost", "error", err)
		}
	}
}

func (m *Manager) saveState(state ScanState) {
	if m.opts.SaveState == nil {
		return
	}
	if err := m.opts.SaveState(state); err != nil {
		m.opts.Logger.Warn("the state of the patch scan could not be stored", "error", err)
	}
}

func (m *Manager) loadSpool(now time.Time) {
	items, err := os.ReadDir(m.opts.Dir)
	if err != nil {
		m.opts.Logger.Warn("the patch scan spool could not be read", "error", err)
		return
	}
	type spooledFile struct {
		id  string
		mod time.Time
	}
	var files []spooledFile
	for _, item := range items {
		id, ok := strings.CutSuffix(item.Name(), spoolSuffix)
		if !ok || !scanIDPattern.MatchString(id) {
			continue
		}
		info, err := item.Info()
		if err != nil {
			continue
		}
		if now.Sub(info.ModTime()) > spoolKeepFor {
			_ = os.Remove(filepath.Join(m.opts.Dir, item.Name()))
			continue
		}
		files = append(files, spooledFile{id, info.ModTime()})
	}
	sort.Slice(files, func(i, j int) bool { return files[i].mod.Before(files[j].mod) })
	for _, f := range files {
		m.spooled = append(m.spooled, f.id)
	}
	m.trimSpool()
}

// Notify signals that reports wait to be sent, or that the status changed.
func (m *Manager) Notify() <-chan struct{} { return m.notify }

func (m *Manager) signal() {
	select {
	case m.notify <- struct{}{}:
	default:
	}
}

// Close stops a running scan and waits for it.
func (m *Manager) Close() {
	m.cancel()
	m.wg.Wait()
}

// Run starts scheduled scans until ctx is cancelled.
func (m *Manager) Run(ctx context.Context) {
	ticker := time.NewTicker(m.opts.CheckInterval)
	defer ticker.Stop()
	for {
		m.Tick()
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
	}
}

// Tick starts a scheduled scan when one is due.
func (m *Manager) Tick() {
	m.mu.Lock()
	due := m.dueLocked(m.opts.Now())
	m.mu.Unlock()
	if due {
		m.start("")
	}
}

// dueLocked reports whether a scheduled scan should start now.
func (m *Manager) dueLocked(now time.Time) bool {
	if m.running || !m.opts.Managed() || InstallRunning() {
		return false
	}
	hours := m.opts.IntervalHours()
	if hours == 0 {
		return false
	}
	if !m.repeatAt.IsZero() {
		return !now.Before(m.repeatAt)
	}
	interval := time.Duration(hours) * time.Hour
	if m.state.HardStops >= hardStopLimit {
		interval = max(interval, hardStopInterval)
	}
	last := m.state.StartedAt
	if !last.IsZero() && !now.Before(last) {
		if next := last.Add(interval); next.After(m.started) {
			return !now.Before(next)
		}
	}
	// No scan within the interval before the agent started (or the clock went back): the first one waits a random delay, so
	// endpoints that start together do not scan together.
	return !now.Before(m.firstDue)
}

// Request answers a PatchScanRequest: it starts a scan, joins the one that runs, or is refused. Status says which from then on; the
// answer is returned too, for the log.
func (m *Manager) Request(requestID string) *agentv1.PatchScanStatus {
	now := m.opts.Now()
	m.mu.Lock()
	reason := agentv1.PatchScanReason_PATCH_SCAN_REASON_UNSPECIFIED
	switch {
	case !m.opts.Managed():
		reason = agentv1.PatchScanReason_PATCH_SCAN_REASON_NOT_MANAGED
	case m.opts.IntervalHours() == 0:
		reason = agentv1.PatchScanReason_PATCH_SCAN_REASON_NOT_ON
	case InstallRunning():
		reason = agentv1.PatchScanReason_PATCH_SCAN_REASON_INSTALLING
	case m.running:
		// The scan that runs answers this request too.
		m.requestID = requestID
		m.mu.Unlock()
		m.signal()
		return m.Status()
	case !m.state.Unfinished && !m.state.StartedAt.IsZero() && !now.Before(m.state.StartedAt) && now.Sub(m.state.StartedAt) < RequestGap:
		reason = agentv1.PatchScanReason_PATCH_SCAN_REASON_TOO_SOON
	}
	if reason != agentv1.PatchScanReason_PATCH_SCAN_REASON_UNSPECIFIED {
		m.refuseLocked(requestID, reason)
		m.mu.Unlock()
		m.signal()
		return m.Status()
	}
	m.mu.Unlock()
	if !m.start(requestID) {
		// An installation or a scheduled scan started in between.
		m.mu.Lock()
		if m.running {
			m.requestID = requestID
		} else {
			m.refuseLocked(requestID, agentv1.PatchScanReason_PATCH_SCAN_REASON_INSTALLING)
		}
		m.mu.Unlock()
		m.signal()
	}
	return m.Status()
}

func (m *Manager) refuseLocked(requestID string, reason agentv1.PatchScanReason) {
	m.refused = &agentv1.PatchScanStatus{State: agentv1.PatchScanState_PATCH_SCAN_STATE_REFUSED, Reason: reason,
		RequestId: cut(requestID, maxRequestIDLen)}
}

// Status is where the scans stand, for the server; nil when there is nothing to say, because this endpoint is not scanned.
func (m *Manager) Status() *agentv1.PatchScanStatus {
	now := m.opts.Now()
	m.mu.Lock()
	defer m.mu.Unlock()
	switch {
	case m.running:
		return &agentv1.PatchScanStatus{State: agentv1.PatchScanState_PATCH_SCAN_STATE_RUNNING, RequestId: cut(m.requestID, maxRequestIDLen),
			ElapsedMs: uint64(max(now.Sub(m.state.StartedAt).Milliseconds(), 0))}
	case m.refused != nil:
		return proto.Clone(m.refused).(*agentv1.PatchScanStatus)
	case !m.opts.Managed() || m.opts.IntervalHours() == 0:
		return nil
	case m.state.Unfinished:
		return &agentv1.PatchScanStatus{State: agentv1.PatchScanState_PATCH_SCAN_STATE_IDLE,
			Reason: agentv1.PatchScanReason_PATCH_SCAN_REASON_INTERRUPTED}
	}
	return &agentv1.PatchScanStatus{State: agentv1.PatchScanState_PATCH_SCAN_STATE_IDLE}
}

// ScanAfterInstall scans now, so the server sees what an installation of updates did. A scan that runs already read the state from
// before the installation ended, so another one follows it. The gap between requested scans does not apply.
func (m *Manager) ScanAfterInstall() {
	if !m.opts.Managed() || m.opts.IntervalHours() == 0 {
		return
	}
	m.mu.Lock()
	if m.running {
		m.again = true
		m.mu.Unlock()
		return
	}
	m.mu.Unlock()
	m.start("")
}

// StopForInstall stops a running scan and waits until it ended, at most stopForInstallWait: an installation searches for itself and a
// scan follows it. The caller holds the installation guard, so no other scan starts meanwhile.
func (m *Manager) StopForInstall() {
	m.mu.Lock()
	if !m.running {
		m.mu.Unlock()
		return
	}
	stop, ended := m.stop, m.ended
	m.mu.Unlock()
	m.opts.Logger.Info("the patch scan is stopped for an installation of updates")
	stop(errInstalling)
	timer := time.NewTimer(stopForInstallWait)
	defer timer.Stop()
	select {
	case <-ended:
	case <-timer.C:
		m.opts.Logger.Warn("the patch scan did not stop in time; the installation goes on")
	}
}

// start runs a scan in the background, unless one or an installation runs already.
func (m *Manager) start(requestID string) bool {
	now := m.opts.Now()
	m.mu.Lock()
	if m.running || m.ctx.Err() != nil || InstallRunning() {
		m.mu.Unlock()
		return false
	}
	ctx, stop := context.WithCancelCause(m.ctx)
	ended := make(chan struct{})
	m.running, m.requestID, m.stop, m.ended, m.refused, m.repeatAt = true, requestID, stop, ended, nil, time.Time{}
	// The first scan after an interrupted one is its repeat, whatever started it.
	m.state = ScanState{StartedAt: now, Unfinished: true, Repeat: m.state.Unfinished, HardStops: m.state.HardStops}
	state := m.state
	m.wg.Add(1)
	m.mu.Unlock()
	m.saveState(state)
	m.signal()
	go func() {
		defer m.wg.Done()
		defer func() {
			installing := errors.Is(context.Cause(ctx), errInstalling)
			stop(nil)
			m.mu.Lock()
			if m.ctx.Err() == nil {
				// Otherwise the agent stops: the scan stays unfinished, and the next start looks at it.
				m.state.Unfinished, m.state.Repeat = false, false
			}
			state := m.state
			m.mu.Unlock()
			m.saveState(state)

			m.mu.Lock()
			if installing && m.requestID != "" {
				m.refuseLocked(m.requestID, agentv1.PatchScanReason_PATCH_SCAN_REASON_INSTALLING)
			}
			m.running = false
			again := m.again
			m.again = false
			m.mu.Unlock()
			close(ended)
			m.signal()
			if again {
				m.start("")
			}
		}()
		defer safego.Recover(m.opts.Logger, "patch scan")
		// The thread is never unlocked: it ends with this goroutine, so its lowered priority never reaches other work. The commands
		// the scan starts are forked from this thread and inherit its CPU and I/O priority.
		runtime.LockOSThread()
		if err := lowerThreadPriority(); err != nil {
			m.opts.Logger.Warn("the patch scan could not lower its priority", "error", err)
		}
		report := m.scan(ctx, requestID, now)
		if report == nil {
			return
		}
		if err := m.store(report); err != nil {
			m.opts.Logger.Error("a patch scan report could not be stored and is lost", "error", err)
			return
		}
		m.opts.Logger.Info("patch scan finished", "engine", report.GetEngine(), "updates", len(report.GetUpdates()),
			"truncated", report.GetTruncated(), "problem", report.GetProblem() != "", "durationMs", report.GetDurationMs())
	}()
	return true
}

// scan runs one scan within the timeout and completes its report. It returns nil for a scan that was stopped before it ended, by an
// installation or because the agent stops: neither says anything about the endpoint.
func (m *Manager) scan(parent context.Context, requestID string, started time.Time) *agentv1.PatchScanReport {
	ctx, cancel := context.WithTimeout(parent, m.opts.Timeout)
	defer cancel()
	report := m.opts.Scan(ctx, requestID)
	if parent.Err() != nil {
		return nil
	}
	timedOut := errors.Is(ctx.Err(), context.DeadlineExceeded)
	m.mu.Lock()
	if timedOut {
		m.state.HardStops++
	} else {
		m.state.HardStops = 0
	}
	hardStops := m.state.HardStops
	m.mu.Unlock()
	if report == nil {
		return nil
	}
	if timedOut {
		problem := problemTimeout
		if hardStops >= hardStopLimit {
			problem = problemNoAnswer
			if report.GetEngine() == EngineWindowsUpdate {
				problem = problemNoAnswerWUA
			}
		}
		if len(report.GetUpdates()) > 0 {
			problem += " The updates listed are what it read until then."
		}
		report.Problem = joinProblem(problem, report.GetProblem())
	}
	report.RequestId = requestID
	report.StartedAt = timestamppb.New(started)
	elapsed := m.opts.Now().Sub(started).Milliseconds()
	report.DurationMs = uint32(min(max(elapsed, 0), math.MaxUint32))
	Finalize(report)
	return report
}

// store writes a report to the spool.
func (m *Manager) store(r *agentv1.PatchScanReport) error {
	if !scanIDPattern.MatchString(r.GetScanId()) {
		return fmt.Errorf("invalid scan id")
	}
	data, err := proto.Marshal(r)
	if err != nil {
		return err
	}
	if err := platform.WriteFileAtomic(m.path(r.GetScanId()), data, m.opts.Access); err != nil {
		return err
	}
	m.mu.Lock()
	m.spooled = append(m.spooled, r.GetScanId())
	m.trimSpool()
	m.mu.Unlock()
	return nil
}

// trimSpool drops the oldest reports above the cap.
func (m *Manager) trimSpool() {
	for len(m.spooled) > m.opts.MaxSpooled {
		_ = os.Remove(m.path(m.spooled[0]))
		m.spooled = m.spooled[1:]
		m.opts.Logger.Warn("dropped the oldest patch scan report: too many wait for the gateway")
	}
}

func (m *Manager) path(id string) string { return filepath.Join(m.opts.Dir, id+spoolSuffix) }

// Pending returns the ids of the reports waiting for their acknowledgement, oldest first.
func (m *Manager) Pending() []string {
	m.mu.Lock()
	defer m.mu.Unlock()
	return append([]string(nil), m.spooled...)
}

// Load reads a spooled report. A report that cannot be read is dropped.
func (m *Manager) Load(id string) (*agentv1.PatchScanReport, error) {
	data, err := os.ReadFile(m.path(id))
	if err == nil {
		var r agentv1.PatchScanReport
		if err = proto.Unmarshal(data, &r); err == nil {
			return &r, nil
		}
	}
	m.Ack(id)
	return nil, err
}

// Ack deletes an acknowledged report. Unknown or malformed ids are ignored.
func (m *Manager) Ack(id string) bool {
	if !scanIDPattern.MatchString(id) {
		return false
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	for i, s := range m.spooled {
		if s == id {
			_ = os.Remove(m.path(id))
			m.spooled = append(m.spooled[:i], m.spooled[i+1:]...)
			return true
		}
	}
	return false
}

// Running reports whether a scan runs.
func (m *Manager) Running() bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.running
}
