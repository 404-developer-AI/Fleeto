package screen

import (
	"errors"
	"io"

	"github.com/404-developer-AI/Fleeto/agent/internal/restartnotice"
)

// The restart notice of Fleeto after updates (0.9.0, PATCHING.md section 17): a card in the same style and the same kind of process as the
// consent prompt, "fleeto-agent restart-notice", started by the agent as the user of a session. The card shows the state the agent writes
// and answers with a postpone from the list or Restart now; the timer is the agent's (internal/jobs).

// ErrNoDisplay is returned when no card can be shown because the endpoint has no screen a card can use (Linux without X11, or with
// Wayland).
var ErrNoDisplay = errors.New("nobody can see a window on this endpoint")

// helperCard turns a started card process into a restartnotice.Card.
func helperCard(h Helper) restartnotice.Card {
	return restartnotice.NewPipeCard(h.In(), h.Out(), func() { _ = h.Close() })
}

// cardAnswers writes the answers of the card to the agent.
type cardAnswers struct{ out io.Writer }

func (c cardAnswers) send(a restartnotice.Answer) { _ = restartnotice.WriteAnswer(c.out, a) }
