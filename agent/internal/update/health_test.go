package update

import (
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
)

// Windows refuses to replace a file that somebody is reading. The end of a connection is written once, so it may not get lost then.
func TestHealthIsWrittenWhileTheFileIsBeingRead(t *testing.T) {
	dir := t.TempDir()
	if err := WriteHealth(dir, platform.AccessCurrentUser, Health{Version: "0.9.0", Connected: true}); err != nil {
		t.Fatal(err)
	}
	reader, err := os.Open(filepath.Join(dir, HealthFileName))
	if err != nil {
		t.Fatal(err)
	}
	go func() {
		time.Sleep(60 * time.Millisecond)
		_ = reader.Close()
	}()
	if err := WriteHealth(dir, platform.AccessCurrentUser, Health{Version: "0.9.0", Connected: false}); err != nil {
		t.Fatalf("the health file was not replaced: %v", err)
	}
	if h, err := ReadHealth(dir); err != nil || h.Connected {
		t.Fatalf("the file still says connected: %+v, %v", h, err)
	}
}
