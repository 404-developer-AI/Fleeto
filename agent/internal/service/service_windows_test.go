//go:build windows

package service

import (
	"encoding/json"
	"os"
	"path/filepath"
	"testing"

	"github.com/404-developer-AI/Fleeto/agent/internal/keystore"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/state"
)

// Every user can create folders in C:\ProgramData, so a state file an uninstall finds there may be one a standard user wrote. The key it
// names is then not the one that is deleted.
func TestAnUninstallTakesTheKeyOnlyFromAStateOfTheSystem(t *testing.T) {
	if platform.IsElevated() {
		t.Skip("an elevated test owns what it creates like the system; this test needs a standard user")
	}
	stateDir := filepath.Join(t.TempDir(), "Watchdog")
	if err := os.MkdirAll(stateDir, 0o755); err != nil {
		t.Fatal(err)
	}
	planted := state.State{
		Server: "agents.rmm.example:443", EndpointID: "00000000-0000-4000-8000-000000000001",
		Key: state.KeyRef{Kind: keystore.KindCNG, Name: "Key of another program", Machine: true},
	}
	data, err := json.Marshal(planted)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(stateDir, state.FileName), data, 0o644); err != nil {
		t.Fatal(err)
	}
	if st, err := state.NewStore(stateDir, platform.AccessSystem).Load(); err != nil || st.Key.Name != planted.Key.Name {
		t.Fatalf("the planted state must be readable for this test to say anything: %v", err)
	}

	fixed := state.KeyRef{Kind: keystore.KindCNG, Name: "Fixed key", Machine: true}
	if got := storedKey(stateDir, fixed); got != fixed {
		t.Fatalf("the uninstall would delete %+v", got)
	}
}
