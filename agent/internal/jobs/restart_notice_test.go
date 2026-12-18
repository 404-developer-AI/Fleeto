package jobs

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/logging"
	"github.com/404-developer-AI/Fleeto/agent/internal/patch"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/restartnotice"
	"github.com/404-developer-AI/Fleeto/agent/internal/signedconfig"
)

// fakeCard is a card on one session that a test answers.
type fakeCard struct {
	session string
	states  chan restartnotice.State
	answers chan restartnotice.Answer
	closed  atomic.Bool
	once    sync.Once
}

func (c *fakeCard) Send(s restartnotice.State) error {
	select {
	case c.states <- s:
	default:
	}
	return nil
}

func (c *fakeCard) Answers() <-chan restartnotice.Answer { return c.answers }

func (c *fakeCard) Close() {
	c.once.Do(func() {
		c.closed.Store(true)
		close(c.answers)
	})
}

// fakeScreen replaces the sessions and the cards, with a clock the test moves.
type fakeScreen struct {
	mu       sync.Mutex
	sessions []string
	users    int
	cards    []*fakeCard
	offset   atomic.Int64
}

func useFakeScreen(t *testing.T, sessions []string, users int) *fakeScreen {
	t.Helper()
	fake := &fakeScreen{sessions: sessions, users: users}
	oldSessions, oldOpen, oldRescan, oldNobody := noticeSessions, openNoticeCard, noticeRescan, nobodySignedIn
	nobodySignedIn = func() (bool, error) {
		fake.mu.Lock()
		defer fake.mu.Unlock()
		return fake.users == 0, nil
	}
	noticeSessions = func() ([]string, int, error) {
		fake.mu.Lock()
		defer fake.mu.Unlock()
		return append([]string(nil), fake.sessions...), fake.users, nil
	}
	openNoticeCard = func(_ context.Context, session string) (restartnotice.Card, error) {
		card := &fakeCard{session: session, states: make(chan restartnotice.State, 64), answers: make(chan restartnotice.Answer, 4)}
		fake.mu.Lock()
		fake.cards = append(fake.cards, card)
		fake.mu.Unlock()
		return card, nil
	}
	noticeRescan = 20 * time.Millisecond
	t.Cleanup(func() {
		noticeSessions, openNoticeCard, noticeRescan, nobodySignedIn = oldSessions, oldOpen, oldRescan, oldNobody
	})
	return fake
}

func (s *fakeScreen) now() time.Time { return time.Now().Add(time.Duration(s.offset.Load())) }

func (s *fakeScreen) advance(d time.Duration) { s.offset.Add(int64(d)) }

func (s *fakeScreen) setUsers(n int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.users = n
}

// openCards is the cards that are not closed.
func (s *fakeScreen) openCards() []*fakeCard {
	s.mu.Lock()
	defer s.mu.Unlock()
	var out []*fakeCard
	for _, c := range s.cards {
		if !c.closed.Load() {
			out = append(out, c)
		}
	}
	return out
}

// waitCard waits for an open card and its latest state.
func (s *fakeScreen) waitCard(t *testing.T) (*fakeCard, restartnotice.State) {
	t.Helper()
	var card *fakeCard
	waitFor(t, "a card", func() bool {
		cards := s.openCards()
		if len(cards) == 0 {
			return false
		}
		card = cards[len(cards)-1]
		return true
	})
	var state restartnotice.State
	select {
	case state = <-card.states:
	case <-time.After(5 * time.Second):
		t.Fatal("the card got no state")
	}
	for {
		select {
		case state = <-card.states:
		default:
			return card, state
		}
	}
}

func (f *fixture) noticeManager(dir string, fake *fakePatch, screen *fakeScreen) *Manager {
	m, err := NewManager(Options{
		Dir: dir, Access: platform.AccessCurrentUser, Logger: logging.Discard(), Now: screen.now,
		Trust: func() signedconfig.Trust { return f.trust }, Managed: func() bool { return true }, FlushInterval: 50 * time.Millisecond,
		PatchScanning: func() bool { return true }, AfterPatchInstall: func() { fake.after.Add(1) },
	})
	if err != nil {
		f.t.Fatal(err)
	}
	f.t.Cleanup(m.Close)
	return m
}

