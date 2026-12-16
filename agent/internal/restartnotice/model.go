package restartnotice

import (
	"slices"
	"time"
)

// The behaviour of the card, the same on Windows and Linux and tested without a screen: the dropdown, the focus, the keys and hiding.
// Postpone is the default button and has the focus, so a stray Enter or Space never restarts the computer; Enter postpones only while
// the list is closed; Escape closes the list or hides the card and never postpones (decided 2026-11-30).

// Part is a part of the card that takes the focus or a click.
type Part int

const (
	PartNone Part = iota
	PartDropdown
	PartPostpone
	PartRestartNow
	PartClose
	// PartOK hides the warning of a server.
	PartOK
	// PartItem is the first item of the open list; item i is PartItem + i.
	PartItem
)

// Key is a key the card handles.
type Key int

const (
	KeyEnter Key = iota + 1
	KeySpace
	KeyEscape
	KeyTab
	KeyShiftTab
	KeyUp
	KeyDown
	KeyAltDown
	KeyLeft
	KeyRight
)

// Action is what the card does after an event.
type Action int

const (
	ActionNone Action = iota
	// ActionRedraw draws the card again.
	ActionRedraw
	// ActionResize lays the card out again: the list opened or closed.
	ActionResize
	// ActionPostpone answers a postpone by Model.Selected minutes.
	ActionPostpone
	// ActionRestartNow answers Restart now.
	ActionRestartNow
	// ActionHide hides the card; it shows again before the end of the bar.
	ActionHide
	// ActionShow shows a hidden card again.
	ActionShow
)

// Model is the state of one card.
type Model struct {
	State State
	// Selected is the duration chosen in the dropdown; Highlight the item under the keys or the pointer while the list is open.
	Selected  int
	Highlight int
	Open      bool
	Focus     Part
	Hover     Part
	Hidden    bool
	// HiddenAt is when the card was hidden; a warning shows again at the first of WarningReminders after it.
	HiddenAt time.Time
	// Now is the clock; nil is time.Now.
	Now func() time.Time
}

// NewModel starts a card for a state: the shortest duration chosen, the focus on Postpone.
func NewModel(s State) *Model {
	m := &Model{}
	m.SetState(s)
	return m
}

// SetState takes a new state from the agent: a chosen duration that no longer fits becomes the shortest, the list closes when nothing
// fits, and the focus leaves what is gone.
func (m *Model) SetState(s State) {
	m.State = s
	if len(s.Choices) == 0 {
		m.Selected, m.Open = 0, false
	} else if !slices.Contains(s.Choices, m.Selected) {
		m.Selected = s.Choices[0]
	}
	if !slices.Contains(m.focusable(), m.Focus) {
		m.Focus = m.defaultFocus()
	}
}

// CanPostpone reports whether the dropdown and Postpone are shown.
func (m *Model) CanPostpone() bool { return len(m.State.Choices) > 0 }

func (m *Model) defaultFocus() Part {
	if m.State.Warning {
		return PartOK
	}
	if m.CanPostpone() {
		return PartPostpone
	}
	return PartNone
}

// focusable is the parts Tab moves through, in order.
func (m *Model) focusable() []Part {
	var parts []Part
	if m.State.Warning {
		return []Part{PartOK}
	}
	if m.CanPostpone() {
		parts = append(parts, PartDropdown, PartPostpone)
	}
	if m.State.RestartNow {
		parts = append(parts, PartRestartNow)
	}
	return parts
}

