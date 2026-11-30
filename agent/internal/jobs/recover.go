package jobs

import (
	"context"
	"crypto/sha256"
	"errors"
	"os"
	"path/filepath"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// A recovery (0.9.0, Recover agent) restarts the other Fleeto service: the watchdog the agent, the agent the watchdog. The signed payload
// carries nothing to run; Options.Recover does the fixed steps and writes them as the output of the job.

// recoverOutputBytes bounds the output of a recovery: a few lines.
const recoverOutputBytes = 16 * 1024

func isRecover(t agentv1.JobType) bool {
	return t == agentv1.JobType_JOB_TYPE_RECOVER_AGENT || t == agentv1.JobType_JOB_TYPE_RECOVER_WATCHDOG
}

func (m *Manager) runRecover(id string, payload *agentv1.JobPayload) {
	if m.opts.Now().After(payload.GetValidUntil().AsTime().Add(ClockTolerance)) {
		m.complete(id, &agentv1.JobCompletion{Result: agentv1.JobResult_JOB_RESULT_REFUSED, Error: "the job expired before it could start"})
		return
	}
	if err := platform.WriteFileAtomic(filepath.Join(m.dir(id), startedFile), []byte(m.opts.Now().UTC().Format(time.RFC3339Nano)), m.opts.Access); err != nil {
		m.complete(id, &agentv1.JobCompletion{Result: agentv1.JobResult_JOB_RESULT_FAILED_TO_START, Error: "could not record the start: " + err.Error()})
		return
	}
	m.signal()
	stdout := &streamWriter{m: m, id: id, stream: agentv1.JobStream_JOB_STREAM_STDOUT, budget: &outputBudget{remaining: recoverOutputBytes},
		hash: sha256.New()}
	ctx, cancel := context.WithTimeout(m.ctx, Timeout(payload))
	defer cancel()
	err := m.opts.Recover(ctx, stdout)
	stdout.flushPartial()
	completion := &agentv1.JobCompletion{Result: agentv1.JobResult_JOB_RESULT_EXITED, Stdout: stdout.summary(), OutputTruncated: stdout.budget.truncated()}
	switch {
	case err == nil:
	case errors.Is(err, ctx.Err()) && ctx.Err() != nil && m.ctx.Err() == nil:
		completion.Result = agentv1.JobResult_JOB_RESULT_TIMED_OUT
		completion.Error = "the recovery did not finish within its time"
	case m.ctx.Err() != nil:
		// This service is stopping: the outcome is unknown, as for any job.
		completion.Result = agentv1.JobResult_JOB_RESULT_INTERRUPTED
		completion.Error = "The service that ran the recovery stopped meanwhile."
	default:
		completion.ExitCode = 1
		completion.Error = err.Error()
	}
	if stdout.err != nil {
		m.opts.Logger.Warn("could not store the output of a recovery", "jobId", id, "error", stdout.err)
		_ = os.Remove(filepath.Join(m.dir(id), chunkName(agentv1.JobStream_JOB_STREAM_STDOUT, 0)))
		completion.Stdout = &agentv1.JobStreamSummary{}
	}
	m.complete(id, completion)
}
