package connect

import (
	"bufio"
	"encoding/binary"
	"encoding/hex"
	"io"
	"net/netip"
	"strconv"
	"strings"
)

// tcpEstablished is the state of an open connection in /proc/net/tcp.
const tcpEstablished = "01"

// socketUser finds the user id of the open socket with these two ends in a table of /proc/net/tcp or /proc/net/tcp6. An address of IPv4 in
// the table of IPv6 (::ffff:127.0.0.1, a browser with one kind of socket for both) counts as the IPv4 address.
func socketUser(table io.Reader, local, remote netip.AddrPort) (uid int, found bool, err error) {
	scanner := bufio.NewScanner(table)
	for scanner.Scan() {
		fields := strings.Fields(scanner.Text())
		if len(fields) < 8 || fields[3] != tcpEstablished {
			continue
		}
		if l, ok := procAddress(fields[1]); !ok || l != local {
			continue
		}
		if r, ok := procAddress(fields[2]); !ok || r != remote {
			continue
		}
		uid, err := strconv.Atoi(fields[7])
		return uid, err == nil, err
	}
	return 0, false, scanner.Err()
}

// procAddress reads "0100007F:1F90": the address in words of 32 bits in the byte order of the machine, and the port.
func procAddress(field string) (netip.AddrPort, bool) {
	address, port, ok := strings.Cut(field, ":")
	if !ok {
		return netip.AddrPort{}, false
	}
	raw, err := hex.DecodeString(address)
	if err != nil || (len(raw) != 4 && len(raw) != 16) {
		return netip.AddrPort{}, false
	}
	for i := 0; i < len(raw); i += 4 {
		binary.NativeEndian.PutUint32(raw[i:], binary.BigEndian.Uint32(raw[i:]))
	}
	number, err := strconv.ParseUint(port, 16, 16)
	if err != nil {
		return netip.AddrPort{}, false
	}
	ip, _ := netip.AddrFromSlice(raw)
	return netip.AddrPortFrom(ip.Unmap(), uint16(number)), true
}
