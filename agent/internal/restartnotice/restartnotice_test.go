package restartnotice

import (
	"bytes"
	"fmt"
	"slices"
	"strings"
	"testing"
	"time"
)

var t0 = time.Date(2026, 11, 30, 12, 0, 0, 0, time.UTC)

func TestALimitOfTwoHoursCanBeSplitAnyWay(t *testing.T) {
	// 120 postpones of 1 minute, answered at once.
	p := NewPlan(t0, 15*time.Minute, 2*time.Hour)
	now := t0
	for i := range 120 {
		next, err := p.Postpone(now, 1)
		if err != nil {
			t.Fatalf("postpone %d: %v", i+1, err)
		}
		p, now = next, next.ShowAt
	}
	if p.Left(now) != 0 || len(p.Fits(now)) != 0 {
		t.Fatalf("after 120 minutes nothing is left: %d %v", p.Left(now), p.Fits(now))
	}
	if _, err := p.Postpone(now, 1); err == nil {
		t.Fatal("a 121st minute does not fit")
	}
	if !p.DueAt.Equal(p.LatestAt) {
		t.Fatalf("the last bar ends at the latest restart: %v %v", p.DueAt, p.LatestAt)
	}

	// 1 hour, then twice 30 minutes.
	p, now = NewPlan(t0, 15*time.Minute, 2*time.Hour), t0
	for _, minutes := range []int{60, 30, 30} {
		next, err := p.Postpone(now, minutes)
		if err != nil {
			t.Fatalf("postpone %d: %v", minutes, err)
		}
		p, now = next, next.ShowAt
	}
	if p.Left(now) != 0 || !p.DueAt.Equal(t0.Add(135*time.Minute)) {
		t.Fatalf("left %d, due %v", p.Left(now), p.DueAt)
	}
}

func TestTheTimeACardStandsOpenCountsAgainstWhatIsLeft(t *testing.T) {
	p := NewPlan(t0, 15*time.Minute, 2*time.Hour)
	late := t0.Add(10 * time.Minute)
	if p.Left(late) != 110 {
		t.Fatalf("left %d", p.Left(late))
	}
	next, err := p.Postpone(late, 60)
	if err != nil {
		t.Fatal(err)
	}
	if !next.ShowAt.Equal(t0.Add(70*time.Minute)) || !next.DueAt.Equal(t0.Add(85*time.Minute)) || next.Left(next.ShowAt) != 50 {
		t.Fatalf("show %v due %v left %d", next.ShowAt, next.DueAt, next.Left(next.ShowAt))
	}
	if got := fmt.Sprint(next.Fits(next.ShowAt.Add(25 * time.Minute))); got != "[1 5 15]" {
		t.Fatalf("only durations that fit: %s", got)
	}
	if _, err := p.Postpone(late, 7); err == nil {
		t.Fatal("a duration that is not in the list is refused")
	}
	if NewPlan(t0, 15*time.Minute, 0).Left(t0) != 0 {
		t.Fatal("no limit, nothing to postpone")
	}
}

func TestDurationsAndLines(t *testing.T) {
	for minutes, want := range map[int]string{90: "1 h 30 min", 60: "1 h", 45: "45 min", 0: "0 min"} {
		if got := Duration(minutes); got != want {
			t.Errorf("Duration(%d) = %q", minutes, got)
		}
	}
	if ChoiceLabel(1) != "1 minute" || ChoiceLabel(15) != "15 minutes" || ChoiceLabel(60) != "1 hour" {
		t.Error("choice labels")
	}
	if got := CountdownLine(14*time.Minute + 31*time.Second + 200*time.Millisecond); got != "Restarts in 14:32 without an answer" {
		t.Error(got)
	}
	if got := CountdownLine(2*time.Hour + 5*time.Second); got != "Restarts in 2:00:05 without an answer" {
		t.Error(got)
	}
	if LeftLine(90) != "You can postpone the restart by 1 h 30 min more" || LeftLine(0) != "The restart can no longer be postponed" {
		t.Error("left lines")
	}
}

