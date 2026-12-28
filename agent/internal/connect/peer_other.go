//go:build !linux

package connect

import "net"

// checkPeer accepts every local connection: other users of a Windows PC cannot read the command line of the browser, so the one-time address
// stays with the user, and the cookie it sets decides.
func checkPeer(net.Conn) error { return nil }
