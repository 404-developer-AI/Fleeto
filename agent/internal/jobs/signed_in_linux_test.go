//go:build linux

package jobs

import (
	"errors"
	"testing"
)

func TestNobodyIsSignedInOnlyWithoutASessionOfAUser(t *testing.T) {
	sessions := map[string]string{
		"c1": "Class=greeter\nState=active\n", "2": "Class=user\nState=online\n", "3": "Class=user\nState=closing\n",
		"4": "Class=manager\nState=active\n", "5": "Class=user-early\nState=active\n", "6": "State=active\n",
	}
	show := func(id string) (string, error) {
		if out, ok := sessions[id]; ok {
			return out, nil
		}
		return "", errors.New("no session")
	}
	cases := []struct {
		list    string
		nobody  bool
		unknown bool
	}{
		{"", true, false},
		{"c1 120 gdm seat0 -\n4 1000 an - -\n3 1000 an - -\n", true, false},
		{"c1 120 gdm seat0 -\n2 1000 an seat0 tty2\n", false, false},
		{"5 0 root seat0 tty1\n", false, false},
		{"6 1000 an - -\n", false, false},
		{"9 1000 an - -\n", false, true},
	}
	for _, c := range cases {
		if nobody, err := nobodyInSessions(c.list, show); nobody != c.nobody || (err != nil) != c.unknown {
			t.Errorf("%q: nobody %v, error %v", c.list, nobody, err)
		}
	}
}