func TestTextsAreCleanedCutAndFallBack(t *testing.T) {
	got := Texts{Title: " Neustart\x07 nach\tUpdates ", Message: "\n\nLine one\r\n\r\n\r\nLine two\n\n", Postpone: "später", Now: "SPÄTER"}.Effective()
	if got.Title != "Neustart nach Updates" || got.Message != "Line one\n\nLine two" {
		t.Fatalf("%+v", got)
	}
	if got.Postpone != DefaultPostpone || got.Now != DefaultNow {
		t.Fatal("two labels that read the same fall back to the defaults")
	}
	if (Texts{}).Effective() != (Texts{Title: DefaultTitle, Message: DefaultMessage, Postpone: DefaultPostpone, Now: DefaultNow}) {
		t.Fatal("empty texts are the defaults")
	}
	long := Texts{Title: strings.Repeat("é", 100), Postpone: strings.Repeat("x", 50), Message: strings.Repeat("a\n", 20)}.Effective()
	if len([]rune(long.Title)) != MaxTitle || len(long.Postpone) != MaxLabel || strings.Count(long.Message, "\n") != MaxMessageLines-1 {
		t.Fatalf("%+v", long)
	}
}

func TestTheCardTrustsNothingOfAStateAndTheAgentNothingOfAnAnswer(t *testing.T) {
	s := State{Answer: 5, Left: 20, Postponing: true, Choices: []int{60, 7, 15, 1, 5}}.Clean()
	if s.Answer != 60 || fmt.Sprint(s.Choices) != "[1 5 15]" || s.Texts.Title != DefaultTitle {
		t.Fatalf("%+v", s)
	}
	if s = (State{Left: 20, Choices: []int{1}}).Clean(); len(s.Choices) != 0 || s.Left != 0 {
		t.Fatal("no postponing, no durations")
	}

	var got []Answer
	err := ReadAnswers(strings.NewReader(`{"answer":"postpone","minutes":5}`+"\n"+`{"answer":"restart_now"}`+"\n"), func(a Answer) { got = append(got, a) })
	if err != nil || len(got) != 2 || got[0].Minutes != 5 || got[1].Answer != AnswerRestartNow {
		t.Fatalf("%v %+v", err, got)
	}
	if err := ReadAnswers(strings.NewReader(`{"answer":"shutdown -r now"}`+"\n"), func(Answer) { t.Fatal("not an answer") }); err == nil {
		t.Fatal("an answer that is not one ends the card")
	}
	if err := ReadAnswers(strings.NewReader(strings.Repeat("x", 10_000)+"\n"), func(Answer) {}); err == nil {
		t.Fatal("a long line ends the card")
	}

	var buf bytes.Buffer
	_ = WriteState(&buf, State{Texts: Texts{Title: "T"}, Postponing: true, Left: 3, Choices: []int{1}, Answer: 900})
	var read []State
	if err := ReadStates(&buf, func(s State) { read = append(read, s) }); err != nil || len(read) != 1 || read[0].Texts.Title != "T" {
		t.Fatalf("%v %+v", err, read)
	}
}

func stateFor(choices []int, restartNow bool) State {
	return State{Texts: Texts{}.Effective(), DueAt: t0.Add(15 * time.Minute), Answer: 900, Postponing: true, Left: 120, Choices: choices,
		RestartNow: restartNow}
}

func modelAt(s State) *Model {
	m := NewModel(s)
	m.Now = func() time.Time { return t0 }
	return m
}