// Key handles a key.
func (m *Model) Key(k Key) Action {
	if m.Open {
		switch k {
		case KeyUp, KeyLeft:
			m.moveHighlight(-1)
			return ActionRedraw
		case KeyDown, KeyRight:
			m.moveHighlight(1)
			return ActionRedraw
		case KeyEnter, KeySpace:
			m.Selected = m.State.Choices[m.Highlight]
			m.Open = false
			return ActionResize
		case KeyEscape, KeyTab, KeyShiftTab:
			m.Open = false
			return ActionResize
		}
		return ActionNone
	}
	if m.State.Warning && (k == KeyEnter || k == KeySpace) {
		// The only answer of a warning is OK, which hides it.
		return m.hide()
	}
	switch k {
	case KeyEnter:
		// Enter is Postpone, whatever has the focus: it never restarts the computer.
		if m.CanPostpone() {
			return ActionPostpone
		}
	case KeySpace:
		switch m.Focus {
		case PartDropdown:
			return m.openList()
		case PartPostpone:
			return ActionPostpone
		case PartRestartNow:
			return ActionRestartNow
		}
	case KeyAltDown:
		if m.Focus == PartDropdown {
			return m.openList()
		}
	case KeyUp, KeyDown:
		if m.Focus == PartDropdown && m.CanPostpone() {
			i := slices.Index(m.State.Choices, m.Selected)
			if k == KeyUp {
				i = max(i-1, 0)
			} else {
				i = min(i+1, len(m.State.Choices)-1)
			}
			m.Selected = m.State.Choices[i]
			return ActionRedraw
		}
	case KeyTab, KeyShiftTab, KeyLeft, KeyRight:
		parts := m.focusable()
		if len(parts) == 0 {
			return ActionNone
		}
		step := 1
		if k == KeyShiftTab || k == KeyLeft {
			step = -1
		}
		i := slices.Index(parts, m.Focus)
		m.Focus = parts[(i+step+len(parts))%len(parts)]
		return ActionRedraw
	case KeyEscape:
		return m.hide()
	}
	return ActionNone
}

// Click handles a click on a part (PartNone: elsewhere on the card).
func (m *Model) Click(p Part) Action {
	if m.Open {
		if p >= PartItem && int(p-PartItem) < len(m.State.Choices) {
			m.Selected = m.State.Choices[p-PartItem]
		}
		// A click on an item chooses it; a click anywhere else only closes the list, never postpones.
		m.Open = false
		return ActionResize
	}
	switch p {
	case PartDropdown:
		m.Focus = PartDropdown
		return m.openList()
	case PartPostpone:
		if m.CanPostpone() {
			m.Focus = PartPostpone
			return ActionPostpone
		}
	case PartRestartNow:
		if m.State.RestartNow {
			return ActionRestartNow
		}
	case PartClose:
		return m.hide()
	case PartOK:
		if m.State.Warning {
			return m.hide()
		}
	}
	return ActionNone
}

// Move sets the part under the pointer; in the open list it is also the highlighted item.
func (m *Model) Move(p Part) Action {
	if p == m.Hover {
		return ActionNone
	}
	m.Hover = p
	if m.Open && p >= PartItem && int(p-PartItem) < len(m.State.Choices) {
		m.Highlight = int(p - PartItem)
	}
	return ActionRedraw
}

// Tick shows a hidden card again: a notice shortly before the end of the bar, a warning at the next of WarningReminders.
func (m *Model) Tick(now time.Time) Action {
	if !m.Hidden {
		return ActionNone
	}
	if m.State.Warning {
		if reminder, ok := m.State.NextReminder(m.HiddenAt); !ok || now.Before(reminder) {
			return ActionNone
		}
	} else if m.State.DueAt.Sub(now) > HideUntilLeft {
		return ActionNone
	}
	m.Hidden = false
	return ActionShow
}

// KeepOnTop reports whether the card stays above windows raised later: a notice in its last minutes; a warning never, so OK leaves the
// user alone until the next reminder.
func (m *Model) KeepOnTop(now time.Time) bool {
	return !m.Hidden && !m.State.Warning && m.State.DueAt.Sub(now) <= HideUntilLeft
}

func (m *Model) hide() Action {
	now := m.now()
	if !m.State.Hideable() || (!m.State.Warning && m.State.DueAt.Sub(now) <= HideUntilLeft) {
		return ActionNone
	}
	m.Open = false
	m.Hidden = true
	m.HiddenAt = now
	return ActionHide
}

func (m *Model) now() time.Time {
	if m.Now != nil {
		return m.Now()
	}
	return time.Now()
}

func (m *Model) openList() Action {
	if !m.CanPostpone() {
		return ActionNone
	}
	m.Open = true
	m.Highlight = max(slices.Index(m.State.Choices, m.Selected), 0)
	return ActionResize
}

func (m *Model) moveHighlight(step int) {
	m.Highlight = min(max(m.Highlight+step, 0), len(m.State.Choices)-1)
}

// PostponeAnswer is the answer for the chosen duration.
func (m *Model) PostponeAnswer() Answer {
	return Answer{Answer: AnswerPostpone, Minutes: m.Selected, DueAt: m.State.DueAt}
}

// RestartNowAnswer is the answer of Restart now.
func (m *Model) RestartNowAnswer() Answer {
	return Answer{Answer: AnswerRestartNow, DueAt: m.State.DueAt}
}