func (f *fixture) noticePayload(id string, answer, limit uint32, server bool) *agentv1.JobPayload {
	payload := f.patchPayload(id, 3600, agentv1.PatchRestart_PATCH_RESTART_IF_REQUIRED)
	payload.PatchInstall.RestartNoticeSeconds = answer
	payload.PatchInstall.RestartPostponeLimitSeconds = limit
	payload.PatchInstall.RestartServer = server
	payload.PatchInstall.RestartTitle = "Neustart"
	payload.PatchInstall.RestartPostponeLabel = "Später"
	payload.PatchInstall.RestartNowLabel = "Jetzt"
	return payload
}

func (fake *fakePatch) restartCalls() []string {
	fake.mu.Lock()
	defer fake.mu.Unlock()
	return append([]string(nil), fake.restarts...)
}

func pendingOutput(m *Manager, id string) string {
	return outputOf(m.Pending(func(string) bool { return false }), id)
}

func TestTheUserPostponesTheRestartAndWithoutAnAnswerItFollowsAfterTheFinalMinute(t *testing.T) {
	useFakeRestart(t, time.Now().Add(-time.Hour))
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	scr := useFakeScreen(t, []string{"1"}, 1)
	f := newFixture(t)
	dir := t.TempDir()
	id := "51111111-1111-1111-1111-111111111111"
	m := f.noticeManager(dir, fake, scr)
	m.Accept(f.sign(f.noticePayload(id, 15*60, 120*60, false)))

	card, state := scr.waitCard(t)
	if state.Texts.Title != "Neustart" || state.Texts.Postpone != "Später" || state.Texts.Now != "Jetzt" || !state.Postponing ||
		state.Left != 120 || fmt.Sprint(state.Choices) != "[1 5 15 30 60]" || !state.RestartNow || state.Answer != 900 {
		t.Fatalf("first state %+v", state)
	}
	if calls := fake.restartCalls(); len(calls) != 0 {
		t.Fatalf("nothing is asked of the operating system while the card shows: %v", calls)
	}
	waitFor(t, "the waiting line", func() bool { return strings.Contains(pendingOutput(m, id), "fleeto-patch: restart waiting ") })

	card.answers <- restartnotice.Answer{Answer: restartnotice.AnswerPostpone, Minutes: 30, DueAt: state.DueAt}
	waitFor(t, "the card to close after the postpone", func() bool { return card.closed.Load() })
	// The cards close before the postponed line is written, so the test waits for the line rather than reading at once.
	waitFor(t, "the postponed line", func() bool { return strings.Contains(pendingOutput(m, id), "fleeto-patch: restart postponed ") })
	out := pendingOutput(m, id)
	if !strings.Contains(out, "fleeto-patch: restart postponed 30 ") || !strings.HasSuffix(strings.TrimSpace(out), " 90") {
		t.Fatalf("the postpone is reported with what is left: %q", out)
	}
	time.Sleep(100 * time.Millisecond)
	if len(scr.openCards()) != 0 {
		t.Fatal("the card stays away until the chosen time passed")
	}

	scr.advance(30*time.Minute + 30*time.Second)
	_, state = scr.waitCard(t)
	if state.Left != 89 || fmt.Sprint(state.Choices) != "[1 5 15 30 60]" {
		t.Fatalf("after the postpone %+v", state)
	}

	scr.advance(15 * time.Minute)
	waitFor(t, "the final minute", func() bool { return len(fake.restartCalls()) == 1 })
	if got := fake.restartCalls()[0]; got != "1m0s|"+restartnotice.FinalMessage {
		t.Fatalf("the final minute has a fixed text: %q", got)
	}
	if out := pendingOutput(m, id); !strings.HasSuffix(out, "fleeto-patch: restart no-answer\n") {
		t.Fatalf("output %q", out)
	}
	for _, message := range m.Pending(func(string) bool { return false }) {
		if message.Msg.GetJobCompletion() != nil {
			t.Fatal("the job completes only after the endpoint started again")
		}
	}
}

