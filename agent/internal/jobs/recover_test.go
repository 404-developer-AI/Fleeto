package jobs

import (
	"context"
	"errors"
	"fmt"
	"io"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/logging"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/signedconfig"
)

func (f *fixture) recoverPayload(id string, t agentv1.JobType) *agentv1.JobPayload {
	return &agentv1.JobPayload{
		JobId: id, InstanceId: testInstance, EndpointId: testEndpoint, Type: t, ValidUntil: timestamppb.New(time.Now().Add(10 * time.Minute)),
		InitiatedBy: "Tess", TimeoutSeconds: 300, MaxOutputBytes: 16 * 1024, Recover: &agentv1.RecoverJob{},
	}
}

// Which service runs what (0.9.0): the watchdog only a recovery of the agent, the agent only a recovery of the watchdog, and neither
// anything that carries more than the empty recovery.
func TestARecoveryRunsOnlyInTheServiceThatRestartsTheOther(t *testing.T) {
	f := newFixture(t)
	now := time.Now()
	agent := Applied{Managed: true, Recover: true}
	watchdog := Applied{Managed: true, Recover: true, Watchdog: true}
	withScript := f.recoverPayload("11111111-1111-1111-1111-111111111118", agentv1.JobType_JOB_TYPE_RECOVER_AGENT)
	withScript.Script = &agentv1.ScriptJob{Body: "x"}
	cases := []struct {
		name    string
		payload *agentv1.JobPayload
		applied Applied
		refusal string
	}{
		{"the agent restarts the watchdog", f.recoverPayload("11111111-1111-1111-1111-111111111111", agentv1.JobType_JOB_TYPE_RECOVER_WATCHDOG), agent, ""},
		{"the watchdog restarts the agent", f.recoverPayload("11111111-1111-1111-1111-111111111112", agentv1.JobType_JOB_TYPE_RECOVER_AGENT), watchdog, ""},
		{"the agent never restarts itself", f.recoverPayload("11111111-1111-1111-1111-111111111113", agentv1.JobType_JOB_TYPE_RECOVER_AGENT), agent, "does not recover itself"},
		{"the watchdog never restarts itself", f.recoverPayload("11111111-1111-1111-1111-111111111114", agentv1.JobType_JOB_TYPE_RECOVER_WATCHDOG), watchdog, "no job but a recovery"},
		{"the watchdog runs no script", f.payload("11111111-1111-1111-1111-111111111115", agentv1.ScriptLanguage_SCRIPT_LANGUAGE_SHELL, "id\n"), watchdog, "no job but a recovery"},
		{"an agent-only endpoint recovers nothing", f.recoverPayload("11111111-1111-1111-1111-111111111116", agentv1.JobType_JOB_TYPE_RECOVER_AGENT), Applied{Watchdog: true, Recover: true}, "agent-only"},
		{"a service that cannot restart refuses", f.recoverPayload("11111111-1111-1111-1111-111111111117", agentv1.JobType_JOB_TYPE_RECOVER_WATCHDOG), Applied{Managed: true}, "does not restart its services"},
		{"a recovery carries nothing else", withScript, watchdog, "malformed"},
	}
	for _, c := range cases {
		_, err := VerifyApplied(f.sign(c.payload), f.trust, c.applied, now)
		switch {
		case c.refusal == "" && err != nil:
			t.Errorf("%s: refused: %v", c.name, err)
		case c.refusal != "" && (err == nil || !strings.Contains(err.Error(), c.refusal)):
			t.Errorf("%s: expected a refusal with %q, got %v", c.name, c.refusal, err)
		}
	}
}

// A recovery runs once, outside the slots of other jobs, and reports its steps as output and a failure as exit code 1.
func TestARecoveryReportsItsStepsAndItsOutcome(t *testing.T) {
	f := newFixture(t)
	var runs atomic.Int32
	m, err := NewManager(Options{
		Dir: t.TempDir(), Access: platform.AccessCurrentUser, Logger: logging.Discard(), Watchdog: true,
		Trust: func() signedconfig.Trust { return f.trust }, Managed: func() bool { return true }, MaxConcurrent: 1,
		Recover: func(_ context.Context, out io.Writer) error {
			n := runs.Add(1)
			fmt.Fprintln(out, "Stopping the fleeto-agent service.")
			if n > 1 {
				return errors.New("the fleeto-agent service did not start")
			}
			return nil
		},
	})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(m.Close)

	const first = "22222222-2222-2222-2222-222222222221"
	signed := f.sign(f.recoverPayload(first, agentv1.JobType_JOB_TYPE_RECOVER_AGENT))
	m.Accept(signed)
	completion, messages := completionOf(t, m, first, 5*time.Second)
	if completion.GetResult() != agentv1.JobResult_JOB_RESULT_EXITED || completion.GetExitCode() != 0 {
		t.Fatalf("expected a successful recovery, got %+v", completion)
	}
	var output strings.Builder
	for _, message := range messages {
		output.Write(message.Msg.GetJobOutput().GetData())
	}
	if !strings.Contains(output.String(), "Stopping the fleeto-agent service.") {
		t.Fatalf("the steps are not in the output: %q", output.String())
	}
	// Delivered again after a reconnect: not run again.
	m.Accept(signed)
	time.Sleep(200 * time.Millisecond)
	if runs.Load() != 1 {
		t.Fatalf("a recovery ran %d times", runs.Load())
	}

	const second = "22222222-2222-2222-2222-222222222222"
	m.Accept(f.sign(f.recoverPayload(second, agentv1.JobType_JOB_TYPE_RECOVER_AGENT)))
	completion, _ = completionOf(t, m, second, 5*time.Second)
	if completion.GetExitCode() != 1 || !strings.Contains(completion.GetError(), "did not start") {
		t.Fatalf("expected a failed recovery with its cause, got %+v", completion)
	}
}
