//go:build linux

package checks

import (
	"context"
	"io"
	"log/slog"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"

	"golang.org/x/sys/unix"
	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

func TestANamedPipeInACertificateFolderIsSkipped(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(filepath.Join(dir, "web.der"), certificate(t, "web.example", time.Now().Add(240*time.Hour)), 0o600); err != nil {
		t.Fatal(err)
	}
	pipe := filepath.Join(dir, "pipe.pem")
	if err := unix.Mkfifo(pipe, 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink("/dev/zero", filepath.Join(dir, "device.pem")); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink(filepath.Join(dir, "web.der"), filepath.Join(dir, "link.der")); err != nil {
		t.Fatal(err)
	}
	rec := &sinkRecorder{}
	s := NewScheduler(SystemCollector{}, rec.sink, slog.New(slog.DiscardHandler))
	s.Apply(&agentv1.AgentConfig{Version: 1, Tier: agentv1.Tier_TIER_MANAGED, Checks: []*agentv1.CheckSpec{{Id: "c", IntervalSeconds: 1,
		Type: agentv1.CheckType_CHECK_TYPE_CERTIFICATE_EXPIRY, Parameters: map[string]string{"location": "path", "path": dir}}}})
	waitFor(t, 5*time.Second, func() bool { return rec.count() > 0 })
	stopped := make(chan struct{})
	go func() { s.Stop(); close(stopped) }()
	select {
	case <-stopped:
	case <-time.After(5 * time.Second):
		t.Fatal("the scheduler did not stop")
	}
	if r := rec.results[0]; !strings.HasPrefix(r.GetTarget(), "web.example (") || r.GetError() != "" {
		t.Fatalf("result = %v", r)
	}
	if got := certificateFolder(context.Background(), pipe); len(got) != 1 || !strings.Contains(got[0].Error, "not a regular file") {
		t.Fatalf("a named pipe as the path itself: %+v", got)
	}
}

func TestAProcessNameThatIsNotTextStaysSendable(t *testing.T) {
	sleep, err := exec.LookPath("sleep")
	if err != nil {
		t.Skip(err)
	}
	in, err := os.Open(sleep)
	if err != nil {
		t.Skip(err)
	}
	defer in.Close()
	// The kernel takes the name of a process from the name of its file.
	path := filepath.Join(t.TempDir(), "a\xffb")
	out, err := os.OpenFile(path, os.O_CREATE|os.O_WRONLY, 0o700)
	if err != nil {
		t.Skip(err)
	}
	_, _ = io.Copy(out, in)
	_ = out.Close()
	cmd := exec.Command(path, "30")
	if err := cmd.Start(); err != nil {
		t.Skipf("could not start: %v", err)
	}
	defer func() { _ = cmd.Process.Kill(); _ = cmd.Wait() }()
	runtime.Gosched()
	ctx := context.Background()
	for _, p := range listProcesses(ctx) {
		if int(p.Pid) != cmd.Process.Pid {
			continue
		}
		waitFor(t, 5*time.Second, func() bool { n, err := p.NameWithContext(ctx); return err == nil && strings.HasPrefix(n, "a") })
		samples := describe(ctx, []share{{pid: p.Pid}}, listProcesses(ctx), nil)
		if len(samples) != 1 || samples[0].GetName() != "a?b" {
			t.Fatalf("samples = %q", samples)
		}
		if _, err := proto.Marshal(samples[0]); err != nil {
			t.Fatal(err)
		}
		return
	}
	t.Fatal("the process was not listed")
}
