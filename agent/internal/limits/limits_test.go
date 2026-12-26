package limits

import (
	"strings"
	"testing"
	"unicode/utf8"
)

func TestText(t *testing.T) {
	for _, c := range []struct {
		in    string
		limit int
		want  string
	}{
		{"short", 10, "short"},
		{"exactly 10", 10, "exactly 10"},
		{strings.Repeat("a", 20), 10, "aaaa (cut)"},
		{"abcéééééééé", 10, "abc (cut)"},
		{"a\xffb", 10, "a?b"},
	} {
		got := Text(c.in, c.limit)
		if got != c.want || len(got) > c.limit || !utf8.ValidString(got) {
			t.Errorf("Text(%q, %d) = %q, want %q", c.in, c.limit, got, c.want)
		}
	}
}

func TestKeyMismatchNeverRepeatsALongKeyID(t *testing.T) {
	if got := KeyMismatch("the job", "other", "pinned").Error(); !strings.Contains(got, `"other"`) || !strings.Contains(got, `"pinned"`) {
		t.Errorf("a short key id is named: %s", got)
	}
	if got := KeyMismatch("the job", strings.Repeat("\x01", 1<<20), "pinned").Error(); len(got) > 200 {
		t.Errorf("a long key id is repeated: %d characters", len(got))
	}
}
