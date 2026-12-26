package logging

import (
	"errors"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func logSize(t *testing.T, dir string) int64 {
	t.Helper()
	files, err := filepath.Glob(filepath.Join(dir, "*.log"))
	if err != nil {
		t.Fatal(err)
	}
	var total int64
	for _, f := range files {
		info, err := os.Stat(f)
		if err != nil {
			t.Fatal(err)
		}
		total += info.Size()
	}
	return total
}

// A value from a message of the gateway is not trusted text: the log keeps only its beginning, whatever kind of value it is.
func TestALongValueIsCutInTheLog(t *testing.T) {
	long := strings.Repeat("\x01", 100_000)
	for name, value := range map[string]any{
		"string": long, "error": errors.New(long), "list": []string{long, long}, "bytes": []byte(long), "group": slog.GroupValue(slog.String("inner", long)),
	} {
		dir := t.TempDir()
		logger, closer, err := New(dir, false, slog.LevelInfo)
		if err != nil {
			t.Fatal(err)
		}
		logger.Warn("refused a message", "jobId", "short", "value", value)
		_ = closer.Close()
		if size := logSize(t, dir); size == 0 || size > 32*1024 {
			t.Errorf("%s: one record took %d bytes", name, size)
		}
	}
}

func TestAShortValueStaysAsItIs(t *testing.T) {
	dir := t.TempDir()
	logger, closer, err := New(dir, false, slog.LevelInfo)
	if err != nil {
		t.Fatal(err)
	}
	logger.Info("connected", "server", "agents.example.test:443", "error", errors.New("a cause"), "n", 7, "ids", []string{"a", "b"})
	_ = closer.(io.Closer).Close()
	files, _ := filepath.Glob(filepath.Join(dir, "*.log"))
	data, err := os.ReadFile(files[0])
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(data), `msg=connected server=agents.example.test:443 error="a cause" n=7 ids="[a b]"`) {
		t.Fatalf("unexpected record: %s", data)
	}
}

// One day of logging never takes more than the limit, also over restarts; the file says so once, and the next day starts again.
func TestTheLogOfOneDayStaysUnderItsLimit(t *testing.T) {
	dir := t.TempDir()
	now := time.Date(2026, 12, 26, 10, 0, 0, 0, time.Local)
	const limit = 10_000
	line := []byte(strings.Repeat("x", 99) + "\n")
	open := func() *DailyFile {
		d, err := NewDailyFile(dir)
		if err != nil {
			t.Fatal(err)
		}
		d.maxBytes = limit
		d.now = func() time.Time { return now }
		return d
	}
	for range 3 {
		d := open()
		for range 500 {
			if n, err := d.Write(line); n != len(line) || err != nil {
				t.Fatalf("logging must never fail: %d %v", n, err)
			}
		}
		_ = d.Close()
	}
	if size := logSize(t, dir); size > limit || size < limit/2 {
		t.Fatalf("the log of the day is %d bytes, the limit is %d", size, limit)
	}
	data, _ := os.ReadFile(filepath.Join(dir, "fleeto-agent-20261226.log"))
	if n := strings.Count(string(data), "no more is logged today"); n != 1 {
		t.Fatalf("the file says %d times that it is full", n)
	}
	now = now.Add(24 * time.Hour)
	d := open()
	defer d.Close()
	_, _ = d.Write(line)
	if data, err := os.ReadFile(filepath.Join(dir, "fleeto-agent-20261227.log")); err != nil || string(data) != string(line) {
		t.Fatalf("the next day did not start a new log: %v", err)
	}
}
