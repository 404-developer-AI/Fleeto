package connect

import (
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/netip"
	"os"
	"strings"
	"testing"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/remote"
)

func noIPv6Error() error {
	probe, err := net.Listen("tcp", "192.0.2.1:0") // an address no PC has: the error of a PC without ::1
	if err == nil {
		_ = probe.Close()
	}
	return err
}

func TestAPortThatSomebodyElseHoldsOnIPv6IsNeverUsed(t *testing.T) {
	var taken []net.Listener
	defer func() {
		for _, l := range taken {
			_ = l.Close()
		}
	}()
	hold := func(times int) func(string, string) (net.Listener, error) {
		return func(network, address string) (net.Listener, error) {
			if strings.HasPrefix(address, "[::1]:") && times > 0 {
				times--
				// Another program was first on ::1 with this port.
				first, err := net.Listen(network, address)
				if err != nil {
					t.Skip("this PC has no IPv6")
				}
				taken = append(taken, first)
			}
			return net.Listen(network, address)
		}
	}
	listeners, port, err := listenLoopback(hold(3))
	if err != nil {
		t.Fatal(err)
	}
	taken = append(taken, listeners...)
	if len(listeners) != 2 || listeners[1].Addr().(*net.TCPAddr).Port != port {
		t.Fatalf("listeners = %v", listeners)
	}
	if _, _, err := listenLoopback(hold(1000)); err == nil || !strings.Contains(err.Error(), "free on both") {
		t.Fatalf("every port held: %v", err)
	}

	// A PC without IPv6 goes on with 127.0.0.1 alone.
	listeners, _, err = listenLoopback(func(network, address string) (net.Listener, error) {
		if strings.HasPrefix(address, "[::1]:") {
			return nil, noIPv6Error()
		}
		return net.Listen(network, address)
	})
	taken = append(taken, listeners...)
	if err != nil || len(listeners) != 1 {
		t.Fatalf("without IPv6: %v, %v", listeners, err)
	}
}

func do(t *testing.T, client *http.Client, address string, header map[string]string, host string) *http.Response {
	t.Helper()
	request, _ := http.NewRequest(http.MethodGet, address, nil)
	for name, value := range header {
		request.Header.Set(name, value)
	}
	if host != "" {
		request.Host = host
	}
	response, err := client.Do(request)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = response.Body.Close() })
	return response
}

func TestOnlyPagesOfThisSessionReachTheHost(t *testing.T) {
	h, err := start(t, agentv1.RemoteSessionKind_REMOTE_SESSION_KIND_PROXMOX_WEB, pveTunnel)
	if err != nil {
		t.Fatal(err)
	}
	proxy := serve(t, h, h.session.Hello.TunnelCertificate)
	client := browser(t)
	if code, _ := get(t, client, proxy.URL); code != http.StatusOK {
		t.Fatalf("open: %d", code)
	}
	own := strings.TrimSuffix(proxy.Base, "/")
	_, port, _ := strings.Cut(proxy.host, ":")
	for name, c := range map[string]struct {
		header map[string]string
		host   string
		want   int
	}{
		"own origin":                    {map[string]string{"Origin": own}, "", http.StatusOK},
		"a form without a referrer":     {map[string]string{"Origin": "null", "Sec-Fetch-Site": "same-origin"}, "", http.StatusOK},
		"a sandboxed page":              {map[string]string{"Origin": "null", "Sec-Fetch-Site": "cross-site"}, "", http.StatusForbidden},
		"another port of the same name": {map[string]string{"Origin": strings.Replace(own, ":"+port, ":1", 1)}, "", http.StatusForbidden},
		"another site":                  {map[string]string{"Origin": "https://attacker.example"}, "", http.StatusForbidden},
		"a service worker":              {map[string]string{"Service-Worker": "script"}, "", http.StatusForbidden},
		"the name of another session":   {nil, "pve-01-lab-0b6a4e2c-000000000000.localhost:" + port, http.StatusForbidden},
		"the name with another port":    {nil, strings.Replace(proxy.host, ":"+port, ":1", 1), http.StatusForbidden},
	} {
		if got := do(t, client, proxy.Base, c.header, c.host).StatusCode; got != c.want {
			t.Errorf("%s: %d, want %d", name, got, c.want)
		}
	}
	if do(t, client, proxy.Base+"worker", nil, "").Header.Get("Service-Worker-Allowed") != "" {
		t.Error("Service-Worker-Allowed reached the browser")
	}
}

