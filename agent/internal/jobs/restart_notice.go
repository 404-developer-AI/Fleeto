package jobs

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"sync"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/patch"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/restartnotice"
	"github.com/404-developer-AI/Fleeto/agent/internal/safego"
	"github.com/404-developer-AI/Fleeto/agent/internal/screen"
)

// The restart notice of Fleeto after updates (0.9.0, PATCHING.md section 17, decided 2026-11-30). The agent keeps the timer, not the
// operating system: when the updates need a restart it fixes the latest restart (now plus the answer time plus the postpone limit of the
// job), shows a card on every signed-in session and waits. The user can postpone by a duration of the list while it fits; without an
// answer the agent asks the operating system for the final minute with a fixed text, which nothing from the card ever becomes part of;
// after Restart now it asks for the restart at once. The record next to the job holds every time, so an agent that restarts in between keeps them. The wait runs
// outside the job slots: a restart that is put off for hours never holds up scripts and tasks.

// noticeRescan is how often the agent looks for sessions without a card while the card shows, and the longest it sleeps.
var noticeRescan = 15 * time.Second

const (
	// finalNotice is the final minute, which cannot be postponed.
	finalNotice = time.Minute
)

// Why no card could be shown; written in the output as "fleeto-patch: restart no-card <reason>".
const (
	noCardNobody  = "nobody-signed-in"
	noCardDisplay = "no-display"
	noCardFailed  = "failed"
)

// noticeRecord is the state of the notice, inside the restart record.
type noticeRecord struct {
	Plan       restartnotice.Plan  `json:"plan"`
	Texts      restartnotice.Texts `json:"texts"`
	Postponing bool                `json:"postponing"`
	Server     bool                `json:"server"`
	// Warning is the warning of a server (decided 2026-12-16): the cards only tell when it restarts, with OK; nobody can postpone or
	// restart now.
	Warning bool `json:"warning,omitempty"`
	// Shown is the ShowAt of the last period a card was asked for, so a period writes its "waiting" line once.
	Shown time.Time `json:"shown"`
	// Final is set once the final minute was asked of the operating system.
	Final bool `json:"final,omitempty"`
}

// The sessions and the cards are reached through these variables, so a test shows nothing.
var (
	// noticeSessions is the sessions to show a card on and the number of signed-in users.
	noticeSessions = osNoticeSessions
	openNoticeCard = screen.OpenRestartNotice
	// nobodySignedIn proves that the endpoint has no session of a user, a disconnected one included.
	nobodySignedIn = osNobodySignedIn
)

func osNoticeSessions() ([]string, int, error) {
	users, err := SignedInUsers()
	if err != nil {
		return nil, 0, err
	}
	var sessions []string
	for _, u := range users {
		for _, s := range u.GetSessions() {
			sessions = append(sessions, s.GetId())
		}
	}
	return screen.RestartNoticeTargets(sessions), len(users), nil
}

// usesNoticeCard reports whether a restart shows the card: always, except a notice of one minute that cannot be postponed (a server whose
// policy switched the message off), which is the final minute alone.
func usesNoticeCard(job *agentv1.PatchInstallJob) bool {
	return job.GetRestartPostponeLimitSeconds() > 0 || job.GetRestartNoticeSeconds() > uint32(finalNotice/time.Second)
}

// newNoticeRecord starts the timing of a restart at now from the signed job, bounded again: the answer time plus the limit stays within
// a day (patch.ValidateInstallJob refused anything else already).
func newNoticeRecord(job *agentv1.PatchInstallJob, now time.Time) *noticeRecord {
	answer := time.Duration(min(max(job.GetRestartNoticeSeconds(), patch.MinRestartNotice), patch.MaxRestartNotice)) * time.Second
	limit := time.Duration(min(uint64(job.GetRestartPostponeLimitSeconds()), uint64(patch.MaxRestartNotice))) * time.Second
	limit = min(limit, time.Duration(patch.MaxRestartNotice)*time.Second-answer)
	warning := job.GetRestartWarning() && job.GetRestartServer()
	if warning {
		limit = 0
	}
	return &noticeRecord{
		Plan: restartnotice.NewPlan(now, answer, limit),
		Texts: restartnotice.Texts{Title: job.GetRestartTitle(), Message: job.GetRestartMessage(), Postpone: job.GetRestartPostponeLabel(),
			Now: job.GetRestartNowLabel()}.Effective(),
		Postponing: limit >= time.Minute,
		Server:     job.GetRestartServer(),
		Warning:    warning,
	}
}

