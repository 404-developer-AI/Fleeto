//go:build linux

package jobs

import (
	"context"
	"fmt"
	"os/exec"
	"strings"
	"time"
)

// osNobodySignedIn reports whether systemd-logind has no session of a user. Unlike SignedInUsers it also counts root, a user who switched
// away and a terminal (SSH): their work is still open. A sign-in screen is no user. An error means it is not known.
func osNobodySignedIn() (bool, error) {
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	tool, err := exec.LookPath("loginctl")
	if err != nil {
		return false, fmt.Errorf("find loginctl: %w", err)
	}
	list, err := commandOutput(ctx, tool, "list-sessions", "--no-legend")
	if err != nil {
		return false, fmt.Errorf("list the sessions of this endpoint: %w", err)
	}
	return nobodyInSessions(list, func(id string) (string, error) {
		return commandOutput(ctx, tool, "show-session", id, "--property=Class", "--property=State")
	})
}

// nobodyInSessions reads every session of the list of loginctl. A session that ends meanwhile cannot be read and leaves it unknown.
func nobodyInSessions(list string, show func(id string) (string, error)) (bool, error) {
	for line := range strings.SplitSeq(list, "\n") {
		fields := strings.Fields(line)
		if len(fields) == 0 {
			continue
		}
		out, err := show(fields[0])
		if err != nil {
			return false, fmt.Errorf("read session %s: %w", fields[0], err)
		}
		class, state := "", ""
		for property := range strings.SplitSeq(out, "\n") {
			switch key, value, _ := strings.Cut(strings.TrimSpace(property), "="); key {
			case "Class":
				class = value
			case "State":
				state = value
			}
		}
		// "user" and its variants, such as "user-early"; not "greeter", "lock-screen", "background" or "manager". An empty class is
		// not known, so it counts as a user.
		if (class == "" || strings.HasPrefix(class, "user")) && state != "closing" {
			return false, nil
		}
	}
	return true, nil
}
