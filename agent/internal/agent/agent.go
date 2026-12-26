// Package agent is the runtime of an enrolled agent: it keeps the gateway session alive, applies signed
// configurations, runs checks and delivers their results, reports inventory and renews its certificate.
package agent

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"path/filepath"
	"sync"
	"sync/atomic"
	"time"

	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/backoff"
	"github.com/404-developer-AI/Fleeto/agent/internal/buffer"
	"github.com/404-developer-AI/Fleeto/agent/internal/checks"
	"github.com/404-developer-AI/Fleeto/agent/internal/distupdates"
	"github.com/404-developer-AI/Fleeto/agent/internal/inventory"
	"github.com/404-developer-AI/Fleeto/agent/internal/jobs"
	"github.com/404-developer-AI/Fleeto/agent/internal/keystore"
	"github.com/404-developer-AI/Fleeto/agent/internal/patch"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/remote"
	"github.com/404-developer-AI/Fleeto/agent/internal/safego"
	"github.com/404-developer-AI/Fleeto/agent/internal/screen"
	"github.com/404-developer-AI/Fleeto/agent/internal/signedconfig"
	"github.com/404-developer-AI/Fleeto/agent/internal/state"
	"github.com/404-developer-AI/Fleeto/agent/internal/storage"
	"github.com/404-developer-AI/Fleeto/agent/internal/update"
	"github.com/404-developer-AI/Fleeto/agent/internal/winupdate"
)

// JobsDirName is the job spool inside the state directory.
const JobsDirName = "jobs"

// StorageScansDirName is the spool of storage scan reports inside the state directory (0.6.0).
const StorageScansDirName = "storage-scans"

// PatchScansDirName is the spool of patch scan reports inside the state directory (0.9.0).
const PatchScansDirName = "patch-scans"

// CheckScriptsDirName holds the scripts of script checks while they run.
const CheckScriptsDirName = "check-scripts"

// ErrRevoked is returned by Run when the gateway says the agent is revoked. WaitUntilAccepted then asks again later.
var ErrRevoked = errors.New("the gateway says the agent certificate was revoked")

// Options configures the runtime. Zero values get production defaults.
type Options struct {
	Store     *state.Store
	Logger    *slog.Logger
	Collector checks.Collector
	// Inventory collects the inventory; default inventory.Collect.
	Inventory func(ctx context.Context) *agentv1.Inventory
	// OSInfo describes the operating system for Hello; default inventory.OSInfo.
	OSInfo func(ctx context.Context) *agentv1.OsInfo
	// SignedInUsers lists the users signed in on the endpoint (0.2.2); default jobs.SignedInUsers.
	SignedInUsers func() ([]*agentv1.SignedInUser, error)
	// SignedInUsersInterval is how often that list is read; default 30 seconds.
	SignedInUsersInterval time.Duration
	// StorageScan scans the volumes (0.6.0); default storage.ScanAll. Tests replace it.
	StorageScan func(ctx context.Context, requestID string) []*agentv1.StorageScanReport
	// PatchScan reads the missing updates (0.9.0); default patch.Scan. Tests replace it.
	PatchScan func(ctx context.Context, requestID string) *agentv1.PatchScanReport
	// WindowsUpdate turns automatic Windows Update off or back on (0.7.0) and returns the state to report and whether it changed
	// anything; default winupdate.Apply. fleeto is whether Fleeto patches the endpoint (0.9.0). Tests replace it.
	WindowsUpdate func(turnOff, action1, fleeto bool) (string, bool, error)
	// MicrosoftUpdate registers the Microsoft Update service or removes the agent's registration (0.9.0, Windows) and returns the
	// outcome and whether it changed anything; default patch.ApplyMicrosoftUpdate. Tests replace it.
	MicrosoftUpdate func(want bool) (string, bool, error)
	// DistributionUpdates turns unattended-upgrades or dnf-automatic off or back on (0.9.0, Linux) and returns the state to report
	// and whether it changed anything; default distupdates.Apply with the state directory. Tests replace it.
	DistributionUpdates func(turnOff bool) (string, bool, error)

	MaxBufferedResults       int
	BatchMinResults          int
	BatchMaxResults          int
	BatchFlushInterval       time.Duration
	BatchAckTimeout          time.Duration
	BackoffBase              time.Duration
	BackoffMax               time.Duration
	HealthyAfter             time.Duration
	DefaultInventoryInterval time.Duration
	RenewalRetry             time.Duration
	// RevokedRetry is how long an agent that was told it is revoked waits before it asks again; default 1 hour (tests shorten it).
	RevokedRetry         time.Duration
	RenewalCheckInterval time.Duration
	HandshakeTimeout     time.Duration
	WriteTimeout         time.Duration
	Now                  func() time.Time

	// Watchdog makes the agent install, supervise and update the watchdog (0.2.1). Nil in foreground development mode.
	Watchdog *WatchdogOptions

	// ScreenLauncher starts the remote control helper (0.3.0); default screen.DefaultLauncher. Tests replace it.
	ScreenLauncher screen.Launcher
	// ClipboardLauncher starts the process that serves the clipboard of a Windows session as its signed-in user (0.3.0 step 4);
	// default screen.DefaultClipboardLauncher. Tests replace it.
	ClipboardLauncher screen.Launcher

	// Uninstall removes the installed agent and watchdog when the instance sends a verified uninstall command (0.6.0): it starts
	// 'fleeto-agent uninstall' in a process of its own. Nil in foreground development mode, where nothing is installed.
	Uninstall func() error
}