// noticeState is what the cards show at now.
func (n *noticeRecord) state(now time.Time, users int) restartnotice.State {
	s := restartnotice.State{Texts: n.Texts, DueAt: n.Plan.DueAt, Answer: int(n.Plan.Answer / time.Second), Postponing: n.Postponing,
		RestartNow: !n.Warning && n.restartNowAllowed(users), Warning: n.Warning}
	if n.Postponing {
		s.Left = n.Plan.Left(now)
		s.Choices = n.Plan.Fits(now)
	}
	return s
}

// restartAt is when the endpoint restarts when nobody answers: the end of the bar plus the final minute.
func (n *noticeRecord) restartAt() time.Time { return n.Plan.DueAt.Add(restartnotice.FinalMinute) }

// waitingLine is the line of a period in which the cards show: the server shows the time of the restart, and for a notice what can still
// be postponed.
func (n *noticeRecord) waitingLine(now time.Time, users int) string {
	if n.Warning {
		return noticeLine("warning %s", utc(n.restartAt()))
	}
	return noticeLine("waiting %s %d", utc(n.Plan.DueAt), n.state(now, users).Left)
}

// restartNowAllowed: on a workstation always (decided 2026-11-30); on a server only while one user is signed in, so one user never ends
// the sessions of others on a terminal server.
func (n *noticeRecord) restartNowAllowed(users int) bool { return !n.Server || users <= 1 }

// noticeLine is one line the server reads.
func noticeLine(format string, args ...any) string {
	return fmt.Sprintf("fleeto-patch: restart "+format+"\n", args...)
}

func utc(t time.Time) string { return t.UTC().Format(time.RFC3339) }

// startNotice records the restart with its notice and starts the wait outside the job slot.
func (m *Manager) startNotice(id string, record restartRecord) error {
	if err := m.saveRestart(id, record); err != nil {
		return err
	}
	m.goNotice(id, record)
	return nil
}

func (m *Manager) goNotice(id string, record restartRecord) {
	m.pendingRestarts.Add(1)
	m.wg.Add(1)
	safego.Go(m.opts.Logger, "restart notice "+id, func() {
		defer m.wg.Done()
		defer m.pendingRestarts.Add(-1)
		m.waitForNotice(id, record)
	})
}

func (m *Manager) saveRestart(id string, record restartRecord) error {
	data, _ := json.Marshal(record)
	return platform.WriteFileAtomic(filepath.Join(m.dir(id), restartFile), data, m.opts.Access)
}

// noticeAnswer is an answer with the card it came from.
type noticeAnswer struct {
	card   restartnotice.Card
	answer restartnotice.Answer
	ended  bool
}

