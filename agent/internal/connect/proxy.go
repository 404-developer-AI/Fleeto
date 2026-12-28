package connect

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"crypto/tls"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/http"
	"net/http/httputil"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	// gatePath is the one-time address Fleeto Connect opens the browser at; it sets the cookie and redirects to the web interface.
	gatePath = "/.fleeto-connect/"
	// cookieName is the cookie that lets the browser in. Removed before a request reaches pveproxy.
	cookieName = "fleeto_connect"
	// upstreamHost is what pveproxy sees as Host and Origin: the connection arrives on its loopback address.
	upstreamHost = "127.0.0.1:8006"
	// synologyUpstreamHost is what DSM sees as Host and Origin: its default HTTPS port on its loopback address.
	synologyUpstreamHost = "127.0.0.1:5001"
)

// Target is the web interface one session shows: what the server behind the tunnel sees as Host and Origin, and its name for messages.
type Target struct {
	// Upstream is the address the agent connects the tunnel to, as the web interface sees it in Host, Origin and Referer.
	Upstream string
	// Product names the web interface in messages, e.g. "the Proxmox web interface".
	Product string
	// Label is the host name below localhost when the endpoint has no usable name.
	Label string
}

// TargetOf is the web interface of the kind the endpoint named in its Hello; false for a kind Fleeto Connect does not show. The address is
// fixed here as in the agent, never taken from the endpoint or the server.
func TargetOf(kind string) (Target, bool) {
	switch kind {
	case "proxmox_web":
		return Target{Upstream: upstreamHost, Product: "the Proxmox web interface", Label: "proxmox"}, true
	case "synology_web":
		return Target{Upstream: synologyUpstreamHost, Product: "the Synology web interface", Label: "synology"}, true
	default:
		return Target{}, false
	}
}

// Dialer opens one raw connection to pveproxy through the session.
type Dialer func(ctx context.Context) (net.Conn, error)

// Proxy serves the web interface of the host to the browser on a loopback address.
type Proxy struct {
	// URL is where the browser opens the web interface the first time; it works once.
	URL string
	// Base is the address of the web interface without the one-time part, for messages.
	Base string

	server    *http.Server
	listeners []net.Listener
	// host is the one Host the browser may name: the name of this session and the port.
	host     string
	gate     string
	cookie   string
	gateMu   sync.Mutex
	gateUsed bool
	ended    atomic.Bool
	product  string
	plainWS  bool
	// peer says why a connection is refused for the user of the PC it comes from (checkPeer); replaced in tests.
	peer   func(net.Conn) error
	logger *slog.Logger
}

// peerKey is the context key of the check of the connection a request came in on.
type peerKey struct{}

// NewProxy listens on 127.0.0.1 and [::1] with a port the system chooses, under a host name of this session below localhost (the browser
// resolves *.localhost to loopback, treats it as a secure context and keeps the cookies of every host name apart), and forwards to pveproxy
// over TLS that accepts only the certificate with the given SHA-256.
func NewProxy(dial Dialer, certificate, hostLabel string, target Target, logger *slog.Logger) (*Proxy, error) {
	if logger == nil {
		logger = slog.New(slog.DiscardHandler)
	}
	pin, err := hex.DecodeString(certificate)
	if err != nil || len(pin) != sha256.Size {
		return nil, errors.New("the endpoint reported no valid certificate of " + target.Product)
	}
	listeners, port, err := listenLoopback(net.Listen)
	if err != nil {
		return nil, err
	}
	p := &Proxy{listeners: listeners, host: fmt.Sprintf("%s.localhost:%d", hostLabel, port), gate: randomToken(), cookie: randomToken(),
		product: target.Product, plainWS: target.Upstream == upstreamHost, peer: checkPeer, logger: logger}
	upstream := target.Upstream
	p.Base = "http://" + p.host + "/"
	p.URL = p.Base + strings.TrimPrefix(gatePath, "/") + p.gate

	transport := &http.Transport{
		Proxy: nil,
		DialTLSContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
			raw, err := dial(ctx)
			if err != nil {
				return nil, err
			}
			conn := tls.Client(raw, &tls.Config{
				MinVersion: tls.VersionTLS12,
				// pveproxy and DSM usually serve a certificate of their own CA or a self-signed one; it is accepted by its exact hash, which
				// the agent read from the web interface on the endpoint itself, and nothing else.
				InsecureSkipVerify: true, //nolint:gosec // verified by VerifyConnection below
				VerifyConnection: func(state tls.ConnectionState) error {
					if len(state.PeerCertificates) == 0 {
						return errors.New("the web interface presented no certificate")
					}
					sum := sha256.Sum256(state.PeerCertificates[0].Raw)
					if subtle.ConstantTimeCompare(sum[:], pin) != 1 {
						return errors.New("the web interface presented another certificate than the endpoint reported")
					}
					return nil
				},
				NextProtos: []string{"http/1.1"},
			})
			if err := conn.HandshakeContext(ctx); err != nil {
				_ = raw.Close()
				return nil, err
			}
			return conn, nil
		},
		ForceAttemptHTTP2:     false,
		TLSNextProto:          map[string]func(string, *tls.Conn) http.RoundTripper{},
		MaxIdleConnsPerHost:   8,
		IdleConnTimeout:       90 * time.Second,
		ResponseHeaderTimeout: 5 * time.Minute,
	}
	reverse := &httputil.ReverseProxy{
		Rewrite: func(r *httputil.ProxyRequest) {
			r.Out.URL.Scheme = "https"
			r.Out.URL.Host = upstream
			r.Out.Host = upstream
			removeCookie(r.Out)
			if r.Out.Header.Get("Origin") != "" {
				r.Out.Header.Set("Origin", "https://"+upstream)
			}
			if referer := r.Out.Header.Get("Referer"); referer != "" {
				if i := strings.Index(referer, "://"); i >= 0 {
					rest := referer[i+3:]
					if j := strings.IndexByte(rest, '/'); j >= 0 {
						r.Out.Header.Set("Referer", "https://"+upstream+rest[j:])
					}
				}
			}
			r.Out.Header.Del("X-Forwarded-For")
		},
		ModifyResponse: func(r *http.Response) error {
			// A service worker would go on answering for this address after the session (see guard).
			r.Header.Del("Service-Worker-Allowed")
			return nil
		},
		Transport:     transport,
		FlushInterval: -1,
		ErrorHandler: func(w http.ResponseWriter, r *http.Request, err error) {
			p.logger.Warn("a request to the web interface failed", "error", err)
			http.Error(w, "Fleeto Connect could not reach "+target.Product+": "+err.Error(), http.StatusBadGateway)
		},
	}
	p.server = &http.Server{Handler: p.guard(reverse), ReadHeaderTimeout: 30 * time.Second,
		ConnContext: func(ctx context.Context, conn net.Conn) context.Context {
			// Checked once per connection, at its first request.
			return context.WithValue(ctx, peerKey{}, sync.OnceValue(func() error { return p.peer(conn) }))
		}}
	return p, nil
}

