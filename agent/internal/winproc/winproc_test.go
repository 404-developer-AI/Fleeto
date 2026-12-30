package winproc

import (
	"io/fs"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// TestOnlyThisPackageCreatesProcessesAsAUser keeps the list of inherited handles from being forgotten: a process with a user's token is
// created through CreateAsUser only.
func TestOnlyThisPackageCreatesProcessesAsAUser(t *testing.T) {
	root := filepath.Join("..", "..")
	found := false
	err := filepath.WalkDir(root, func(path string, entry fs.DirEntry, err error) error {
		if err != nil || entry.IsDir() || !strings.HasSuffix(path, ".go") || strings.HasSuffix(path, "_test.go") {
			return err
		}
		content, err := os.ReadFile(path)
		if err != nil {
			return err
		}
		if !strings.Contains(string(content), "windows.CreateProcessAsUser(") {
			return nil
		}
		if filepath.Base(path) == "winproc_windows.go" {
			found = true
		} else {
			t.Errorf("%s calls CreateProcessAsUser itself; use winproc.CreateAsUser", path)
		}
		return nil
	})
	if err != nil {
		t.Fatal(err)
	}
	if !found {
		t.Error("CreateAsUser was not found; the test looks in the wrong place")
	}
}
