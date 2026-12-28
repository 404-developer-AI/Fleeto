//go:build windows

package update

import (
	"errors"
	"fmt"
	"path/filepath"
	"strings"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// The program folder is readable for every user, and a program can open a file without letting others rename or delete it. An installation
// that finds out after it stopped the service interrupts that service for nothing, every time it tries again.

const (
	// replaceableWait is how long a file may be held before the installation gives up, for a virus scanner that looks at it for a moment.
	replaceableWait  = 3 * time.Second
	replaceableRetry = 250 * time.Millisecond
	// maxHolders bounds how many programs an error names.
	maxHolders = 5
)

// checkReplaceable reports why the installed binary, the binary before it or the new copy cannot be renamed or deleted now. It changes
// nothing. A running program does not stand in the way of a rename, only of a deletion, which .previous needs.
func checkReplaceable(exe, previous, next string) error {
	for _, file := range []struct {
		path   string
		remove bool
	}{{exe, false}, {previous, true}, {next, false}} {
		deadline := time.Now().Add(replaceableWait)
		for {
			err := probeDelete(file.path, file.remove)
			if err == nil || errors.Is(err, windows.ERROR_FILE_NOT_FOUND) && file.path == previous {
				break
			}
			if time.Now().Before(deadline) {
				time.Sleep(replaceableRetry)
				continue
			}
			holders := fileHolders(file.path)
			if holders == "" {
				holders = "the program that holds it is not known"
			}
			return fmt.Errorf("%s cannot be replaced: %s (%s). Close that program or restart the endpoint", filepath.Base(file.path),
				strings.TrimSuffix(err.Error(), "."), holders)
		}
	}
	return nil
}

// probeDelete opens path with the access a rename needs. With remove it also marks the file for deletion and takes that back at once, which
// fails like a deletion does for a program that still runs.
func probeDelete(path string, remove bool) error {
	name, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return err
	}
	h, err := windows.CreateFile(name, windows.DELETE|windows.SYNCHRONIZE, windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE|windows.FILE_SHARE_DELETE,
		nil, windows.OPEN_EXISTING, windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return err
	}
	defer windows.CloseHandle(h)
	if !remove {
		return nil
	}
	disposition := byte(1)
	if err := windows.SetFileInformationByHandle(h, windows.FileDispositionInfo, &disposition, 1); err != nil {
		return err
	}
	disposition = 0
	return windows.SetFileInformationByHandle(h, windows.FileDispositionInfo, &disposition, 1)
}

var procNtQueryInformationFile = windows.NewLazySystemDLL("ntdll.dll").NewProc("NtQueryInformationFile")

// fileProcessIDsUsingFileInformation is FILE_INFORMATION_CLASS FileProcessIdsUsingFileInformation.
const fileProcessIDsUsingFileInformation = 47

// fileHolders names the programs that have path open, for a message: "held open by notepad.exe (process 1234, session 2)". Programs that
// only run from path are left out, because that does not hold it. Empty when none is known.
func fileHolders(path string) string {
	name, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return ""
	}
	// Reading attributes never conflicts with how others opened the file.
	h, err := windows.CreateFile(name, windows.FILE_READ_ATTRIBUTES|windows.SYNCHRONIZE,
		windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE|windows.FILE_SHARE_DELETE, nil, windows.OPEN_EXISTING, windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return ""
	}
	defer windows.CloseHandle(h)
	// The number of processes, then their ids.
	buffer := make([]uintptr, 1024)
	var status windows.IO_STATUS_BLOCK
	r, _, _ := procNtQueryInformationFile.Call(uintptr(h), uintptr(unsafe.Pointer(&status)), uintptr(unsafe.Pointer(&buffer[0])),
		uintptr(len(buffer))*unsafe.Sizeof(buffer[0]), fileProcessIDsUsingFileInformation)
	if r != 0 {
		return ""
	}
	count := min(int(*(*uint32)(unsafe.Pointer(&buffer[0]))), len(buffer)-1)
	var holders []string
	for _, id := range buffer[1 : 1+count] {
		pid := uint32(id)
		if pid == windows.GetCurrentProcessId() {
			continue
		}
		image := processImage(pid)
		if strings.EqualFold(image, filepath.Clean(path)) {
			continue
		}
		if len(holders) == maxHolders {
			holders = append(holders, "and others")
			break
		}
		program := "a program"
		if image != "" {
			program = filepath.Base(image)
		}
		var session uint32
		if err := windows.ProcessIdToSessionId(pid, &session); err != nil {
			holders = append(holders, fmt.Sprintf("%s (process %d)", program, pid))
			continue
		}
		holders = append(holders, fmt.Sprintf("%s (process %d, session %d)", program, pid, session))
	}
	if len(holders) == 0 {
		return ""
	}
	return "held open by " + strings.Join(holders, ", ")
}

// processImage is the full path of the program a process runs, "" when it cannot be read.
func processImage(pid uint32) string {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	if err != nil {
		return ""
	}
	defer windows.CloseHandle(h)
	path := make([]uint16, windows.MAX_LONG_PATH)
	size := uint32(len(path))
	if err := windows.QueryFullProcessImageName(h, 0, &path[0], &size); err != nil {
		return ""
	}
	return windows.UTF16ToString(path[:size])
}
