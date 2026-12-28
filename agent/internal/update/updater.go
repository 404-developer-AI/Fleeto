package update

import (
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"math"
	"math/rand/v2"
	"net/http"
	"os"
	"path/filepath"
	"runtime"
	"sync"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/release"
	"github.com/404-developer-AI/Fleeto/agent/internal/svcctl"
)

// Target is the service an updater installs: the watchdog installs the agent, the agent installs the watchdog.
type Target struct {
	// Component as named in the release manifest.
	Component string
	Service   string
	// Exe is where the service binary is installed.
	Exe string
	// HealthDir is the state directory of the target, holding its health file.
	HealthDir string
}

// Status is one progress report of an installation, sent to the gateway as UpdateStatus.
type Status struct {
	Component string
	Version   string
	State     agentv1.UpdateState
	Detail    string
	// WaitReason and WaitFor go with UPDATE_STATE_WAITING; WaitFor is zero when the end of the wait is not known.
	WaitReason agentv1.UpdateWaitReason
	WaitFor    time.Duration
}

// Message is the status as the protocol message for the gateway.
func (s Status) Message() *agentv1.UpdateStatus {
	component := agentv1.Component_COMPONENT_AGENT
	if s.Component == release.ComponentWatchdog {
		component = agentv1.Component_COMPONENT_WATCHDOG
	}
	wait := uint32(0)
	if s.WaitFor > 0 {
		wait = uint32(min(math.Ceil(s.WaitFor.Seconds()), math.MaxUint32))
	}
	return &agentv1.UpdateStatus{
		Component: component, Version: s.Version, State: s.State, Detail: s.Detail, WaitReason: s.WaitReason, WaitSeconds: wait,
	}
}

// UpdaterOptions configures an Updater. Zero durations get production defaults.
type UpdaterOptions struct {
	Target     Target
	Keys       []ed25519.PublicKey
	StateDir   string
	Access     platform.Access
	Controller svcctl.Controller
	// Client returns an mTLS HTTP client for the gateway and the gateway host:port.
	Client func() (*http.Client, string, error)
	Report func(Status)
	Logger *slog.Logger
	// Connected reports whether the installing service has a gateway session now.
	Connected func() bool
	// InstalledVersion returns the installed version of the target, "" when it is not installed.
	InstalledVersion func(ctx context.Context) (string, error)
	// Ready reports whether the installing service already runs the release. The agent updates the watchdog only then; it provisions a
	// missing watchdog when the ring allows the release or when it runs the release itself, so a paused release reaches no new endpoint.
	Ready func(m *release.Manifest) bool
	// Provision installs a target that is not installed (the agent installs the watchdog). Nil: a missing target is left alone.
	Provision func(ctx context.Context, staged string, m *release.Manifest, binary release.Binary) error
	// OwnVersion is the version of the installing service. A missing target is never installed from an older release: there is no installed
	// version to compare with, and an older signed release can hold a flaw that was fixed since.
	OwnVersion string
	// Pause stops the supervision of the target while its binary is replaced.
	Pause func(paused bool)

	MaxDelay         time.Duration
	HealthTimeout    time.Duration
	HealthMaxTimeout time.Duration
	RetryAfter       time.Duration
	// TransientRetry is the first wait after a transient failure; it doubles with each further one up to RetryAfter.
	TransientRetry time.Duration
	Now            func() time.Time
}

type offer struct {
	manifest  []byte
	signature []byte
	allowed   bool
	// retryID is set when a user rolled the release out again to this endpoint (0.9.0).
	retryID string
	// paused is set while the release is paused: a retry, also one accepted earlier, then waits.
	paused bool
}

// Updater acts on the release offers of the gateway for one target, one installation at a time.
type Updater struct {
	opts      UpdaterOptions
	memory    *Memory
	mu        sync.Mutex
	latest    *offer
	notBefore map[string]time.Time
	lastBad   [32]byte
	// lastWait is the wait logged last, so each reason is logged once per release instead of at every evaluation.
	lastWait string
	// transientFailures counts transient failures in a row, for the backoff.
	transientFailures int
	// unreadable counts the evaluations in a row that could not read the installed version.
	unreadable int
	wake       chan struct{}
}