func TestAnotherUserOfThePCGetsNothingAlsoWithTheOneTimeAddress(t *testing.T) {
	h, err := start(t, agentv1.RemoteSessionKind_REMOTE_SESSION_KIND_PROXMOX_WEB, pveTunnel)
	if err != nil {
		t.Fatal(err)
	}
	proxy := serve(t, h, h.session.Hello.TunnelCertificate, func(p *Proxy) {
		refuse := true
		p.peer = func(net.Conn) error {
			if refuse {
				refuse = false
				return errors.New("this address belongs to another user")
			}
			return nil
		}
	})
	if response := do(t, browser(t), proxy.URL, nil, ""); response.StatusCode != http.StatusForbidden || len(response.Cookies()) != 0 {
		t.Fatalf("another user: %d, cookies %v", response.StatusCode, response.Cookies())
	}
	// The one-time address was not used up by it.
	if code, _ := get(t, browser(t), proxy.URL); code != http.StatusOK {
		t.Fatalf("the technician: %d", code)
	}
}

func TestAfterTheSessionTheAddressRemovesTheSignInFromTheBrowser(t *testing.T) {
	h, err := start(t, agentv1.RemoteSessionKind_REMOTE_SESSION_KIND_PROXMOX_WEB, pveTunnel)
	if err != nil {
		t.Fatal(err)
	}
	proxy := serve(t, h, h.session.Hello.TunnelCertificate)
	client := browser(t)
	if code, _ := get(t, client, proxy.URL); code != http.StatusOK {
		t.Fatalf("open: %d", code)
	}
	base, _ := http.NewRequest(http.MethodGet, proxy.Base, nil)
	if len(client.Jar.Cookies(base.URL)) != 2 {
		t.Fatalf("cookies during the session: %v", client.Jar.Cookies(base.URL))
	}
	h.session.End("done")
	proxy.End()
	response := do(t, client, proxy.Base+"api2/json/version", nil, "")
	body, _ := io.ReadAll(response.Body)
	if response.StatusCode != http.StatusGone || !strings.Contains(string(body), "The session ended") ||
		!strings.Contains(response.Header.Get("Clear-Site-Data"), `"cookies"`) {
		t.Fatalf("after the session: %d %v", response.StatusCode, response.Header)
	}
	// Also in a browser that does not know Clear-Site-Data.
	if left := client.Jar.Cookies(base.URL); len(left) != 0 {
		t.Fatalf("cookies after the session: %v", left)
	}
}

// browserUI hands the address Fleeto Connect opens to the test.
type browserUI struct {
	fakeUI
	opened chan string
}

func (u *browserUI) OpenBrowser(address string) error { u.opened <- address; return nil }

func TestFleetoConnectStopsByItselfAWhileAfterTheSession(t *testing.T) {
	h, err := startUnread(t, agentv1.RemoteSessionKind_REMOTE_SESSION_KIND_PROXMOX_WEB, pveTunnel)
	if err != nil {
		t.Fatal(err)
	}
	ui := &browserUI{opened: make(chan string, 1)}
	app := &App{UI: ui, Logger: nilLogger(), EndedWait: 2 * time.Second}
	done := make(chan error, 1)
	go func() { done <- app.serve(context.Background(), h.session, h.token) }()
	address := <-ui.opened
	client := browser(t)
	if code, body := get(t, client, address); code != http.StatusOK || body != "pve ok" {
		t.Fatalf("during the session: %d %q", code, body)
	}
	h.relay.close()
	base := address[:strings.Index(address, gatePath)+1]
	for waited := time.Now(); ; time.Sleep(20 * time.Millisecond) {
		code, _ := get(t, client, base)
		if code == http.StatusGone {
			break
		}
		if time.Since(waited) > 1500*time.Millisecond {
			t.Fatalf("after the session: %d", code)
		}
	}
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(10 * time.Second):
		t.Fatal("Fleeto Connect goes on after the session")
	}
	if response, err := client.Get(base); err == nil {
		_ = response.Body.Close()
		t.Fatal("the address still answers")
	}
}

