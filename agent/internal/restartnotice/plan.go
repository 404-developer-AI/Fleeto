// Package restartnotice holds what the restart notice of Fleeto after updates (0.9.0, MD-Files/PATCHING.md section 17) decides without a
// screen: the timing of the countdown and of postponing, the texts, the messages between the agent and the card process, the dropdown and
// the layout of the card. The agent keeps the timer (internal/jobs); the card (internal/screen, "fleeto-agent restart-notice") only shows
// the state it is given and answers with a postpone from the list or Restart now.
package restartnotice

import (
	"errors"
	"fmt"
	"slices"
	"time"
)

// Choices are the durations of the dropdown in minutes, the same list as PatchRules.PostponeChoices of the server (decided 2026-11-30);
// the first, the shortest, is chosen when the card opens.
var Choices = []int{1, 5, 15, 30, 60}

// leftSlack is added to what is left before it is rounded down to whole minutes; Postpone never lets the bar end after LatestAt.
const leftSlack = 5 * time.Second

// Plan is the timing of one restart: fixed when the updates were installed, moved only by a postpone the agent accepted.
type Plan struct {
	// Answer is how long the countdown bar runs before the endpoint restarts without an answer.
	Answer time.Duration `json:"answer"`
	// LatestAt is the latest restart: the installation plus the answer time plus the postpone limit. Nothing moves it.
	LatestAt time.Time `json:"latestAt"`
	// ShowAt is when the card shows (again); DueAt is the end of the current countdown bar.
	ShowAt time.Time `json:"showAt"`
	DueAt  time.Time `json:"dueAt"`
}

// NewPlan starts the timing at now: the card shows at once and its bar ends after the answer time.
func NewPlan(now time.Time, answer, limit time.Duration) Plan {
	now = now.UTC()
	answer, limit = max(answer, time.Minute), max(limit, 0)
	return Plan{Answer: answer, LatestAt: now.Add(answer + limit), ShowAt: now, DueAt: now.Add(answer)}
}

// Left is the whole minutes the user can still postpone: the latest restart minus now minus a full countdown, rounded down. The time a
// card stands open before the answer therefore counts as well (decided 2026-11-30).
func (p Plan) Left(now time.Time) int {
	// A few seconds of slack absorb the time between fixing the plan and showing the card, so a limit of 2 hours shows as 2 hours.
	left := p.LatestAt.Sub(now) - p.Answer + leftSlack
	if left < time.Minute {
		return 0
	}
	return int(left / time.Minute)
}

// Fits is the durations of the dropdown that still fit in what is left, shortest first; none when the restart can no longer be postponed.
func (p Plan) Fits(now time.Time) []int {
	left := p.Left(now)
	var out []int
	for _, c := range Choices {
		if c <= left {
			out = append(out, c)
		}
	}
	return out
}

// ErrNotAllowed is the reason a postpone is ignored.
var ErrNotAllowed = errors.New("the postpone is not one of the durations or does not fit in what is left")

// Postpone moves the card and the end of the bar: the card shows again after the chosen minutes and its bar ends a full answer time later,
// never after the latest restart.
func (p Plan) Postpone(now time.Time, minutes int) (Plan, error) {
	if !slices.Contains(Choices, minutes) || minutes > p.Left(now) {
		return p, fmt.Errorf("%w (%d minutes, %d left)", ErrNotAllowed, minutes, p.Left(now))
	}
	now = now.UTC()
	p.ShowAt = now.Add(time.Duration(minutes) * time.Minute)
	p.DueAt = p.ShowAt.Add(p.Answer)
	if p.DueAt.After(p.LatestAt) {
		p.DueAt = p.LatestAt
	}
	return p, nil
}

// Duration is a number of minutes as the card and the output write it: "1 h 30 min", "45 min", "1 h".
func Duration(minutes int) string {
	h, m := minutes/60, minutes%60
	switch {
	case h > 0 && m > 0:
		return fmt.Sprintf("%d h %d min", h, m)
	case h > 0:
		return fmt.Sprintf("%d h", h)
	}
	return fmt.Sprintf("%d min", m)
}

// ChoiceLabel is a duration of the dropdown.
func ChoiceLabel(minutes int) string {
	switch {
	case minutes == 1:
		return "1 minute"
	case minutes == 60:
		return "1 hour"
	case minutes%60 == 0:
		return fmt.Sprintf("%d hours", minutes/60)
	}
	return fmt.Sprintf("%d minutes", minutes)
}