// NewUpdater creates an updater; call Run in a goroutine and Offer for every UpdateOffer.
func NewUpdater(opts UpdaterOptions) *Updater {
	if opts.MaxDelay < 0 {
		opts.MaxDelay = 0
	} else if opts.MaxDelay == 0 {
		opts.MaxDelay = 10 * time.Minute
	}
	if opts.HealthTimeout <= 0 {
		opts.HealthTimeout = 5 * time.Minute
	}
	if opts.HealthMaxTimeout <= 0 {
		opts.HealthMaxTimeout = 30 * time.Minute
	}
	if opts.RetryAfter <= 0 {
		opts.RetryAfter = time.Hour
	}
	if opts.TransientRetry <= 0 {
		opts.TransientRetry = time.Minute
	}
	if opts.Now == nil {
		opts.Now = time.Now
	}
	if opts.Report == nil {
		opts.Report = func(Status) {}
	}
	return &Updater{
		opts:      opts,
		memory:    OpenMemory(opts.StateDir, opts.Access),
		notBefore: map[string]time.Time{},
		wake:      make(chan struct{}, 1),
	}
}

// Offer records the latest offer of the gateway and wakes the updater. retryID is the id of a roll-out again by a user, "" when none;
// paused says that the release is paused.
func (u *Updater) Offer(manifest, signature []byte, allowed bool, retryID string, paused bool) {
	u.mu.Lock()
	u.latest = &offer{manifest: manifest, signature: signature, allowed: allowed, retryID: retryID, paused: paused}
	u.mu.Unlock()
	u.Wake()
}

// Wake makes the updater look at the latest offer again, e.g. after the agent installed its own update.
func (u *Updater) Wake() {
	select {
	case u.wake <- struct{}{}:
	default:
	}
}

// Run evaluates offers until ctx is cancelled: when one arrives and every 5 minutes (retry waits and delays pass).
func (u *Updater) Run(ctx context.Context) {
	ticker := time.NewTicker(5 * time.Minute)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-u.wake:
		case <-ticker.C:
		}
		u.Evaluate(ctx)
	}
}

// Evaluate acts on the latest offer once. Exported for tests.
func (u *Updater) Evaluate(ctx context.Context) {
	u.mu.Lock()
	o := u.latest
	u.mu.Unlock()
	if o == nil {
		return
	}
	logger := u.opts.Logger.With("component", u.opts.Target.Component)
	m, err := release.Verify(o.manifest, o.signature, u.opts.Keys)
	if err != nil {
		if sum := sha256.Sum256(o.manifest); sum != u.lastBad {
			u.lastBad = sum
			logger.Warn("the offered release is not used", "error", err)
		}
		return
	}
	binary, ok := m.Binary(u.opts.Target.Component, runtime.GOOS, runtime.GOARCH)
	if !ok {
		return
	}
	now := u.opts.Now()
	installed, err := u.opts.InstalledVersion(ctx)
	if err != nil {
		u.reportUnreadable(logger, m.Version, err)
		return
	}
	if u.unreadable >= unreadableReportAfter && installed == m.Version {
		// Ends the reported failure: nothing was wrong with the installed version itself.
		u.opts.Report(Status{Component: u.opts.Target.Component, Version: m.Version, State: agentv1.UpdateState_UPDATE_STATE_INSTALLED})
	}
	u.unreadable = 0
	provision := installed == ""
	if provision && u.opts.Provision == nil || !provision && !release.Newer(m.Version, installed) {
		return
	}
	if provision && !u.mayProvision(logger, m.Version) {
		return
	}
	// A user rolled the release out again (0.9.0): forget that it was rolled back and the wait for the next attempt, once per id. Only
	// for a release that verified and is newer, so an old id never brings back an older version.
	if !o.paused && validRetryID(o.retryID) && u.memory.StartRetry(o.retryID, u.opts.Target.Component, m.Version) {
		u.lastWait = ""
		u.transientFailures = 0
		delete(u.notBefore, m.Version)
		logger.Info("the release was rolled out again by a user; installing it now", "version", m.Version, "installed", installed)
	}
	// A pause holds back a retry that was accepted before it as well; the mark stays, so the retry goes on when the release is resumed.
	retrying := !o.paused && u.memory.Retrying(u.opts.Target.Component, m.Version)
	allowed := !o.paused && (o.allowed || retrying)
	if reason, until := u.waitReason(m, allowed, provision, now); reason != agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_UNSPECIFIED {
		u.reportWait(logger, m.Version, installed, reason, o.paused, until, now)
		return
	}
	u.lastWait = ""

	// Spread the downloads of many endpoints over time; a missing service is repaired without waiting, and so is a release a user rolled
	// out again.
	if !provision && !retrying {
		at, planned := u.notBefore[m.Version]
		if !planned {
			at = now.Add(time.Duration(rand.Int64N(int64(u.opts.MaxDelay) + 1)))
			u.notBefore[m.Version] = at
			logger.Info("release offered; installing after a random delay", "version", m.Version, "installed", installed, "at", at.UTC().Format(time.RFC3339))
			if at.After(now) {
				u.opts.Report(Status{Component: u.opts.Target.Component, Version: m.Version, State: agentv1.UpdateState_UPDATE_STATE_WAITING,
					WaitReason: agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_RANDOM_DELAY, WaitFor: at.Sub(now)})
			}
		}
		if now.Before(at) {
			time.AfterFunc(at.Sub(now), u.Wake)
			return
		}
	}

	u.install(ctx, logger, m, binary, installed, provision)
}

