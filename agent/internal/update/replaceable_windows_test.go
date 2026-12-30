//go:build windows

package update

import (
	"bufio"
	"context"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"

	"golang.org/x/sys/windows"
)

// holdFile is what the test binary does with FLEETO_HOLD_FILE: it keeps the file open for reading, shared for reading only (or not at all),
// until its input ends.
func holdFile(path string) {
	share := uint32(windows.FILE_SHARE_READ)
	if os.Getenv("FLEETO_HOLD_EXCLUSIVE") != "" {
		share = 0
	}
	name, _ := windows.UTF16PtrFromString(path)
	h, err := windows.CreateFile(name, windows.GENERIC_READ, share, nil, windows.OPEN_EXISTING, 0, 0)
	if err != nil {
		fmt.Println("failed:", err)
		return
	}
	defer windows.CloseHandle(h)
	fmt.Println("held")
	_, _ = bufio.NewReader(os.Stdin).ReadString('\n')
}

func startHolder(t *testing.T, path string, exclusive bool) (release func()) {
	t.Helper()
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	cmd := exec.Command(self)
	cmd.Env = append(os.Environ(), "FLEETO_HOLD_FILE="+path)
	if exclusive {
		cmd.Env = append(cmd.Env, "FLEETO_HOLD_EXCLUSIVE=1")
	}
	in, err := cmd.StdinPipe()
	if err != nil {
		t.Fatal(err)
	}
	out, err := cmd.StdoutPipe()
	if err != nil {
		t.Fatal(err)
	}
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	done := false
	release = func() {
		if !done {
			done = true
			_ = in.Close()
			_ = cmd.Wait()
		}
	}
	t.Cleanup(release)
	if line, _ := bufio.NewReader(out).ReadString('\n'); strings.TrimSpace(line) != "held" {
		t.Fatalf("the file could not be held: %s", line)
	}
	return release
}

// A program of any user that keeps a program file open must not interrupt the service: the installation ends before the stop and names it.
func TestInstallDoesNotStopTheServiceWhileAFileIsHeld(t *testing.T) {
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	holder := "held open by " + filepath.Base(self) + " (process "
	for _, suffix := range []string{"", ".previous"} {
		for _, exclusive := range []bool{false, true} {
			r, controller := installRequest(t)
			release := startHolder(t, r.Exe+suffix, exclusive)
			outcome, err := Install(context.Background(), r)
			if outcome != Failed || err == nil || controller.stops != 0 {
				t.Fatalf("held %q, exclusive %v: outcome %v, %v, %d stops", suffix, exclusive, outcome, err, controller.stops)
			}
			if !strings.Contains(err.Error(), holder) {
				t.Errorf("held %q, exclusive %v: the error does not name the program: %v", suffix, exclusive, err)
			}
			if _, err := os.Stat(r.Exe + ".new"); err == nil {
				t.Error("the new copy was left behind")
			}
			release()
			if outcome, err := Install(context.Background(), r); outcome != Installed {
				t.Fatalf("the installation must work once the file is free: %v, %v", outcome, err)
			}
		}
	}
}

// The binary of a running service can be renamed, a .previous that still runs cannot be deleted.
func TestCheckReplaceableWithRunningPrograms(t *testing.T) {
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	r, _ := installRequest(t)
	writeFile(t, r.Exe+".new", "new binary")
	if err := checkReplaceable(self, r.Exe+".previous", r.Exe+".new"); err != nil {
		t.Errorf("a running program can be renamed: %v", err)
	}
	if err := checkReplaceable(r.Exe, self, r.Exe+".new"); err == nil {
		t.Error("a running .previous cannot be deleted")
	}
	if err := checkReplaceable(r.Exe, r.Exe+".absent", r.Exe+".new"); err != nil {
		t.Errorf("without a .previous nothing is in the way: %v", err)
	}
	if readFile(t, r.Exe+".previous") != "older binary" {
		t.Error("the check changed .previous")
	}
}