func TestAnswersThatDoNotCountAreIgnored(t *testing.T) {
	useFakeRestart(t, time.Now().Add(-time.Hour))
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	scr := useFakeScreen(t, []string{"1", "2"}, 2)
	f := newFixture(t)
	dir := t.TempDir()
	id := "52222222-2222-2222-2222-222222222222"
	m := f.noticeManager(dir, fake, scr)
	m.Accept(f.sign(f.noticePayload(id, 15*60, 20*60, true)))

	waitFor(t, "two cards", func() bool { return len(scr.openCards()) == 2 })
	card, state := scr.waitCard(t)
	if state.RestartNow {
		t.Fatal("a server with two signed-in users offers no Restart now")
	}
	if fmt.Sprint(state.Choices) != "[1 5 15]" {
		t.Fatalf("only the durations that fit: %v", state.Choices)
	}
	for _, a := range []restartnotice.Answer{
		{Answer: restartnotice.AnswerPostpone, Minutes: 15, DueAt: state.DueAt.Add(-time.Minute)}, // an earlier countdown
		{Answer: restartnotice.AnswerPostpone, Minutes: 7, DueAt: state.DueAt},                    // not in the list
		{Answer: restartnotice.AnswerPostpone, Minutes: 30, DueAt: state.DueAt},                   // does not fit
		{Answer: restartnotice.AnswerRestartNow, DueAt: state.DueAt},                              // a server with two users
	} {
		card.answers <- a
	}
	time.Sleep(200 * time.Millisecond)
	if card.closed.Load() || len(fake.restartCalls()) != 0 || strings.Contains(pendingOutput(m, id), "postponed") {
		t.Fatal("no answer above may change anything")
	}

	// With one user left on the server, Restart now counts.
	scr.setUsers(1)
	card.answers <- restartnotice.Answer{Answer: restartnotice.AnswerRestartNow, DueAt: state.DueAt}
	waitFor(t, "the restart", func() bool { return len(fake.restartCalls()) == 1 })
	if got := fake.restartCalls()[0]; got != "0s|"+restartnotice.FinalMessage {
		t.Fatalf("Restart now restarts at once, without the final minute: %q", got)
	}
	if out := pendingOutput(m, id); !strings.HasSuffix(out, "fleeto-patch: restart now\n") {
		t.Fatalf("output %q", out)
	}
	waitFor(t, "every card to close", func() bool { return len(scr.openCards()) == 0 })
}

func TestRestartNowIsAlwaysOfferedOnAWorkstationAndALimitOfZeroOffersNoPostpone(t *testing.T) {
	useFakeRestart(t, time.Now().Add(-time.Hour))
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	scr := useFakeScreen(t, []string{"1", "2"}, 2)
	f := newFixture(t)
	m := f.noticeManager(t.TempDir(), fake, scr)
	m.Accept(f.sign(f.noticePayload("53333333-3333-3333-3333-333333333333", 10*60, 0, false)))
	card, state := scr.waitCard(t)
	if !state.RestartNow || state.Postponing || len(state.Choices) != 0 || state.Left != 0 {
		t.Fatalf("state %+v", state)
	}
	card.answers <- restartnotice.Answer{Answer: restartnotice.AnswerPostpone, Minutes: 1, DueAt: state.DueAt}
	time.Sleep(150 * time.Millisecond)
	if card.closed.Load() {
		t.Fatal("a restart that cannot be postponed ignores a postpone")
	}
	card.answers <- restartnotice.Answer{Answer: restartnotice.AnswerRestartNow, DueAt: state.DueAt}
	waitFor(t, "the restart", func() bool { return len(fake.restartCalls()) == 1 })
	if got := fake.restartCalls()[0]; !strings.HasPrefix(got, "0s|") {
		t.Fatalf("Restart now restarts at once: %q", got)
	}
}

