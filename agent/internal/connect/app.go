package connect

import (
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"slices"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/remote"
)

const (
	// questionWait is how long the technician can take over the question about a session: the token opens the relay for 60 seconds.
	questionWait = 50 * time.Second
	// endedWait is how long the local address says that the session ended before Fleeto Connect stops (Proxy.End).
	endedWait = 5 * time.Minute
)

// UI is what Fleeto Connect shows: one question, errors, and the browser. A Windows message box or zenity on Ubuntu.
type UI interface {
	Confirm(title, message string) bool
	Error(title, message string)
	OpenBrowser(url string) error
}

// ErrDeclined is returned when the technician did not allow an instance or a session.
var ErrDeclined = errors.New("the technician did not allow it")

// App opens the web interface of an endpoint (Proxmox VE or Synology DSM) for one link.
type App struct {
	Version  string
	Platform string
	UI       UI
	// ConfigDir holds the instances the technician allowed, with what is pinned of each.
	ConfigDir string
	HTTP      *http.Client
	Logger    *slog.Logger
	// EndedWait replaces endedWait in tests.
	EndedWait time.Duration
}

// Open runs one session: from the link to the end of the session. Every failure is shown to the technician with its cause.
func (a *App) Open(ctx context.Context, raw string) error {
	err := a.open(ctx, raw)
	if err != nil && !errors.Is(err, ErrDeclined) {
		a.Logger.Warn("the web interface could not be opened", "error", err)
		a.UI.Error("Fleeto Connect", "The web interface could not be opened.\n\n"+err.Error())
	}
	return err
}

func (a *App) open(ctx context.Context, raw string) error {
	link, err := ParseLink(raw)
	if err != nil {
		return err
	}
	// Any web page can open a fleeto-connect: link; only an instance the technician allowed may take Fleeto Connect anywhere.
	known, err := a.readInstances()
	if err != nil {
		return err
	}
	if !slices.Contains(known.Allowed, link.Instance) {
		if !a.UI.Confirm("Fleeto Connect", fmt.Sprintf("%s wants to open the web interface of an endpoint (a Proxmox VE host or a Synology NAS) through Fleeto Connect.\n\n"+
			"Allow Fleeto Connect to connect to %s? Allow only the Fleeto instance of your organisation.", link.Instance, link.Instance)) {
			return ErrDeclined
		}
		if err := a.allow(link.Instance); err != nil {
			a.Logger.Warn("could not remember the allowed instance", "error", err)
		}
	}

	a.Logger.Info("claiming a session", "instance", link.Instance, "participant", link.ClaimID)
	ticket, private, err := Claim(ctx, a.HTTP, link, a.Version, a.Platform)
	if err != nil {
		return err
	}
	claimed := time.Now()
	token, err := verify(link, ticket, private.PublicKey().Bytes(), known.Pinned[link.Instance])
	if err != nil {
		return err
	}
	if err := a.confirm(link, ticket, token, known.Pinned[link.Instance]); err != nil {
		return err
	}
	if time.Since(claimed) > questionWait {
		return errors.New("the question was answered too late for this session. Fleeto Connect remembers the answer: open the web interface from Fleeto again")
	}
	transport, err := DialRelay(ctx, a.HTTP, link, ticket)
	if err != nil {
		return err
	}
	session, err := Open(ctx, transport, ticket, token, private)
	if err != nil {
		_ = transport.Close("handshake failed")
		return err
	}
	return a.serve(ctx, session, token)
}

// serve shows the web interface of an open session in the browser until the session ends, and for a while says that it ended.
func (a *App) serve(ctx context.Context, session *Session, token *remote.ConnectToken) error {
	target, _ := TargetOf(session.Hello.Kind)
	proxy, err := NewProxy(session.Dial, session.Hello.TunnelCertificate, HostLabel(token.GetEndpointHostname(), token.GetEndpointId(), target.Label), target, a.Logger)
	if err != nil {
		session.End("Fleeto Connect could not open a local address.")
		return err
	}
	go func() {
		if err := proxy.Serve(); err != nil {
			a.Logger.Warn("the local address stopped", "error", err)
		}
	}()
	runCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	ended := make(chan string, 1)
	go func() { ended <- session.Run(runCtx) }()
	a.Logger.Info("session started", "endpoint", token.GetEndpointHostname(), "address", proxy.Base)
	if err := a.UI.OpenBrowser(proxy.URL); err != nil {
		a.Logger.Warn("could not open the browser", "error", err)
	}

	var reason string
	select {
	case reason = <-ended:
	case <-ctx.Done():
		session.End("Fleeto Connect was stopped on the technician's PC.")
		reason = "stopped"
	}
	a.Logger.Info("session ended", "endpoint", token.GetEndpointHostname(), "reason", reason)
	// A tab that is still open goes on asking this address. It is told that the session ended and its sign-in is removed from the browser,
	// before the port can become somebody else's.
	proxy.End()
	wait := a.EndedWait
	if wait == 0 {
		wait = endedWait
	}
	select {
	case <-time.After(wait):
	case <-ctx.Done():
	}
	_ = proxy.Close()
	return nil
}

// confirm asks about a session of an instance nothing is pinned of yet, or of another user than the last one, and remembers the answer yes.
func (a *App) confirm(link Link, ticket *Ticket, token *remote.ConnectToken, known pinned) error {
	key, _ := base64.StdEncoding.DecodeString(ticket.SigningKey)
	text := question(link, token, known, key)
	if text == "" {
		return nil
	}
	if !a.UI.Confirm("Fleeto Connect", text) {
		return ErrDeclined
	}
	if err := a.pin(link.Instance, pinned{InstanceID: token.GetInstanceId(), SigningKey: ticket.SigningKey, UserID: token.GetTechnicianId(),
		UserName: token.GetTechnicianName()}); err != nil {
		a.Logger.Warn("could not remember the signing key and the user of the instance", "error", err)
	}
	return nil
}

// NewHTTPClient is the client for the claim and the relay: the system's trust store, the proxy of the environment, and timeouts.
func NewHTTPClient() *http.Client {
	transport := http.DefaultTransport.(*http.Transport).Clone()
	transport.TLSHandshakeTimeout = 20 * time.Second
	transport.ResponseHeaderTimeout = claimWait
	return &http.Client{Transport: transport}
}
