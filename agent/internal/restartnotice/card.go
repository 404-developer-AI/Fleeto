package restartnotice

import (
	"io"
	"sync"
)

// Card is one running card process on one session, as the agent sees it.
type Card interface {
	// Send writes a new state to the card.
	Send(State) error
	// Answers delivers the answers of the card; it is closed when the card process ended or wrote something that is not an answer.
	Answers() <-chan Answer
	// Close ends the card process.
	Close()
}

// PipeCard is a card behind the standard input and output of its process.
type PipeCard struct {
	in      io.Writer
	answers chan Answer
	close   func()
	once    sync.Once
	mu      sync.Mutex
}

// NewPipeCard reads the answers of a started card process from out until it ends; closeFn ends the process.
func NewPipeCard(in io.Writer, out io.Reader, closeFn func()) *PipeCard {
	c := &PipeCard{in: in, answers: make(chan Answer, 4), close: closeFn}
	go func() {
		defer close(c.answers)
		_ = ReadAnswers(out, func(a Answer) {
			// A card that answers faster than the agent reads loses answers, never the agent its loop.
			select {
			case c.answers <- a:
			default:
			}
		})
	}()
	return c
}

// Send writes a state.
func (c *PipeCard) Send(s State) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	return WriteState(c.in, s)
}

// Answers delivers the answers.
func (c *PipeCard) Answers() <-chan Answer { return c.answers }

// Close ends the process once.
func (c *PipeCard) Close() {
	c.once.Do(func() {
		if c.close != nil {
			c.close()
		}
	})
}
