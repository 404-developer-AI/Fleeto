package connect

import (
	"fmt"
	"net"
)

// listenAttempts is how many ports are tried before Fleeto Connect gives up.
const listenAttempts = 20

// listenLoopback listens on 127.0.0.1 and [::1] on one port. A browser may try ::1 first for a name below localhost, so a port that somebody
// else holds there is never used: they would get the one-time address. Only a PC without IPv6 goes on with 127.0.0.1 alone.
func listenLoopback(listen func(network, address string) (net.Listener, error)) ([]net.Listener, int, error) {
	var last error
	for range listenAttempts {
		v4, err := listen("tcp", "127.0.0.1:0")
		if err != nil {
			return nil, 0, fmt.Errorf("Fleeto Connect could not open a local address: %w", err)
		}
		port := v4.Addr().(*net.TCPAddr).Port
		v6, err := listen("tcp", fmt.Sprintf("[::1]:%d", port))
		if err == nil {
			return []net.Listener{v4, v6}, port, nil
		}
		if noIPv6(err) {
			return []net.Listener{v4}, port, nil
		}
		_ = v4.Close()
		last = err
	}
	return nil, 0, fmt.Errorf("Fleeto Connect found no local port that is free on both 127.0.0.1 and ::1, so nothing was opened; "+
		"another program or user of this PC may hold them. Restart the PC and open the web interface again: %w", last)
}
