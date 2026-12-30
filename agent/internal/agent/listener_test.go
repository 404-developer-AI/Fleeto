package agent

import (
	"context"
	"encoding/binary"
	"encoding/hex"
	"fmt"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// socketRow is one line of /proc/net/tcp or tcp6 as the kernel of this machine writes it.
func socketRow(t *testing.T, local, state string, uid int) string {
	t.Helper()
	at := netip.MustParseAddrPort(local)
	raw := at.Addr().AsSlice()
	for i := 0; i < len(raw); i += 4 {
		binary.BigEndian.PutUint32(raw[i:], binary.NativeEndian.Uint32(raw[i:]))
	}
	return fmt.Sprintf("   0: %s:%04X 00000000:0000 %s 00000000:00000000 00:00000000 00000000 %5d        0 12345 1 0000000000000000\n",
		strings.ToUpper(hex.EncodeToString(raw)), at.Port(), state, uid)
}

func TestTheWebInterfaceIsTrustedOnlyFromTheAccountOfItsService(t *testing.T) {
	const v4, v6 = "127.0.0.1:8006", "[::1]:8006"
	for _, test := range []struct {
		name, target string
		rows         func(t *testing.T) (string, string)
		want         string
	}{
		{"root on every address", v4, func(t *testing.T) (string, string) { return "", socketRow(t, "[::]:8006", "0A", 0) }, ""},
		{"root on loopback", v4, func(t *testing.T) (string, string) { return socketRow(t, v4, "0A", 0), "" }, ""},
		{"root on IPv6", v6, func(t *testing.T) (string, string) { return "", socketRow(t, v6, "0A", 0) }, ""},
		{"a user on loopback while the service has another address", v4, func(t *testing.T) (string, string) {
			return socketRow(t, "192.0.2.10:8006", "0A", 0) + socketRow(t, v4, "0A", 1000), ""
		}, "another account (user id 1000), not by pveproxy"},
		{"a user next to root", v4, func(t *testing.T) (string, string) {
			return socketRow(t, "0.0.0.0:8006", "0A", 0), socketRow(t, "[::ffff:127.0.0.1]:8006", "0A", 1000)
		}, "user id 1000"},
		{"only a connection", v4, func(t *testing.T) (string, string) { return socketRow(t, v4, "01", 0), "" }, "could not check"},
		{"another port", v4, func(t *testing.T) (string, string) { return socketRow(t, "127.0.0.1:8007", "0A", 0), "" }, "could not check"},
	} {
		t.Run(test.name, func(t *testing.T) {
			dir := t.TempDir()
			old := listenerTables
			defer func() { listenerTables = old }()
			listenerTables = []string{filepath.Join(dir, "tcp"), filepath.Join(dir, "tcp6")}
			tcp, tcp6 := test.rows(t)
			for i, rows := range []string{tcp, tcp6} {
				if err := os.WriteFile(listenerTables[i], []byte("  sl  local_address rem_address   st\n"+rows), 0o600); err != nil {
					t.Fatal(err)
				}
			}
			err := trustedListener("pveproxy")(netip.MustParseAddrPort(test.target))
			if test.want == "" && err != nil || test.want != "" && (err == nil || !strings.Contains(err.Error(), test.want)) {
				t.Fatalf("got %v, want %q", err, test.want)
			}
		})
	}
}

// Nothing is said to a program that is not trusted, and its certificate is not passed on.
func TestTheCertificateOfAnUntrustedListenerIsNotRead(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	dial := fixedDialer([]string{listener.Addr().String()}, "nothing answers")
	var asked netip.AddrPort
	got, err := targetCertificate(context.Background(), dial, "pveproxy", "8006", func(at netip.AddrPort) error {
		asked = at
		return fmt.Errorf("not the service")
	})
	if got != "" || err == nil || err.Error() != "not the service" || asked.String() != listener.Addr().String() {
		t.Fatalf("got %q, %v for %s", got, err, asked)
	}
}