// Serve serves until Close.
func (p *Proxy) Serve() error {
	errs := make(chan error, len(p.listeners))
	for _, listener := range p.listeners {
		go func() { errs <- p.server.Serve(listener) }()
	}
	err := <-errs
	if errors.Is(err, http.ErrServerClosed) {
		return nil
	}
	return err
}

// Close stops the local address and every connection through it.
func (p *Proxy) Close() error { return p.server.Close() }

// End keeps the local address after the session, but answers every request with a page that says so and removes the sign-in of the session
// from the browser. A tab that stays open would otherwise send its cookies to whoever gets the port next.
func (p *Proxy) End() { p.ended.Store(true) }

// guard lets in only the browser that opened the one-time address: other local users and programs get 403.
func (p *Proxy) guard(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		check, ok := r.Context().Value(peerKey{}).(func() error)
		if !ok {
			http.Error(w, "Forbidden", http.StatusForbidden)
			return
		}
		if err := check(); err != nil {
			p.logger.Warn("a connection to the local address was refused", "error", err)
			http.Error(w, "Refused: "+err.Error()+".", http.StatusForbidden)
			return
		}
		if !strings.EqualFold(r.Host, p.host) {
			// A name that is not that of this session (DNS rebinding, an address of an earlier session) never reaches the host.
			http.Error(w, "Forbidden", http.StatusForbidden)
			return
		}
		if p.ended.Load() {
			sessionEnded(w, r, p.product)
			return
		}
		if !p.ownOrigin(r) {
			http.Error(w, "This request came from another page than "+p.product+" and was refused.", http.StatusForbidden)
			return
		}
		if r.Header.Get("Service-Worker") != "" {
			// A service worker stays in the browser after the session and could answer for this address.
			http.Error(w, "Fleeto Connect does not allow service workers on this address.", http.StatusForbidden)
			return
		}
		if strings.HasPrefix(r.URL.Path, gatePath) {
			p.open(w, r)
			return
		}
		cookie, err := r.Cookie(cookieName)
		if err != nil || subtle.ConstantTimeCompare([]byte(cookie.Value), []byte(p.cookie)) != 1 {
			http.Error(w, "This address belongs to a Fleeto Connect session of another browser. Open "+p.product+" from Fleeto.",
				http.StatusForbidden)
			return
		}
		if p.plainWS && consoleWithoutEncrypt(r) {
			// The noVNC console of Proxmox always opens wss://, which the browser cannot reach on this plain HTTP address, so every VM,
			// container and host console failed with code 1006 (found on the test VPS, 2026-11-04). noVNC takes encrypt=0 from the address
			// and then opens ws:// here. Nothing is weakened: the leg to pveproxy is the TLS of Fleeto Connect, the browser leg stays on
			// loopback. The xterm.js consoles already follow the protocol of the page.
			q := r.URL.Query()
			q.Set("encrypt", "0")
			w.Header().Set("Cache-Control", "no-store")
			http.Redirect(w, r, r.URL.Path+"?"+q.Encode(), http.StatusFound)
			return
		}
		next.ServeHTTP(w, r)
	})
}