func TestTheNoticeContinuesFromItsRecordAfterTheAgentStarted(t *testing.T) {
	boot := time.Now().Add(-time.Hour).Truncate(time.Second)
	restart := useFakeRestart(t, boot)
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	scr := useFakeScreen(t, []string{"1"}, 1)
	f := newFixture(t)
	dir := t.TempDir()
	id := "54444444-4444-4444-4444-444444444444"
	m := f.noticeManager(dir, fake, scr)
	m.Accept(f.sign(f.noticePayload(id, 15*60, 120*60, false)))
	card, state := scr.waitCard(t)
	card.answers <- restartnotice.Answer{Answer: restartnotice.AnswerPostpone, Minutes: 60, DueAt: state.DueAt}
	waitFor(t, "the postpone", func() bool { return strings.Contains(pendingOutput(m, id), "postponed 60") })
	m.Close()

	// The agent starts again during the postpone: no card until the hour passed, then one with what is left.
	m = f.noticeManager(dir, fake, scr)
	time.Sleep(100 * time.Millisecond)
	if len(scr.openCards()) != 0 {
		t.Fatal("the postpone survives a start of the agent")
	}
	scr.advance(time.Hour + 30*time.Second)
	_, state = scr.waitCard(t)
	if state.Left != 59 {
		t.Fatalf("left %d", state.Left)
	}
	m.Close()

	// A start during the bar: the card is back at once, with the same end of the bar.
	m = f.noticeManager(dir, fake, scr)
	_, again := scr.waitCard(t)
	if !again.DueAt.Equal(state.DueAt) {
		t.Fatalf("the bar ends at %v, was %v", again.DueAt, state.DueAt)
	}
	m.Close()

	// The user restarted the endpoint during the bar: the job completes.
	restart.boot.Store(boot.Add(2 * time.Hour).Unix())
	completion, messages := completionOf(t, f.noticeManager(dir, fake, scr), id, 5*time.Second)
	if completion.GetResult() != agentv1.JobResult_JOB_RESULT_EXITED {
		t.Fatalf("got %v: %s", completion.GetResult(), completion.GetError())
	}
	if out := outputOf(messages, id); !strings.Contains(out, "postponed 60") || !strings.Contains(out, "The endpoint restarted at") {
		t.Fatalf("output %q", out)
	}
}

func TestWithoutACardTheNoticeOfTheOperatingSystemFollowsTheAnswerTime(t *testing.T) {
	useFakeRestart(t, time.Now().Add(-time.Hour))
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	scr := useFakeScreen(t, []string{"1"}, 1)
	openNoticeCard = func(context.Context, string) (restartnotice.Card, error) {
		return nil, errors.New("CreateProcessAsUser failed")
	}
	f := newFixture(t)
	dir := t.TempDir()
	id := "55555555-5555-5555-5555-555555555555"
	m := f.noticeManager(dir, fake, scr)
	m.Accept(f.sign(f.noticePayload(id, 15*60, 120*60, false)))
	waitFor(t, "the restart", func() bool { return len(fake.restartCalls()) == 1 })
	if got := fake.restartCalls()[0]; !strings.HasPrefix(got, "15m0s|") {
		t.Fatalf("the notice of the operating system for the answer time: %q", got)
	}
	out := pendingOutput(m, id)
	if !strings.Contains(out, "Postponing was not possible: the notice of Fleeto could not be shown.") ||
		!strings.Contains(out, "fleeto-patch: restart no-card failed\n") {
		t.Fatalf("output %q", out)
	}
	var record restartRecord
	data, _ := os.ReadFile(filepath.Join(dir, id, restartFile))
	if err := json.Unmarshal(data, &record); err != nil || record.Notice == nil || !record.Notice.Final {
		t.Fatalf("the record says the operating system has the restart: %s", data)
	}
}