func TestEverySessionHasANameOfItsOwn(t *testing.T) {
	first, second := HostLabel("PVE-01", endpointID, "proxmox"), HostLabel("PVE-01", endpointID, "proxmox")
	if first == second {
		t.Fatalf("two sessions share the name %s", first)
	}
	if long := HostLabel(strings.Repeat("a", 200), endpointID, "proxmox"); len(long) > 63 {
		t.Fatalf("%s is longer than a DNS label", long)
	}
}

func TestTheUserOfASocketIsReadFromTheKernelTable(t *testing.T) {
	// The kernel prints words in the byte order of the machine.
	word := func(a, b, c, d byte) string {
		return fmt.Sprintf("%08X", binary.NativeEndian.Uint32([]byte{a, b, c, d}))
	}
	zero := word(0, 0, 0, 0)
	v4 := word(127, 0, 0, 1)
	mapped, v6 := zero+zero+word(0, 0, 0xff, 0xff)+v4, zero+zero+zero+word(0, 0, 0, 1)
	const rest = " 00000000:00000000 00:00000000 00000000 "
	table := "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
		"   0: " + v4 + ":1F90 00000000:0000 0A" + rest + " 1000        0 1 1\n" +
		"   1: " + v4 + ":1F90 " + v4 + ":C001 01" + rest + " 1000        0 2 1\n" + // the server side of the same connection
		"   2: " + v4 + ":C001 " + v4 + ":1F90 01" + rest + " 1001        0 3 1\n" +
		"   3: " + mapped + ":C002 " + mapped + ":1F90 01" + rest + " 1002        0 4 1\n" +
		"   4: " + v6 + ":C003 " + v6 + ":1F90 01" + rest + " 1003        0 5 1\n" +
		"   5: " + v4 + ":C004 " + v4 + ":1F90 06" + rest + " 1000        0 6 1\n" // closed already
	for from, want := range map[string]int{"127.0.0.1:49153": 1001, "127.0.0.1:49154": 1002, "[::1]:49155": 1003, "127.0.0.1:49156": -1, "127.0.0.1:49157": -1} {
		client := netip.MustParseAddrPort(from)
		server := netip.AddrPortFrom(client.Addr(), 8080)
		uid, found, err := socketUser(strings.NewReader(table), client, server)
		if err != nil || found != (want >= 0) || (found && uid != want) {
			t.Errorf("%s: uid %d, found %v, %v; want %d", from, uid, found, err, want)
		}
	}
}

// feeder is a transport that hands a session the frames a test queued, and drops what the session sends.
type feeder struct {
	frames chan []byte
	closed chan struct{}
}

func (f *feeder) ReadText(ctx context.Context) ([]byte, []byte, error) {
	select {
	case frame := <-f.frames:
		return nil, frame, nil
	case <-f.closed:
		return nil, nil, io.EOF
	case <-ctx.Done():
		return nil, nil, ctx.Err()
	}
}
func (f *feeder) WriteText(context.Context, []byte) error { return nil }
func (f *feeder) Write(context.Context, []byte) error     { return nil }
func (f *feeder) Close(string) error                      { return nil }

func fedSession(t *testing.T) (*Session, func(...byte), func(id uint16, size int)) {
	t.Helper()
	f := &feeder{frames: make(chan []byte), closed: make(chan struct{})}
	t.Cleanup(func() { close(f.closed) })
	endpoint, _ := remote.NewCipher([32]byte{1})
	receive, _ := remote.NewCipher([32]byte{1})
	send, _ := remote.NewCipher([32]byte{2})
	s := newSession(f, send, receive)
	frame := func(plain ...byte) {
		t.Helper()
		sealed, err := endpoint.Seal(plain)
		if err != nil {
			t.Fatal(err)
		}
		select {
		case f.frames <- sealed:
		case <-time.After(10 * time.Second):
			t.Fatal("the session stopped reading")
		}
	}
	return s, frame, func(id uint16, size int) {
		t.Helper()
		frame(append([]byte{remote.FrameTunnelData, byte(id >> 8), byte(id)}, make([]byte, size)...)...)
	}
}