// consoleWithoutEncrypt is a request for the noVNC console page of Proxmox (/?console=...&novnc=1) that does not say encrypt yet.
func consoleWithoutEncrypt(r *http.Request) bool {
	if r.Method != http.MethodGet || r.URL.Path != "/" {
		return false
	}
	q := r.URL.Query()
	return q.Get("novnc") == "1" && q.Has("console") && !q.Has("encrypt")
}

// ownOrigin reports whether a request that names its origin comes from a page of this address. Cookies do not depend on the port, so a page
// of another local program could otherwise use the one of the browser. A form of a page that sends no referrer names "null"; the browser says
// apart from that whether it is of the same origin.
func (p *Proxy) ownOrigin(r *http.Request) bool {
	origins := r.Header.Values("Origin")
	if len(origins) == 0 {
		return true
	}
	if len(origins) > 1 {
		return false
	}
	return strings.EqualFold(origins[0], "http://"+p.host) || (origins[0] == "null" && r.Header.Get("Sec-Fetch-Site") == "same-origin")
}

// sessionEnded answers a request after the session: a short page, and the browser removes what it kept for this address. The cookies are
// also expired one by one, for a browser that does not know Clear-Site-Data.
func sessionEnded(w http.ResponseWriter, r *http.Request, product string) {
	for _, c := range r.Cookies() {
		// Secure, because the web interfaces set their cookies so and only such an answer replaces those.
		http.SetCookie(w, &http.Cookie{Name: c.Name, Path: "/", MaxAge: -1, Secure: c.Name != cookieName, HttpOnly: true, SameSite: http.SameSiteStrictMode})
	}
	header := w.Header()
	header.Set("Clear-Site-Data", `"cache", "cookies", "storage"`)
	header.Set("Cache-Control", "no-store")
	header.Set("Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'")
	header.Set("Content-Type", "text/html; charset=utf-8")
	w.WriteHeader(http.StatusGone)
	_, _ = io.WriteString(w, "<!DOCTYPE html><html lang=\"en\"><head><title>Session ended - Fleeto Connect</title></head><body><h1>The session ended</h1>"+
		"<p>Close this tab. Open "+product+" from Fleeto again to go on; do not sign in on this address.</p></body></html>")
}

func (p *Proxy) open(w http.ResponseWriter, r *http.Request) {
	given := strings.TrimPrefix(r.URL.Path, gatePath)
	p.gateMu.Lock()
	ok := !p.gateUsed && subtle.ConstantTimeCompare([]byte(given), []byte(p.gate)) == 1
	if ok {
		p.gateUsed = true
	}
	p.gateMu.Unlock()
	if !ok {
		http.Error(w, "This link of Fleeto Connect was used before. Open "+p.product+" from Fleeto again.", http.StatusForbidden)
		return
	}
	http.SetCookie(w, &http.Cookie{Name: cookieName, Value: p.cookie, Path: "/", HttpOnly: true, SameSite: http.SameSiteStrictMode})
	w.Header().Set("Cache-Control", "no-store")
	http.Redirect(w, r, "/", http.StatusSeeOther)
}

func removeCookie(r *http.Request) {
	cookies := r.Cookies()
	r.Header.Del("Cookie")
	for _, c := range cookies {
		if c.Name != cookieName {
			r.AddCookie(c)
		}
	}
}

func randomToken() string {
	b := make([]byte, 32)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	return base64.RawURLEncoding.EncodeToString(b)
}

// HostLabel is the host name of one session below localhost: the name of the endpoint made safe, a part of its id, and a random part. The
// browser keeps cookies per name and not per port, so with a name of its own a session never shares its sign-in with another endpoint, nor
// with a tab that was left open from an earlier session. fallback is the name used when the endpoint has no usable one.
func HostLabel(hostname, endpointID, fallback string) string {
	var b strings.Builder
	for _, r := range strings.ToLower(hostname) {
		switch {
		case r >= 'a' && r <= 'z', r >= '0' && r <= '9':
			b.WriteRune(r)
		case r == '-' || r == '.' || r == '_':
			b.WriteByte('-')
		}
		if b.Len() >= 40 {
			break
		}
	}
	label := strings.Trim(b.String(), "-")
	if label == "" {
		label = fallback
	}
	id := strings.ToLower(strings.ReplaceAll(endpointID, "-", ""))
	if len(id) > 8 {
		id = id[:8]
	}
	session := make([]byte, 6)
	if _, err := rand.Read(session); err != nil {
		panic(err)
	}
	return label + "-" + id + "-" + hex.EncodeToString(session)
}