func (o *Options) setDefaults() {
	if o.Collector == nil {
		collector := checks.SystemCollector{}
		if o.Store != nil {
			collector.ScriptDir = filepath.Join(o.Store.Dir(), CheckScriptsDirName)
			collector.Access = o.Store.Access()
		}
		o.Collector = collector
	}
	if o.Inventory == nil {
		logger := o.Logger
		o.Inventory = func(ctx context.Context) *agentv1.Inventory { return inventory.Collect(ctx, logger) }
	}
	if o.OSInfo == nil {
		o.OSInfo = inventory.OSInfo
	}
	if o.WindowsUpdate == nil {
		o.WindowsUpdate = winupdate.Apply
	}
	if o.MicrosoftUpdate == nil {
		logger := o.Logger
		o.MicrosoftUpdate = func(want bool) (string, bool, error) { return patch.ApplyMicrosoftUpdate(want, logger) }
	}
	if o.DistributionUpdates == nil {
		stateDir := ""
		if o.Store != nil {
			stateDir = o.Store.Dir()
		}
		o.DistributionUpdates = func(turnOff bool) (string, bool, error) { return distupdates.Apply(stateDir, turnOff) }
	}
	if o.SignedInUsers == nil {
		o.SignedInUsers = jobs.SignedInUsers
	}
	setDefault(&o.SignedInUsersInterval, 30*time.Second)
	setDefault(&o.MaxBufferedResults, buffer.DefaultMaxResults)
	setDefault(&o.BatchMinResults, 100)
	setDefault(&o.BatchMaxResults, buffer.MaxBatchResults)
	setDefault(&o.BatchFlushInterval, 10*time.Second)
	setDefault(&o.BatchAckTimeout, 2*time.Minute)
	setDefault(&o.BackoffBase, time.Second)
	setDefault(&o.BackoffMax, 5*time.Minute)
	setDefault(&o.HealthyAfter, 30*time.Second)
	setDefault(&o.DefaultInventoryInterval, time.Hour)
	setDefault(&o.RenewalRetry, time.Hour)
	setDefault(&o.RevokedRetry, state.RevokedRetry)
	setDefault(&o.RenewalCheckInterval, time.Minute)
	setDefault(&o.HandshakeTimeout, 30*time.Second)
	setDefault(&o.WriteTimeout, 30*time.Second)
	if o.Now == nil {
		o.Now = time.Now
	}
}

func setDefault[T int | time.Duration](v *T, def T) {
	if *v <= 0 {
		*v = def
	}
}