// unreadableReportAfter is how many evaluations in a row must fail to read the installed version before the instance is told: a virus
// scanner can hold the file for a moment.
const unreadableReportAfter = 2

// reportUnreadable logs that the installed version cannot be read, so nothing can be updated, and tells the instance when that stays so.
func (u *Updater) reportUnreadable(logger *slog.Logger, version string, err error) {
	if holders := fileHolders(u.opts.Target.Exe); holders != "" {
		err = fmt.Errorf("%w (%s)", err, holders)
	}
	logger.Warn("the installed version could not be read; no update now", "error", err)
	u.unreadable++
	if u.unreadable == unreadableReportAfter {
		u.opts.Report(Status{Component: u.opts.Target.Component, Version: version, State: agentv1.UpdateState_UPDATE_STATE_FAILED,
			Detail: truncate("The installed version could not be read, so this release is not installed: "+err.Error(), 500)})
	}
}

// mayProvision reports whether a missing target may be installed from this release: never from one older than the installing service, and
// not when that cannot be compared. The refusal is logged and reported once per release.
func (u *Updater) mayProvision(logger *slog.Logger, version string) bool {
	own, ownOK := release.ParseVersion(u.opts.OwnVersion)
	offered, offeredOK := release.ParseVersion(version)
	if ownOK && offeredOK && release.Compare(offered, own) >= 0 {
		return true
	}
	if key := version + "|older"; key != u.lastWait {
		u.lastWait = key
		detail := fmt.Sprintf("The offered release is older than the installing service (%s), so the missing %s is not installed from it. It is installed once the instance offers %s or newer.",
			u.opts.OwnVersion, u.opts.Target.Component, u.opts.OwnVersion)
		logger.Warn("a missing service is not installed from an older release", "version", version, "own", u.opts.OwnVersion)
		u.opts.Report(Status{Component: u.opts.Target.Component, Version: version, State: agentv1.UpdateState_UPDATE_STATE_FAILED, Detail: detail})
	}
	return false
}

// waitReason says why an offered release that this updater would install is not installed now; unspecified when nothing holds it
// back. until is the time the wait ends, when it is known.
func (u *Updater) waitReason(m *release.Manifest, allowed, provision bool, now time.Time) (reason agentv1.UpdateWaitReason, until time.Time) {
	component := u.opts.Target.Component
	switch {
	case u.memory.RolledBack(component, m.Version):
		return agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_ROLLED_BACK, time.Time{}
	// A missing target is installed from a release the ring has not reached when this service already runs that release.
	case !allowed && (!provision || u.opts.Ready == nil || !u.opts.Ready(m)):
		return agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_UPDATE_RING, time.Time{}
	case !u.memory.MayAttempt(component, now):
		return agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_NEXT_ATTEMPT, u.memory.NextAttempt(component)
	case !provision && u.opts.Ready != nil && !u.opts.Ready(m):
		return agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_INSTALLER_UPDATE, time.Time{}
	}
	return agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_UNSPECIFIED, time.Time{}
}

var waitTexts = map[agentv1.UpdateWaitReason]string{
	agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_ROLLED_BACK:      "this version was rolled back before and is not tried again",
	agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_UPDATE_RING:      "waiting for the update ring of the endpoint",
	agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_NEXT_ATTEMPT:     "waiting for the next attempt after a failed or postponed one",
	agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_INSTALLER_UPDATE: "waiting until this service runs the release itself",
}

