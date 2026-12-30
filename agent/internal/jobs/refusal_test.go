package jobs

import (
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

func everything(string) bool { return false }

// The key id of a job is not signed: a refusal never repeats a long one, so it always fits in one message.
func TestARefusalOfALongKeyIdStaysShort(t *testing.T) {
	f := newFixture(t)
	m := f.manager(t.TempDir())
	language, body := nativeScript(false)
	id := "11111111-1111-1111-1111-111111111111"
	job := f.sign(f.payload(id, language, body))
	job.KeyId = strings.Repeat("\x01", 1_200_000)
	m.Accept(job)

	pending := m.Pending(everything)
	if len(pending) != 1 || pending[0].Msg.GetJobCompletion().GetResult() != agentv1.JobResult_JOB_RESULT_REFUSED {
		t.Fatalf("expected one refusal, got %d messages", len(pending))
	}
	if size := proto.Size(pending[0].Msg); size > 4096 {
		t.Fatalf("the refusal is %d bytes", size)
	}
}

// A completion an earlier version stored may be larger than a message: it is sent with a short text instead of blocking the others.
func TestAStoredCompletionThatIsTooLargeIsCut(t *testing.T) {
	f := newFixture(t)
	dir := t.TempDir()
	m := f.manager(dir)
	id := "11111111-1111-1111-1111-111111111111"
	data, err := proto.Marshal(&agentv1.JobCompletion{JobId: id, Result: agentv1.JobResult_JOB_RESULT_REFUSED, Error: strings.Repeat("x", 5<<20)})
	if err != nil {
		t.Fatal(err)
	}
	if err := platform.EnsureProtectedDir(filepath.Join(dir, id), platform.AccessCurrentUser); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, id, completionFile), data, 0o600); err != nil {
		t.Fatal(err)
	}
	pending := m.Pending(everything)
	if len(pending) != 1 || proto.Size(pending[0].Msg) > 4096 || pending[0].Msg.GetJobCompletion().GetResult() != agentv1.JobResult_JOB_RESULT_REFUSED {
		t.Fatalf("the stored completion was not cut: %d messages", len(pending))
	}
}

// The list of seen jobs is written whole for every job: unsigned messages cannot make it grow without end, and a signed job is always in it.
func TestUnsignedJobsDoNotFillTheListOfSeenJobs(t *testing.T) {
	f := newFixture(t)
	m := f.manager(t.TempDir())
	until := m.opts.Now().Unix()
	for i := range maxSeenUnsigned {
		m.seen[fmt.Sprintf("%08x-0000-0000-0000-000000000000", i)] = until
	}
	language, body := nativeScript(false)
	unsigned := f.sign(f.payload("11111111-1111-1111-1111-111111111111", language, body))
	unsigned.KeyId = "another-key"
	m.Accept(unsigned)
	if len(m.seen) != maxSeenUnsigned {
		t.Fatalf("an unsigned job was added to a full list: %d", len(m.seen))
	}
	expired := f.payload("22222222-2222-2222-2222-222222222222", language, body)
	expired.EndpointId = "33333333-3333-3333-3333-333333333333"
	m.Accept(f.sign(expired))
	if _, ok := m.seen["22222222-2222-2222-2222-222222222222"]; !ok {
		t.Fatal("a signed job that was refused is not remembered")
	}
}
