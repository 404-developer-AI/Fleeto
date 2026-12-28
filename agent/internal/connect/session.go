package connect

import (
	"context"
	"crypto/ecdh"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"sync"
	"time"

	"github.com/coder/websocket"

	"github.com/404-developer-AI/Fleeto/agent/internal/remote"
)

const (
	handshakeWait = 45 * time.Second
	openWait      = 20 * time.Second
	writeWait     = 30 * time.Second
	// maxChunk is the most bytes one data frame carries, in both directions; the agent never sends more (tunnelChunk in package remote).
	maxChunk = 32 * 1024
	// maxQueued is how many bytes wait for the local connections of a session together before the session waits for the browser.
	maxQueued = 32 << 20
	// stuckAfter is how long a connection may leave its bytes unread once the session waits; then it is closed, so the others go on.
	stuckAfter = time.Minute
)

// errStuck is what a connection reads after it was closed for leaving its bytes unread, so a download never looks complete.
var errStuck = errors.New("the connection was closed because nothing read from it for a minute while the session waited for it")

// Transport is the relay connection: one message per frame. A WebSocket in production, a pipe in tests.
type Transport interface {
	ReadText(ctx context.Context) (text []byte, binary []byte, err error)
	WriteText(ctx context.Context, text []byte) error
	Write(ctx context.Context, frame []byte) error
	Close(reason string) error
}

// DialRelay opens the relay WebSocket of a ticket with the instance's web URL as Origin, as the gateway requires.
func DialRelay(ctx context.Context, client *http.Client, link Link, ticket *Ticket) (Transport, error) {
	scheme := "https://"
	if link.isLocal() && len(ticket.RelayURL) > 3 && ticket.RelayURL[:3] == "ws:" {
		scheme = "http://"
	}
	conn, response, err := websocket.Dial(ctx, ticket.RelayURL, &websocket.DialOptions{
		HTTPClient: noRedirects(client), HTTPHeader: http.Header{"Origin": {scheme + link.Instance}},
	})
	if err != nil {
		if response != nil {
			return nil, fmt.Errorf("the relay refused the session (HTTP %d)", response.StatusCode)
		}
		return nil, fmt.Errorf("Fleeto Connect could not reach the relay: %w", err)
	}
	conn.SetReadLimit(remote.MaxFrameBytes + 1024)
	return &wsTransport{conn: conn}, nil
}

type wsTransport struct{ conn *websocket.Conn }

func (t *wsTransport) ReadText(ctx context.Context) ([]byte, []byte, error) {
	typ, data, err := t.conn.Read(ctx)
	if err != nil {
		return nil, nil, err
	}
	if typ == websocket.MessageText {
		return data, nil, nil
	}
	return nil, data, nil
}

func (t *wsTransport) WriteText(ctx context.Context, text []byte) error {
	return t.conn.Write(ctx, websocket.MessageText, text)
}

func (t *wsTransport) Write(ctx context.Context, frame []byte) error {
	return t.conn.Write(ctx, websocket.MessageBinary, frame)
}

func (t *wsTransport) Close(reason string) error {
	if len(reason) > 120 {
		reason = reason[:120]
	}
	return t.conn.Close(websocket.StatusNormalClosure, reason)
}

// Hello is what the endpoint offers, the first frame of the session.
type Hello struct {
	Hostname           string `json:"hostname"`
	Kind               string `json:"kind"`
	Version            string `json:"version"`
	IdleTimeoutSeconds int    `json:"idleTimeoutSeconds"`
	TunnelCertificate  string `json:"tunnelCertificate"`
}

// Session is the Fleeto Connect side of a session of the Proxmox or the Synology web interface.
type Session struct {
	transport Transport
	send      *remote.Cipher
	recv      *remote.Cipher
	sendMu    sync.Mutex
	Hello     Hello

	mu       sync.Mutex
	next     uint16
	channels map[uint16]*channel
	// waiting holds the channels with bytes nothing read yet, also when the endpoint closed them already; queued counts those bytes.
	waiting map[*channel]struct{}
	queued  int
	// space is signalled when queued went down.
	space      chan struct{}
	maxQueued  int
	stuckAfter time.Duration
	ended      chan struct{}
	endOnce    sync.Once
	reason     string
}

