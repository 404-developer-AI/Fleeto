package update

import (
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/release"
	"github.com/404-developer-AI/Fleeto/agent/internal/svcctl"
)

// offered is a signed release with this test binary as its only binary, served over HTTPS, and an updater that is offered it.
type offered struct {
	manifest, signature []byte
	options             UpdaterOptions
	controller          *fakeController
	exe                 string
	now                 time.Time
	reports             []Status
	installed           string
	installedErr        error
	provisioned         int
	// status is what the download answers.
	status int
}

func newOffered(t *testing.T, component, version string) *offered {
	t.Helper()
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	binary, err := os.ReadFile(self)
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("FLEETO_PROBE_VERSION", version)
	o := &offered{now: time.Date(2026, 12, 28, 12, 0, 0, 0, time.UTC), status: http.StatusOK, controller: &fakeController{state: svcctl.StateRunning}}
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(o.status)
		if o.status == http.StatusOK {
			_, _ = w.Write(binary)
		}
	}))
	t.Cleanup(server.Close)
	pub, priv, _ := ed25519.GenerateKey(rand.Reader)
	sum := sha256.Sum256(binary)
	o.manifest = []byte(fmt.Sprintf(`{"formatVersion":1,"version":%q,"agentBinaries":[{"component":%q,"platform":%q,"architecture":%q,"file":%q,"sha256":%q,"size":%d}]}`,
		version, component, runtime.GOOS, runtime.GOARCH, release.ExpectedFile(component, runtime.GOOS, runtime.GOARCH), hex.EncodeToString(sum[:]), len(binary)))
	o.signature = ed25519.Sign(priv, o.manifest)

	dir := t.TempDir()
	healthDir := filepath.Join(dir, "target-state")
	if err := os.MkdirAll(healthDir, 0o700); err != nil {
		t.Fatal(err)
	}
	o.exe = filepath.Join(dir, "installed.exe")
	writeFile(t, o.exe, "old binary")
	o.controller.onStart = func() {
		_ = WriteHealth(healthDir, platform.AccessCurrentUser, Health{Version: version, Connected: true, ConnectedAt: o.now.Add(time.Second)})
	}
	o.options = UpdaterOptions{
		Target: Target{Component: component, Service: "fleeto-" + component, Exe: o.exe, HealthDir: healthDir}, Keys: []ed25519.PublicKey{pub},
		StateDir: dir, Access: platform.AccessCurrentUser, Controller: o.controller, Logger: discard(), MaxDelay: -1,
		Now: func() time.Time { return o.now },
		Client: func() (*http.Client, string, error) {
			return server.Client(), strings.TrimPrefix(server.URL, "https://"), nil
		},
		Report:           func(s Status) { o.reports = append(o.reports, s) },
		Connected:        func() bool { return true },
		InstalledVersion: func(context.Context) (string, error) { return o.installed, o.installedErr },
	}
	return o
}

func (o *offered) last() Status {
	if len(o.reports) == 0 {
		return Status{}
	}
	return o.reports[len(o.reports)-1]
}

// Pausing a release holds back every endpoint, also one that was told to install it again before the pause; resuming lets that go on.
func TestAPauseHoldsBackARetry(t *testing.T) {
	const id = "4b1f0f5e-8c7a-4d0e-9a51-2a3f6f0d7c11"

	t.Run("an id that arrives during the pause", func(t *testing.T) {
		o := newOffered(t, "agent", "0.9.2")
		o.installed = "0.9.1"
		u := NewUpdater(o.options)
		u.Offer(o.manifest, o.signature, false, id, true)
		u.Evaluate(context.Background())
		if o.last().State != agentv1.UpdateState_UPDATE_STATE_WAITING || o.controller.stops != 0 {
			t.Fatalf("a paused release was installed: %+v", o.reports)
		}
		// The id was not used up: it counts once the release is resumed, also outside the ring.
		u.Offer(o.manifest, o.signature, false, id, false)
		u.Evaluate(context.Background())
		if o.last().State != agentv1.UpdateState_UPDATE_STATE_INSTALLED {
			t.Fatalf("the retry did not go on after the pause: %+v", o.reports)
		}
	})

	t.Run("a retry that waits for its next attempt", func(t *testing.T) {
		o := newOffered(t, "agent", "0.9.2")
		o.installed = "0.9.1"
		o.status = http.StatusNotFound
		u := NewUpdater(o.options)
		u.Offer(o.manifest, o.signature, false, id, false)
		u.Evaluate(context.Background())
		if o.last().State != agentv1.UpdateState_UPDATE_STATE_FAILED {
			t.Fatalf("expected a failed first attempt: %+v", o.reports)
		}
		o.status = http.StatusOK
		o.now = o.now.Add(2 * time.Hour)
		u.Offer(o.manifest, o.signature, false, "", true)
		u.Evaluate(context.Background())
		if o.last().State != agentv1.UpdateState_UPDATE_STATE_WAITING || o.controller.stops != 0 {
			t.Fatalf("a stored retry installed a paused release: %+v", o.reports)
		}
		u.Offer(o.manifest, o.signature, false, "", false)
		u.Evaluate(context.Background())
		if o.last().State != agentv1.UpdateState_UPDATE_STATE_INSTALLED {
			t.Fatalf("the retry did not go on after the pause: %+v", o.reports)
		}
	})
}