// Decided 2026-12-16: with nobody signed in the restart does not wait for the answer time, on a workstation and on a server; a disconnected
// session or an unknown answer keeps the wait.
func TestWithNobodySignedInTheEndpointRestartsAfterAMinute(t *testing.T) {
	cases := []struct {
		name    string
		server  bool
		nobody  bool
		err     error
		delay   string
		line    string
		explain string
	}{
		{"workstation", false, true, nil, "1m0s|", "no-card nobody-signed-in\n", "nobody is signed in on this endpoint"},
		{"server with a warning", true, true, nil, "1m0s|", "no-card nobody-signed-in warning\n", "nobody is signed in on this endpoint"},
		{"disconnected session", false, false, nil, "2h0m0s|", "no-card no-display\n", "nobody can see a window on this endpoint"},
		{"unknown", false, false, errors.New("access denied"), "2h0m0s|", "no-card no-display\n", "nobody can see a window on this endpoint"},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			useFakeRestart(t, time.Now().Add(-time.Hour))
			fake := useFakePatch(t, patch.EngineApt)
			fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
			scr := useFakeScreen(t, nil, 0)
			nobodySignedIn = func() (bool, error) { return c.nobody, c.err }
			f := newFixture(t)
			dir := t.TempDir()
			id := "57777777-7777-7777-7777-777777777777"
			m := f.noticeManager(dir, fake, scr)
			payload := f.noticePayload(id, 2*60*60, 0, c.server)
			payload.PatchInstall.RestartWarning = c.server
			m.Accept(f.sign(payload))
			waitFor(t, "the restart", func() bool { return len(fake.restartCalls()) == 1 })
			if got := fake.restartCalls()[0]; !strings.HasPrefix(got, c.delay) {
				t.Fatalf("restart %q", got)
			}
			if out := pendingOutput(m, id); !strings.Contains(out, "fleeto-patch: restart "+c.line) || !strings.Contains(out, c.explain) {
				t.Fatalf("output %q", out)
			}
			// The wait for the restart follows the earlier time, also after the agent started again.
			var record restartRecord
			data, _ := os.ReadFile(filepath.Join(dir, id, restartFile))
			if err := json.Unmarshal(data, &record); err != nil || !record.Deadline.Equal(record.Notice.Plan.DueAt.Add(patchRestartGrace)) {
				t.Fatalf("record %s", data)
			}
		})
	}
}

func TestANoticeOfOneMinuteThatCannotBePostponedIsTheFinalMinuteAlone(t *testing.T) {
	useFakeRestart(t, time.Now().Add(-time.Hour))
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	scr := useFakeScreen(t, []string{"1"}, 1)
	f := newFixture(t)
	m := f.noticeManager(t.TempDir(), fake, scr)
	m.Accept(f.sign(f.noticePayload("56666666-6666-6666-6666-666666666666", 60, 0, true)))
	waitFor(t, "the restart", func() bool { return len(fake.restartCalls()) == 1 })
	if len(scr.openCards()) != 0 || !strings.HasPrefix(fake.restartCalls()[0], "1m0s|") {
		t.Fatalf("no card; restart %v", fake.restartCalls())
	}
}

func TestNoInstallationStartsWhileARestartWaits(t *testing.T) {
	useFakeRestart(t, time.Now().Add(-time.Hour))
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	scr := useFakeScreen(t, []string{"1"}, 1)
	f := newFixture(t)
	m := f.noticeManager(t.TempDir(), fake, scr)
	m.Accept(f.sign(f.noticePayload("57777777-7777-7777-7777-777777777777", 15*60, 60*60, false)))
	scr.waitCard(t)
	second := "58888888-8888-8888-8888-888888888888"
	m.Accept(f.sign(f.noticePayload(second, 15*60, 60*60, false)))
	completion, _ := completionOf(t, m, second, 5*time.Second)
	if completion.GetResult() != agentv1.JobResult_JOB_RESULT_REFUSED || completion.GetError() != errPatchRestartPending {
		t.Fatalf("got %v: %s", completion.GetResult(), completion.GetError())
	}
	if fake.calls.Load() != 1 {
		t.Fatalf("installations %d", fake.calls.Load())
	}
}