// Agent is an enrolled, running agent.
type Agent struct {
	opts      Options
	logger    *slog.Logger
	store     *state.Store
	key       keystore.Key
	buffer    *buffer.Buffer
	scheduler *checks.Scheduler
	jobs      *jobs.Manager
	storage   *storage.Manager
	patch     *patch.Manager

	resultsAdded chan struct{}

	// outbox holds messages from background work (update reports, the watchdog certificate request) for the next accepted session.
	outbox    chan *agentv1.AgentMessage
	connected atomic.Bool
	peer      atomic.Pointer[agentv1.PeerStatus]
	// signedIn is the latest list of signed-in users; nil until it was read once.
	signedIn atomic.Pointer[agentv1.SignedInUsers]
	watchdog *watchdogManager
	// watchdogReady is watchdog once it exists, for a recovery the job spool may start before (0.9.0).
	watchdogReady atomic.Pointer[watchdogManager]
	// remote serves remote control sessions (0.3.0 step 3).
	remote *remote.Server

	mu             sync.Mutex
	st             *state.State
	trust          signedconfig.Trust
	config         *agentv1.AgentConfig
	appliedPayload []byte

	// runCtx is the context of Run: remote control sessions live as long as the agent, not as long as one control connection.
	runCtx context.Context

	lastBufferError time.Time
	nextRenewal     time.Time
	nextRecovery    time.Time
}

