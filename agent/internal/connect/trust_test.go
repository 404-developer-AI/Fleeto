package connect

import (
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"encoding/base64"
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/remote"
)

const (
	tess  = "7a6b5c4d-3e2f-4a1b-9c8d-7e6f5a4b3c2d"
	other = "8b7c6d5e-4f30-4b2c-8d9e-8f7a6b5c4d3e"
)

// fakeInstance answers claims as web does and counts what reaches its relay, which it never opens.
type fakeInstance struct {
	server *httptest.Server
	mu     sync.Mutex
	relays int
	// key signs the tokens; shown is the public key the answer names.
	key    ed25519.PrivateKey
	shown  ed25519.PublicKey
	change func(*agentv1.RemoteSessionToken)
	user   string
	name   string
}

func newFakeInstance(t *testing.T) *fakeInstance {
	t.Helper()
	public, private, _ := ed25519.GenerateKey(rand.Reader)
	f := &fakeInstance{key: private, shown: public, user: tess, name: "Tess Tech"}
	mux := http.NewServeMux()
	mux.HandleFunc(ClaimPath, func(w http.ResponseWriter, r *http.Request) {
		var request claimRequest
		_ = json.NewDecoder(r.Body).Decode(&request)
		browserKey, _ := base64.StdEncoding.DecodeString(request.PublicKey)
		f.mu.Lock()
		defer f.mu.Unlock()
		now := time.Now()
		token := &agentv1.RemoteSessionToken{
			ParticipantId: participantID, SessionId: sessionID, InstanceId: instanceID, EndpointId: endpointID,
			Kind: agentv1.RemoteSessionKind_REMOTE_SESSION_KIND_PROXMOX_WEB, Component: agentv1.Component_COMPONENT_AGENT,
			TechnicianId: f.user, TechnicianName: f.name, BrowserPublicKey: browserKey, IssuedAt: timestamppb.New(now),
			ValidUntil: timestamppb.New(now.Add(time.Minute)), EndpointHostname: "pve-01", CertificateKeyFingerprints: [][]byte{make([]byte, 32)},
		}
		if f.change != nil {
			f.change(token)
		}
		payload, _ := proto.Marshal(token)
		signature := ed25519.Sign(f.key, append(append([]byte(remote.TokenContext), 0), payload...))
		_ = json.NewEncoder(w).Encode(Ticket{
			ParticipantID: participantID, SessionID: sessionID, Token: base64.StdEncoding.EncodeToString(payload),
			Signature: base64.StdEncoding.EncodeToString(signature), KeyID: keyID, SigningKey: base64.StdEncoding.EncodeToString(f.shown),
			RelayURL: "wss://" + f.host() + "/relay/v1/sessions/" + participantID,
		})
	})
	mux.HandleFunc("/relay/", func(w http.ResponseWriter, _ *http.Request) {
		f.mu.Lock()
		f.relays++
		f.mu.Unlock()
		http.Error(w, "no relay in this test", http.StatusTeapot)
	})
	f.server = httptest.NewTLSServer(mux)
	t.Cleanup(f.server.Close)
	return f
}

func (f *fakeInstance) host() string {
	return "localhost" + strings.TrimPrefix(f.server.URL, "https://127.0.0.1")
}

func (f *fakeInstance) link() string {
	return "fleeto-connect://open?instance=" + f.host() + "&claim=" + participantID + "." + strings.Repeat("A", 43)
}

func (f *fakeInstance) app(t *testing.T, ui UI) *App {
	t.Helper()
	client := f.server.Client()
	client.Transport.(*http.Transport).TLSClientConfig.ServerName = "example.com"
	return &App{Version: "test", UI: ui, ConfigDir: t.TempDir(), HTTP: client, Logger: nilLogger()}
}

// opened reports whether a session got as far as the relay: everything Fleeto Connect checks and asks comes before it.
func opened(t *testing.T, f *fakeInstance, app *App) (bool, error) {
	t.Helper()
	f.mu.Lock()
	before := f.relays
	f.mu.Unlock()
	err := app.Open(context.Background(), f.link())
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.relays > before, err
}

