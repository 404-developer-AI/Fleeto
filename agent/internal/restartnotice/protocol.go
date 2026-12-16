package restartnotice

import (
	"bufio"
	"encoding/json"
	"errors"
	"io"
	"slices"
	"time"
)

// Between the agent and a card process: the agent writes a State as one line of JSON when the card starts and on every change; the card
// answers with one line of JSON per answer. The card runs as the user of the session, so the agent reads its answers as untrusted: short
// lines only, and an answer counts only when it is one of the two words, for the current end of the bar, with a duration that fits.

// Command is the argument of fleeto-agent that shows the card.
const Command = "restart-notice"

const (
	// AnswerPostpone asks to postpone by Answer.Minutes.
	AnswerPostpone = "postpone"
	// AnswerRestartNow asks to restart now (after the final minute).
	AnswerRestartNow = "restart_now"

	maxStateLine  = 64 << 10
	maxAnswerLine = 512
	// HideMinAnswer is the shortest answer time with which the card can be hidden; it shows again HideUntilLeft before the end of the bar.
	HideMinAnswer = 5 * time.Minute
	HideUntilLeft = 5 * time.Minute
	// FinalMinute is the notice of the operating system after the bar, which no card shows.
	FinalMinute = time.Minute
)

// WarningReminders are the moments before the restart at which a hidden warning of a server shows again (decided 2026-12-16); the final
// minute is the notice of the operating system.
var WarningReminders = []time.Duration{15 * time.Minute, 10 * time.Minute, 5 * time.Minute}

// State is what the card shows.
type State struct {
	Texts Texts `json:"texts"`
	// DueAt is the end of the bar; Answer is its full length.
	DueAt  time.Time `json:"dueAt"`
	Answer int       `json:"answerSeconds"`
	// Postponing is false when the policy allows no postponing at all: no dropdown and no line with what is left.
	Postponing bool `json:"postponing"`
	// Left is the whole minutes that can still be postponed; Choices the durations that fit.
	Left    int   `json:"left"`
	Choices []int `json:"choices,omitempty"`
	// RestartNow shows the button.
	RestartNow bool `json:"restartNow"`
	// Warning is the warning of a server (decided 2026-12-16): the card only tells when the server restarts, with an OK button that hides
	// it until the next of WarningReminders; never postponing or Restart now.
	Warning bool `json:"warning,omitempty"`
}

// Clean bounds a state the card read: the texts made effective, the answer time inside the limits of a job, and only durations of the
// list that fit in what is left.
func (s State) Clean() State {
	s.Texts = s.Texts.Effective()
	s.Answer = min(max(s.Answer, 60), 86400)
	s.Left = max(s.Left, 0)
	var choices []int
	for _, c := range Choices {
		if slices.Contains(s.Choices, c) && c <= s.Left {
			choices = append(choices, c)
		}
	}
	s.Choices = choices
	if s.Warning {
		s.Postponing, s.RestartNow = false, false
	}
	if !s.Postponing {
		s.Choices, s.Left = nil, 0
	}
	return s
}

// Hideable reports whether the card can be hidden: a warning always, a notice not with an answer time of 5 minutes or less.
func (s State) Hideable() bool {
	return s.Warning || time.Duration(s.Answer)*time.Second > HideMinAnswer
}

// RestartAt is when the card says the endpoint restarts: the end of the bar, or for a warning the end of the final minute after it, the
// moment the server really restarts.
func (s State) RestartAt() time.Time {
	if s.Warning {
		return s.DueAt.Add(FinalMinute)
	}
	return s.DueAt
}

// Remaining is the time until RestartAt and the full length of the bar, for the bar and the countdown.
func (s State) Remaining(now time.Time) (left, total time.Duration) {
	total = time.Duration(s.Answer) * time.Second
	if s.Warning {
		total += FinalMinute
	}
	return max(s.RestartAt().Sub(now), 0), max(total, time.Second)
}

// NextReminder is the first moment of WarningReminders after after, before the restart; none when only the final minute is left.
func (s State) NextReminder(after time.Time) (time.Time, bool) {
	for _, before := range WarningReminders {
		if at := s.RestartAt().Add(-before); at.After(after) {
			return at, true
		}
	}
	return time.Time{}, false
}

// Countdown is the line under the bar.
func (s State) Countdown(now time.Time) string {
	left, _ := s.Remaining(now)
	if s.Warning {
		return WarningLine(left)
	}
	return CountdownLine(left)
}

// Answer is one answer of the card, about the bar that ends at DueAt.
type Answer struct {
	Answer  string    `json:"answer"`
	Minutes int       `json:"minutes,omitempty"`
	DueAt   time.Time `json:"dueAt"`
}

// WriteState writes one state.
func WriteState(w io.Writer, s State) error { return writeLine(w, s) }

// WriteAnswer writes one answer.
func WriteAnswer(w io.Writer, a Answer) error { return writeLine(w, a) }

func writeLine(w io.Writer, v any) error {
	data, err := json.Marshal(v)
	if err != nil {
		return err
	}
	_, err = w.Write(append(data, '\n'))
	return err
}

// ReadStates calls fn for every state the agent writes, until the stream ends.
func ReadStates(r io.Reader, fn func(State)) error {
	return readLines(r, maxStateLine, func(line []byte) error {
		var s State
		if err := json.Unmarshal(line, &s); err != nil {
			return err
		}
		fn(s.Clean())
		return nil
	})
}

// ReadAnswers calls fn for every answer of a card, until its stream ends or it writes something that is not an answer.
func ReadAnswers(r io.Reader, fn func(Answer)) error {
	return readLines(r, maxAnswerLine, func(line []byte) error {
		var a Answer
		if err := json.Unmarshal(line, &a); err != nil {
			return err
		}
		if a.Answer != AnswerPostpone && a.Answer != AnswerRestartNow {
			return errors.New("the card wrote an answer that is not one")
		}
		fn(a)
		return nil
	})
}

func readLines(r io.Reader, limit int, fn func([]byte) error) error {
	scanner := bufio.NewScanner(r)
	scanner.Buffer(make([]byte, 0, min(limit, 4096)), limit)
	for scanner.Scan() {
		if len(scanner.Bytes()) == 0 {
			continue
		}
		if err := fn(scanner.Bytes()); err != nil {
			return err
		}
	}
	return scanner.Err()
}