func TestTheDropdown(t *testing.T) {
	m := modelAt(stateFor(Choices, true))
	if m.Selected != 1 || m.Focus != PartPostpone {
		t.Fatalf("the shortest is chosen and Postpone has the focus: %d %v", m.Selected, m.Focus)
	}
	// Enter with the list closed postpones by the chosen duration, whatever has the focus.
	m.Focus = PartRestartNow
	if m.Key(KeyEnter) != ActionPostpone || m.PostponeAnswer().Minutes != 1 {
		t.Fatal("a stray Enter postpones, it never restarts")
	}
	// Space on Restart now is the only key that restarts.
	if m.Key(KeySpace) != ActionRestartNow || m.RestartNowAnswer().Answer != AnswerRestartNow {
		t.Fatal("Space on Restart now")
	}

	m.Focus = PartDropdown
	if m.Key(KeyAltDown) != ActionResize || !m.Open || m.Highlight != 0 {
		t.Fatal("Alt+Down opens the list on the chosen duration")
	}
	m.Key(KeyDown)
	m.Key(KeyDown)
	m.Key(KeyDown)
	if m.Key(KeyEnter) != ActionResize || m.Open || m.Selected != 30 {
		t.Fatalf("Enter in the list chooses and closes without postponing: %d", m.Selected)
	}
	m.Key(KeySpace)
	m.Key(KeyDown)
	if m.Key(KeyEscape) != ActionResize || m.Open || m.Selected != 30 {
		t.Fatal("Escape closes the list and keeps the choice")
	}
	if m.Click(PartDropdown) != ActionResize || !m.Open {
		t.Fatal("a click opens the list")
	}
	if m.Click(PartPostpone) != ActionResize || m.Open {
		t.Fatal("a click elsewhere only closes the list, it never postpones")
	}
	m.Click(PartDropdown)
	m.Move(PartItem + 4)
	if m.Highlight != 4 || m.Click(PartItem+4) != ActionResize || m.Selected != 60 {
		t.Fatal("a click on an item chooses it")
	}
	if m.Click(PartPostpone) != ActionPostpone || m.PostponeAnswer().Minutes != 60 {
		t.Fatal("Postpone")
	}
	m.Key(KeyUp)
	if m.Selected != 60 {
		t.Fatal("arrows change the duration only with the focus on the dropdown")
	}

	// A new state where the chosen duration no longer fits.
	m.SetState(stateFor([]int{1, 5}, true))
	if m.Selected != 1 {
		t.Fatalf("selected %d", m.Selected)
	}
	m.SetState(stateFor(nil, true))
	if m.CanPostpone() || m.Focus != PartNone || m.Key(KeyEnter) != ActionNone || m.Click(PartPostpone) != ActionNone {
		t.Fatal("nothing left: no dropdown, no Postpone, and Enter does nothing")
	}
	m.SetState(stateFor(Choices, false))
	if m.Click(PartRestartNow) != ActionNone {
		t.Fatal("no Restart now where it is not offered")
	}
	m.Key(KeyTab)
	m.Key(KeyTab)
	if !slices.Contains([]Part{PartDropdown, PartPostpone}, m.Focus) {
		t.Fatalf("Tab skips what is not shown: %v", m.Focus)
	}
}

func TestHiding(t *testing.T) {
	m := modelAt(stateFor(Choices, true))
	if m.Key(KeyEscape) != ActionHide || !m.Hidden {
		t.Fatal("Escape hides the card")
	}
	if m.Tick(t0.Add(9*time.Minute)) != ActionNone || m.Tick(t0.Add(10*time.Minute)) != ActionShow || m.Hidden {
		t.Fatal("the card comes back 5 minutes before the end of the bar")
	}
	m.Now = func() time.Time { return t0.Add(11 * time.Minute) }
	if m.Click(PartClose) != ActionNone {
		t.Fatal("in the last 5 minutes it stays")
	}
	short := stateFor(Choices, true)
	short.Answer = 300
	if modelAt(short).Key(KeyEscape) != ActionNone || short.Hideable() {
		t.Fatal("an answer time of 5 minutes or less cannot be hidden")
	}
}

func scale1(v int) int { return v }

