//go:build !windows

package platform

import (
	"errors"
	"fmt"
	"os"
	"runtime"
	"syscall"
)

// DefaultStateDir is the state directory of the agent service.
func DefaultStateDir() string {
	if runtime.GOOS == "darwin" {
		return "/Library/Application Support/Fleeto/Agent"
	}
	return "/var/lib/fleeto/agent"
}

// ProgramDir is where the agent and watchdog binaries are installed. It is deliberately not under /opt/fleeto: that path holds the
// instances of a Fleeto server, which can run on an endpoint that also has an agent.
func ProgramDir() string {
	if runtime.GOOS == "darwin" {
		return "/Library/Fleeto/Agent"
	}
	return "/opt/fleeto-agent"
}

// BinaryName is the file name of the agent executable.
const BinaryName = "fleeto-agent"

// WatchdogBinaryName is the file name of the watchdog executable (0.2.1).
const WatchdogBinaryName = "fleeto-watchdog"

// WatchdogStateDir is the state directory of the watchdog service.
func WatchdogStateDir() string {
	if runtime.GOOS == "darwin" {
		return "/Library/Application Support/Fleeto/Watchdog"
	}
	return "/var/lib/fleeto/watchdog"
}

// DataDir holds the markers shared by agent and watchdog.
func DataDir() string {
	if runtime.GOOS == "darwin" {
		return "/Library/Application Support/Fleeto"
	}
	return "/var/lib/fleeto"
}

// IsElevated reports whether the process runs as root.
func IsElevated() bool {
	return os.Geteuid() == 0
}

// ElevationHint tells the technician how to get the required rights.
const ElevationHint = "run the command again with sudo"

// ensureProtectedDir creates dir when needed and protects it. The directories of the services lie below directories only root may write
// (/var/lib, /opt), so nobody else can have created them; a link is still refused, because Chmod and Chown would follow it and protect
// (and give to root) whatever it points to.
func ensureProtectedDir(dir string, access Access) error {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return fmt.Errorf("create directory %s: %w", dir, err)
	}
	if access == AccessSystem {
		info, err := os.Lstat(dir)
		if err != nil {
			return fmt.Errorf("protect %s: %w", dir, err)
		}
		if info.Mode()&os.ModeSymlink != 0 || !info.IsDir() {
			return fmt.Errorf("protect %s: it is a link or not a directory", dir)
		}
	}
	return protect(dir, access, true)
}

// CheckSystemOwned returns an error unless path exists, is no link and is owned by root. For what a service takes from a location it
// did not create itself.
func CheckSystemOwned(path string) error {
	info, err := os.Lstat(path)
	if err != nil {
		return err
	}
	if info.Mode()&os.ModeSymlink != 0 {
		return fmt.Errorf("%s is a link", path)
	}
	if st, ok := info.Sys().(*syscall.Stat_t); !ok || st.Uid != 0 {
		return fmt.Errorf("%s is not owned by root", path)
	}
	return nil
}

// WriteSystemFile writes a small file that CheckSystemOwned accepts when root writes it: always a new file, never through a link.
func WriteSystemFile(path string, data []byte) error {
	if err := os.Remove(path); err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	return os.WriteFile(path, data, 0o600)
}

func protect(path string, access Access, dir bool) error {
	mode := os.FileMode(0o600)
	if dir {
		mode = 0o700
	}
	if err := os.Chmod(path, mode); err != nil {
		return fmt.Errorf("restrict access to %s: %w", path, err)
	}
	if access == AccessSystem && os.Geteuid() == 0 {
		if err := os.Chown(path, 0, 0); err != nil {
			return fmt.Errorf("set owner of %s: %w", path, err)
		}
	}
	return nil
}
