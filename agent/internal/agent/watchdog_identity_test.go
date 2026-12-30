package agent

import (
	"context"
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/keystore"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/state"
	"github.com/404-developer-AI/Fleeto/agent/internal/svcctl"
)

// stopHookController runs onStop while the watchdog stops, as the last thing the previous process does.
type stopHookController struct {
	recordingController
	onStop func()
}

func (c *stopHookController) Stop(ctx context.Context, name string, timeout time.Duration) error {
	if c.onStop != nil {
		c.onStop()
	}
	return c.recordingController.Stop(ctx, name, timeout)
}

type identityFixture struct {
	gateway    *fakeGateway
	conn       *gwConn
	manager    *watchdogManager
	controller *stopHookController
	store      *state.Store
	dir        string
}

// newIdentityFixture is a connected agent with a running watchdog that has no identity yet.
func newIdentityFixture(t *testing.T) *identityFixture {
	t.Helper()
	g := newFakeGateway(t)
	a, _, _ := startAgent(t, testOptions(enrollForTest(t, g)))
	c := g.accept(t)
	c.expect(t, "Hello", isType[*agentv1.AgentMessage_Hello])
	c.send(t, &agentv1.ServerMessage{Body: &agentv1.ServerMessage_HelloAck{HelloAck: &agentv1.HelloAck{EndpointId: gwEndpoint, HeartbeatIntervalSeconds: 1}}})
	for deadline := time.Now().Add(10 * time.Second); !a.connected.Load(); time.Sleep(10 * time.Millisecond) {
		if time.Now().After(deadline) {
			t.Fatal("the agent did not connect")
		}
	}
	dir := t.TempDir()
	controller := &stopHookController{recordingController: recordingController{state: svcctl.StateRunning}}
	m, err := newWatchdogManager(a, WatchdogOptions{StateDir: dir, ProgramDir: t.TempDir(), Controller: controller})
	if err != nil {
		t.Fatal(err)
	}
	return &identityFixture{gateway: g, conn: c, manager: m, controller: controller, store: state.NewStore(dir, platform.AccessCurrentUser), dir: dir}
}

// repairWithNewCertificate runs an identity check that must ask for a certificate, and answers it.
func (f *identityFixture) repairWithNewCertificate(t *testing.T) *state.State {
	t.Helper()
	// The session of the agent hands the answer to the manager of the agent; this one is the manager under test.
	done := make(chan error, 1)
	go func() { done <- f.manager.repairIdentity(context.Background()) }()
	request := f.conn.expect(t, "a watchdog certificate request", isType[*agentv1.AgentMessage_WatchdogCertificate])
	der, err := f.gateway.ca.IssueAgent(request.GetWatchdogCertificate().GetCsrDer(), gwEndpoint, gwInstance, time.Now().Add(-time.Minute), 90*24*time.Hour)
	if err != nil {
		t.Fatal(err)
	}
	f.manager.certificateResponse(&agentv1.WatchdogCertificateResponse{CertificateDer: der})
	select {
	case err := <-done:
		if err != nil {
			t.Fatalf("repair: %v", err)
		}
	case <-time.After(15 * time.Second):
		t.Fatal("the repair did not end")
	}
	st, err := f.store.Load()
	if err != nil {
		t.Fatal(err)
	}
	if st.CertificatePEM != state.EncodeCertificatePEM(der) {
		t.Fatal("the stored certificate is not the one that was issued last")
	}
	return st
}

// checkKeeps runs an identity check that must not ask for a certificate.
func (f *identityFixture) checkKeeps(t *testing.T, want *state.State) {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	if err := f.manager.repairIdentity(ctx); err != nil {
		t.Fatalf("the identity check asked for a new certificate: %v", err)
	}
	if st, err := f.store.Load(); err == nil && st.CertificatePEM != want.CertificatePEM {
		t.Fatal("the identity check replaced the certificate")
	}
}

