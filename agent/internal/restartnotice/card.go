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
	// next is the newest state the card did not get yet; done ends its writer.
	next    chan State
	done    chan struct{}
	answers chan Answer
	close   func()
	once    sync.Once
	mu      sync.Mutex
}

// NewPipeCard reads the answers of a started card process from out until it ends; closeFn ends the process.
func NewPipeCard(in io.Writer, out io.Reader, closeFn func()) *PipeCard {
	c := &PipeCard{next: make(chan State, 1), done: make(chan struct{}), answers: make(chan Answer, 4), close: closeFn}
	gone := make(chan struct{})
	go func() {
		for {
			select {
			case <-c.done:
				return
			case <-gone:
				return
			case s := <-c.next:
				if WriteState(in, s) != nil {
					return
				}
			}
		}
	}()
	go func() {
		defer close(gone)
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

// Send gives the card a new state and never waits for it: the card runs as the user, who can suspend it, and the agent sends from the loop
// that keeps the time of the restart. A card that does not read gets the newest state only.
func (c *PipeCard) Send(s State) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	select {
	case <-c.next:
	default:
	}
	c.next <- s
	return nil
}

// Answers delivers the answers.
func (c *PipeCard) Answers() <-chan Answer { return c.answers }

// Close ends the process once.
func (c *PipeCard) Close() {
	c.once.Do(func() {
		close(c.done)
		if c.close != nil {
			c.close()
		}
	})
}
