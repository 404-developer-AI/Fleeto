//go:build !windows

package connect

import (
	"errors"
	"syscall"
)

// noIPv6 reports whether listening on ::1 failed because this PC has no IPv6, and not because somebody holds the port.
func noIPv6(err error) bool {
	return errors.Is(err, syscall.EADDRNOTAVAIL) || errors.Is(err, syscall.EAFNOSUPPORT)
}
