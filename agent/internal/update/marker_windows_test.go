//go:build windows

package update

import (
	"os"
	"testing"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
)

// The marker of an uninstall counts only when the system wrote it; WriteUninstallMarker does, also over a file of somebody else.
func TestOnlyAMarkerOfTheSystemCounts(t *testing.T) {
	t.Setenv("ProgramData", t.TempDir())
	marker, err := WriteUninstallMarker()
	if platform.IsElevated() {
		if err != nil || !UninstallInProgress() {
			t.Fatalf("the marker of an uninstall does not count: %v", err)
		}
		return
	}
	if _, statErr := os.Stat(marker); statErr != nil {
		t.Fatal(statErr)
	}
	if err == nil || UninstallInProgress() {
		t.Fatalf("a marker of a standard user counts (%v)", err)
	}
}
