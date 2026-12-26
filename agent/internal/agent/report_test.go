package agent

import (
	"strings"
	"testing"
	"time"

	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

func TestARemoteActionIsAlwaysReported(t *testing.T) {
	a := &Agent{outbox: make(chan *agentv1.AgentMessage, 1), opts: Options{Now: time.Now}}
	for _, target := range []string{"a\xff (pid 1)", strings.Repeat("a", 999) + strings.Repeat("é", 100)} {
		a.reportRemoteAction("p", "clipboard.paste", target, target)
		if _, err := proto.Marshal(<-a.outbox); err != nil {
			t.Fatalf("%q: %v", target[:2], err)
		}
	}
}