// reportWait logs a wait and reports it to the gateway, once per release, reason and end time.
func (u *Updater) reportWait(logger *slog.Logger, version, installed string, reason agentv1.UpdateWaitReason, paused bool, until, now time.Time) {
	text := waitTexts[reason]
	if paused && reason == agentv1.UpdateWaitReason_UPDATE_WAIT_REASON_UPDATE_RING {
		text = "the release is paused"
	}
	key := version + "|" + text + "|" + until.UTC().Format(time.RFC3339)
	if key == u.lastWait {
		return
	}
	u.lastWait = key
	if installed == "" {
		installed = "not installed"
	}
	attrs := []any{"version", version, "installed", installed, "reason", text}
	status := Status{Component: u.opts.Target.Component, Version: version, State: agentv1.UpdateState_UPDATE_STATE_WAITING, WaitReason: reason}
	if !until.IsZero() {
		attrs = append(attrs, "nextAttempt", until.UTC().Format(time.RFC3339))
		status.WaitFor = until.Sub(now)
	}
	logger.Info("release offered; not installing it yet", attrs...)
	u.opts.Report(status)
}

// PeerJournalMaxAge bounds how long the update journal of the target holds an installation back: an older journal is left from a crash,
// and Recover of the target removes it when the target starts again.
const PeerJournalMaxAge = time.Hour

// peerBusyRetry is how soon an installation that waited for the target's own update is tried again.
const peerBusyRetry = 30 * time.Second

// peerBusy reports whether the target is replacing a binary itself right now: its update journal exists and is recent. The target's
// state directory holds both its health file and its journal. While the watchdog installs a new agent it waits for that agent to come
// up; an agent that replaced the watchdog in that window stopped it mid-wait (WS-FIL-00, 0.9.0-alpha.7), so neither replaces the other
// while the other's replacement runs.
func (u *Updater) peerBusy() bool {
	dir := u.opts.Target.HealthDir
	if dir == "" || filepath.Clean(dir) == filepath.Clean(u.opts.StateDir) {
		return false
	}
	path := filepath.Join(dir, JournalFileName)
	info, err := os.Stat(path)
	if err != nil {
		return false
	}
	started := info.ModTime()
	if data, err := os.ReadFile(path); err == nil && len(data) <= 64*1024 {
		var j Journal
		if json.Unmarshal(data, &j) == nil && !j.StartedAt.IsZero() {
			started = j.StartedAt
		}
	}
	return startedRecently(started, u.opts.Now(), PeerJournalMaxAge)
}

// waitForPeer postpones an installation while the target replaces a binary itself, logging it once per release.
func (u *Updater) waitForPeer(logger *slog.Logger, version string) {
	if key := version + "|peer"; key != u.lastWait {
		u.lastWait = key
		logger.Info("release offered; waiting until the other service finished its own update", "version", version)
	}
	time.AfterFunc(peerBusyRetry, u.Wake)
}

