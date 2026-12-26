// Package logging writes the agent log to a daily file and removes files older than the retention period.
//
// Nothing that is a secret may be logged: enrollment tokens, private keys and certificate private parts never reach
// a logger. Callers log identifiers (endpoint id, key id, sequence numbers), never payloads.
package logging

import (
	"fmt"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/limits"
)

const (
	filePrefix = "fleeto-agent-"
	fileSuffix = ".log"
	// Retention is how long log files are kept.
	Retention = 7 * 24 * time.Hour
	// MaxDayBytes is the most one service logs in a day. A normal day stays far below it; what comes after it is not logged.
	MaxDayBytes = 20 << 20
	// maxValueBytes is the longest message or value in a record: enough for a stack trace.
	maxValueBytes = 4096
	fullNotice    = "The log of this day reached its limit; no more is logged today.\n"
)

// DailyFile is an io.Writer that writes to <dir>/fleeto-agent-YYYYMMDD.log (local date) and rotates at midnight.
type DailyFile struct {
	dir    string
	prefix string
	now    func() time.Time
	// maxBytes limits the file of one day, size is what it holds, and full stops the rest of the day.
	maxBytes int64
	size     int64
	full     bool
	mu       sync.Mutex
	day      string
	file     *os.File
	lastErr  time.Time
}

// NewDailyFile creates the log directory when needed.
func NewDailyFile(dir string) (*DailyFile, error) {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return nil, fmt.Errorf("create log directory %s: %w", dir, err)
	}
	return &DailyFile{dir: dir, prefix: filePrefix, now: time.Now, maxBytes: MaxDayBytes}, nil
}

// WatchdogPrefix names the log files of the watchdog: fleeto-watchdog-YYYYMMDD.log (0.2.1).
const WatchdogPrefix = "fleeto-watchdog-"

// NewNamed builds a logger like New with another file name prefix.
func NewNamed(dir, prefix string, console bool, level slog.Level) (*slog.Logger, io.Closer, error) {
	return newLogger(dir, prefix, console, level)
}

// Write appends p to the file of the current day. Write errors (a full disk) are swallowed after reporting once a
// minute on stderr: logging must never stop the agent.
func (d *DailyFile) Write(p []byte) (int, error) {
	d.mu.Lock()
	defer d.mu.Unlock()
	written := len(p)
	now := d.now()
	day := now.Format("20060102")
	if d.file == nil || day != d.day {
		if d.file != nil {
			_ = d.file.Close()
			d.file = nil
		}
		f, err := os.OpenFile(filepath.Join(d.dir, d.prefix+day+fileSuffix), os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
		if err != nil {
			d.reportError(now, err)
			return len(p), nil
		}
		d.file = f
		d.day = day
		d.size, d.full = 0, false
		if info, err := f.Stat(); err == nil {
			d.size = info.Size()
		}
		// A service that starts again on the same day goes on with the file, also when that is full already.
		d.full = d.size > 0 && d.endsWithNotice()
		d.prune(now)
	}
	if d.full {
		return len(p), nil
	}
	if d.size+int64(len(p))+int64(len(fullNotice)) > d.maxBytes {
		d.full = true
		p = []byte(fullNotice)
	}
	n, err := d.file.Write(p)
	d.size += int64(n)
	if err != nil {
		d.reportError(now, err)
	}
	return written, nil
}

// endsWithNotice reports whether the file of today already says that it is full.
func (d *DailyFile) endsWithNotice() bool {
	f, err := os.Open(filepath.Join(d.dir, d.prefix+d.day+fileSuffix))
	if err != nil {
		return false
	}
	defer f.Close()
	end := make([]byte, len(fullNotice))
	if _, err := f.ReadAt(end, max(d.size-int64(len(end)), 0)); err != nil {
		return false
	}
	return string(end) == fullNotice
}

// Close closes the current file.
func (d *DailyFile) Close() error {
	d.mu.Lock()
	defer d.mu.Unlock()
	if d.file == nil {
		return nil
	}
	err := d.file.Close()
	d.file = nil
	return err
}

func (d *DailyFile) reportError(now time.Time, err error) {
	if now.Sub(d.lastErr) < time.Minute {
		return
	}
	d.lastErr = now
	fmt.Fprintf(os.Stderr, "fleeto-agent: cannot write log file: %v\n", err)
}

// prune removes log files whose date is older than the retention period.
func (d *DailyFile) prune(now time.Time) {
	entries, err := os.ReadDir(d.dir)
	if err != nil {
		return
	}
	cutoff := now.Add(-Retention)
	for _, e := range entries {
		name := e.Name()
		if e.IsDir() || !strings.HasPrefix(name, d.prefix) || !strings.HasSuffix(name, fileSuffix) {
			continue
		}
		day, err := time.ParseInLocation("20060102", strings.TrimSuffix(strings.TrimPrefix(name, d.prefix), fileSuffix), now.Location())
		if err != nil {
			continue
		}
		// A file is dated at the start of its day; keep it until its last moment is older than the cutoff.
		if day.Add(24 * time.Hour).Before(cutoff) {
			_ = os.Remove(filepath.Join(d.dir, name))
		}
	}
}

// New builds the agent logger. When console is true, records also go to stderr (foreground mode).
func New(dir string, console bool, level slog.Level) (*slog.Logger, io.Closer, error) {
	return newLogger(dir, filePrefix, console, level)
}

func newLogger(dir, prefix string, console bool, level slog.Level) (*slog.Logger, io.Closer, error) {
	file, err := NewDailyFile(dir)
	if err != nil {
		return nil, nil, err
	}
	file.prefix = prefix
	var w io.Writer = file
	if console {
		w = io.MultiWriter(file, os.Stderr)
	}
	handler := slog.NewTextHandler(w, &slog.HandlerOptions{Level: level, ReplaceAttr: cutValue})
	return slog.New(handler), file, nil
}

// cutValue keeps a long message or value out of the log: it can come from a message that is not verified.
func cutValue(_ []string, attr slog.Attr) slog.Attr {
	switch attr.Value.Kind() {
	case slog.KindString:
		if s := attr.Value.String(); len(s) > maxValueBytes {
			attr.Value = slog.StringValue(limits.Text(s, maxValueBytes))
		}
	case slog.KindAny:
		var s string
		switch v := attr.Value.Any().(type) {
		case *slog.Source:
			return attr
		case []byte:
			s = string(v)
		default:
			s = fmt.Sprintf("%+v", v)
		}
		if len(s) > maxValueBytes {
			attr.Value = slog.StringValue(limits.Text(s, maxValueBytes))
		}
	}
	return attr
}

// Discard returns a logger that drops everything, for tests and short-lived commands.
func Discard() *slog.Logger {
	return slog.New(slog.DiscardHandler)
}
