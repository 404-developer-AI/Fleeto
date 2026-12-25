//go:build windows

package remote

import (
	"io"
	"os"
	"path/filepath"
	"testing"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// TestAScriptAsTheUserInheritsOnlyItsOwnPipes starts a script the way it runs as the signed-in user, here with the token of the test, while
// another pipe of the service can be inherited. The script must not hold that pipe: its reader sees the end once the test closes its side.
func TestAScriptAsTheUserInheritsOnlyItsOwnPipes(t *testing.T) {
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
	system32 := filepath.Join(os.Getenv("SystemRoot"), "System32")
	terminal, err := openUserPipes(token, nil, `"`+filepath.Join(system32, "cmd.exe")+`" /d /q /c "echo ready& set /p answer=& exit 7"`, system32, "the test")
	if err != nil {
		_ = windows.CloseHandle(write)
		t.Fatal(err)
	}
	defer terminal.Close()
	_ = windows.CloseHandle(write)

	ended := make(chan struct{})
	go func() {
		_, _ = io.Copy(io.Discard, reader)
		close(ended)
	}()
	select {
	case <-ended:
	case <-time.After(5 * time.Second):
		t.Error("the script holds a pipe of another process")
	}

	// Its own input, output and exit code work.
	buffer := make([]byte, 64)
	if n, err := terminal.Read(buffer); err != nil || string(buffer[:min(n, 5)]) != "ready" {
		t.Fatalf("output %q, error %v", buffer[:n], err)
	}
	if _, err := terminal.Write([]byte("go\r")); err != nil {
		t.Fatal(err)
	}
	if code, err := terminal.Wait(); err != nil || code != 7 {
		t.Fatalf("exit code %d, error %v", code, err)
	}
}
