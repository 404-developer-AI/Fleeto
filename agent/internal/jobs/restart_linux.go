//go:build linux

package jobs

import (
	"context"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"strconv"
	"strings"
	"time"
)

// shutdownPath is the shutdown command of the system, by absolute path only.
func shutdownPath() (string, error) {
	for _, path := range []string{"/usr/sbin/shutdown", "/sbin/shutdown", "/usr/bin/shutdown"} {
		if info, err := os.Stat(path); err == nil && !info.IsDir() {
			return path, nil
		}
	}
	return "", errors.New("the shutdown command was not found")
}

// osRequestRestart plans a restart in one minute.
func osRequestRestart(ctx context.Context) error {
	path, err := shutdownPath()
	if err != nil {
		return err
	}
	out, err := exec.CommandContext(ctx, path, "-r", "+1", restartNotice).CombinedOutput()
	if err != nil {
		return fmt.Errorf("%w: %s", err, strings.TrimSpace(string(out)))
	}
	return nil
}

// osRestartAtOnce restarts now for a user who confirmed it; it replaces a restart that was already planned.
func osRestartAtOnce(ctx context.Context) error {
	path, err := shutdownPath()
	if err != nil {
		return err
	}
	_ = osCancelRestart()
	out, err := exec.CommandContext(ctx, path, "-r", "now").CombinedOutput()
	if err != nil {
		return fmt.Errorf("%w: %s", err, strings.TrimSpace(string(out)))
	}
	return nil
}

func osCancelRestart() error {
	path, err := shutdownPath()
	if err != nil {
		return err
	}
	return exec.Command(path, "-c").Run()
}

// osRequestRestartAfter plans a restart after the notice for updates, in whole minutes rounded up; shutdown sends the message to the
// terminals of signed-in users (wall) and repeats it as the time runs out. The message never starts with a dash.
func osRequestRestartAfter(ctx context.Context, delay time.Duration, message string) error {
	path, err := shutdownPath()
	if err != nil {
		return err
	}
	when := "now" // Restart now: at once
	if delay > 0 {
		when = "+" + strconv.FormatUint(uint64(noticeMinutes(uint32(min(delay/time.Second, time.Duration(MaxNoticeSeconds))))), 10)
	}
	out, err := exec.CommandContext(ctx, path, "-r", when, message).CombinedOutput()
	if err != nil {
		return fmt.Errorf("%w: %s", err, strings.TrimSpace(string(out)))
	}
	return nil
}