func TestTheLayout(t *testing.T) {
	ms := Measures{Scale: scale1, MessageHeight: 40, ChoiceWidth: 80, PostponeWidth: 60, NowWidth: 80}
	m := modelAt(stateFor(Choices, true))
	l := LayoutCard(m, ms)
	if l.W != 460 || l.Dropdown.Empty() || l.Postpone.Empty() || l.RestartNow.Empty() || l.Left.Empty() || l.Close.Empty() || len(l.Items) != 0 {
		t.Fatalf("%+v", l)
	}
	if l.Postpone.Left <= l.Dropdown.Right || l.RestartNow.Left <= l.Postpone.Right || l.RestartNow.Right > l.W-28 {
		t.Fatalf("the row overlaps: %+v", l)
	}
	if l.Hit(l.Dropdown.Left+1, l.Dropdown.Top+1) != PartDropdown || l.Hit(l.RestartNow.Left+1, l.RestartNow.Top+1) != PartRestartNow ||
		l.Hit(1, l.H-1) != PartNone {
		t.Fatal("hit")
	}

	m.Click(PartDropdown)
	open := LayoutCard(m, ms)
	if len(open.Items) != 5 || open.H < open.List.Bottom || open.List.Top < open.Dropdown.Bottom || open.H <= l.H {
		t.Fatalf("the open list stays inside the card, which grows: %+v", open)
	}
	if got := open.Hit(open.Items[2].Left+2, open.Items[2].Top+2); got != PartItem+2 {
		t.Fatalf("items are above everything else: %v", got)
	}

	wide := LayoutCard(modelAt(stateFor(Choices, true)), Measures{Scale: scale1, ChoiceWidth: 80, PostponeWidth: 200, NowWidth: 200})
	if wide.W <= 460 || wide.RestartNow.Right > wide.W-28 {
		t.Fatalf("long labels widen the card: %d", wide.W)
	}

	none := stateFor(nil, false)
	none.Postponing = false
	bare := LayoutCard(modelAt(none), ms)
	if !bare.Dropdown.Empty() || !bare.Postpone.Empty() || !bare.RestartNow.Empty() || !bare.Left.Empty() || bare.H >= l.H {
		t.Fatalf("%+v", bare)
	}

	double := LayoutCard(modelAt(stateFor(Choices, true)), Measures{Scale: func(v int) int { return v * 2 }, MessageHeight: 80,
		ChoiceWidth: 160, PostponeWidth: 120, NowWidth: 160})
	if double.W != 920 || double.H < 2*l.H-4 {
		t.Fatalf("200 %% scaling: %d x %d", double.W, double.H)
	}
}

func TestTheWarningOfAServerHidesWithOKAndComesBackAtTheReminders(t *testing.T) {
	// The bar ends at t0+29 min, so the server restarts at t0+30 min, after the final minute.
	s := State{Texts: Texts{}.Effective(), DueAt: t0.Add(29 * time.Minute), Answer: 29 * 60, Warning: true, RestartNow: true, Postponing: true,
		Left: 30, Choices: []int{1, 5}}.Clean()
	if s.RestartNow || s.Postponing || len(s.Choices) != 0 || !s.Hideable() {
		t.Fatalf("a warning offers OK only: %+v", s)
	}
	if left, total := s.Remaining(t0); left != 30*time.Minute || total != 30*time.Minute {
		t.Fatalf("the bar runs until the real restart: %v %v", left, total)
	}
	if got := s.Countdown(t0.Add(15*time.Minute + 28*time.Second)); got != "Restarts in 14:32" {
		t.Fatalf("nobody answers a warning: %q", got)
	}

	now := t0
	m := NewModel(s)
	m.Now = func() time.Time { return now }
	if m.Focus != PartOK || m.Key(KeyEnter) != ActionHide || !m.Hidden {
		t.Fatal("Enter on the warning is OK, which hides it")
	}
	if m.KeepOnTop(now) || m.Tick(t0.Add(14*time.Minute)) != ActionNone {
		t.Fatal("hidden until the first reminder")
	}
	for _, at := range []time.Duration{15, 20, 25} {
		now = t0.Add(at * time.Minute)
		if m.Tick(now) != ActionShow || m.Hidden {
			t.Fatalf("the warning shows again %v before the restart", 30*time.Minute-at*time.Minute)
		}
		if m.KeepOnTop(now) {
			t.Fatal("a warning never forces itself on top")
		}
		if m.Click(PartOK) != ActionHide {
			t.Fatal("OK hides it, also in the last minutes")
		}
	}
	if m.Tick(t0.Add(29*time.Minute)) != ActionNone {
		t.Fatal("after the last reminder only the final minute of the operating system follows")
	}

	l := LayoutCard(NewModel(s), Measures{Scale: func(v int) int { return v }, OKWidth: 20})
	if l.OK.Empty() || !l.Postpone.Empty() || !l.RestartNow.Empty() || l.Hit(l.OK.Left+1, l.OK.Top+1) != PartOK {
		t.Fatalf("the card of a warning has OK only: %+v", l)
	}
}