// New loads the state, opens the identity key and the result buffer, and re-verifies the stored configuration.
func New(opts Options) (*Agent, error) {
	opts.setDefaults()
	st, err := opts.Store.Load()
	if err != nil {
		return nil, err
	}
	key, err := keystore.Open(opts.Store.Dir(), st.Key)
	if err != nil {
		return nil, fmt.Errorf("open the identity key: %w", err)
	}
	cert, err := st.IssuedCertificate()
	if err != nil {
		_ = key.Close()
		return nil, err
	}
	if !keystore.SamePublicKey(cert, key) {
		_ = key.Close()
		return nil, errors.New("the stored agent certificate does not match the identity key: enroll the agent again")
	}
	signingKey, err := st.SigningKey()
	if err != nil {
		_ = key.Close()
		return nil, err
	}
	buf, err := buffer.Open(filepath.Join(opts.Store.Dir(), BufferFileName), opts.MaxBufferedResults, opts.Logger)
	if err != nil {
		_ = key.Close()
		return nil, err
	}
	a := &Agent{
		opts:         opts,
		logger:       opts.Logger,
		store:        opts.Store,
		key:          key,
		buffer:       buf,
		resultsAdded: make(chan struct{}, 1),
		outbox:       make(chan *agentv1.AgentMessage, 64),
		st:           st,
		trust: signedconfig.Trust{
			SigningKey: signingKey, KeyID: st.SigningKeyID, InstanceID: st.InstanceID, EndpointID: st.EndpointID,
			Since: st.SignedSince, MinimumConfigVersion: st.MinimumConfigVersion,
		},
	}
	a.scheduler = checks.NewScheduler(opts.Collector, a.storeResults, opts.Logger)
	a.loadAppliedConfig()
	// The patch scans open before the jobs, so a patch job the jobs answer at the start can ask for a scan (0.9.0).
	patchScans, err := patch.NewManager(patch.Options{
		Dir:    filepath.Join(opts.Store.Dir(), PatchScansDirName),
		Access: opts.Store.Access(),
		Logger: opts.Logger,
		Now:    opts.Now,
		Managed: func() bool {
			a.mu.Lock()
			defer a.mu.Unlock()
			return a.config.GetTier() == agentv1.Tier_TIER_MANAGED
		},
		IntervalHours: func() uint32 {
			a.mu.Lock()
			defer a.mu.Unlock()
			return a.config.GetPatchScanIntervalHours()
		},
		LoadState: func() patch.ScanState {
			a.mu.Lock()
			defer a.mu.Unlock()
			return patch.ScanState{StartedAt: a.st.PatchScanStartedAt, Unfinished: a.st.PatchScanUnfinished, Repeat: a.st.PatchScanRepeat,
				HardStops: a.st.PatchScanHardStops}
		},
		SaveState:      a.savePatchScanState,
		IncludeDrivers: a.patchIncludeDrivers,
		Scan:           opts.PatchScan,
	})
	if err != nil {
		_ = buf.Close()
		_ = key.Close()
		return nil, fmt.Errorf("open the patch scan spool: %w", err)
	}
	a.patch = patchScans
	manager, err := jobs.NewManager(jobs.Options{
		Dir:    filepath.Join(opts.Store.Dir(), JobsDirName),
		Access: opts.Store.Access(),
		Logger: opts.Logger,
		Now:    opts.Now,
		Trust: func() signedconfig.Trust {
			a.mu.Lock()
			defer a.mu.Unlock()
			return a.trust
		},
		Managed: func() bool {
			a.mu.Lock()
			defer a.mu.Unlock()
			return a.config.GetTier() == agentv1.Tier_TIER_MANAGED
		},
		PatchScanning: func() bool {
			a.mu.Lock()
			defer a.mu.Unlock()
			return a.config.GetTier() == agentv1.Tier_TIER_MANAGED && a.config.GetPatchScanIntervalHours() > 0
		},
		PatchIncludeDrivers: a.patchIncludeDrivers,
		BeforePatchInstall:  a.patch.StopForInstall,
		AfterPatchInstall:   a.patch.ScanAfterInstall,
		Recover:             a.recoverFunc(opts.Watchdog != nil),
	})
	if err != nil {
		patchScans.Close()
		_ = buf.Close()
		_ = key.Close()
		return nil, fmt.Errorf("open the job spool: %w", err)
	}
	a.jobs = manager
	scans, err := storage.NewManager(storage.Options{
		Dir:    filepath.Join(opts.Store.Dir(), StorageScansDirName),
		Access: opts.Store.Access(),
		Logger: opts.Logger,
		Now:    opts.Now,
		Managed: func() bool {
			a.mu.Lock()
			defer a.mu.Unlock()
			return a.config.GetTier() == agentv1.Tier_TIER_MANAGED
		},
		IntervalHours: func() uint32 {
			a.mu.Lock()
			defer a.mu.Unlock()
			return a.config.GetStorageScanIntervalHours()
		},
		LastStarted: func() time.Time {
			a.mu.Lock()
			defer a.mu.Unlock()
			return a.st.StorageScanStartedAt
		},
		SaveStarted: a.saveStorageScanStarted,
		Scan:        opts.StorageScan,
	})
	if err != nil {
		manager.Close()
		patchScans.Close()
		_ = buf.Close()
		_ = key.Close()
		return nil, fmt.Errorf("open the storage scan spool: %w", err)
	}
	a.storage = scans
	a.remote = a.newRemoteServer()
	if opts.Watchdog != nil {
		watchdog, err := newWatchdogManager(a, *opts.Watchdog)
		if err != nil {
			patchScans.Close()
			scans.Close()
			manager.Close()
			_ = buf.Close()
			_ = key.Close()
			return nil, fmt.Errorf("prepare the watchdog: %w", err)
		}
		a.watchdog = watchdog
		a.watchdogReady.Store(watchdog)
	}
	return a, nil
}

// loadAppliedConfig re-verifies the persisted configuration. The state directory is protected, but verifying again
// costs nothing and means a modified state file cannot make the agent run anything.
func (a *Agent) loadAppliedConfig() {
	if len(a.st.AppliedConfig) == 0 {
		return
	}
	var sc agentv1.SignedConfig
	if err := proto.Unmarshal(a.st.AppliedConfig, &sc); err != nil {
		a.logger.Error("the stored configuration is unreadable; waiting for the gateway to send it again", "error", err)
		return
	}
	cfg, err := signedconfig.VerifySignature(&sc, a.trust)
	if err != nil || cfg.GetVersion() != a.st.AppliedConfigVersion {
		a.logger.Error("the stored configuration failed verification; waiting for the gateway to send it again", "error", err)
		return
	}
	a.config = cfg
	a.appliedPayload = sc.GetPayload()
}

// Close releases the key and the buffer. Run must have returned.
func (a *Agent) Close() error {
	a.scheduler.Stop()
	a.jobs.Close()
	a.storage.Close()
	a.patch.Close()
	return errors.Join(a.buffer.Close(), a.key.Close())
}