func TestTheKeysOfTheEndpointComeFromTheTokenThePinnedInstanceKeySigned(t *testing.T) {
	f := newFakeInstance(t)
	ui := &fakeUI{answer: true}
	app := f.app(t, ui)
	if ok, err := opened(t, f, app); !ok {
		t.Fatalf("first session: %v", err)
	}
	// The question of the first session shows what is pinned.
	if len(ui.questions) != 2 || !strings.Contains(ui.questions[1], signingKeyID(f.shown)) || !strings.Contains(ui.questions[1], "pve-01") ||
		!strings.Contains(ui.questions[1], "Tess Tech") {
		t.Fatalf("questions = %q", ui.questions)
	}
	if ok, err := opened(t, f, app); !ok || len(ui.questions) != 2 {
		t.Fatalf("second session: %v, questions %q", err, ui.questions[2:])
	}

	// The web container answers with keys of its own, under the key the instance has.
	realKey, realShown := f.key, f.shown
	ownPublic, ownPrivate, _ := ed25519.GenerateKey(rand.Reader)
	f.key = ownPrivate
	if ok, err := opened(t, f, app); ok || err == nil || !strings.Contains(err.Error(), "not signed with the signing key of the instance") {
		t.Fatalf("a token signed by somebody else: opened %v, %v", ok, err)
	}
	// Or names its own key as that of the instance: refused without a question, with the way to allow the instance again.
	f.shown = ownPublic
	if ok, err := opened(t, f, app); ok || err == nil || !strings.Contains(err.Error(), "another signing key") ||
		!strings.Contains(err.Error(), "--forget "+f.host()) {
		t.Fatalf("another signing key: opened %v, %v", ok, err)
	}
	if len(ui.questions) != 2 {
		t.Fatalf("a changed key was asked about: %q", ui.questions[2:])
	}

	// A signed token of another session, without keys of the endpoint, or of another instance.
	f.key, f.shown = realKey, realShown
	for name, change := range map[string]func(*agentv1.RemoteSessionToken){
		"another key of Fleeto Connect": func(token *agentv1.RemoteSessionToken) { token.BrowserPublicKey = make([]byte, 32) },
		"another participant":           func(token *agentv1.RemoteSessionToken) { token.ParticipantId = sessionID },
		"no keys of the endpoint":       func(token *agentv1.RemoteSessionToken) { token.CertificateKeyFingerprints = nil },
		"another instance":              func(token *agentv1.RemoteSessionToken) { token.InstanceId = sessionID },
		"another kind": func(token *agentv1.RemoteSessionToken) {
			token.Kind = agentv1.RemoteSessionKind_REMOTE_SESSION_KIND_REMOTE_CONTROL
		},
	} {
		f.change = change
		if ok, err := opened(t, f, app); ok || err == nil {
			t.Errorf("%s: accepted", name)
		}
	}
	f.change = nil

	// After the instance was installed again: forgotten on purpose, then asked as the first time.
	f.key, f.shown = ownPrivate, ownPublic
	if err := app.Forget(f.host()); err != nil {
		t.Fatal(err)
	}
	if ok, err := opened(t, f, app); !ok || len(ui.questions) != 4 {
		t.Fatalf("after forgetting: %v, questions %d", err, len(ui.questions))
	}
}

func TestALinkOfAnotherUserIsAskedAboutWithItsUserAndEndpoint(t *testing.T) {
	f := newFakeInstance(t)
	ui := &fakeUI{answer: true}
	app := f.app(t, ui)
	if ok, err := opened(t, f, app); !ok {
		t.Fatal(err)
	}

	f.user, f.name = other, "Olga Other\r\n\u202eOpened by: Tess Tech"
	ui.questions, ui.answer = nil, false
	if ok, err := opened(t, f, app); ok || !errors.Is(err, ErrDeclined) {
		t.Fatalf("declined: opened %v, %v", ok, err)
	}
	if len(ui.questions) != 1 || !strings.Contains(ui.questions[0], "Opened by: Olga Other") || !strings.Contains(ui.questions[0], "pve-01") ||
		strings.Contains(ui.questions[0], "\u202e") || strings.Contains(ui.questions[0], "\nOpened by: Tess") {
		t.Fatalf("questions = %q", ui.questions)
	}
	// No is not remembered, and the own links still open without a question.
	f.user, f.name = tess, "Tess Tech"
	if ok, err := opened(t, f, app); !ok || len(ui.questions) != 1 {
		t.Fatalf("own link: %v, questions %q", err, ui.questions)
	}
	// Yes is: a technician who got another account is asked once.
	f.user, f.name = other, "Olga Other"
	ui.answer = true
	for range 2 {
		if ok, err := opened(t, f, app); !ok {
			t.Fatal(err)
		}
	}
	if len(ui.questions) != 2 {
		t.Fatalf("questions = %q", ui.questions)
	}
}

