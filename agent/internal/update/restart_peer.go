package update

import (
	"context"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/svcctl"
)

// RestartPeerRequest restarts the other Fleeto service (0.9.0, Recover agent): the watchdog restarts the agent, the agent the watchdog. It is
// what the supervision cannot do: the supervision only starts a stopped service, while a hung service still counts as running.
type RestartPeerRequest struct {
	Controller svcctl.Controller
	Service    string
	// HealthDir is the state directory of the service, with its health file and its own update journal.
	HealthDir string
	// StateDir is the state directory of the service that recovers it, with the journal of its own replacement of the service.
	StateDir string
	// Pause stops the supervision of the service meanwhile, so it does not start the service halfway.
	Pause func(paused bool)
	// Kill ends the process of a service that does not stop; default svcctl.Kill.
	Kill func(ctx context.Context, name string) error
	// Out receives one line per step, for the job output.
	Out io.Writer
	// StopTimeout bounds the normal stop (default 30 seconds), ConnectTimeout the wait until the service connected again (default 2
	// minutes).
	StopTimeout    time.Duration
	ConnectTimeout time.Duration
	Interval       time.Duration
	Now            func() time.Time
}

// ErrRestartRefused marks a recovery that was not started; nothing on the endpoint was changed.
var ErrRestartRefused = errors.New("not recovered")

// RestartPeer stops the service, ends its process when it does not stop, starts it and waits until it reports a gateway session accepted after
// the start. It refuses while either service replaces a binary, while Fleeto is being uninstalled and for a service an administrator
// disabled or that is not installed.
func RestartPeer(ctx context.Context, r RestartPeerRequest) error {
	if r.Now == nil {
		r.Now = time.Now
	}
	if r.Kill == nil {
		r.Kill = svcctl.Kill
	}
	if r.Out == nil {
		r.Out = io.Discard
	}
	if r.StopTimeout <= 0 {
		r.StopTimeout = 30 * time.Second
	}
	if r.ConnectTimeout <= 0 {
		r.ConnectTimeout = 2 * time.Minute
	}
	if r.Interval <= 0 {
		r.Interval = 2 * time.Second
	}
	say := func(format string, args ...any) { _, _ = fmt.Fprintf(r.Out, format+"\n", args...) }
	refuse := func(reason string) error {
		say("%s", reason)
		return fmt.Errorf("%w: %s", ErrRestartRefused, reason)
	}

	if UninstallInProgress() {
		return refuse("Fleeto is being uninstalled from this endpoint, so the " + r.Service + " service is not restarted.")
	}
	for _, dir := range []string{r.HealthDir, r.StateDir} {
		if journalRecent(dir, r.Now()) {
			return refuse("An agent update is replacing a Fleeto service right now, so the " + r.Service +
				" service is not restarted. Try again in a few minutes.")
		}
	}
	state, err := r.Controller.Query(r.Service)
	if err != nil {
		return refuse(fmt.Sprintf("The state of the %s service cannot be read: %v", r.Service, err))
	}
	switch state {
	case svcctl.StateNotInstalled:
		return refuse("The " + r.Service + " service is not installed on this endpoint.")
	case svcctl.StateDisabled:
		return refuse("An administrator disabled the " + r.Service + " service, so Fleeto does not start it.")
	}

	if r.Pause != nil {
		r.Pause(true)
		defer r.Pause(false)
	}
	say("The %s service is %s. Stopping it.", r.Service, state)
	if err := r.Controller.Stop(ctx, r.Service, r.StopTimeout); err != nil {
		if ctx.Err() != nil {
			return ctx.Err()
		}
		say("It did not stop within %s (%v). Ending its process.", r.StopTimeout, err)
		if err := r.Kill(ctx, r.Service); err != nil {
			say("Its process could not be ended: %v", err)
			// Ask for a start anyway, so this attempt never leaves the service down.
			_ = r.Controller.Start(r.Service)
			return fmt.Errorf("the %s service did not stop and its process could not be ended: %w", r.Service, err)
		}
		say("Its process was ended.")
	} else {
		say("Stopped.")
	}

	started := r.Now()
	say("Starting the %s service.", r.Service)
	if err := r.Controller.Start(r.Service); err != nil {
		say("It could not be started: %v", err)
		return fmt.Errorf("the %s service could not be started: %w", r.Service, err)
	}
	if err := r.Controller.WaitRunning(ctx, r.Service, r.StopTimeout); err != nil {
		say("It did not start: %v", err)
		return fmt.Errorf("the %s service did not start: %w", r.Service, err)
	}
	say("Running. Waiting until it connected to Fleeto.")
	deadline := started.Add(r.ConnectTimeout)
	for {
		if h, err := ReadHealth(r.HealthDir); err == nil && h.Connected && !h.ConnectedAt.Before(started) {
			say("The %s service runs version %s and connected to Fleeto at %s.", r.Service, h.Version, h.ConnectedAt.UTC().Format(time.RFC3339))
			return nil
		}
		if r.Now().After(deadline) {
			say("It runs, but did not connect to Fleeto within %s.", r.ConnectTimeout)
			return fmt.Errorf("the %s service runs again but did not connect to Fleeto within %s", r.Service, r.ConnectTimeout)
		}
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-time.After(r.Interval):
		}
	}
}

// journalRecent reports whether the update journal in dir shows a replacement that runs now.
func journalRecent(dir string, now time.Time) bool {
	if dir == "" {
		return false
	}
	info, err := os.Stat(filepath.Join(dir, JournalFileName))
	return err == nil && startedRecently(info.ModTime(), now, PeerJournalMaxAge)
}