// State returns a copy of the current state.
func (a *Agent) State() state.State {
	a.mu.Lock()
	defer a.mu.Unlock()
	return *a.st
}

// Run keeps the agent connected until ctx is cancelled. It returns nil on cancellation and ErrRevoked when the
// gateway revoked the agent.
func (a *Agent) Run(ctx context.Context) error {
	a.mu.Lock()
	revoked := a.st.Revoked
	cfg := a.config
	a.mu.Unlock()
	if revoked {
		return ErrRevoked
	}
	if cfg != nil {
		a.scheduler.Apply(cfg)
	}
	defer a.scheduler.Stop()
	a.mu.Lock()
	a.runCtx = ctx
	a.mu.Unlock()
	if a.watchdog != nil {
		// A replacement of the watchdog binary that a crash interrupted is undone first.
		update.Recover(a.store.Dir(), filepath.Join(a.watchdog.opts.ProgramDir, platform.WatchdogBinaryName), a.logger)
		update.CancelPendingUninstall(a.logger)
		watchdogCtx, stopWatchdog := context.WithCancel(ctx)
		defer stopWatchdog()
		safego.Go(a.logger, "watchdog manager", func() { a.watchdog.run(watchdogCtx) })
	}

	usersCtx, stopUsers := context.WithCancel(ctx)
	defer stopUsers()
	safego.Go(a.logger, "signed-in users", func() { a.watchSignedInUsers(usersCtx) })
	safego.Go(a.logger, "storage scan schedule", func() { a.storage.Run(usersCtx) })
	safego.Go(a.logger, "patch scan schedule", func() { a.patch.Run(usersCtx) })

	bo := backoff.New(a.opts.BackoffBase, a.opts.BackoffMax)
	for {
		started := a.opts.Now()
		var outcome sessionOutcome
		err := safego.Call(a.logger, "session", func() error {
			var err error
			outcome, err = a.runSession(ctx)
			return err
		})
		if ctx.Err() != nil {
			return nil
		}
		switch outcome {
		case outcomeRevoked:
			a.scheduler.Stop()
			return ErrRevoked
		case outcomeRenewed:
			a.logger.Info("reconnecting with the renewed certificate")
			bo.Reset()
			continue
		}
		if outcome == outcomeHealthy && a.opts.Now().Sub(started) >= a.opts.HealthyAfter {
			bo.Reset()
		}
		delay := bo.Next()
		if err != nil {
			a.logger.Warn("gateway session ended", "error", err, "retryIn", delay.Round(time.Millisecond).String())
		}
		select {
		case <-ctx.Done():
			return nil
		case <-time.After(delay):
		}
	}
}

// storeResults is the scheduler sink: results go to disk first, whether or not the gateway is reachable.
func (a *Agent) storeResults(results []*agentv1.CheckResult) {
	if err := a.buffer.Add(results...); err != nil {
		now := a.opts.Now()
		a.mu.Lock()
		report := now.Sub(a.lastBufferError) >= time.Minute
		if report {
			a.lastBufferError = now
		}
		a.mu.Unlock()
		if report {
			a.logger.Error("check results could not be stored and were dropped (is the disk full?)", "error", err, "results", len(results))
		}
		return
	}
	select {
	case a.resultsAdded <- struct{}{}:
	default:
	}
}

// watchSignedInUsers reads the signed-in users now and every interval, off the session loop: listing sessions may run loginctl. A list
// that cannot be read keeps the previous one; the error is logged once until the list can be read again.
func (a *Agent) watchSignedInUsers(ctx context.Context) {
	ticker := time.NewTicker(a.opts.SignedInUsersInterval)
	defer ticker.Stop()
	failing := false
	for {
		users, err := a.opts.SignedInUsers()
		switch {
		case err != nil && !failing:
			failing = true
			a.logger.Warn("the signed-in users could not be read; the list is not updated", "error", err)
		case err == nil:
			failing = false
			a.signedIn.Store(&agentv1.SignedInUsers{Users: users})
		}
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
	}
}