func (u *Updater) install(ctx context.Context, logger *slog.Logger, m *release.Manifest, binary release.Binary, installed string, provision bool) {
	t := u.opts.Target
	if u.peerBusy() {
		u.waitForPeer(logger, m.Version)
		return
	}
	report := func(state agentv1.UpdateState, detail string) {
		u.opts.Report(Status{Component: t.Component, Version: m.Version, State: state, Detail: truncate(detail, 500)})
	}
	fail := func(err error) {
		report(agentv1.UpdateState_UPDATE_STATE_FAILED, err.Error())
		if IsTransient(err) {
			wait := u.transientWait()
			logger.Warn("installing the release failed for now; retrying soon", "version", m.Version, "retryIn", wait.Round(time.Second).String(), "error", err)
			u.memory.RetryAt(t.Component, u.opts.Now().Add(wait))
			time.AfterFunc(wait, u.Wake)
			return
		}
		u.transientFailures = 0
		logger.Warn("installing the release failed; the installed version keeps running", "version", m.Version, "error", err)
		u.memory.RetryAt(t.Component, u.opts.Now().Add(u.opts.RetryAfter))
	}

	report(agentv1.UpdateState_UPDATE_STATE_DOWNLOADING, "")
	client, server, err := u.opts.Client()
	if err != nil {
		fail(err)
		return
	}
	staged := filepath.Join(u.opts.StateDir, "updates", filepath.Base(binary.File))
	defer os.Remove(staged)
	if err := Download(ctx, client, server, m.Version, binary, staged, u.opts.Access); err != nil {
		var later *RetryLaterError
		if errors.As(err, &later) {
			logger.Info("the gateway is busy; downloading later", "retryIn", later.After.String())
			u.memory.RetryAt(t.Component, u.opts.Now().Add(later.After))
			time.AfterFunc(later.After, u.Wake)
			return
		}
		fail(err)
		return
	}
	reported, err := ProbeStaged(ctx, staged, binary)
	if err == nil && reported != m.Version || errors.Is(err, ErrInvalidVersion) {
		if err == nil {
			err = errors.New("the downloaded binary reports version " + reported + " instead of " + m.Version)
		}
		// A defect of the release itself: do not download it again.
		u.memory.RecordRollback(t.Component, m.Version)
		report(agentv1.UpdateState_UPDATE_STATE_FAILED, err.Error())
		logger.Error("the downloaded binary does not match its release; this version is skipped", "version", m.Version, "error", err)
		return
	}
	if err != nil {
		// The binary could not be run to read its version (0.9.0): an antivirus holding the new file, a slow first start. That says nothing
		// about the release, so it is tried again later instead of being skipped for good.
		fail(Transient(err))
		return
	}

	report(agentv1.UpdateState_UPDATE_STATE_INSTALLING, "")
	if provision {
		if err := u.opts.Provision(ctx, staged, m, binary); err != nil {
			fail(err)
			return
		}
		u.memory.Clear(t.Component)
		u.transientFailures = 0
		logger.Info("installed", "version", m.Version)
		report(agentv1.UpdateState_UPDATE_STATE_INSTALLED, "")
		return
	}

	// The download takes a while: look again right before the service is stopped.
	if u.peerBusy() {
		u.waitForPeer(logger, m.Version)
		return
	}
	if u.opts.Pause != nil {
		u.opts.Pause(true)
		defer u.opts.Pause(false)
	}
	outcome, err := Install(ctx, InstallRequest{
		Controller: u.opts.Controller, Service: t.Service, Exe: t.Exe, Staged: staged, SHA256: binary.SHA256, Size: binary.Size,
		Version: m.Version, JournalDir: u.opts.StateDir, Access: u.opts.Access, Logger: logger, Now: u.opts.Now,
		Healthy: func(ctx context.Context, since time.Time) error {
			return WaitHealthy(HealthWait{
				Dir: t.HealthDir, Version: m.Version, Since: since, Timeout: u.opts.HealthTimeout, MaxTimeout: u.opts.HealthMaxTimeout,
				InstallerConnected: u.opts.Connected, Now: u.opts.Now,
			}, ctx.Done())
		},
	})
	switch outcome {
	case Installed:
		u.memory.Clear(t.Component)
		u.transientFailures = 0
		logger.Info("updated", "from", installed, "to", m.Version)
		report(agentv1.UpdateState_UPDATE_STATE_INSTALLED, "")
	case Interrupted:
		// This service is stopping; the new version keeps running and nothing is recorded against it.
		u.memory.Clear(t.Component)
		logger.Warn("the update was interrupted by a stop of this service; the new version is left running", "version", m.Version, "error", err)
	case RolledBack:
		u.memory.RecordRollback(t.Component, m.Version)
		logger.Error("the update was rolled back; this version is not tried again", "version", m.Version, "error", err)
		report(agentv1.UpdateState_UPDATE_STATE_ROLLED_BACK, err.Error())
	default:
		fail(err)
	}
}

// validRetryID accepts a canonical GUID only; anything else is no retry.
func validRetryID(id string) bool {
	if len(id) != 36 {
		return false
	}
	for i, r := range id {
		switch i {
		case 8, 13, 18, 23:
			if r != '-' {
				return false
			}
		default:
			if !('0' <= r && r <= '9' || 'a' <= r && r <= 'f' || 'A' <= r && r <= 'F') {
				return false
			}
		}
	}
	return true
}

// transientWait is the wait after one more transient failure in a row: TransientRetry doubled per earlier failure, at most RetryAfter,
// between half and all of that so the endpoints that failed together do not retry together.
func (u *Updater) transientWait() time.Duration {
	ceiling := u.opts.TransientRetry
	for i := 0; i < u.transientFailures && ceiling < u.opts.RetryAfter; i++ {
		ceiling *= 2
	}
	ceiling = min(ceiling, u.opts.RetryAfter)
	if u.transientFailures < 32 {
		u.transientFailures++
	}
	half := ceiling / 2
	return half + time.Duration(rand.Int64N(int64(ceiling-half)+1))
}
