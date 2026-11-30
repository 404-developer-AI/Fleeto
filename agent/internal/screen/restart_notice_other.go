//go:build !windows && !linux

package screen

import (
	"context"
	"io"
	"log/slog"

	"github.com/404-developer-AI/Fleeto/agent/internal/restartnotice"
)

// OpenRestartNotice is not available off Windows and Linux.
func OpenRestartNotice(context.Context, string) (restartnotice.Card, error) { return nil, ErrNoDisplay }

// RestartNoticeTargets is empty off Windows and Linux.
func RestartNoticeTargets([]string) []string { return nil }

// RunRestartNotice is not available off Windows and Linux.
func RunRestartNotice(context.Context, io.Reader, io.Writer, *slog.Logger) error {
	return ErrNotSupported
}
