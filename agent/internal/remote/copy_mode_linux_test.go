package remote

import (
	"os"
	"path/filepath"
	"syscall"
	"testing"
)

func TestACopiedFolderIsNeverMoreOpenThanItsSource(t *testing.T) {
	old := syscall.Umask(0)
	defer syscall.Umask(old)
	bs := startBackground(t)
	root := t.TempDir()
	src := filepath.Join(root, "src")
	writeFile(t, filepath.Join(src, "inner", "secret.txt"), "content")
	writeFile(t, filepath.Join(src, "open", "public.txt"), "content")
	want := map[string]os.FileMode{"": 0o700, "inner": 0o750, "open": 0o777}
	for name, mode := range want {
		if err := os.Chmod(filepath.Join(src, name), mode); err != nil {
			t.Fatal(err)
		}
	}
	if result := bs.request("copy", map[string]any{"path": src, "dest": filepath.Join(root, "copy")}); result["ok"] != true {
		t.Fatalf("copy: %v", result)
	}
	want["open"] = 0o755
	for name, mode := range want {
		info, err := os.Stat(filepath.Join(root, "copy", name))
		if err != nil {
			t.Fatal(err)
		}
		if info.Mode().Perm() != mode {
			t.Errorf("%q has mode %o, want %o", name, info.Mode().Perm(), mode)
		}
	}
	if content, err := os.ReadFile(filepath.Join(root, "copy", "inner", "secret.txt")); err != nil || string(content) != "content" {
		t.Fatalf("%q %v", content, err)
	}
}
