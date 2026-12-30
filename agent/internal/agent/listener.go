package agent

import (
	"bufio"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net/netip"
	"os"
	"os/user"
	"slices"
	"strconv"
	"strings"
)

// Who listens on the port of a web interface. The ports of Proxmox VE and DSM are above 1023, so any account of the endpoint can listen there
// while the real service does not. The certificate alone says nothing about that: the agent vouches for it to the technician, so it first
// checks the account that owns the listening socket, as the kernel lists it.

// listenerTables are the listening sockets of this system (IPv4 and IPv6).
var listenerTables = []string{"/proc/net/tcp", "/proc/net/tcp6"}

// trustedListener returns a check that every socket that can answer on a loopback address belongs to root or to one of the accounts.
func trustedListener(name string, accounts ...string) func(netip.AddrPort) error {
	return func(target netip.AddrPort) error {
		trusted := []uint32{0}
		for _, account := range accounts {
			if u, err := user.Lookup(account); err == nil {
				if uid, err := strconv.ParseUint(u.Uid, 10, 32); err == nil {
					trusted = append(trusted, uint32(uid))
				}
			}
		}
		var owners []uint32
		for _, table := range listenerTables {
			f, err := os.Open(table)
			if errors.Is(err, os.ErrNotExist) {
				continue // no IPv6
			}
			if err != nil {
				return fmt.Errorf("could not check which program listens on port %d: %w", target.Port(), err)
			}
			found, err := listenerOwners(f, target)
			f.Close()
			if err != nil {
				return fmt.Errorf("could not check which program listens on port %d: %w", target.Port(), err)
			}
			owners = append(owners, found...)
		}
		if len(owners) == 0 {
			return fmt.Errorf("could not check which program listens on port %d", target.Port())
		}
		for _, uid := range owners {
			if !slices.Contains(trusted, uid) {
				return fmt.Errorf("port %d of this endpoint is used by a program of another account (user id %d), not by %s. "+
					"Check which program listens there before you sign in", target.Port(), uid, name)
			}
		}
		return nil
	}
}

// listenerOwners reads the user ids of the listening sockets of a table that can answer on target: on its own address, or on every address.
func listenerOwners(r io.Reader, target netip.AddrPort) ([]uint32, error) {
	const listening = "0A"
	var owners []uint32
	scanner := bufio.NewScanner(r)
	for scanner.Scan() {
		// sl local_address rem_address st tx:rx tr:when retrnsmt uid ...
		fields := strings.Fields(scanner.Text())
		if len(fields) < 8 || fields[3] != listening {
			continue
		}
		local, err := parseKernelAddress(fields[1])
		if err != nil {
			return nil, err
		}
		if local.Port() != target.Port() || !local.Addr().IsUnspecified() && local.Addr() != target.Addr() {
			continue
		}
		uid, err := strconv.ParseUint(fields[7], 10, 32)
		if err != nil {
			return nil, err
		}
		owners = append(owners, uint32(uid))
	}
	return owners, scanner.Err()
}

// parseKernelAddress reads "0100007F:1F46": the address in 32-bit words of the byte order of the machine, and the port.
func parseKernelAddress(text string) (netip.AddrPort, error) {
	address, port, ok := strings.Cut(text, ":")
	raw, err := hex.DecodeString(address)
	if !ok || err != nil || len(raw) != 4 && len(raw) != 16 {
		return netip.AddrPort{}, fmt.Errorf("unexpected address %q in the socket table", text)
	}
	number, err := strconv.ParseUint(port, 16, 16)
	if err != nil {
		return netip.AddrPort{}, fmt.Errorf("unexpected port %q in the socket table", text)
	}
	for i := 0; i < len(raw); i += 4 {
		binary.NativeEndian.PutUint32(raw[i:], binary.BigEndian.Uint32(raw[i:]))
	}
	addr, _ := netip.AddrFromSlice(raw)
	return netip.AddrPortFrom(addr.Unmap(), uint16(number)), nil
}