// Open performs the handshake on a relay connection: the token as the first message, the endpoint's key accepted only by a fingerprint
// in the verified token, then the Hello, which must be of the web interface the token names, with a certificate to pin.
func Open(ctx context.Context, transport Transport, ticket *Ticket, token *remote.ConnectToken, private *ecdh.PrivateKey) (*Session, error) {
	payload, err := base64.StdEncoding.DecodeString(ticket.Token)
	if err != nil {
		return nil, errors.New("the session token cannot be read")
	}
	hello, _ := json.Marshal(map[string]string{"token": ticket.Token, "signature": ticket.Signature, "keyId": ticket.KeyID})
	ctx, cancel := context.WithTimeout(ctx, handshakeWait)
	defer cancel()
	if err := transport.WriteText(ctx, hello); err != nil {
		return nil, fmt.Errorf("the relay closed the connection: %w", err)
	}
	var keys remote.Keys
	for {
		text, _, err := transport.ReadText(ctx)
		if err != nil {
			return nil, fmt.Errorf("the relay closed the connection before the session started: %w", err)
		}
		if text == nil {
			return nil, errors.New("the relay sent data before the session was set up")
		}
		var message struct {
			Type                 string `json:"type"`
			Message              string `json:"message"`
			EndpointPublicKey    []byte `json:"endpointPublicKey"`
			Signature            []byte `json:"signature"`
			CertificatePublicKey []byte `json:"certificatePublicKey"`
		}
		if json.Unmarshal(text, &message) != nil {
			continue
		}
		if message.Type == "error" {
			return nil, errors.New(message.Message)
		}
		if message.Type != "ready" {
			continue
		}
		keys, err = remote.BrowserHandshake(private, sha256.Sum256(payload), message.EndpointPublicKey, message.Signature,
			message.CertificatePublicKey, token.Fingerprints)
		if err != nil {
			return nil, err
		}
		break
	}
	send, err := remote.NewCipher(keys.BrowserToEndpoint)
	if err != nil {
		return nil, err
	}
	recv, err := remote.NewCipher(keys.EndpointToBrowser)
	if err != nil {
		return nil, err
	}
	s := newSession(transport, send, recv)
	frame, err := s.read(ctx)
	if err != nil {
		return nil, err
	}
	switch {
	case len(frame) > 0 && frame[0] == remote.FrameEnd:
		return nil, errors.New(endReason(frame[1:]))
	case len(frame) == 0 || frame[0] != remote.FrameHello || json.Unmarshal(frame[1:], &s.Hello) != nil:
		return nil, errors.New("the endpoint did not start the session")
	case len(s.Hello.TunnelCertificate) != 64:
		return nil, errors.New("the endpoint did not offer a web interface; update the agent")
	}
	target, ok := TargetOf(s.Hello.Kind)
	if !ok {
		return nil, errors.New("the endpoint offered a web interface this Fleeto Connect does not know; install the current Fleeto Connect")
	}
	if target.Product != remote.WebInterface(token.GetKind()) {
		return nil, errors.New("the endpoint offered another web interface than the one that was opened")
	}
	return s, nil
}

func newSession(transport Transport, send, recv *remote.Cipher) *Session {
	return &Session{transport: transport, send: send, recv: recv, channels: map[uint16]*channel{}, waiting: map[*channel]struct{}{},
		space: make(chan struct{}, 1), maxQueued: maxQueued, stuckAfter: stuckAfter, ended: make(chan struct{})}
}

func (s *Session) read(ctx context.Context) ([]byte, error) {
	for {
		text, data, err := s.transport.ReadText(ctx)
		if err != nil {
			return nil, err
		}
		if text != nil {
			continue
		}
		plaintext, err := s.recv.Open(data)
		if err != nil {
			// Never answer a forged frame: end the session.
			_ = s.transport.Close("frame authentication failed")
			return nil, errors.New("a frame of the session failed authentication; the session was closed")
		}
		return plaintext, nil
	}
}

// Run reads the frames of the endpoint until the session ends, and returns why it ended. It hands the bytes to the connections without
// waiting for them, so one that nobody reads holds up neither the others nor the end of the session.
func (s *Session) Run(ctx context.Context) string {
	defer s.closeChannels()
	for {
		frame, err := s.read(ctx)
		if err != nil {
			s.finish("The connection to the endpoint was lost.")
			return s.reason
		}
		if len(frame) == 0 {
			continue
		}
		body := frame[1:]
		switch frame[0] {
		case remote.FrameTunnelOpened:
			var opened struct {
				Channel int    `json:"channel"`
				Error   string `json:"error"`
			}
			if json.Unmarshal(body, &opened) == nil {
				if c := s.channel(uint16(opened.Channel)); c != nil {
					c.opened(opened.Error)
				}
			}
		case remote.FrameTunnelData:
			if len(body) > 2+maxChunk {
				// The agent never does this.
				s.End("The endpoint sent more data at once than allowed.")
				return s.reason
			}
			if len(body) > 2 {
				s.deliver(ctx, binary.BigEndian.Uint16(body), append([]byte(nil), body[2:]...))
			}
		case remote.FrameTunnelClose:
			var closed struct {
				Channel int `json:"channel"`
			}
			if json.Unmarshal(body, &closed) == nil {
				if c := s.remove(uint16(closed.Channel)); c != nil {
					c.remoteClosed()
				}
			}
		case remote.FrameIdleWarning:
			// Only a request of the browser counts as activity; the page of the web interface polls while it is open.
		case remote.FrameEnd:
			s.finish(endReason(body))
			_ = s.transport.Close("ended by the endpoint")
			return s.reason
		}
	}
}

