//go:build windows

package jobs

import (
	"testing"

	"golang.org/x/sys/windows"
)

func TestNobodyIsSignedInOnlyWhenEverySessionProvesIt(t *testing.T) {
	cases := []struct {
		name    string
		answers map[uint32]error
		nobody  bool
		unknown bool
	}{
		{"no session", nil, true, false},
		{"the sign-in screen", map[uint32]error{1: windows.ERROR_NO_TOKEN}, true, false},
		{"a disconnected session next to the sign-in screen", map[uint32]error{1: windows.ERROR_NO_TOKEN, 2: nil}, false, false},
		{"a session that cannot be read", map[uint32]error{1: windows.ERROR_NO_TOKEN, 2: windows.ERROR_PRIVILEGE_NOT_HELD}, false, true},
	}
	for _, c := range cases {
		var ids []uint32
		for id := range c.answers {
			ids = append(ids, id)
		}
		nobody, err := nobodyIn(ids, func(id uint32) error { return c.answers[id] })
		if nobody != c.nobody || (err != nil) != c.unknown {
			t.Errorf("%s: nobody %v, error %v", c.name, nobody, err)
		}
	}
}
