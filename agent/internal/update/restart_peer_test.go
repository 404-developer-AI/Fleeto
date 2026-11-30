package update

import (
	"context"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/svcctl"
)

// A hung service does not stop: its process is ended, it is started, and the recovery waits until it connected again (0.9.0).
func TestRestartPeerEndsAHungServiceAndWaitsUntilItConnected(t *testing.T) {
	healthDir := t.TempDir()
	controller := &fakeController{state: svcctl.StateRunning, stopErr: errors.New("timeout")}
	controller.onStart = func() {
		_ = WriteHealth(healthDir, platform.AccessCurrentUser, Health{Version: "0.9.0", Connected: true, ConnectedAt: time.Now().Add(time.Second)})
	}
	var paused []bool
	killed := 0
	var out strings.Builder
	err := RestartPeer(context.Background(), RestartPeerRequest{
		Controller: controller, Service: "fleeto-agent", HealthDir: healthDir, StateDir: t.TempDir(),
		Pause: func(p bool) { paused = append(paused, p) },
		Kill: func(context.Context, string) error {
			killed++
			controller.mu.Lock()
			controller.state = svcctl.StateStopped
			controller.mu.Unlock()
			return nil
		},
		Out: &out, Interval: 10 * time.Millisecond,
	})
	if err != nil {
		t.Fatalf("recovery failed: %v\n%s", err, out.String())
	}
	if killed != 1 || controller.starts != 1 || len(paused) != 2 || !paused[0] || paused[1] {
		t.Fatalf("expected one kill, one start and a paused supervision: kills %d, starts %d, paused %v", killed, controller.starts, paused)
	}
	if !strings.Contains(out.String(), "Ending its process") || !strings.Contains(out.String(), "runs version 0.9.0") {
		t.Fatalf("the output does not tell the steps:\n%s", out.String())
	}
}

// A service that runs but never connects fails the recovery after its wait; one being replaced by an update, or disabled by an
// administrator, is left alone.
func TestRestartPeerFailsWithoutAConnectionAndRefusesDuringAnUpdate(t *testing.T) {
	healthDir := t.TempDir()
	controller := &fakeController{state: svcctl.StateRunning}
	err := RestartPeer(context.Background(), RestartPeerRequest{
		Controller: controller, Service: "fleeto-agent", HealthDir: healthDir, ConnectTimeout: 50 * time.Millisecond, Interval: 10 * time.Millisecond,
	})
	if err == nil || !strings.Contains(err.Error(), "did not connect") {
		t.Fatalf("expected a failure without a connection, got %v", err)
	}

	stateDir := t.TempDir()
	if err := os.WriteFile(filepath.Join(stateDir, JournalFileName), []byte(`{}`), 0o600); err != nil {
		t.Fatal(err)
	}
	stops := controller.stops
	err = RestartPeer(context.Background(), RestartPeerRequest{Controller: controller, Service: "fleeto-agent", HealthDir: healthDir, StateDir: stateDir})
	if !errors.Is(err, ErrRestartRefused) || controller.stops != stops {
		t.Fatalf("expected a refusal that changed nothing during an update, got %v (stops %d)", err, controller.stops-stops)
	}

	controller.state = svcctl.StateDisabled
	if err := RestartPeer(context.Background(), RestartPeerRequest{Controller: controller, Service: "fleeto-agent", HealthDir: healthDir}); !errors.Is(err, ErrRestartRefused) {
		t.Fatalf("a disabled service was restarted: %v", err)
	}
}
