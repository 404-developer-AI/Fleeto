//go:build windows

package jobs

import (
	"errors"
	"fmt"
	"unsafe"

	"golang.org/x/sys/windows"
)

// osNobodySignedIn reports whether no session of this endpoint has a signed-in user. Unlike SignedInUsers it also counts a disconnected
// remote desktop session and a user who switched away: their work is still open. An error means it is not known.
func osNobodySignedIn() (bool, error) {
	var count uint32
	var first *windows.WTS_SESSION_INFO
	if err := windows.WTSEnumerateSessions(windows.Handle(0), 0, 1, &first, &count); err != nil {
		return false, fmt.Errorf("list the sessions of this endpoint: %w", err)
	}
	defer windows.WTSFreeMemory(uintptr(unsafe.Pointer(first)))
	var ids []uint32
	for _, info := range unsafe.Slice(first, int(count)) {
		// Session 0 is the services session; a listener only waits for connections.
		if info.SessionID != 0 && info.State != windows.WTSListen {
			ids = append(ids, info.SessionID)
		}
	}
	return nobodyIn(ids, func(id uint32) error {
		var token windows.Token
		if err := windows.WTSQueryUserToken(id, &token); err != nil {
			return err
		}
		return token.Close()
	})
}

// nobodyIn asks every session for its user. Only "no token" proves that a session has none, as the sign-in screen.
func nobodyIn(ids []uint32, user func(uint32) error) (bool, error) {
	var unknown error
	for _, id := range ids {
		err := user(id)
		if err == nil {
			return false, nil
		}
		if !errors.Is(err, windows.ERROR_NO_TOKEN) {
			unknown = fmt.Errorf("read the user of session %d: %w", id, err)
		}
	}
	return unknown == nil, unknown
}
