package jobs

import (
	"context"
	"io"
	"strings"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/patch"
	"github.com/404-developer-AI/Fleeto/agent/internal/restartnotice"
)

func TestACardThatDoesNotReadDoesNotPutOffTheRestart(t *testing.T) {
	useFakeRestart(t, time.Now().Add(-time.Hour))
	fake := useFakePatch(t, patch.EngineApt)
	fake.result = patch.InstallResult{Installed: 1, RestartRequired: true}
	scr := useFakeScreen(t, []string{"1", "2"}, 2)
	openNoticeCard = func(context.Context, string) (restartnotice.Card, error) {
		inR, inW := io.Pipe()
		outR, outW := io.Pipe()
		return restartnotice.NewPipeCard(inW, outR, func() { _ = inR.Close(); _ = outW.Close() }), nil
	}
	f := newFixture(t)
	id := "52222222-2222-2222-2222-222222222222"
	m := f.noticeManager(t.TempDir(), fake, scr)
	m.Accept(f.sign(f.noticePayload(id, 15*60, 0, true)))
	waitFor(t, "the waiting line", func() bool { return strings.Contains(pendingOutput(m, id), "fleeto-patch: restart ") })
	time.Sleep(300 * time.Millisecond) // several states later
	scr.advance(16 * time.Minute)
	waitFor(t, "the restart", func() bool { return len(fake.restartCalls()) == 1 })
}