// The previous watchdog hears that its certificate was revoked while the agent stores the new one, and may write that into the state file
// last. The new identity must survive it: before, the watchdog stayed away until the next check.
func TestANewWatchdogIdentitySurvivesTheRevocationOfThePreviousOne(t *testing.T) {
	for name, interfere := range map[string]func(f *identityFixture, previous *state.State) *state.State{
		"the new certificate marked as revoked": func(f *identityFixture, _ *state.State) *state.State {
			st, _ := f.store.Load()
			st.Revoked, st.RevokedReason = true, "revoked"
			return st
		},
		"the previous state written back": func(_ *identityFixture, previous *state.State) *state.State {
			st := *previous
			st.Revoked, st.RevokedReason = true, "revoked"
			return &st
		},
	} {
		t.Run(name, func(t *testing.T) {
			f := newIdentityFixture(t)
			first := f.repairWithNewCertificate(t)
			revoked := *first
			revoked.Revoked = true
			if err := f.store.Save(&revoked); err != nil {
				t.Fatal(err)
			}
			f.controller.onStop = func() {
				if err := f.store.Save(interfere(f, first)); err != nil {
					t.Error(err)
				}
			}

			second := f.repairWithNewCertificate(t)
			if second.Revoked || second.CertificatePEM == first.CertificatePEM {
				t.Fatal("the watchdog did not keep its new identity")
			}
			if state, _ := f.controller.Query(WatchdogServiceName); state != svcctl.StateRunning {
				t.Fatal("the watchdog was not started again")
			}
			f.checkKeeps(t, second)
		})
	}
}

// The watchdog refuses work of an earlier enrollment as the agent does, so its identity belongs to the enrollment of the agent.
func TestTheWatchdogFollowsTheEnrollmentOfTheAgent(t *testing.T) {
	f := newIdentityFixture(t)
	first := f.repairWithNewCertificate(t)
	agentState := f.manager.a.State()
	if first.SignedSince.IsZero() || !first.SignedSince.Equal(agentState.SignedSince) || first.MinimumConfigVersion != agentState.MinimumConfigVersion {
		t.Fatalf("the watchdog has %s and %d, the agent %s and %d", first.SignedSince, first.MinimumConfigVersion, agentState.SignedSince,
			agentState.MinimumConfigVersion)
	}
	f.checkKeeps(t, first)

	earlier := *first
	earlier.SignedSince = first.SignedSince.Add(-time.Hour)
	if err := f.store.Save(&earlier); err != nil {
		t.Fatal(err)
	}
	second := f.repairWithNewCertificate(t)
	if !second.SignedSince.Equal(agentState.SignedSince) {
		t.Fatal("the identity of an earlier enrollment was kept")
	}
}

// A state file or key that cannot be read for a moment is no reason for a new certificate, because that revokes the one in use. One that
// stays unreadable is replaced.
func TestAWatchdogIdentityIsReplacedOnlyWhenItStaysUnreadable(t *testing.T) {
	for name, path := range map[string]func(f *identityFixture, st *state.State) string{
		"state file": func(f *identityFixture, _ *state.State) string { return f.store.Path() },
		"key":        func(f *identityFixture, st *state.State) string { return filepath.Join(f.dir, st.Key.File) },
	} {
		t.Run(name, func(t *testing.T) {
			f := newIdentityFixture(t)
			st := f.repairWithNewCertificate(t)
			if st.Key.Kind != keystore.KindFile {
				t.Fatalf("unexpected key store %q", st.Key.Kind)
			}
			file := path(f, st)
			good, err := os.ReadFile(file)
			if err != nil {
				t.Fatal(err)
			}
			write := func(data []byte) {
				if err := os.WriteFile(file, data, 0o600); err != nil {
					t.Fatal(err)
				}
			}

			// Twice unreadable, then fine again: the count starts over.
			for range 2 {
				write([]byte("not readable"))
				for range identityReadAttempts - 1 {
					f.checkKeeps(t, st)
				}
				write(good)
				f.checkKeeps(t, st)
			}

			write([]byte("not readable"))
			for range identityReadAttempts - 1 {
				f.checkKeeps(t, st)
			}
			if f.repairWithNewCertificate(t).CertificatePEM == st.CertificatePEM {
				t.Fatal("an identity that stays unreadable was not replaced")
			}
		})
	}
}