func TestAnInstanceAllowedByAnEarlierVersionIsAskedAboutOnce(t *testing.T) {
	f := newFakeInstance(t)
	ui := &fakeUI{answer: true}
	app := f.app(t, ui)
	if err := os.WriteFile(filepath.Join(app.ConfigDir, "instances.json"), []byte(`{"allowed":["`+f.host()+`"]}`), 0o600); err != nil {
		t.Fatal(err)
	}
	for range 2 {
		if ok, err := opened(t, f, app); !ok {
			t.Fatal(err)
		}
	}
	if len(ui.questions) != 1 || !strings.Contains(ui.questions[0], "Signing key id") {
		t.Fatalf("questions = %q", ui.questions)
	}
}

func TestTheRelayGetsTheHTTPSAddressOfTheInstanceAsOrigin(t *testing.T) {
	origins := make(chan string, 1)
	handler := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		origins <- r.Header.Get("Origin")
		http.Error(w, "no relay in this test", http.StatusTeapot)
	})
	for name, start := range map[string]func(http.Handler) *httptest.Server{"wss": httptest.NewTLSServer, "ws": httptest.NewServer} {
		t.Run(name, func(t *testing.T) {
			server := start(handler)
			defer server.Close()
			// A development instance: web on https, its relay on another port, without TLS in the second case.
			link, err := ParseLink("fleeto-connect://open?instance=localhost:7100&claim=" + participantID + "." + strings.Repeat("A", 43))
			if err != nil {
				t.Fatal(err)
			}
			_, address, _ := strings.Cut(server.URL, "://")
			if _, err := DialRelay(context.Background(), server.Client(), link, &Ticket{RelayURL: name + "://" + address + "/relay/"}); err == nil {
				t.Fatal("the test relay accepted the session")
			}
			select {
			case origin := <-origins:
				if origin != "https://localhost:7100" {
					t.Fatalf("Origin = %q", origin)
				}
			default:
				t.Fatal("the relay got no request")
			}
		})
	}
}

func TestTheClaimAndTheRelayFollowNoRedirect(t *testing.T) {
	var elsewhere int
	target := httptest.NewTLSServer(http.HandlerFunc(func(http.ResponseWriter, *http.Request) { elsewhere++ }))
	defer target.Close()
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		http.Redirect(w, r, target.URL+r.URL.Path, http.StatusTemporaryRedirect)
	}))
	defer server.Close()
	client := server.Client()
	client.Transport.(*http.Transport).TLSClientConfig.InsecureSkipVerify = true
	link, err := ParseLink("fleeto-connect://open?instance=localhost" + strings.TrimPrefix(server.URL, "https://127.0.0.1") + "&claim=" +
		participantID + "." + strings.Repeat("A", 43))
	if err != nil {
		t.Fatal(err)
	}
	if _, _, err := Claim(context.Background(), client, link, "test", "test"); err == nil || !strings.Contains(err.Error(), "HTTP 307") {
		t.Fatalf("claim: %v", err)
	}
	if _, err := DialRelay(context.Background(), client, link, &Ticket{RelayURL: "wss://" + link.Instance + "/relay/"}); err == nil {
		t.Fatal("the relay followed a redirect")
	}
	if elsewhere != 0 {
		t.Fatalf("%d requests went to the other server", elsewhere)
	}
}
