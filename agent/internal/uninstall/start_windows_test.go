//go:build windows

package uninstall

import (
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/update"
)

// A marker an interrupted uninstall left behind must not make Start report an uninstall that does not run.
func TestStartIgnoresAMarkerThatWasLeftBehind(t *testing.T) {
	t.Setenv("ProgramData", t.TempDir())
	if err := os.MkdirAll(platform.DataDir(), 0o700); err != nil {
		t.Fatal(err)
	}
	marker := filepath.Join(platform.DataDir(), update.UninstallMarkerName)
	if err := os.WriteFile(marker, nil, 0o600); err != nil {
		t.Fatal(err)
	}
	for _, at := range []time.Time{time.Now().Add(-24 * time.Hour), time.Now().Add(24 * time.Hour)} {
		if err := os.Chtimes(marker, at, at); err != nil {
			t.Fatal(err)
		}
		if err := Start(filepath.Join(t.TempDir(), "missing.exe")); err == nil {
			t.Fatal("reported as started while nothing was started")
		}
	}
}
