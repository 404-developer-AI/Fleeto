//go:build windows

package connect

import (
	"errors"

	"golang.org/x/sys/windows"
)

// noIPv6 reports whether listening on ::1 failed because this PC has no IPv6, and not because somebody holds the port.
func noIPv6(err error) bool {
	return errors.Is(err, windows.WSAEADDRNOTAVAIL) || errors.Is(err, windows.WSAEAFNOSUPPORT)
}
