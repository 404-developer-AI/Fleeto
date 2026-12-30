package agent

import (
	"context"
	"errors"
	"strings"
	"testing"
	"time"

	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/state"
)

func revokedMessage(reason string) *agentv1.ServerMessage {
	return &agentv1.ServerMessage{Body: &agentv1.ServerMessage_Disconnect{Disconnect: &agentv1.Disconnect{
		Code: agentv1.DisconnectCode_DISCONNECT_CODE_REVOKED, Reason: reason}}}
}

func ackMessage() *agentv1.ServerMessage {
	return &agentv1.ServerMessage{Body: &agentv1.ServerMessage_HelloAck{HelloAck: &agentv1.HelloAck{EndpointId: gwEndpoint, HeartbeatIntervalSeconds: 30}}}
}

func isHello(m *agentv1.AgentMessage) bool { return isType[*agentv1.AgentMessage_Hello](m) }

func revokedStore(t *testing.T, g *fakeGateway) *state.Store {
	t.Helper()
	store := enrollForTest(t, g)
	if _, err := store.Update(func(st *state.State) error {
		st.Revoked, st.RevokedReason, st.RevokedAt = true, "a test", time.Now().UTC()
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	return store
}

// The gateway's word that an agent is revoked is not signed: it stops the work, and the agent asks again until it is accepted.
func TestARevokedAgentAsksAgainAndStartsWhenItIsAccepted(t *testing.T) {
	g := newFakeGateway(t)
	store := enrollForTest(t, g)
	_, done, _ := startAgent(t, testOptions(store))
	c1 := g.accept(t)
	c1.expect(t, "Hello", isHello)
	c1.send(t, revokedMessage(strings.Repeat("x", 100_000)))
	select {
	case err := <-done:
		if !errors.Is(err, ErrRevoked) {
			t.Fatalf("expected ErrRevoked, got %v", err)
		}
	case <-time.After(10 * time.Second):
		t.Fatal("the agent did not stop its work")
	}
	st, err := store.Load()
	if err != nil || !st.Revoked || len(st.RevokedReason) > state.MaxRevokedReasonBytes {
		t.Fatalf("expected a revoked state with a short reason: revoked %v, %d characters, %v", st.Revoked, len(st.RevokedReason), err)
	}

	opts := testOptions(store)
	opts.RevokedRetry = 300 * time.Millisecond
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	accepted := make(chan error, 1)
	go func() { accepted <- WaitUntilAccepted(ctx, opts) }()

	// Refused again: it stays revoked and asks another time.
	c2 := g.accept(t)
	c2.expect(t, "Hello", isHello)
	c2.send(t, revokedMessage("still"))
	c3 := g.accept(t)
	select {
	case err := <-accepted:
		t.Fatalf("a refused agent started: %v", err)
	default:
	}
	if st, _ := store.Load(); !st.Revoked {
		t.Fatal("a refused agent is not revoked any more")
	}
	// A configuration before the gateway accepted the agent is not followed.
	c3.expect(t, "Hello", isHello)
	c3.send(t, &agentv1.ServerMessage{Body: &agentv1.ServerMessage_Config{Config: g.signed(t, &agentv1.AgentConfig{
		InstanceId: gwInstance, EndpointId: gwEndpoint, Version: 7, Tier: agentv1.Tier_TIER_MANAGED}, g.signingKey)}})
	c3.send(t, ackMessage())
	select {
	case err := <-accepted:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(10 * time.Second):
		t.Fatal("the agent did not start after the gateway accepted it")
	}
	if st, err := store.Load(); err != nil || st.Revoked || st.RevokedReason != "" || !st.RevokedAt.IsZero() || st.AppliedConfigVersion != 0 {
		t.Fatalf("unexpected state after the agent was accepted: %+v %v", st, err)
	}
}

func TestARevokedAgentWaitsBeforeItAsksAgain(t *testing.T) {
	g := newFakeGateway(t)
	store := revokedStore(t, g)
	ctx, cancel := context.WithTimeout(context.Background(), time.Second)
	defer cancel()
	if err := WaitUntilAccepted(ctx, testOptions(store)); !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("expected the agent to wait, got %v", err)
	}
	select {
	case <-g.conns:
		t.Fatal("the agent asked again within the hour")
	default:
	}
}

func TestAnAgentThatEnrolledAgainStartsAtOnce(t *testing.T) {
	g := newFakeGateway(t)
	if err := WaitUntilAccepted(context.Background(), testOptions(enrollForTest(t, g))); err != nil {
		t.Fatal(err)
	}
}

// One job message that can never be sent does not hold up the results behind it.
func TestAMessageThatIsTooLargeDoesNotBlockTheOthers(t *testing.T) {
	g := newFakeGateway(t)
	store := enrollForTest(t, g)
	startAgent(t, testOptions(store))
	c := g.accept(t)
	c.expect(t, "Hello", isHello)
	c.send(t, ackMessage())
	refused := func(id, keyID string) {
		c.send(t, &agentv1.ServerMessage{Body: &agentv1.ServerMessage_Job{Job: &agentv1.SignedJob{
			Payload: mustMarshal(t, &agentv1.JobPayload{JobId: id, InstanceId: gwInstance, EndpointId: gwEndpoint}), Signature: make([]byte, 64), KeyId: keyID}}})
	}
	first, second := "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222"
	refused(first, strings.Repeat("\x01", 1_200_000))
	refused(second, "another-key")
	got := map[string]bool{}
	for len(got) < 2 {
		m := c.expect(t, "a refusal of both jobs", func(m *agentv1.AgentMessage) bool { return isType[*agentv1.AgentMessage_JobCompletion](m) })
		got[m.GetJobCompletion().GetJobId()] = true
	}
	if !got[first] || !got[second] {
		t.Fatalf("unexpected completions: %v", got)
	}
}

func TestAnOversizedMessageIsAnErrorOfItsOwn(t *testing.T) {
	s := &session{a: &Agent{}, ctx: context.Background()}
	err := s.send(&agentv1.AgentMessage{Body: &agentv1.AgentMessage_JobCompletion{JobCompletion: &agentv1.JobCompletion{Error: strings.Repeat("x", MaxMessageBytes)}}})
	if !errors.Is(err, errTooLarge) || errors.Is(err, errWrite) {
		t.Fatalf("got %v", err)
	}
}

func mustMarshal(t *testing.T, m proto.Message) []byte {
	t.Helper()
	data, err := proto.Marshal(m)
	if err != nil {
		t.Fatal(err)
	}
	return data
}
