package agent

import (
	"net"
	"net/netip"
	"os"
	"strings"
	"testing"
)

// The table of the running kernel names the account of a real listener.
func TestTheKernelNamesTheAccountOfAListener(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	err = trustedListener("the service")(netip.MustParseAddrPort(listener.Addr().String()))
	if os.Getuid() == 0 && err != nil {
		t.Fatal(err)
	}
	if os.Getuid() != 0 && (err == nil || !strings.Contains(err.Error(), "another account")) {
		t.Fatalf("got %v", err)
	}
}
