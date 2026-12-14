package patch

import (
	"context"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

type fakeClock struct {
	mu  sync.Mutex
	now time.Time
}

func (c *fakeClock) Now() time.Time {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.now
}

func (c *fakeClock) Advance(d time.Duration) {
	c.mu.Lock()
	c.now = c.now.Add(d)
	c.mu.Unlock()
}

type harness struct {
	m       *Manager
	clock   *fakeClock
	scans   atomic.Int32
	release chan struct{}
	managed atomic.Bool
	hours   atomic.Uint32
	saved   atomic.Pointer[ScanState]
}

type harnessOptions struct {
	last    time.Time
	state   *ScanState
	block   bool
	timeout time.Duration
	scan    func(ctx context.Context, requestID string) *agentv1.PatchScanReport
}

func newHarness(t *testing.T, dir string, o harnessOptions) *harness {
	t.Helper()
	h := &harness{clock: &fakeClock{now: time.Date(2026, 11, 4, 10, 0, 0, 0, time.UTC)}, release: make(chan struct{})}
	h.managed.Store(true)
	h.hours.Store(6)
	if !o.block {
		close(h.release)
	}
	scan := o.scan
	if scan == nil {
		scan = func(ctx context.Context, requestID string) *agentv1.PatchScanReport {
			h.scans.Add(1)
			<-h.release
			return &agentv1.PatchScanReport{Engine: EngineApt, Updates: []*agentv1.PatchUpdate{
				{Id: "openssl:amd64", Name: "openssl", Version: "3.0.2-0ubuntu1.19", Classification: "security"},
			}}
		}
	}
	m, err := NewManager(Options{
		Dir:           dir,
		Access:        platform.AccessCurrentUser,
		Logger:        slog.New(slog.NewTextHandler(io.Discard, nil)),
		Now:           h.clock.Now,
		Managed:       h.managed.Load,
		IntervalHours: h.hours.Load,
		LoadState: func() ScanState {
			if o.state != nil {
				return *o.state
			}
			return ScanState{StartedAt: o.last}
		},
		SaveState:     func(state ScanState) error { h.saved.Store(&state); return nil },
		FirstDelayMax: time.Hour,
		Timeout:       o.timeout,
		Scan:          scan,
	})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(m.Close)
	h.m = m
	return h
}

func waitIdle(t *testing.T, m *Manager) {
	t.Helper()
	deadline := time.Now().Add(5 * time.Second)
	for m.Running() {
		if time.Now().After(deadline) {
			t.Fatal("the scan did not finish")
		}
		time.Sleep(5 * time.Millisecond)
	}
}

const (
	stateIdle     = agentv1.PatchScanState_PATCH_SCAN_STATE_IDLE
	stateRunning  = agentv1.PatchScanState_PATCH_SCAN_STATE_RUNNING
	stateRefused  = agentv1.PatchScanState_PATCH_SCAN_STATE_REFUSED
	reasonNone    = agentv1.PatchScanReason_PATCH_SCAN_REASON_UNSPECIFIED
	reasonManaged = agentv1.PatchScanReason_PATCH_SCAN_REASON_NOT_MANAGED
	reasonNotOn   = agentv1.PatchScanReason_PATCH_SCAN_REASON_NOT_ON
	reasonTooSoon = agentv1.PatchScanReason_PATCH_SCAN_REASON_TOO_SOON
	reasonInstall = agentv1.PatchScanReason_PATCH_SCAN_REASON_INSTALLING
	reasonInterr  = agentv1.PatchScanReason_PATCH_SCAN_REASON_INTERRUPTED
)

func wantStatus(t *testing.T, got *agentv1.PatchScanStatus, state agentv1.PatchScanState, reason agentv1.PatchScanReason, requestID string) {
	t.Helper()
	if got.GetState() != state || got.GetReason() != reason || got.GetRequestId() != requestID {
		t.Fatalf("status = %v, want %v %v %q", got, state, reason, requestID)
	}
}

func (h *harness) started(requestID string) bool {
	return h.m.Request(requestID).GetState() == stateRunning
}

func TestRequestsFollowTheRules(t *testing.T) {
	h := newHarness(t, t.TempDir(), harnessOptions{block: true})
	h.managed.Store(false)
	if h.m.Status() != nil {
		t.Fatal("an agent-only endpoint has no status")
	}
	wantStatus(t, h.m.Request("r0"), stateRefused, reasonManaged, "r0")
	h.managed.Store(true)
	h.hours.Store(0)
	wantStatus(t, h.m.Request("r0"), stateRefused, reasonNotOn, "r0")
	h.hours.Store(6)
	wantStatus(t, h.m.Request("r1"), stateRunning, reasonNone, "r1")
	h.clock.Advance(time.Minute)
	// A request while a scan runs joins it: the scan answers both.
	joined := h.m.Request("r2")
	wantStatus(t, joined, stateRunning, reasonNone, "r2")
	if joined.GetElapsedMs() != 60_000 {
		t.Fatalf("elapsed %d", joined.GetElapsedMs())
	}
	if state := h.saved.Load(); state == nil || !state.Unfinished || state.Repeat {
		t.Fatalf("stored while running: %+v", state)
	}
	close(h.release)
	waitIdle(t, h.m)
	wantStatus(t, h.m.Status(), stateIdle, reasonNone, "")
	h.clock.Advance(13 * time.Minute)
	wantStatus(t, h.m.Request("r3"), stateRefused, reasonTooSoon, "r3")
	h.clock.Advance(time.Minute)
	if !h.started("r4") {
		t.Fatal("after 15 minutes a request starts a scan")
	}
	waitIdle(t, h.m)
	pending := h.m.Pending()
	if len(pending) != 2 || h.scans.Load() != 2 {
		t.Fatalf("pending = %v, scans = %d", pending, h.scans.Load())
	}
	r, err := h.m.Load(pending[0])
	if err != nil || r.GetRequestId() != "r1" || r.GetStartedAt() == nil || r.GetEngine() != EngineApt || len(r.GetUpdates()) != 1 {
		t.Fatalf("first report = %+v, %v", r, err)
	}
	if !scanIDPattern.MatchString(r.GetScanId()) {
		t.Fatalf("scan id %q", r.GetScanId())
	}
	if state := h.saved.Load(); state.StartedAt.IsZero() || state.Unfinished {
		t.Fatalf("stored after a scan: %+v", state)
	}
}

func TestScheduleWaitsForTheIntervalAndTheFirstDelay(t *testing.T) {
	// A scan 2 hours before the agent started: the next one is due 6 hours after it, not after a random first delay.
	h := newHarness(t, t.TempDir(), harnessOptions{last: time.Date(2026, 11, 4, 8, 0, 0, 0, time.UTC)})
	h.m.Tick()
	if h.m.Running() || h.scans.Load() != 0 {
		t.Fatal("no scan within the interval")
	}
	h.clock.Advance(4 * time.Hour)
	h.m.Tick()
	waitIdle(t, h.m)
	if h.scans.Load() != 1 {
		t.Fatalf("scans = %d", h.scans.Load())
	}
	// Agent-only or no interval: nothing is scheduled.
	h.clock.Advance(48 * time.Hour)
	h.managed.Store(false)
	h.m.Tick()
	h.managed.Store(true)
	h.hours.Store(0)
	h.m.Tick()
	waitIdle(t, h.m)
	if h.scans.Load() != 1 {
		t.Fatalf("scans = %d", h.scans.Load())
	}
}

func TestFirstScanWaitsARandomDelay(t *testing.T) {
	h := newHarness(t, t.TempDir(), harnessOptions{})
	h.m.mu.Lock()
	h.m.firstDue = h.clock.Now().Add(30 * time.Minute)
	h.m.mu.Unlock()
	h.m.Tick()
	if h.scans.Load() != 0 {
		t.Fatal("the first scan waits its delay")
	}
	h.clock.Advance(30 * time.Minute)
	h.m.Tick()
	waitIdle(t, h.m)
	if h.scans.Load() != 1 {
		t.Fatalf("scans = %d", h.scans.Load())
	}
}

func TestAScanThatTakesTooLongReportsAProblem(t *testing.T) {
	h := newHarness(t, t.TempDir(), harnessOptions{
		timeout: 50 * time.Millisecond,
		scan: func(ctx context.Context, _ string) *agentv1.PatchScanReport {
			<-ctx.Done()
			return &agentv1.PatchScanReport{Engine: EngineDnf, Problem: "The repository epel could not be read."}
		},
	})
	if !h.started("slow") {
		t.Fatal("scan did not start")
	}
	waitIdle(t, h.m)
	r, err := h.m.Load(h.m.Pending()[0])
	if err != nil {
		t.Fatal(err)
	}
	if r.GetProblem() != problemTimeout+" The repository epel could not be read." {
		t.Fatalf("problem %q", r.GetProblem())
	}
}

func TestNoReportOnAPlatformWithoutAnEngine(t *testing.T) {
	h := newHarness(t, t.TempDir(), harnessOptions{scan: func(context.Context, string) *agentv1.PatchScanReport { return nil }})
	if !h.started("r") {
		t.Fatal("scan did not start")
	}
	waitIdle(t, h.m)
	if p := h.m.Pending(); len(p) != 0 {
		t.Fatalf("pending = %v", p)
	}
}

func TestSpoolSurvivesARestartAndAcksDelete(t *testing.T) {
	dir := t.TempDir()
	h := newHarness(t, dir, harnessOptions{})
	if !h.started("r") {
		t.Fatal("scan did not start")
	}
	waitIdle(t, h.m)
	id := h.m.Pending()[0]
	h.m.Close()

	again := newHarness(t, dir, harnessOptions{})
	if p := again.m.Pending(); len(p) != 1 || p[0] != id {
		t.Fatalf("pending after restart = %v", p)
	}
	if again.m.Ack("../../state.json") || again.m.Ack("unknown") {
		t.Fatal("a malformed id must be ignored")
	}
	if !again.m.Ack(id) || len(again.m.Pending()) != 0 {
		t.Fatal("ack must remove the report")
	}
	if _, err := os.Stat(filepath.Join(dir, id+spoolSuffix)); !os.IsNotExist(err) {
		t.Fatalf("the spool file must be deleted: %v", err)
	}
}

func TestSpoolDropsTheOldestAboveTheCap(t *testing.T) {
	h := newHarness(t, t.TempDir(), harnessOptions{})
	var ids []string
	for range DefaultMaxSpooled + 3 {
		r := &agentv1.PatchScanReport{ScanId: newUUID()}
		ids = append(ids, r.ScanId)
		if err := h.m.store(r); err != nil {
			t.Fatal(err)
		}
	}
	pending := h.m.Pending()
	if len(pending) != DefaultMaxSpooled || pending[0] != ids[3] {
		t.Fatalf("pending = %d, first %s", len(pending), pending[0])
	}
}

func TestAnUnreadableReportIsDropped(t *testing.T) {
	dir := t.TempDir()
	id := newUUID()
	if err := os.WriteFile(filepath.Join(dir, id+spoolSuffix), []byte("\xff\xff\xff"), 0o600); err != nil {
		t.Fatal(err)
	}
	h := newHarness(t, dir, harnessOptions{})
	if _, err := h.m.Load(id); err == nil {
		t.Fatal("garbage must not load")
	}
	if len(h.m.Pending()) != 0 || strings.Contains(strings.Join(h.m.Pending(), ","), id) {
		t.Fatal("an unreadable report is dropped")
	}
}

func TestNoScanRunsDuringAnInstallationAndOneFollowsIt(t *testing.T) {
	h := newHarness(t, t.TempDir(), harnessOptions{block: true})
	release, ok := BeginInstall()
	if !ok {
		t.Fatal("the guard is free")
	}
	wantStatus(t, h.m.Request("r1"), stateRefused, reasonInstall, "r1")
	h.clock.Advance(2 * time.Hour)
	h.m.Tick()
	if h.m.Running() {
		t.Fatal("no scheduled scan during an installation")
	}
	release()

	// The installation ended while a scan ran: another scan follows it, whatever the gap between requested scans.
	h.m.Tick()
	if !h.m.Running() {
		t.Fatal("the scheduled scan starts once the installation ended")
	}
	h.m.ScanAfterInstall()
	close(h.release)
	deadline := time.Now().Add(5 * time.Second)
	for h.scans.Load() < 2 && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	waitIdle(t, h.m)
	if h.scans.Load() != 2 {
		t.Fatalf("scans = %d, want the running one and the one after the installation", h.scans.Load())
	}
	h.m.ScanAfterInstall()
	deadline = time.Now().Add(5 * time.Second)
	for h.scans.Load() < 3 && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	waitIdle(t, h.m)
	if h.scans.Load() != 3 {
		t.Fatalf("scans = %d, a scan after an installation ignores the gap of 15 minutes", h.scans.Load())
	}

	h.hours.Store(0)
	h.m.ScanAfterInstall()
	time.Sleep(50 * time.Millisecond)
	if h.scans.Load() != 3 {
		t.Fatal("without patch management by Fleeto there is no scan after an installation")
	}
}

func TestAnInterruptedScanIsRepeatedOnceAndThenReported(t *testing.T) {
	dir := t.TempDir()
	started := time.Date(2026, 11, 4, 9, 55, 0, 0, time.UTC)
	h := newHarness(t, dir, harnessOptions{state: &ScanState{StartedAt: started, Unfinished: true}})
	if len(h.m.Pending()) != 0 {
		t.Fatal("the first interruption is not a failure")
	}
	wantStatus(t, h.m.Status(), stateIdle, reasonInterr, "")
	h.clock.Advance(repeatDelayMin - time.Second)
	h.m.Tick()
	if h.m.Running() || h.scans.Load() != 0 {
		t.Fatal("the repeat waits a few minutes")
	}
	h.clock.Advance(repeatDelayMax - repeatDelayMin + time.Second)
	h.m.Tick()
	waitIdle(t, h.m)
	if h.scans.Load() != 1 || len(h.m.Pending()) != 1 {
		t.Fatalf("scans = %d, pending = %v", h.scans.Load(), h.m.Pending())
	}
	wantStatus(t, h.m.Status(), stateIdle, reasonNone, "")
	if state := h.saved.Load(); state.Unfinished || state.Repeat {
		t.Fatalf("stored after the repeat: %+v", state)
	}

	// The repeat was interrupted too: a failed scan, and the normal schedule.
	again := newHarness(t, t.TempDir(), harnessOptions{state: &ScanState{StartedAt: started, Unfinished: true, Repeat: true}})
	wantStatus(t, again.m.Status(), stateIdle, reasonNone, "")
	if InstallEngine() != "" {
		pending := again.m.Pending()
		if len(pending) != 1 {
			t.Fatalf("pending = %v", pending)
		}
		if r, err := again.m.Load(pending[0]); err != nil || r.GetProblem() != problemInterrupted || r.GetEngine() != InstallEngine() {
			t.Fatalf("report %+v, %v", r, err)
		}
	}
	again.clock.Advance(time.Hour)
	again.m.Tick()
	if again.m.Running() || again.scans.Load() != 0 {
		t.Fatal("after the second interruption the normal schedule applies")
	}
}

func TestAScanNowRepeatsAnInterruptedScanWithinTheGap(t *testing.T) {
	h := newHarness(t, t.TempDir(), harnessOptions{block: true,
		state: &ScanState{StartedAt: time.Date(2026, 11, 4, 9, 58, 0, 0, time.UTC), Unfinished: true}})
	if !h.started("r1") {
		t.Fatal("a request right after an interrupted scan starts one")
	}
	if state := h.saved.Load(); !state.Unfinished || !state.Repeat {
		t.Fatalf("that scan is the repeat: %+v", state)
	}
	close(h.release)
	waitIdle(t, h.m)
}

func TestAStoppingAgentLeavesTheScanUnfinished(t *testing.T) {
	dir := t.TempDir()
	h := newHarness(t, dir, harnessOptions{scan: func(ctx context.Context, _ string) *agentv1.PatchScanReport {
		<-ctx.Done()
		return &agentv1.PatchScanReport{Engine: EngineApt}
	}})
	if !h.started("r1") {
		t.Fatal("scan did not start")
	}
	h.m.Close()
	if state := h.saved.Load(); !state.Unfinished || state.Repeat || len(h.m.Pending()) != 0 {
		t.Fatalf("state %+v, pending %v", state, h.m.Pending())
	}
}

func TestAfterTwoHardStopsTheScheduleRunsOnceADay(t *testing.T) {
	hang := atomic.Bool{}
	hang.Store(true)
	var scans atomic.Int32
	h := newHarness(t, t.TempDir(), harnessOptions{timeout: 20 * time.Millisecond, last: time.Date(2026, 11, 4, 9, 0, 0, 0, time.UTC),
		scan: func(ctx context.Context, _ string) *agentv1.PatchScanReport {
			scans.Add(1)
			if hang.Load() {
				<-ctx.Done()
			}
			return &agentv1.PatchScanReport{Engine: EngineWindowsUpdate}
		}})
	tick := func(wait time.Duration, want int32) {
		t.Helper()
		h.clock.Advance(wait)
		h.m.Tick()
		waitIdle(t, h.m)
		if scans.Load() != want {
			t.Fatalf("scans = %d, want %d", scans.Load(), want)
		}
	}
	problem := func(i int) string {
		t.Helper()
		r, err := h.m.Load(h.m.Pending()[i])
		if err != nil {
			t.Fatal(err)
		}
		return r.GetProblem()
	}
	tick(6*time.Hour, 1)
	if problem(0) != problemTimeout {
		t.Fatalf("first hard stop: %q", problem(0))
	}
	tick(6*time.Hour, 2)
	if problem(1) != problemNoAnswerWUA || h.saved.Load().HardStops != 2 {
		t.Fatalf("second hard stop: %q, %+v", problem(1), h.saved.Load())
	}
	tick(6*time.Hour, 2)
	// Asked by hand it still scans.
	if !h.started("r1") {
		t.Fatal("a request still starts a scan")
	}
	waitIdle(t, h.m)
	hang.Store(false)
	tick(23*time.Hour, 3)
	tick(time.Hour, 4)
	if h.saved.Load().HardStops != 0 {
		t.Fatal("a scan that ends by itself resets the count")
	}
	tick(6*time.Hour, 5)
}

func TestAnInstallationStopsAScan(t *testing.T) {
	h := newHarness(t, t.TempDir(), harnessOptions{scan: func(ctx context.Context, _ string) *agentv1.PatchScanReport {
		<-ctx.Done()
		return &agentv1.PatchScanReport{Engine: EngineApt}
	}})
	h.m.StopForInstall()
	if !h.started("r1") {
		t.Fatal("scan did not start")
	}
	release, ok := BeginInstall()
	if !ok {
		t.Fatal("the guard is free")
	}
	h.m.StopForInstall()
	if h.m.Running() || len(h.m.Pending()) != 0 {
		t.Fatalf("the scan is gone and reports nothing: %v", h.m.Pending())
	}
	wantStatus(t, h.m.Status(), stateRefused, reasonInstall, "r1")
	if state := h.saved.Load(); state.Unfinished || state.HardStops != 0 {
		t.Fatalf("a stopped scan is not repeated: %+v", state)
	}
	release()
	h.m.ScanAfterInstall()
	wantStatus(t, h.m.Status(), stateRunning, reasonNone, "")
}
