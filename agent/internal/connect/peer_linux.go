//go:build linux

package connect

import (
	"errors"
	"fmt"
	"net"
	"net/netip"
	"os"
	"time"
)

// checkPeer refuses a connection to the local address that is not of the user who runs Fleeto Connect: another user of the PC can read the
// one-time address on the command line of the browser. The kernel says whose socket the other end is; when that cannot be read, the
// connection is refused.
func checkPeer(conn net.Conn) error {
	client, ok := conn.RemoteAddr().(*net.TCPAddr)
	server, ok2 := conn.LocalAddr().(*net.TCPAddr)
	if !ok || !ok2 {
		return errors.New("Fleeto Connect could not see which user of this PC opened this address")
	}
	local, remote := plain(client.AddrPort()), plain(server.AddrPort())
	var last error
	// The kernel can leave out a row while the table changes under the reader, so a socket that is not found is looked up again.
	for attempt := range 3 {
		if attempt > 0 {
			time.Sleep(10 * time.Millisecond)
		}
		for _, name := range []string{"/proc/net/tcp", "/proc/net/tcp6"} {
			file, err := os.Open(name)
			if err != nil {
				if !errors.Is(err, os.ErrNotExist) || name == "/proc/net/tcp" {
					last = err
				}
				continue
			}
			uid, found, err := socketUser(file, local, remote)
			_ = file.Close()
			if err != nil {
				last = err
				continue
			}
			if !found {
				continue
			}
			if uid != os.Getuid() {
				return errors.New("this address belongs to a Fleeto Connect session of another user of this PC")
			}
			return nil
		}
	}
	if last == nil {
		last = errors.New("the connection is not in /proc/net/tcp")
	}
	return fmt.Errorf("Fleeto Connect could not see which user of this PC opened this address, so it was refused (%w). Open the web interface from Fleeto again", last)
}

func plain(address netip.AddrPort) netip.AddrPort {
	return netip.AddrPortFrom(address.Addr().Unmap().WithZone(""), address.Port())
}
