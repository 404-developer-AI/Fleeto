//go:build windows

// Package winproc starts Windows processes with the token of somebody else.
package winproc

import (
	"errors"
	"fmt"
	"runtime"
	"slices"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Process is what to start. Desktop, window and standard handles come from Startup, which must name all three standard handles.
type Process struct {
	Token windows.Token
	// Application is the program, or empty to take it from CommandLine.
	Application string
	CommandLine string
	// Environment is a UTF-16 block, or nil for the environment of the service.
	Environment *uint16
	// Dir is the working directory, or empty for that of the service.
	Dir string
	// Flags are creation flags on top of the ones CreateAsUser sets itself.
	Flags   uint32
	Startup windows.StartupInfo
}

// CreateAsUser creates the process with its token. It inherits its own standard handles and nothing else, whatever other handles of the
// service can be inherited at that moment: the pipes of another script or of a shell that runs as SYSTEM. Every process that gets a user's
// token is created here; os/exec limits the handles of its processes the same way.
func CreateAsUser(p Process) (windows.ProcessInformation, error) {
	var information windows.ProcessInformation
	// Windows refuses a list that names a handle twice, as output and errors to one pipe would.
	var handles []windows.Handle
	for _, handle := range []windows.Handle{p.Startup.StdInput, p.Startup.StdOutput, p.Startup.StdErr} {
		if handle == 0 || handle == windows.InvalidHandle {
			return information, errors.New("a standard handle is missing")
		}
		if !slices.Contains(handles, handle) {
			handles = append(handles, handle)
		}
	}
	attributes, err := windows.NewProcThreadAttributeList(1)
	if err != nil {
		return information, fmt.Errorf("limit the inherited handles: %w", err)
	}
	defer attributes.Delete()
	if err := attributes.Update(windows.PROC_THREAD_ATTRIBUTE_HANDLE_LIST, unsafe.Pointer(&handles[0]),
		uintptr(len(handles))*unsafe.Sizeof(handles[0])); err != nil {
		return information, fmt.Errorf("limit the inherited handles: %w", err)
	}

	commandLine, err := windows.UTF16PtrFromString(p.CommandLine)
	if err != nil {
		return information, err
	}
	var application, dir *uint16
	if p.Application != "" {
		if application, err = windows.UTF16PtrFromString(p.Application); err != nil {
			return information, err
		}
	}
	if p.Dir != "" {
		if dir, err = windows.UTF16PtrFromString(p.Dir); err != nil {
			return information, err
		}
	}
	startup := windows.StartupInfoEx{StartupInfo: p.Startup, ProcThreadAttributeList: attributes.List()}
	startup.Flags |= windows.STARTF_USESTDHANDLES
	startup.Cb = uint32(unsafe.Sizeof(startup))
	err = windows.CreateProcessAsUser(p.Token, application, commandLine, nil, nil, true,
		p.Flags|windows.CREATE_UNICODE_ENVIRONMENT|windows.CREATE_NO_WINDOW|windows.EXTENDED_STARTUPINFO_PRESENT,
		p.Environment, dir, &startup.StartupInfo, &information)
	runtime.KeepAlive(handles)
	return information, err
}