func TestAConnectionNobodyReadsHoldsUpNeitherTheOthersNorTheEnd(t *testing.T) {
	s, frame, data := fedSession(t)
	s.maxQueued, s.stuckAfter = 200*maxChunk, time.Hour
	unread, read := newChannel(s, 1), newChannel(s, 2)
	s.channels[1], s.channels[2] = unread, read
	done := make(chan string, 1)
	go func() { done <- s.Run(context.Background()) }()
	for range 150 {
		data(1, maxChunk)
	}
	data(2, 5)
	buffer := make([]byte, 16)
	if n, err := read.Read(buffer); n != 5 || err != nil {
		t.Fatalf("the other connection: %d, %v", n, err)
	}
	frame(append([]byte{remote.FrameEnd}, `{"reason":"Ended in Fleeto."}`...)...)
	select {
	case reason := <-done:
		if reason != "Ended in Fleeto." {
			t.Fatalf("reason = %q", reason)
		}
	case <-time.After(10 * time.Second):
		t.Fatal("the end of the session was not seen")
	}
}

func TestAStuckConnectionIsClosedOnceTheSessionWaitsForIt(t *testing.T) {
	for _, closedByEndpoint := range []bool{false, true} {
		s, frame, data := fedSession(t)
		s.maxQueued, s.stuckAfter = 4*maxChunk, 200*time.Millisecond
		stuck, read := newChannel(s, 1), newChannel(s, 2)
		s.channels[1], s.channels[2] = stuck, read
		go s.Run(context.Background())
		for range 4 {
			data(1, maxChunk)
		}
		if closedByEndpoint {
			frame(append([]byte{remote.FrameTunnelClose}, `{"channel":1}`...)...)
		}
		data(2, maxChunk)
		if n, err := io.ReadFull(read, make([]byte, maxChunk)); err != nil {
			t.Fatalf("the other connection: %d, %v", n, err)
		}
		if _, err := stuck.Read(make([]byte, 1)); !errors.Is(err, errStuck) {
			t.Errorf("closed by the endpoint %v: err = %v", closedByEndpoint, err)
		}
		if s.channel(1) != nil || s.queued != 0 || len(s.waiting) != 0 {
			t.Errorf("closed by the endpoint %v: queued %d, waiting %d", closedByEndpoint, s.queued, len(s.waiting))
		}
	}
}

func TestAFrameLargerThanTheAgentSendsEndsTheSession(t *testing.T) {
	s, _, data := fedSession(t)
	s.channels[1] = newChannel(s, 1)
	done := make(chan string, 1)
	go func() { done <- s.Run(context.Background()) }()
	data(1, maxChunk+1)
	select {
	case reason := <-done:
		if !strings.Contains(reason, "more data at once") {
			t.Fatalf("reason = %q", reason)
		}
	case <-time.After(10 * time.Second):
		t.Fatal("the frame was accepted")
	}
}

func TestALargeAnswerArrivesWhole(t *testing.T) {
	h, err := start(t, agentv1.RemoteSessionKind_REMOTE_SESSION_KIND_PROXMOX_WEB, pveTunnel)
	if err != nil {
		t.Fatal(err)
	}
	proxy := serve(t, h, h.session.Hello.TunnelCertificate)
	client := browser(t)
	if code, _ := get(t, client, proxy.URL); code != http.StatusOK {
		t.Fatalf("open: %d", code)
	}
	if code, body := get(t, client, proxy.Base+"large"); code != http.StatusOK || body != strings.Repeat("fleeto", largeAnswer) {
		t.Fatalf("large answer: %d, %d bytes", code, len(body))
	}
}

func TestSettingsThatCannotBeReadOpenNothing(t *testing.T) {
	f := newFakeInstance(t)
	app := f.app(t, &fakeUI{answer: true})
	// A folder in the place of the file: neither missing nor readable.
	if err := os.Mkdir(app.instancesFile(), 0o700); err != nil {
		t.Fatal(err)
	}
	if ok, err := opened(t, f, app); ok || err == nil || !strings.Contains(err.Error(), "cannot read its settings") {
		t.Fatalf("opened %v, %v", ok, err)
	}
}
