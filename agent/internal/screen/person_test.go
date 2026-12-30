package screen

import (
	"context"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// screenUsers is the console and who is signed in on each session, changed by a test.
type screenUsers struct {
	console atomic.Uint32
	users   [8]atomic.Value
}

func personHarness(t *testing.T) (*sessionsHarness, *screenUsers, chan string, chan ConsentAnswer) {
	old := userSettle
	userSettle = 100 * time.Millisecond
	who := &screenUsers{}
	for i := range who.users {
		who.users[i].Store("")
	}
	who.console.Store(1)
	who.users[1].Store(`ACME\anna`)
	who.users[2].Store(`ACME\bob`)
	h := newSessionsHarness(t, func(o *SessionsOptions) {
		o.ConsoleCheck = 10 * time.Millisecond
		o.ConsoleSession = who.console.Load
		o.SessionUser = func(session uint32) string { return who.users[session].Load().(string) }
	})
	t.Cleanup(func() { userSettle = old })
	asked, answers := make(chan string, 8), make(chan ConsentAnswer, 8)
	h.consent = func(ctx context.Context, session uint32, technician string, _ time.Duration) (ConsentAnswer, error) {
		asked <- who.users[session].Load().(string) + " about " + technician
		select {
		case a := <-answers:
			return a, nil
		case <-ctx.Done():
			return ConsentRefused, ctx.Err()
		}
	}
	return h, who, asked, answers
}

func needConsent(o *JoinOptions) { o.ConsentRequired = true }

func expectAsked(t *testing.T, asked chan string, want string) {
	t.Helper()
	select {
	case got := <-asked:
		if got != want {
			t.Fatalf("asked %q, want %q", got, want)
		}
	case <-time.After(5 * time.Second):
		t.Fatalf("nobody was asked, want %q", want)
	}
}

func notAsked(t *testing.T, asked chan string) {
	t.Helper()
	select {
	case got := <-asked:
		t.Fatalf("asked %q without a reason", got)
	case <-time.After(200 * time.Millisecond):
	}
}

func eventually(t *testing.T, what string, check func() bool) {
	t.Helper()
	deadline := time.Now().Add(5 * time.Second)
	for !check() {
		if time.Now().After(deadline) {
			t.Fatalf("waiting for %s", what)
		}
		time.Sleep(5 * time.Millisecond)
	}
}

var typeKey = append([]byte{FrameKey}, `{"code":"KeyA","key":"a","down":true}`...)

func TestSomebodyElseOnTheScreenIsAskedBeforeTheyAreShown(t *testing.T) {
	h, who, asked, answers := personHarness(t)
	answers <- ConsentAllowed
	tech := h.join("p1", "Tom", needConsent)
	other := h.join("p2", "Tina", needConsent)
	start(tech)
	expectAsked(t, asked, `ACME\anna about Tom, Tina`)
	first := h.helper(0)
	waitFor(t, first, FrameStart)
	if got := <-tech.actions; got != `consent.granted ACME\anna` {
		t.Fatalf("audited %q", got)
	}

	// The console moves to the session of bob: the screen stops, and nothing starts there before the answer.
	who.console.Store(2)
	expectAsked(t, asked, `ACME\bob about Tom, Tina`)
	eventually(t, "the helper to stop", func() bool { return first.closed.Load() })
	for _, v := range []*technician{tech, other} {
		eventually(t, "the wait", func() bool { return strings.Contains(string(v.next(FrameConsent)), `"waiting"`) })
	}
	tech.p.Handle(t.Context(), typeKey)
	start(other)
	time.Sleep(50 * time.Millisecond)
	if h.helperCount() != 1 {
		t.Fatal("the screen of bob was shown before his answer")
	}
	if _, err := tech.p.StagingBatch(); err == nil {
		t.Fatal("files were accepted before the answer")
	}
	if err := tech.p.PlaceFiles(nil); err == nil {
		t.Fatal("files were placed before the answer")
	}

	answers <- ConsentAllowed
	second := h.helper(1)
	if second.session != 2 {
		t.Fatalf("shown session %d", second.session)
	}
	waitFor(t, second, FrameStart)
	if got := <-tech.actions; got != `consent.granted ACME\bob` {
		t.Fatalf("audited %q", got)
	}
	tech.p.Handle(t.Context(), typeKey)
	waitFor(t, second, FrameKey)
	notAsked(t, asked)
}

func TestARefusalOfTheNextPersonEndsTheSession(t *testing.T) {
	h, who, asked, answers := personHarness(t)
	answers <- ConsentAllowed
	tech := h.join("p1", "Tom", needConsent)
	start(tech)
	h.helper(0)
	<-asked
	who.console.Store(2)
	answers <- ConsentRefused
	select {
	case reason := <-tech.ended:
		if !strings.Contains(reason, `ACME\bob refused`) {
			t.Fatalf("ended with %q", reason)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("the session went on")
	}
	if h.helperCount() != 1 {
		t.Fatal("the screen of bob was shown")
	}
}

// The sign-in screen needs no answer, but who signs in on that same session does.
func TestASignInOnTheSameSessionIsAsked(t *testing.T) {
	h, who, asked, answers := personHarness(t)
	who.users[1].Store("")
	tech := h.join("p1", "Tom", needConsent)
	start(tech)
	first := h.helper(0)
	notAsked(t, asked)
	who.users[1].Store(`ACME\anna`)
	expectAsked(t, asked, `ACME\anna about Tom`)
	eventually(t, "the helper to stop", func() bool { return first.closed.Load() })
	answers <- ConsentTimedOut
	waitFor(t, h.helper(1), FrameStart)

	// Lock or switch to the sign-in screen and back: the same person already answered.
	who.console.Store(3)
	h.helper(2)
	who.console.Store(1)
	h.helper(3)
	notAsked(t, asked)
}

// A session that cannot be read in the middle of a switch hides the screen, without a question when the same person is there after it.
func TestAnUnreadableSessionHidesTheScreen(t *testing.T) {
	h, who, asked, answers := personHarness(t)
	answers <- ConsentAllowed
	tech := h.join("p1", "Tom", needConsent)
	start(tech)
	first := h.helper(0)
	<-asked
	userSettleBefore := first
	who.users[1].Store(UnknownUser)
	eventually(t, "the helper to stop", func() bool { return userSettleBefore.closed.Load() })
	who.users[1].Store(`ACME\anna`)
	waitFor(t, h.helper(1), FrameStart)
	notAsked(t, asked)

	who.users[1].Store(UnknownUser)
	expectAsked(t, asked, UnknownUser+" about Tom")
}

func TestWithoutConsentInThePolicyTheConsoleIsFollowedAtOnce(t *testing.T) {
	h, who, asked, _ := personHarness(t)
	tech := h.join("p1", "Tom", nil)
	start(tech)
	h.helper(0)
	who.console.Store(2)
	waitFor(t, h.helper(1), FrameStart)
	notAsked(t, asked)
}

func TestFilesPastedForTheNextPersonGetAFolderOfTheirOwn(t *testing.T) {
	h, who, _, _ := personHarness(t)
	tech := h.join("p1", "Tom", nil)
	start(tech)
	h.helper(0)
	one, err := tech.p.StagingBatch()
	if err != nil {
		t.Fatal(err)
	}
	who.console.Store(2)
	h.helper(1)
	two, err := tech.p.StagingBatch()
	if err != nil {
		t.Fatal(err)
	}
	if filepath.Dir(one) == filepath.Dir(two) || h.staged.Load() != 2 {
		t.Fatalf("both persons share %s", filepath.Dir(one))
	}
	if err := tech.p.PlaceFiles([]string{filepath.Join(one, "a.txt")}); err == nil {
		t.Fatal("a file for the first person went to the second")
	}
	if err := tech.p.PlaceFiles([]string{filepath.Join(two, "a.txt")}); err != nil {
		t.Fatal(err)
	}
	tech.p.Close()
	for _, dir := range []string{one, two} {
		if _, err := os.Stat(filepath.Dir(dir)); !os.IsNotExist(err) {
			t.Fatalf("%s is left behind", dir)
		}
	}
}

// deafHelper is a process that never reads its input, as one its user suspended.
type deafHelper struct {
	in  *io.PipeWriter
	inR *io.PipeReader
	*fakeHelper
}

func newDeafHelper() *deafHelper {
	r, w := io.Pipe()
	return &deafHelper{in: w, inR: r, fakeHelper: newFakeHelper(1)}
}

func (d *deafHelper) In() io.Writer { return d.in }
func (d *deafHelper) Close() error  { _ = d.inR.Close(); return d.fakeHelper.Close() }

// countedHelper counts the processes that were ended.
type countedHelper struct {
	*deafHelper
	ended *atomic.Int32
}

func (c *countedHelper) Close() error { c.ended.Add(1); return c.deafHelper.Close() }

func TestAClipboardProcessThatDoesNotReadNeverHoldsTheSession(t *testing.T) {
	old := childWriteTimeout
	childWriteTimeout = 300 * time.Millisecond
	var ended atomic.Int32
	h := newSessionsHarness(t, func(o *SessionsOptions) {
		o.ClipboardLaunch = func(context.Context, uint32) (Helper, error) {
			// A process of its own per start: two texts at once can start two, of which one is ended at once.
			return &countedHelper{deafHelper: newDeafHelper(), ended: &ended}, nil
		}
	})
	tech := h.join("p1", "Tom", nil)
	start(tech)
	helper := h.helper(0)
	begin := time.Now()
	tech.p.Handle(t.Context(), append([]byte{FrameClipboard}, "text"...))
	tech.p.Handle(t.Context(), append([]byte{FrameClipboard}, "more"...))
	tech.p.Handle(t.Context(), typeKey)
	if took := time.Since(begin); took > 200*time.Millisecond {
		t.Fatalf("the session waited %s", took)
	}
	waitFor(t, helper, FrameKey)
	eventually(t, "the process to be ended", func() bool { return ended.Load() > 0 })
	eventually(t, "a notice", func() bool { return strings.Contains(string(tech.next(FrameNotice)), "does not respond") })
	tech.p.Close()
	eventually(t, "the session to end", func() bool { return h.s.Count() == 0 })
	time.Sleep(50 * time.Millisecond)
	childWriteTimeout = old
}

func TestAConsentPromptThatDoesNotReadTheQuestionEnds(t *testing.T) {
	deaf := newDeafHelper()
	defer deaf.Close()
	ctx, cancel := context.WithTimeout(t.Context(), 100*time.Millisecond)
	defer cancel()
	done := make(chan error, 1)
	go func() {
		_, err := askConsentChild(ctx, deaf, ConsentAskBody{Technician: "Tom"}, time.Minute)
		done <- err
	}()
	select {
	case err := <-done:
		if err == nil {
			t.Fatal("a prompt nobody saw was answered")
		}
	case <-time.After(5 * time.Second):
		t.Fatal("the question waits for the prompt")
	}
}

// A technician that never asks for the screen gets no clipboard of somebody who was not asked.
func TestTheClipboardWithoutTheScreenAsksTheNextPerson(t *testing.T) {
	clip := append([]byte{FrameClipboard}, "from the technician"...)
	noClipboard := func(t *testing.T, h *sessionsHarness, n int) {
		t.Helper()
		time.Sleep(50 * time.Millisecond)
		h.mu.Lock()
		defer h.mu.Unlock()
		if len(h.clipboard) != n {
			t.Fatalf("%d clipboard processes started, want %d", len(h.clipboard), n)
		}
	}
	options := func(o *JoinOptions) { o.ConsentRequired, o.ClipboardEnabled = true, true }

	t.Run("after a session on the sign-in screen", func(t *testing.T) {
		h, who, asked, answers := personHarness(t)
		who.users[1].Store("")
		tech := h.join("p1", "Tom", options)
		eventually(t, "the session to be granted", func() bool { return strings.Contains(string(tech.next(FrameConsent)), `"granted"`) })
		who.users[1].Store(`ACME\anna`)
		tech.p.Handle(t.Context(), clip)
		expectAsked(t, asked, `ACME\anna about Tom`)
		noClipboard(t, h, 0)
		answers <- ConsentAllowed
		eventually(t, "the clipboard of anna", func() bool {
			tech.p.Handle(t.Context(), clip)
			h.mu.Lock()
			defer h.mu.Unlock()
			return len(h.clipboard) == 1
		})
	})

	t.Run("while the clipboard of the person before runs", func(t *testing.T) {
		h, who, asked, answers := personHarness(t)
		answers <- ConsentAllowed
		tech := h.join("p1", "Tom", options)
		expectAsked(t, asked, `ACME\anna about Tom`)
		eventually(t, "the session to be granted", func() bool { return strings.Contains(string(tech.next(FrameConsent)), `"granted"`) })
		tech.p.Handle(t.Context(), clip)
		first := h.clipboardHelper(0)
		who.console.Store(2)
		eventually(t, "the clipboard of anna to stop", func() bool { return first.closed.Load() })
		tech.p.Handle(t.Context(), clip)
		expectAsked(t, asked, `ACME\bob about Tom`)
		noClipboard(t, h, 1)
	})
}