// A missing service has no version to compare with, so the version of the installing service is the lowest one that counts.
func TestAMissingServiceIsNeverInstalledFromAnOlderRelease(t *testing.T) {
	for _, test := range []struct {
		own  string
		want bool
	}{{"0.9.2", true}, {"0.9.1", true}, {"0.9.3", false}, {"", false}, {"unknown", false}} {
		for _, allowed := range []bool{true, false} {
			o := newOffered(t, "watchdog", "0.9.2")
			o.options.OwnVersion = test.own
			o.options.Ready = func(*release.Manifest) bool { return true }
			o.options.Provision = func(context.Context, string, *release.Manifest, release.Binary) error {
				o.provisioned++
				return nil
			}
			u := NewUpdater(o.options)
			u.Offer(o.manifest, o.signature, allowed, "", false)
			u.Evaluate(context.Background())
			u.Evaluate(context.Background())
			if got := o.provisioned > 0; got != test.want {
				t.Errorf("own version %q, allowed %v: installed = %v", test.own, allowed, got)
			}
			if !test.want && (len(o.reports) != 1 || o.last().State != agentv1.UpdateState_UPDATE_STATE_FAILED || !strings.Contains(o.last().Detail, "older")) {
				t.Errorf("own version %q: the refusal must be reported once, got %+v", test.own, o.reports)
			}
		}
	}
}

// An installed binary that cannot be read is reported once it stays so, and the report ends when it can be read again.
func TestAnUnreadableInstalledVersionIsReported(t *testing.T) {
	o := newOffered(t, "agent", "0.9.2")
	o.installedErr = errors.New("run fleeto-agent.exe version: the file is used by another process")
	u := NewUpdater(o.options)
	u.Offer(o.manifest, o.signature, true, "", false)
	u.Evaluate(context.Background())
	if len(o.reports) != 0 {
		t.Fatalf("one failure can be a virus scanner: %+v", o.reports)
	}
	u.Evaluate(context.Background())
	u.Evaluate(context.Background())
	if len(o.reports) != 1 || o.last().State != agentv1.UpdateState_UPDATE_STATE_FAILED || !strings.Contains(o.last().Detail, "used by another process") {
		t.Fatalf("expected one failure with the cause, got %+v", o.reports)
	}
	o.installed, o.installedErr = "0.9.2", nil
	u.Evaluate(context.Background())
	u.Evaluate(context.Background())
	if len(o.reports) != 2 || o.last().State != agentv1.UpdateState_UPDATE_STATE_INSTALLED {
		t.Fatalf("the failure must end once the version is read again, got %+v", o.reports)
	}
}

func installRequest(t *testing.T) (InstallRequest, *fakeController) {
	t.Helper()
	dir := t.TempDir()
	exe := filepath.Join(dir, "fleeto-agent.exe")
	writeFile(t, exe, "old binary")
	writeFile(t, exe+".previous", "older binary")
	staged := filepath.Join(dir, "staged")
	sha, size := writeFile(t, staged, "new binary")
	controller := &fakeController{state: svcctl.StateRunning}
	return InstallRequest{
		Controller: controller, Service: "fleeto-agent", Exe: exe, Staged: staged, SHA256: sha, Size: size, Version: "0.9.2",
		JournalDir: dir, Access: platform.AccessCurrentUser, Logger: discard(),
	}, controller
}

func TestInstallLeavesTheServiceAloneDuringAnUninstall(t *testing.T) {
	t.Run("before the stop", func(t *testing.T) {
		r, controller := installRequest(t)
		r.Uninstalling = func() bool { return true }
		if outcome, err := Install(context.Background(), r); outcome != Failed || !errors.Is(err, errUninstalling) || controller.stops+controller.starts != 0 {
			t.Fatalf("got %v, %v, stops %d, starts %d", outcome, err, controller.stops, controller.starts)
		}
	})
	t.Run("before the start", func(t *testing.T) {
		r, controller := installRequest(t)
		r.Uninstalling = func() bool { return controller.stops > 0 }
		if outcome, err := Install(context.Background(), r); outcome != Failed || !errors.Is(err, errUninstalling) || controller.starts != 0 {
			t.Fatalf("got %v, %v, starts %d", outcome, err, controller.starts)
		}
		if readFile(t, r.Exe) != "old binary" {
			t.Fatal("the installed binary was not put back")
		}
	})
}

// tamperingController changes the new copy while the service stops.
type tamperingController struct {
	*fakeController
	path string
}

func (c tamperingController) Stop(ctx context.Context, name string, timeout time.Duration) error {
	if err := os.WriteFile(c.path, []byte("tampered!!"), 0o700); err != nil {
		return err
	}
	return c.fakeController.Stop(ctx, name, timeout)
}

func TestInstallComparesTheNewCopyAgainAfterTheStop(t *testing.T) {
	r, controller := installRequest(t)
	r.Controller = tamperingController{controller, r.Exe + ".new"}
	outcome, err := Install(context.Background(), r)
	if outcome != Failed || err == nil || readFile(t, r.Exe) != "old binary" || controller.state != svcctl.StateRunning {
		t.Fatalf("a copy that changed during the stop was put in place: %v %v", outcome, err)
	}
}
