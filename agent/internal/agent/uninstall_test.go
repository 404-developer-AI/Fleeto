package agent

import (
	"crypto/ed25519"
	"errors"
	"testing"
	"time"

	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/uninstall"
)

// The instance shows an accepted uninstall as removed and does not send it again, so the agent accepts only one that was started.
func TestAnUninstallIsAcceptedOnlyOnceItWasStarted(t *testing.T) {
	g := newFakeGateway(t)
	starts := make(chan error, 2)
	starts <- errors.New("the program is not there")
	starts <- nil
	opts := testOptions(enrollForTest(t, g))
	opts.Uninstall = func() error { return <-starts }
	startAgent(t, opts)

	c := g.accept(t)
	c.expect(t, "Hello", isType[*agentv1.AgentMessage_Hello])
	payload, _ := proto.Marshal(&agentv1.UninstallCommand{UninstallId: "33333333-3333-3333-3333-333333333333", InstanceId: gwInstance,
		EndpointId: gwEndpoint, ValidUntil: timestamppb.New(time.Now().Add(time.Hour))})
	message := append(append([]byte(uninstall.Context), 0), payload...)
	command := &agentv1.ServerMessage{Body: &agentv1.ServerMessage_Uninstall{Uninstall: &agentv1.SignedUninstall{
		Payload: payload, Signature: ed25519.Sign(g.signingKey, message), KeyId: gwKeyID}}}

	// The first one cannot be started: the answer to the ping comes without an acceptance before it.
	c.send(t, command)
	c.send(t, &agentv1.ServerMessage{Body: &agentv1.ServerMessage_Ping{Ping: &agentv1.Ping{Nonce: 1}}})
	c.expect(t, "Pong", func(m *agentv1.AgentMessage) bool {
		if isType[*agentv1.AgentMessage_UninstallAccepted](m) {
			t.Fatal("an uninstall that was not started was accepted")
		}
		return isType[*agentv1.AgentMessage_Pong](m)
	})
	c.send(t, command)
	c.expect(t, "UninstallAccepted", isType[*agentv1.AgentMessage_UninstallAccepted])
}
