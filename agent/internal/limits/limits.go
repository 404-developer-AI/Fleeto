// Package limits keeps text from messages that are not verified, or not under the control of the agent, at a fixed size before it is
// stored, logged or sent back.
package limits

import (
	"fmt"
	"strings"
	"unicode/utf8"
)

// MaxKeyID is the longest key id a refusal repeats. A real one is 16 characters.
const MaxKeyID = 128

// Text returns s as valid UTF-8 of at most limit bytes, with a mark when something was cut. The result does not keep s in memory.
func Text(s string, limit int) string {
	const mark = " (cut)"
	if len(s) <= limit {
		return strings.ToValidUTF8(s, "?")
	}
	end := max(limit-len(mark), 0)
	for end > 0 && !utf8.RuneStart(s[end]) {
		end--
	}
	// An invalid byte becomes one byte, so the limit holds.
	return strings.ToValidUTF8(s[:end], "?") + mark
}

// KeyMismatch is the refusal of a message, named by subject, that another key signed. The key id is not signed, so a long one is not
// repeated.
func KeyMismatch(subject, got, pinned string) error {
	if len(got) > MaxKeyID {
		return fmt.Errorf("%s names a key id of %d characters, but the pinned instance signing key is %q", subject, len(got), pinned)
	}
	return fmt.Errorf("%s is signed with key %q, but the pinned instance signing key is %q", subject, got, pinned)
}
