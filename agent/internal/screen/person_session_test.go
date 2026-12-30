package screen

import "testing"

func TestRootOnADesktopIsAPerson(t *testing.T) {
	for _, c := range []struct {
		session loginSession
		person  bool
		name    string
	}{
		{loginSession{uid: 0, name: "root", class: "user"}, true, "root"},
		{loginSession{uid: 0, name: "root", class: ""}, true, "root"},
		{loginSession{uid: 1000, name: "", class: "user"}, true, UnknownUser},
		{loginSession{uid: 0, name: "root", class: "greeter"}, false, "root"},
		{loginSession{uid: 120, name: "gdm", class: "greeter"}, false, "gdm"},
		{loginSession{uid: 1000, name: "ann", class: "lock-screen"}, false, "ann"},
	} {
		if c.session.isPerson() != c.person || c.session.person() != c.name {
			t.Errorf("%+v: person %v, name %q", c.session, c.session.isPerson(), c.session.person())
		}
	}
}