// waitForNotice shows the cards while their period runs, takes the answers and asks for the final minute at the end of the bar. When the
// agent stops, the job stays open and recover continues it from the record.
func (m *Manager) waitForNotice(id string, record restartRecord) {
	n := record.Notice
	logger := m.opts.Logger
	cards := map[string]restartnotice.Card{}
	tried := map[string]bool{}
	answers := make(chan noticeAnswer, 16)
	// done ends the goroutines that pass the answers on, when the wait ends.
	done := make(chan struct{})
	defer close(done)
	closeCards := func() {
		// Together: a card that has to be ended takes its time, and a server can have many.
		var closing sync.WaitGroup
		for session, card := range cards {
			closing.Go(card.Close)
			delete(cards, session)
		}
		closing.Wait()
		clear(tried)
	}
	defer closeCards()
	users := 0
	lastScan := time.Time{}

	for {
		now := m.opts.Now().UTC()
		if !now.Before(n.Plan.DueAt) {
			closeCards()
			m.restartAfter(id, record, finalNotice, noticeLine("no-answer"))
			return
		}
		if !now.Before(n.Plan.ShowAt) && now.Sub(lastScan) >= noticeRescan {
			lastScan = now
			first := !n.Shown.Equal(n.Plan.ShowAt)
			reason := m.openCards(id, n, cards, tried, answers, done, now, &users)
			if first {
				if len(cards) == 0 && n.Shown.IsZero() {
					// Nobody can see a card when the restart is first due: the notice of the operating system, without postponing.
					m.noticeFallback(id, record, reason)
					return
				}
				n.Shown = n.Plan.ShowAt
				record = m.noticeOutput(id, record, n.waitingLine(now, users))
			}
		}
		wake := minTime(n.Plan.DueAt, now.Add(noticeRescan))
		if now.Before(n.Plan.ShowAt) {
			wake = minTime(wake, n.Plan.ShowAt)
		}
		timer := time.NewTimer(max(wake.Sub(m.opts.Now()), 0))
		select {
		case <-m.ctx.Done():
			timer.Stop()
			return
		case <-timer.C:
			continue
		case a := <-answers:
			timer.Stop()
			if a.ended {
				for session, card := range cards {
					if card == a.card {
						delete(cards, session)
						safego.Go(logger, "restart notice close "+id, card.Close)
					}
				}
				continue
			}
			now = m.opts.Now().UTC()
			if !a.answer.DueAt.Equal(n.Plan.DueAt) {
				logger.Info("ignored an answer of the restart notice about an earlier countdown", "jobId", id)
				continue
			}
			switch a.answer.Answer {
			case restartnotice.AnswerPostpone:
				if !n.Postponing {
					logger.Warn("ignored a postpone of a restart that cannot be postponed", "jobId", id)
					continue
				}
				plan, err := n.Plan.Postpone(now, a.answer.Minutes)
				if err != nil {
					logger.Warn("ignored a postpone of the restart", "jobId", id, "error", err)
					continue
				}
				n.Plan = plan
				closeCards()
				lastScan = time.Time{}
				logger.Info("the user postponed the restart for updates", "jobId", id, "minutes", a.answer.Minutes,
					"dueAt", utc(plan.DueAt), "left", plan.Left(plan.ShowAt))
				record = m.noticeOutput(id, record, noticeLine("postponed %d %s %d", a.answer.Minutes, utc(plan.DueAt), plan.Left(plan.ShowAt)))
			case restartnotice.AnswerRestartNow:
				if n.Warning {
					logger.Warn("ignored Restart now on the warning of a server", "jobId", id)
					continue
				}
				if _, count, err := noticeSessions(); err == nil && !n.restartNowAllowed(count) {
					logger.Warn("ignored Restart now on a server with more than one signed-in user", "jobId", id, "users", count)
					continue
				}
				closeCards()
				logger.Info("the user chose to restart now for updates", "jobId", id)
				m.restartAfter(id, record, 0, noticeLine("now"))
				return
			}
		}
	}
}

// openCards starts a card on every session that has none yet in this period and sends every card the state. It returns why no card
// could be shown when none shows.
func (m *Manager) openCards(id string, n *noticeRecord, cards map[string]restartnotice.Card, tried map[string]bool,
	answers chan<- noticeAnswer, done <-chan struct{}, now time.Time, users *int) string {
	sessions, count, err := noticeSessions()
	if err != nil {
		m.opts.Logger.Warn("could not list the signed-in users for the restart notice", "jobId", id, "error", err)
		if len(cards) == 0 {
			return noCardFailed
		}
	}
	*users = count
	reason := noCardNobody
	for _, session := range sessions {
		if tried[session] {
			continue
		}
		tried[session] = true
		card, err := openNoticeCard(m.ctx, session)
		if err != nil {
			m.opts.Logger.Warn("could not show the restart notice on a session", "jobId", id, "session", session, "error", err)
			if errors.Is(err, screen.ErrNoDisplay) {
				reason = noCardDisplay
			} else if reason != noCardDisplay {
				reason = noCardFailed
			}
			continue
		}
		cards[session] = card
		safego.Go(m.opts.Logger, "restart notice answers "+id, func() {
			for a := range card.Answers() {
				select {
				case answers <- noticeAnswer{card: card, answer: a}:
				case <-done:
					return
				}
			}
			select {
			case answers <- noticeAnswer{card: card, ended: true}:
			case <-done:
			}
		})
	}
	state := n.state(now, count)
	for _, card := range cards {
		_ = card.Send(state)
	}
	if len(cards) > 0 {
		return ""
	}
	return reason
}

