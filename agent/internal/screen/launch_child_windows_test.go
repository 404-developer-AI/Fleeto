//go:build windows

package screen

import (
	"io"
	"log/slog"
	"os"
	"testing"
	"time"

	"golang.org/x/sys/windows"
)

const echoCommand = "test-echo-child"

// The test binary stands in for the agent binary: started with echoCommand it sends its input back.
func init() {
	if len(os.Args) == 2 && os.Args[1] == echoCommand {
		_, _ = io.CopyN(os.Stdout, os.Stdin, 5)
		os.Exit(0)
	}
}

// TestAChildOfTheAgentTalksOverItsPipes starts a child the way the helper, the clipboard and the notices start, with the token of the test.
func TestAChildOfTheAgentTalksOverItsPipes(t *testing.T) {
	var token windows.Token
	if err := windows.OpenProcessToken(windows.CurrentProcess(), windows.TOKEN_ALL_ACCESS, &token); err != nil {
		t.Fatal(err)
	}
	defer token.Close()
	child, err := spawnChild(slog.New(slog.DiscardHandler), 0, echoCommand, "test child", token, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer child.Close()
	if _, err := child.In().Write([]byte("hello")); err != nil {
		t.Fatal(err)
	}
	answer := make(chan string, 1)
	go func() {
		buffer := make([]byte, 5)
		n, _ := io.ReadFull(child.Out(), buffer)
		answer <- string(buffer[:n])
	}()
	select {
	case got := <-answer:
		if got != "hello" {
			t.Fatalf("the child answered %q", got)
		}
	case <-time.After(20 * time.Second):
		t.Fatal("the child did not answer")
	}
}