func TestTheNoticeRecordIsBoundedByTheJob(t *testing.T) {
	now := time.Date(2026, 11, 30, 12, 0, 0, 0, time.UTC)
	n := newNoticeRecord(&agentv1.PatchInstallJob{RestartNoticeSeconds: 20 * 3600, RestartPostponeLimitSeconds: 10 * 3600}, now)
	if got := n.Plan.LatestAt.Sub(now); got != 24*time.Hour {
		t.Fatalf("never past a day: %v", got)
	}
	n = newNoticeRecord(&agentv1.PatchInstallJob{RestartNoticeSeconds: 900, RestartPostponeLimitSeconds: 30}, now)
	if n.Postponing {
		t.Fatal("less than a minute to postpone is no postponing")
	}
	if !usesNoticeCard(&agentv1.PatchInstallJob{RestartNoticeSeconds: 60, RestartPostponeLimitSeconds: 60}) ||
		usesNoticeCard(&agentv1.PatchInstallJob{RestartNoticeSeconds: 60}) || !usesNoticeCard(&agentv1.PatchInstallJob{RestartNoticeSeconds: 61}) {
		t.Fatal("the card shows unless the notice is the final minute alone")
	}
}

func TestTheWarningOfAServerOnlyTellsWhenItRestartsAndNobodyCanAnswerIt(t *testing.T) {
	useFakeRestart(t, time.Now().Add(-time.Hour))
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	// One signed-in user: on a server notice that would offer Restart now; a warning never does.
	scr := useFakeScreen(t, []string{"1"}, 1)
	f := newFixture(t)
	id := "56666666-6666-6666-6666-666666666666"
	m := f.noticeManager(t.TempDir(), fake, scr)
	payload := f.noticePayload(id, 14*60, 0, true)
	payload.PatchInstall.RestartWarning = true
	m.Accept(f.sign(payload))

	card, state := scr.waitCard(t)
	if !state.Warning || state.RestartNow || state.Postponing || len(state.Choices) != 0 || state.Answer != 14*60 {
		t.Fatalf("a warning only tells: %+v", state)
	}
	waitFor(t, "the warning line", func() bool { return strings.Contains(pendingOutput(m, id), "fleeto-patch: restart warning ") })
	out := pendingOutput(m, id)
	if !strings.Contains(out, "Signed-in users see the warning of Fleeto; the server restarts after 15 min") ||
		!strings.Contains(out, "fleeto-patch: restart warning "+utc(state.DueAt.Add(time.Minute))) {
		t.Fatalf("the warning names the real restart: %q", out)
	}
	for _, a := range []restartnotice.Answer{
		{Answer: restartnotice.AnswerRestartNow, DueAt: state.DueAt},
		{Answer: restartnotice.AnswerPostpone, Minutes: 1, DueAt: state.DueAt},
	} {
		card.answers <- a
	}
	time.Sleep(150 * time.Millisecond)
	if card.closed.Load() || len(fake.restartCalls()) != 0 {
		t.Fatal("no answer moves the restart of a warning")
	}

	scr.advance(14*time.Minute + time.Second)
	waitFor(t, "the final minute", func() bool { return len(fake.restartCalls()) == 1 })
	if got := fake.restartCalls()[0]; got != "1m0s|"+restartnotice.FinalMessage {
		t.Fatalf("the final minute is the notice of the operating system: %q", got)
	}
}

func TestAWarningWithoutAServerIsAnOrdinaryNotice(t *testing.T) {
	payload := &agentv1.PatchInstallJob{RestartNoticeSeconds: 600, RestartPostponeLimitSeconds: 1200, RestartWarning: true}
	n := newNoticeRecord(payload, time.Now())
	if n.Warning || !n.Postponing {
		t.Fatalf("only a server gets the warning: %+v", n)
	}
	payload.RestartServer = true
	if n = newNoticeRecord(payload, time.Now()); !n.Warning || n.Postponing || n.Plan.Left(time.Now()) != 0 {
		t.Fatalf("a warning cannot be postponed, whatever the job says: %+v", n)
	}
}
