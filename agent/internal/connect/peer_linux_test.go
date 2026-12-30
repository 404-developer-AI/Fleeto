//go:build linux

package connect

import (
	"net"
	"testing"
)

func TestAConnectionOfTheOwnUserIsAccepted(t *testing.T) {
	for _, address := range []string{"127.0.0.1:0", "[::1]:0"} {
		listener, err := net.Listen("tcp", address)
		if err != nil {
			t.Logf("%s: %v", address, err)
			continue
		}
		defer listener.Close()
		client, err := net.Dial("tcp", listener.Addr().String())
		if err != nil {
			t.Fatal(err)
		}
		server, err := listener.Accept()
		if err != nil {
			t.Fatal(err)
		}
		defer server.Close()
		if err := checkPeer(server); err != nil {
			t.Errorf("%s: %v", address, err)
		}
		// Whose connection it was cannot be said once the other end is gone: refused.
		_ = client.Close()
		if checkPeer(server) == nil {
			t.Errorf("%s: a closed connection was accepted", address)
		}
	}
}
