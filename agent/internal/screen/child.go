package screen

import (
	"errors"
	"log/slog"
	"sync"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/safego"
)

const (
	// helperFrames and clipboardFrames are how many frames wait for a child process. The clipboard carries up to MaxClipboardBytes a frame.
	helperFrames    = 1024
	clipboardFrames = 8
)

// childWriteTimeout is how long one frame may take to be read by a child process before the process is ended.
var childWriteTimeout = 15 * time.Second

var (
	errChildStuck  = errors.New("the process does not read what it gets")
	errChildClosed = errors.New("the process ended")
)

// child is a helper process with a queue in front of its input. A child can run with the token of the person at the endpoint, who can
// suspend it: a write to its pipe then blocks for as long as they like. So only the queue's own goroutine writes, the technician's session
// never waits for it, and a child that stops reading is ended.
type child struct {
	Helper
	frames  chan []byte
	done    chan struct{}
	once    sync.Once
	onStuck func()
	logger  *slog.Logger
}

func newChild(h Helper, frames int, logger *slog.Logger, onStuck func()) *child {
	c := &child{Helper: h, frames: make(chan []byte, frames), done: make(chan struct{}), onStuck: onStuck, logger: logger}
	safego.Go(logger, "remote control child writer", c.write)
	return c
}

// send queues one frame. It never blocks.
func (c *child) send(frame []byte) error {
	select {
	case <-c.done:
		return errChildClosed
	default:
	}
	select {
	case c.frames <- frame:
		return nil
	default:
		c.stuck()
		return errChildStuck
	}
}

func (c *child) write() {
	for {
		select {
		case <-c.done:
			return
		case frame := <-c.frames:
			timer := time.AfterFunc(childWriteTimeout, c.stuck)
			err := WriteFrame(c.In(), frame)
			timer.Stop()
			if err != nil {
				c.logger.Debug("could not pass a frame to a remote control process", "error", err)
				return
			}
		}
	}
}

// stuck ends the child without waiting for it.
func (c *child) stuck() {
	select {
	case <-c.done:
		return
	default:
	}
	safego.Go(c.logger, "remote control stuck child", func() {
		first := false
		c.once.Do(func() { close(c.done); first = true })
		if !first {
			return
		}
		c.logger.Warn("a remote control process stopped reading its input and is ended")
		_ = c.Helper.Close()
		if c.onStuck != nil {
			c.onStuck()
		}
	})
}

// Close ends the child; frames that still wait are dropped.
func (c *child) Close() error {
	c.once.Do(func() { close(c.done) })
	return c.Helper.Close()
}