// End ends the session from this side.
func (s *Session) End(reason string) {
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	body, _ := json.Marshal(map[string]string{"reason": reason})
	_ = s.sendFrame(ctx, append([]byte{remote.FrameEnd}, body...))
	_ = s.transport.Close(reason)
	s.finish(reason)
}

// Ended is closed once the session ended.
func (s *Session) Ended() <-chan struct{} { return s.ended }

func (s *Session) finish(reason string) {
	s.endOnce.Do(func() {
		s.mu.Lock()
		s.reason = reason
		s.mu.Unlock()
		close(s.ended)
	})
}

func (s *Session) sendFrame(ctx context.Context, plaintext []byte) error {
	s.sendMu.Lock()
	defer s.sendMu.Unlock()
	frame, err := s.send.Seal(plaintext)
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(ctx, writeWait)
	defer cancel()
	return s.transport.Write(ctx, frame)
}

func (s *Session) sendJSON(ctx context.Context, kind byte, body any) error {
	data, _ := json.Marshal(body)
	return s.sendFrame(ctx, append([]byte{kind}, data...))
}

// Dial opens a tunnel channel to pveproxy on the endpoint. The returned connection carries raw bytes; the caller speaks TLS over it.
func (s *Session) Dial(ctx context.Context) (net.Conn, error) {
	select {
	case <-s.ended:
		return nil, errors.New("the session ended")
	default:
	}
	s.mu.Lock()
	if len(s.channels) >= remote.MaxTunnelChannels {
		s.mu.Unlock()
		return nil, fmt.Errorf("the session keeps at most %d connections open", remote.MaxTunnelChannels)
	}
	var id uint16
	for {
		s.next++
		if s.next == 0 {
			s.next = 1
		}
		if _, taken := s.channels[s.next]; !taken {
			id = s.next
			break
		}
	}
	c := newChannel(s, id)
	s.channels[id] = c
	s.mu.Unlock()
	if err := s.sendJSON(ctx, remote.FrameTunnelOpen, map[string]int{"channel": int(id)}); err != nil {
		s.remove(id)
		return nil, err
	}
	ctx, cancel := context.WithTimeout(ctx, openWait)
	defer cancel()
	select {
	case refusal := <-c.openResult:
		if refusal != "" {
			s.remove(id)
			return nil, errors.New(refusal)
		}
		return c, nil
	case <-s.ended:
		return nil, errors.New("the session ended")
	case <-ctx.Done():
		s.remove(id)
		_ = s.sendJSON(context.Background(), remote.FrameTunnelClose, map[string]int{"channel": int(id)})
		return nil, errors.New("the endpoint did not connect to the web interface in time")
	}
}

// deliver queues bytes for a connection. Only when the connections of the session together left maxQueued unread does it wait for them, and
// then no longer than it takes to close the ones that are stuck.
func (s *Session) deliver(ctx context.Context, id uint16, data []byte) {
	for {
		s.mu.Lock()
		c := s.channels[id]
		if c == nil {
			s.mu.Unlock()
			return
		}
		if s.queued+len(data) <= s.maxQueued {
			if len(c.queue) == 0 {
				c.waitingSince = time.Now()
				s.waiting[c] = struct{}{}
			}
			c.queue = append(c.queue, data)
			c.size += len(data)
			s.queued += len(data)
			s.mu.Unlock()
			c.wake()
			return
		}
		wait := s.stuckAfter
		var stuck []*channel
		for other := range s.waiting {
			if left := s.stuckAfter - time.Since(other.waitingSince); left <= 0 {
				stuck = append(stuck, other)
			} else {
				wait = min(wait, left)
			}
		}
		for _, other := range stuck {
			other.err = errStuck
			s.discard(other)
			if s.channels[other.id] == other {
				delete(s.channels, other.id)
				go func() {
					_ = s.sendJSON(context.Background(), remote.FrameTunnelClose, map[string]int{"channel": int(other.id)})
				}()
			}
		}
		s.mu.Unlock()
		if len(stuck) > 0 {
			for _, other := range stuck {
				other.remoteClosed()
			}
			continue
		}
		timer := time.NewTimer(wait)
		select {
		case <-s.space:
		case <-timer.C:
		case <-s.ended:
			timer.Stop()
			return
		case <-ctx.Done():
			timer.Stop()
			return
		}
		timer.Stop()
	}
}

// discard drops what waits for a connection. s.mu is held.
func (s *Session) discard(c *channel) {
	s.queued -= c.size
	c.queue, c.size = nil, 0
	delete(s.waiting, c)
	s.freed()
}

