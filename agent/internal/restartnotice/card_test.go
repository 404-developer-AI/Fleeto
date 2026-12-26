package restartnotice

import (
	"io"
	"testing"
	"time"
)

func TestSendNeverWaitsForACardThatDoesNotRead(t *testing.T) {
	inR, inW := io.Pipe()
	outR, outW := io.Pipe()
	card := NewPipeCard(inW, outR, func() { _ = inR.Close(); _ = outW.Close() })
	defer card.Close()
	sent := make(chan struct{})
	go func() {
		for i := 1; i <= 50; i++ {
			_ = card.Send(State{Answer: 60 + i})
		}
		close(sent)
	}()
	select {
	case <-sent:
	case <-time.After(5 * time.Second):
		t.Fatal("the agent waits for the card")
	}
	// Once it reads again it gets the newest state.
	newest := make(chan struct{})
	go func() {
		_ = ReadStates(inR, func(s State) {
			if s.Answer == 110 {
				close(newest)
			}
		})
	}()
	select {
	case <-newest:
	case <-time.After(5 * time.Second):
		t.Fatal("the newest state did not arrive")
	}
}
