package watchdog

import (
	"strings"
	"testing"
	"time"

	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

func TestARemoteActionIsAlwaysReported(t *testing.T) {
	w := &Watchdog{outbox: make(chan *agentv1.AgentMessage, 1), opts: Options{Now: time.Now}}
	for _, target := range []string{"a\xff (pid 1)", strings.Repeat("a", 999) + strings.Repeat("é", 100)} {
		w.reportRemoteAction("p", "process.kill", target, target)
		if _, err := proto.Marshal(<-w.outbox); err != nil {
			t.Fatalf("%q: %v", target[:2], err)
		}
	}
}
