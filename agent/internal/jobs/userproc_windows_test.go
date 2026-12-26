//go:build windows

package jobs

import (
	"bytes"
	"context"
	"io"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// TestAJobAsTheUserInheritsOnlyItsOwnPipes starts a job the way it runs as the signed-in user, here with the token of the test, while
// another pipe of the service can be inherited. The job must not hold that pipe: its reader sees the end once the test closes its side.
func TestAJobAsTheUserInheritsOnlyItsOwnPipes(t *testing.T) {
	inherit := &windows.SecurityAttributes{InheritHandle: 1}
	inherit.Length = uint32(unsafe.Sizeof(*inherit))
	var read, write windows.Handle
	if err := windows.CreatePipe(&read, &write, inherit, 0); err != nil {
		t.Fatal(err)
	}
	reader := os.NewFile(uintptr(read), "other-output")
	defer reader.Close()

	var token windows.Token
	if err := windows.OpenProcessToken(windows.CurrentProcess(), windows.TOKEN_ALL_ACCESS, &token); err != nil {
		t.Fatal(err)
	}
	defer token.Close()
	dir := t.TempDir()
	script := filepath.Join(dir, "script.cmd")
	body := "@echo off\r\necho out\r\necho err 1>&2\r\nset /p answer=\r\nping -n 9 127.0.0.1 >nul\r\nexit 5\r\n"
	if err := os.WriteFile(script, []byte(body), 0o600); err != nil {
		t.Fatal(err)
	}
	var stdout, stderr bytes.Buffer
	process, tree, err := command(t.Context(), commandOptions{language: agentv1.ScriptLanguage_SCRIPT_LANGUAGE_BATCH, scriptPath: script, dir: dir,
		stdout: &stdout, stderr: &stderr, wait: time.Second, session: &signedInUser{token: token}})
	if err != nil {
		_ = windows.CloseHandle(write)
		t.Fatal(err)
	}
	defer tree.close()
	if err := process.Start(); err != nil {
		_ = windows.CloseHandle(write)
		t.Fatal(err)
	}
	tree.attach(process.Pid())
	_ = windows.CloseHandle(write)

	ended := make(chan struct{})
	go func() {
		_, _ = io.Copy(io.Discard, reader)
		close(ended)
	}()
	select {
	case <-ended:
	case <-time.After(5 * time.Second):
		t.Error("the job holds a pipe of another process")
	}

	// Its own streams and exit code work, and its input is empty.
	if err := process.Wait(); err != nil {
		t.Fatal(err)
	}
	if process.ExitCode() != 5 || strings.TrimSpace(stdout.String()) != "out" || strings.TrimSpace(stderr.String()) != "err" {
		t.Fatalf("exit code %d, output %q, errors %q", process.ExitCode(), stdout.String(), stderr.String())
	}
}

// startAsTheUser starts a script that runs for half a minute with the token of the test.
func startAsTheUser(t *testing.T, ctx context.Context, prepare func(*processTree)) (scriptProcess, error) {
	t.Helper()
	var token windows.Token
	if err := windows.OpenProcessToken(windows.CurrentProcess(), windows.TOKEN_ALL_ACCESS, &token); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { token.Close() })
	dir := t.TempDir()
	script := filepath.Join(dir, "script.cmd")
	if err := os.WriteFile(script, []byte("@echo off\r\necho ran> \"%~dp0ran.txt\"\r\nfor /l %%i in () do rem\r\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	process, tree, err := command(ctx, commandOptions{language: agentv1.ScriptLanguage_SCRIPT_LANGUAGE_BATCH, scriptPath: script, dir: dir,
		stdout: io.Discard, stderr: io.Discard, wait: time.Second, session: &signedInUser{token: token}})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(tree.close)
	if prepare != nil {
		prepare(tree)
	}
	err = process.Start()
	if err != nil {
		time.Sleep(300 * time.Millisecond)
		if _, statErr := os.Stat(filepath.Join(dir, "ran.txt")); statErr == nil {
			t.Fatal("a script that could not be contained ran")
		}
		return process, err
	}
	tree.attach(process.Pid())
	return process, nil
}

func TestAScriptThatCannotBeContainedNeverRuns(t *testing.T) {
	_, err := startAsTheUser(t, t.Context(), func(tree *processTree) {
		_ = windows.CloseHandle(tree.job)
		tree.job = 0
	})
	if err == nil || !strings.Contains(err.Error(), "contain the process") {
		t.Fatalf("started: %v", err)
	}
}

func TestTheTimeoutEndsTheScriptWhateverItsJobDoes(t *testing.T) {
	ctx, cancel := context.WithCancel(t.Context())
	defer cancel()
	var tree *processTree
	process, err := startAsTheUser(t, ctx, func(p *processTree) { tree = p })
	if err != nil {
		t.Fatal(err)
	}
	// Another, empty job in its place: ending it ends nothing.
	empty, err := windows.CreateJobObject(nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	real := tree.job
	defer windows.CloseHandle(real)
	tree.job = empty
	cancel()
	done := make(chan error, 1)
	go func() { done <- process.Wait() }()
	select {
	case <-done:
	case <-time.After(10 * time.Second):
		_ = windows.TerminateJobObject(real, 1)
		t.Fatal("the script goes on after its timeout")
	}
}
