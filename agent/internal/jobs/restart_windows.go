//go:build windows

package jobs

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

func shutdownExe() string {
	systemRoot := os.Getenv("SystemRoot")
	if systemRoot == "" {
		systemRoot = `C:\Windows`
	}
	return filepath.Join(systemRoot, "System32", "shutdown.exe")
}

// osRequestRestart plans a restart in 60 seconds with the reason "planned, application maintenance".
func osRequestRestart(ctx context.Context) error {
	out, err := exec.CommandContext(ctx, shutdownExe(), "/r", "/t", "60", "/d", "p:4:1", "/c", restartNotice).CombinedOutput()
	if err != nil {
		return fmt.Errorf("%w: %s", err, strings.TrimSpace(string(out)))
	}
	return nil
}

// osRestartAtOnce restarts now for a user who confirmed it. A restart that was already planned, for example after updates, would make
// shutdown refuse, so it is cancelled first. /f closes applications with unsaved work, as the planned restart does after its minute:
// without it one open document would keep the endpoint from restarting.
func osRestartAtOnce(ctx context.Context) error {
	_ = osCancelRestart()
	out, err := exec.CommandContext(ctx, shutdownExe(), "/r", "/f", "/t", "0", "/d", "p:4:1").CombinedOutput()
	if err != nil {
		return fmt.Errorf("%w: %s", err, strings.TrimSpace(string(out)))
	}
	return nil
}

func osCancelRestart() error {
	return exec.Command(shutdownExe(), "/a").Run()
}

// osRequestRestartAfter plans a restart after the notice for updates, with the reason "planned, operating system hot fix". Windows
// shows the message with the time left to every signed-in user. The message is one argument of the vector, never a command line of
// its own. With a delay of 0 (Restart now) shutdown does not imply /f, so Windows restarts as from the Start menu: an application with
// unsaved work can still ask the user.
func osRequestRestartAfter(ctx context.Context, delay time.Duration, message string) error {
	seconds := strconv.Itoa(int(max(delay, 0) / time.Second))
	out, err := exec.CommandContext(ctx, shutdownExe(), "/r", "/t", seconds, "/d", "p:2:17", "/c", message).CombinedOutput()
	if err != nil {
		return fmt.Errorf("%w: %s", err, strings.TrimSpace(string(out)))
	}
	return nil
}