// noticeOutput appends lines to the output of the job and stores where the output stands, so the completion after the restart continues
// it.
func (m *Manager) noticeOutput(id string, record restartRecord, lines string) restartRecord {
	w, err := m.resumeStream(id, record.Patch.Stdout)
	if err != nil {
		m.opts.Logger.Warn("could not continue the output of a patch job", "jobId", id, "error", err)
		return record
	}
	_, _ = w.Write([]byte(lines))
	w.flushPartial()
	if state, err := w.state(); err == nil {
		record.Patch.Stdout = state
	}
	if err := m.saveRestart(id, record); err != nil {
		m.opts.Logger.Warn("could not record the restart notice", "jobId", id, "error", err)
	}
	m.signal()
	return record
}

// restartAfter writes the line, asks the operating system to restart after delay with its fixed text, and waits for the restart. The
// delay is the final minute when the bar ended, and 0 after Restart now (decided 2026-12-02): the user asked for it, and a minute in which
// nothing seems to happen made users think it failed and carry on working. With 0 the operating system restarts as from its own menu: an
// application with unsaved work can still ask the user, and nothing is closed by force.
func (m *Manager) restartAfter(id string, record restartRecord, delay time.Duration, line string) {
	now := m.opts.Now().UTC()
	record.Notice.Final = true
	record.Deadline = now.Add(delay + patchRestartGrace)
	record = m.noticeOutput(id, record, line)
	if err := requestRestartAfter(m.ctx, delay, restartnotice.FinalMessage); err != nil {
		m.notRestartedAfterNotice(id, record, "The endpoint could not be restarted: "+err.Error())
		return
	}
	m.opts.Logger.Info("asked the operating system to restart the endpoint for updates", "jobId", id, "after", delay.String())
	m.waitForRestart(id, record)
}

// noticeFallback is the notice when no card can be shown: the operating system shows its message for the answer time. With nobody signed in
// there is nobody to wait for, so the endpoint restarts after the final minute (decided 2026-12-16, PATCHING.md section 17.9); when
// that is not certain, or a disconnected session still has work open, the answer time stays.
func (m *Manager) noticeFallback(id string, record restartRecord, reason string) {
	n := record.Notice
	now := m.opts.Now().UTC()
	nobody, err := nobodySignedIn()
	if err != nil {
		m.opts.Logger.Warn("could not tell whether nobody is signed in; the restart waits for the answer time", "jobId", id, "error", err)
	}
	switch {
	case err == nil && nobody:
		reason = noCardNobody
		n.Plan.DueAt = minTime(n.Plan.DueAt, now.Add(finalNotice))
	case reason == noCardNobody:
		reason = noCardDisplay
	}
	explain := map[string]string{
		noCardNobody:  "nobody is signed in on this endpoint",
		noCardDisplay: "nobody can see a window on this endpoint",
		noCardFailed:  "the notice of Fleeto could not be shown",
	}[reason]
	n.Final = true
	n.Postponing = false
	record.Deadline = n.Plan.DueAt.Add(patchRestartGrace)
	shown, kind := "Postponing was not possible: ", ""
	if n.Warning {
		// The server reads the last word to tell the warning of a server from a notice; an older server ignores it.
		shown, kind = "The warning of Fleeto was not shown: ", " warning"
	}
	record = m.noticeOutput(id, record, shown+explain+". The endpoint restarts at "+utc(n.Plan.DueAt)+".\n"+
		noticeLine("no-card %s%s", reason, kind))
	delay := (n.Plan.DueAt.Sub(now) + time.Second - 1).Truncate(time.Second)
	if err := requestRestartAfter(m.ctx, delay, patchRestartNotice(n.Texts.Message, uint32(delay/time.Second))); err != nil {
		m.notRestartedAfterNotice(id, record, "The endpoint could not be restarted: "+err.Error())
		return
	}
	m.waitForRestart(id, record)
}

// notRestartedAfterNotice completes a patch job whose restart could not be asked for.
func (m *Manager) notRestartedAfterNotice(id string, record restartRecord, reason string) {
	m.opts.Logger.Warn("the endpoint could not be restarted for updates", "jobId", id, "reason", reason)
	_ = os.Remove(filepath.Join(m.dir(id), restartFile))
	m.complete(id, m.patchCompletion(id, record.Patch, agentv1.JobResult_JOB_RESULT_EXITED, reason,
		reason+"\n"+patch.RestartLine(patch.RestartRequired)))
	m.afterPatchInstall()
}

func minTime(a, b time.Time) time.Time {
	if b.Before(a) {
		return b
	}
	return a
}
