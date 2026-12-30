package checks

import (
	"context"
	"strings"
	"testing"
)

// The agent runs as SYSTEM: a path on another machine would sign in there as this endpoint.
func TestAbsolutePathIsOnThisMachine(t *testing.T) {
	for path, want := range map[string]bool{
		`C:\Backups\nightly.bak`: true,
		`d:/data`:                true,
		`/`:                      true,
		`/var/backups`:           true,
		`\\server\share\file`:    false,
		`//server/share/file`:    false,
		`\/server/share`:         false,
		`/\server\share`:         false,
		`\\?\UNC\server\share`:   false,
		`\\.\pipe\name`:          false,
		`\??\C:\file`:            false,
		`/??/UNC/server/share`:   false,
		`\Windows`:               false,
		`relative\file`:          false,
		``:                       false,
	} {
		if got := absolutePath(path); got != want {
			t.Errorf("absolutePath(%q) = %v, want %v", path, got, want)
		}
	}
	m := fileCheck(context.Background(), map[string]string{"path": `\\127.0.0.1\share\file`})
	if !strings.Contains(m.Error, "network paths") {
		t.Errorf("the file check answered %+v for a network path", m)
	}
}