// saveStorageScanStarted keeps the start of the last storage scan in the state file.
// patchedByFleetoLocked reports whether the applied configuration is managed and scans for missing updates, which the server asks
// only of an endpoint whose engine is Fleeto (0.9.0). The caller holds a.mu.
func (a *Agent) patchedByFleetoLocked() bool {
	return a.config.GetTier() == agentv1.Tier_TIER_MANAGED && a.config.GetPatchScanIntervalHours() > 0
}

// patchIncludeDrivers reports whether the scans and installations search drivers too (patch_include_drivers, 0.9.0).
func (a *Agent) patchIncludeDrivers() bool {
	a.mu.Lock()
	defer a.mu.Unlock()
	return a.patchedByFleetoLocked() && a.config.GetPatchIncludeDrivers()
}

// applyMicrosoftUpdate registers Microsoft Update or removes the agent's registration as the applied configuration asks (0.9.0).
// Only a managed configuration of an endpoint Fleeto patches can ask for it. Errors are logged, never fatal.
func (a *Agent) applyMicrosoftUpdate() {
	a.mu.Lock()
	want := a.patchedByFleetoLocked() && a.config.GetMicrosoftUpdate()
	a.mu.Unlock()
	outcome, changed, err := a.opts.MicrosoftUpdate(want)
	if err != nil {
		a.logger.Warn("could not bring the Microsoft Update registration in line with the configuration", "error", err)
		return
	}
	if changed {
		a.logger.Info("changed the Microsoft Update registration as the configuration asks", "outcome", outcome)
	}
}

// applyDistributionUpdates turns the automatic updates of a Linux distribution off or back on as the applied configuration asks
// (0.9.0) and returns the state for the inventory. Only a managed configuration of an endpoint Fleeto patches can ask for it.
func (a *Agent) applyDistributionUpdates() string {
	a.mu.Lock()
	turnOff := a.patchedByFleetoLocked() && a.config.GetTurnOffDistributionUpdates()
	a.mu.Unlock()
	state, changed, err := a.opts.DistributionUpdates(turnOff)
	if err != nil {
		a.logger.Warn("could not bring the automatic updates of the distribution in line with the configuration", "error", err)
		return state
	}
	if changed {
		a.logger.Info("changed the automatic updates of the distribution as the configuration asks", "state", state)
	}
	return state
}

// applyWindowsUpdate turns automatic Windows Update off or back on as the applied configuration asks (0.7.0) and returns the state
// for the inventory. Only a managed configuration can ask for it; action1 is whether the inventory found the Action1 agent, and from
// 0.9.0 it is also turned off on an endpoint Fleeto patches itself.
func (a *Agent) applyWindowsUpdate(action1 bool) string {
	a.mu.Lock()
	turnOff := a.config.GetTier() == agentv1.Tier_TIER_MANAGED && a.config.GetTurnOffWindowsUpdate()
	fleeto := a.patchedByFleetoLocked()
	a.mu.Unlock()
	state, changed, err := a.opts.WindowsUpdate(turnOff, action1, fleeto)
	if err != nil {
		a.logger.Warn("could not bring automatic Windows Update in line with the configuration", "error", err)
		return ""
	}
	if changed {
		a.logger.Info("changed automatic Windows Update as the configuration asks", "state", state)
	}
	return state
}

// savePatchScanState keeps the state of the last patch scan in the state file.
func (a *Agent) savePatchScanState(scan patch.ScanState) error {
	st, err := a.store.Update(func(st *state.State) error {
		st.PatchScanStartedAt = scan.StartedAt.UTC()
		st.PatchScanUnfinished, st.PatchScanRepeat, st.PatchScanHardStops = scan.Unfinished, scan.Repeat, scan.HardStops
		return nil
	})
	if err != nil {
		return err
	}
	a.mu.Lock()
	a.st = st
	a.mu.Unlock()
	return nil
}

func (a *Agent) saveStorageScanStarted(started time.Time) error {
	st, err := a.store.Update(func(st *state.State) error {
		st.StorageScanStartedAt = started.UTC()
		return nil
	})
	if err != nil {
		return err
	}
	a.mu.Lock()
	a.st = st
	a.mu.Unlock()
	return nil
}