func (s *Session) freed() {
	select {
	case s.space <- struct{}{}:
	default:
	}
}

func (s *Session) channel(id uint16) *channel {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.channels[id]
}

func (s *Session) remove(id uint16) *channel {
	s.mu.Lock()
	defer s.mu.Unlock()
	c := s.channels[id]
	delete(s.channels, id)
	return c
}

func (s *Session) closeChannels() {
	s.mu.Lock()
	channels := s.channels
	s.channels = map[uint16]*channel{}
	s.mu.Unlock()
	for _, c := range channels {
		c.remoteClosed()
	}
}

func endReason(body []byte) string {
	var end struct {
		Reason string `json:"reason"`
	}
	if json.Unmarshal(body, &end) == nil && end.Reason != "" {
		return end.Reason
	}
	return "The endpoint ended the session."
}

// channel is one tunnel connection as a net.Conn.
type channel struct {
	s          *Session
	id         uint16
	openResult chan string
	pending    []byte
	done       chan struct{}
	doneOnce   sync.Once
	readMu     sync.Mutex
	// arrived wakes the reader; what arrived is in queue.
	arrived chan struct{}
	// These are guarded by the mutex of the session. waitingSince is when the first bytes of the queue started to wait for a read.
	queue        [][]byte
	size         int
	waitingSince time.Time
	err          error
	// deadline handling is minimal: net/http sets none on a dialed connection it does not own a deadline for.
}

func newChannel(s *Session, id uint16) *channel {
	return &channel{s: s, id: id, openResult: make(chan string, 1), arrived: make(chan struct{}, 1), done: make(chan struct{})}
}

func (c *channel) opened(refusal string) {
	select {
	case c.openResult <- refusal:
	default:
	}
}

func (c *channel) wake() {
	select {
	case c.arrived <- struct{}{}:
	default:
	}
}

// take returns the next bytes that wait, or nil, and why the connection ended when it did not end by a close.
func (c *channel) take() ([]byte, error) {
	c.s.mu.Lock()
	defer c.s.mu.Unlock()
	if len(c.queue) == 0 {
		return nil, c.err
	}
	data := c.queue[0]
	c.queue[0] = nil
	c.queue = c.queue[1:]
	c.size -= len(data)
	c.s.queued -= len(data)
	c.waitingSince = time.Now()
	if len(c.queue) == 0 {
		c.queue = nil
		delete(c.s.waiting, c)
	}
	c.s.freed()
	return data, nil
}

func (c *channel) remoteClosed() { c.doneOnce.Do(func() { close(c.done) }) }

func (c *channel) Read(p []byte) (int, error) {
	c.readMu.Lock()
	defer c.readMu.Unlock()
	for len(c.pending) == 0 {
		// Looked at before the queue, so bytes that arrived before the close are read first.
		closed := false
		select {
		case <-c.done:
			closed = true
		default:
		}
		data, err := c.take()
		switch {
		case data != nil:
			c.pending = data
		case err != nil:
			return 0, err
		case closed:
			return 0, io.EOF
		default:
			select {
			case <-c.arrived:
			case <-c.done:
			}
		}
	}
	n := copy(p, c.pending)
	c.pending = c.pending[n:]
	return n, nil
}

func (c *channel) Write(p []byte) (int, error) {
	written := 0
	for len(p) > 0 {
		select {
		case <-c.done:
			return written, net.ErrClosed
		default:
		}
		n := min(len(p), maxChunk)
		frame := make([]byte, 3+n)
		frame[0] = remote.FrameTunnelData
		binary.BigEndian.PutUint16(frame[1:3], c.id)
		copy(frame[3:], p[:n])
		if err := c.s.sendFrame(context.Background(), frame); err != nil {
			return written, err
		}
		written += n
		p = p[n:]
	}
	return written, nil
}

func (c *channel) Close() error {
	if c.s.remove(c.id) == c {
		_ = c.s.sendJSON(context.Background(), remote.FrameTunnelClose, map[string]int{"channel": int(c.id)})
	}
	c.remoteClosed()
	c.s.mu.Lock()
	c.s.discard(c)
	c.s.mu.Unlock()
	return nil
}

func (c *channel) LocalAddr() net.Addr              { return tunnelAddr{} }
func (c *channel) RemoteAddr() net.Addr             { return tunnelAddr{} }
func (c *channel) SetDeadline(time.Time) error      { return nil }
func (c *channel) SetReadDeadline(time.Time) error  { return nil }
func (c *channel) SetWriteDeadline(time.Time) error { return nil }

type tunnelAddr struct{}

func (tunnelAddr) Network() string { return "fleeto-tunnel" }
func (tunnelAddr) String() string  { return "pveproxy" }
