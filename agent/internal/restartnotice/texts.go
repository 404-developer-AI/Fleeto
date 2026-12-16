package restartnotice

import (
	"fmt"
	"strings"
	"time"
	"unicode"
)

// The texts of the notice: the title, the message and the two labels come from the patch policy (decided 2026-11-30), so a client can
// have its own language; an empty text is the English default. The durations, the countdown line and the line with what is left stay
// English. The limits match PatchPolicyRules of the server; the card cuts longer texts itself and never trusts their length.
const (
	MaxTitle        = 60
	MaxMessage      = 500
	MaxMessageLines = 8
	MaxLabel        = 20

	DefaultTitle    = "Restart for updates"
	DefaultMessage  = "Updates were installed on this computer and it has to restart to finish them. Save your work."
	DefaultPostpone = "Postpone"
	DefaultNow      = "Restart now"

	// FinalMessage is the fixed text of the final minute, shown by the operating system; nothing of the policy or the card is in it.
	FinalMessage = "This computer restarts in one minute to finish installing updates."
)

// Texts are the words of the card.
type Texts struct {
	Title    string `json:"title,omitempty"`
	Message  string `json:"message,omitempty"`
	Postpone string `json:"postpone,omitempty"`
	Now      string `json:"now,omitempty"`
}

// Effective is the texts the card shows: cleaned of control characters, cut to the limits and the default for every empty text. Two labels
// that read the same fall back to the defaults, so the person at the screen can always tell the buttons apart.
func (t Texts) Effective() Texts {
	out := Texts{
		Title:    orDefault(line(t.Title, MaxTitle), DefaultTitle),
		Message:  orDefault(lines(t.Message, MaxMessage, MaxMessageLines), DefaultMessage),
		Postpone: orDefault(line(t.Postpone, MaxLabel), DefaultPostpone),
		Now:      orDefault(line(t.Now, MaxLabel), DefaultNow),
	}
	if strings.EqualFold(out.Postpone, out.Now) {
		out.Postpone, out.Now = DefaultPostpone, DefaultNow
	}
	return out
}

// CountdownLine is the line under the bar: "Restarts in 14:32 without an answer".
func CountdownLine(remaining time.Duration) string {
	seconds := int((max(remaining, 0) + time.Second - 1) / time.Second)
	if seconds >= 3600 {
		return fmt.Sprintf("Restarts in %d:%02d:%02d without an answer", seconds/3600, seconds/60%60, seconds%60)
	}
	return fmt.Sprintf("Restarts in %d:%02d without an answer", seconds/60, seconds%60)
}

// WarningLine is the line under the bar of the warning of a server: "Restarts in 14:32"; nobody answers it.
func WarningLine(remaining time.Duration) string {
	return strings.TrimSuffix(CountdownLine(remaining), " without an answer")
}

// OK is the label of the button that hides the warning of a server.
const OK = "OK"

// LeftLine is the line with what is left of the postpone limit.
func LeftLine(left int) string {
	if left < 1 {
		return "The restart can no longer be postponed"
	}
	return "You can postpone the restart by " + Duration(left) + " more"
}

// PostponeFor is the label above the dropdown.
const PostponeFor = "Postpone for"

func orDefault(value, fallback string) string {
	if value == "" {
		return fallback
	}
	return value
}

// line is one line: control and other spaces become spaces, runs of spaces one, trimmed and cut to max runes.
func line(value string, max int) string {
	value = strings.ToValidUTF8(value, "")
	value = strings.Map(func(r rune) rune {
		if unicode.IsControl(r) || unicode.IsSpace(r) || r == ' ' || r == ' ' {
			return ' '
		}
		return r
	}, value)
	return cutRunes(strings.Join(strings.Fields(value), " "), max)
}

// lines keeps line breaks (at most maxLines lines, no empty first or last line, at most one empty line in a row) and cuts the whole text
// to max runes.
func lines(value string, max, maxLines int) string {
	value = strings.NewReplacer("\r\n", "\n", "\r", "\n").Replace(value)
	var kept []string
	for _, raw := range strings.Split(value, "\n") {
		l := line(raw, max)
		if l == "" && (len(kept) == 0 || kept[len(kept)-1] == "") {
			continue
		}
		kept = append(kept, l)
	}
	for len(kept) > 0 && kept[len(kept)-1] == "" {
		kept = kept[:len(kept)-1]
	}
	if len(kept) > maxLines {
		kept = kept[:maxLines]
	}
	return strings.TrimSpace(cutRunes(strings.Join(kept, "\n"), max))
}

func cutRunes(value string, max int) string {
	runes := []rune(value)
	if len(runes) <= max {
		return value
	}
	return strings.TrimSpace(string(runes[:max]))
}
