package storage

import (
	"context"
	"strings"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/logging"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// The id of a request goes back in the report and is not signed, so a long one is cut before the scan starts.
func TestALongRequestIdIsCut(t *testing.T) {
	got := make(chan string, 1)
	m, err := NewManager(Options{Dir: t.TempDir(), Access: platform.AccessCurrentUser, Logger: logging.Discard(), Managed: func() bool { return true },
		Scan: func(_ context.Context, requestID string) []*agentv1.StorageScanReport { got <- requestID; return nil }})
	if err != nil {
		t.Fatal(err)
	}
	defer m.Close()
	if started, reason := m.Request(strings.Repeat("x", 4_000_000)); !started {
		t.Fatal(reason)
	}
	select {
	case id := <-got:
		if len(id) > 200 {
			t.Fatalf("the request id has %d characters", len(id))
		}
	case <-time.After(10 * time.Second):
		t.Fatal("the scan did not start")
	}
}
