package agent

import (
	"path/filepath"
	"strings"
	"testing"

	bolt "go.etcd.io/bbolt"
	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/buffer"
	"github.com/404-developer-AI/Fleeto/agent/internal/logging"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// A batch an older agent stored can be too large for a message; the results behind it must still arrive.
func TestABatchThatCannotBeSentDoesNotHoldBackLaterResults(t *testing.T) {
	g := newFakeGateway(t)
	store := enrollForTest(t, g)
	path := filepath.Join(store.Dir(), BufferFileName)
	b, err := buffer.Open(path, 0, logging.Discard())
	if err != nil {
		t.Fatal(err)
	}
	if err := b.Add(&agentv1.CheckResult{CheckId: "old"}); err != nil {
		t.Fatal(err)
	}
	batch, err := b.NextBatch(0)
	if err != nil {
		t.Fatal(err)
	}
	if err := b.Add(&agentv1.CheckResult{CheckId: "later"}); err != nil {
		t.Fatal(err)
	}
	_ = b.Close()
	batch.Results[0].Target = strings.Repeat("x", MaxMessageBytes)
	data, err := proto.Marshal(batch)
	if err != nil {
		t.Fatal(err)
	}
	db, err := bolt.Open(path, 0o600, nil)
	if err != nil {
		t.Fatal(err)
	}
	err = db.Update(func(tx *bolt.Tx) error {
		k, _ := tx.Bucket([]byte("batches")).Cursor().First()
		return tx.Bucket([]byte("batches")).Put(append([]byte(nil), k...), data)
	})
	if err != nil {
		t.Fatal(err)
	}
	_ = db.Close()

	startAgent(t, testOptions(store))
	c := g.accept(t)
	c.expect(t, "Hello", func(m *agentv1.AgentMessage) bool { return isType[*agentv1.AgentMessage_Hello](m) })
	c.send(t, &agentv1.ServerMessage{Body: &agentv1.ServerMessage_HelloAck{HelloAck: &agentv1.HelloAck{EndpointId: gwEndpoint, HeartbeatIntervalSeconds: 30}}})
	got := c.expect(t, "a batch", func(m *agentv1.AgentMessage) bool { return isType[*agentv1.AgentMessage_CheckResults](m) }).GetCheckResults()
	if got.GetSequence() != 2 || len(got.GetResults()) != 1 || got.GetResults()[0].GetCheckId() != "later" {
		t.Fatalf("batch %d with %d results", got.GetSequence(), len(got.GetResults()))
	}
}
