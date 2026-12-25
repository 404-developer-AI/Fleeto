package watchdog

import (
	"crypto/ed25519"
	"crypto/rand"
	"encoding/base64"
	"errors"
	"io"
	"log/slog"
	"testing"
	"time"

	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/state"
	"github.com/404-developer-AI/Fleeto/agent/internal/uninstall"
)

// As the agent does, the watchdog accepts only an uninstall that was started.
func TestTheWatchdogAcceptsAnUninstallOnlyOnceItWasStarted(t *testing.T) {
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	payload, _ := proto.Marshal(&agentv1.UninstallCommand{UninstallId: "33333333-3333-3333-3333-333333333333", InstanceId: testInstance,
		EndpointId: testEndpoint, ValidUntil: timestamppb.New(time.Now().Add(time.Hour))})
	message := append(append([]byte(uninstall.Context), 0), payload...)
	signed := &agentv1.SignedUninstall{Payload: payload, Signature: ed25519.Sign(priv, message), KeyId: "key-1"}

	for _, startErr := range []error{errors.New("the program is not there"), nil} {
		started, accepted := false, false
		w := &Watchdog{logger: slog.New(slog.NewTextHandler(io.Discard, nil)),
			opts: Options{Now: time.Now, Uninstall: func() error { started = true; return startErr }}}
		w.st.Store(&state.State{InstanceID: testInstance, EndpointID: testEndpoint, SigningKeyID: "key-1",
			SigningPublicKey: base64.StdEncoding.EncodeToString(pub)})
		if err := w.handleUninstall(signed, func(m *agentv1.AgentMessage) error {
			accepted = m.GetUninstallAccepted() != nil && started
			return nil
		}); err != nil {
			t.Fatal(err)
		}
		if !started || accepted != (startErr == nil) {
			t.Fatalf("start error %v: started %v, accepted %v", startErr, started, accepted)
		}
	}
}
