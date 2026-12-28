//go:build windows

package platform

import (
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// The directories of the services live in C:\ProgramData, where every user may create folders (security audit of 0.9.0). Whoever creates
// a folder owns it, and an owner can always change its access list again, whatever that list says. A user who created
// C:\ProgramData\Fleeto\Agent, the Watchdog folder or an updates folder in it before the install would so keep control over the state
// (the pinned trust) and the binaries SYSTEM runs from there. So a directory for AccessSystem must be owned by SYSTEM or Administrators:
// a new one is created with its owner and access list in one step, an existing one of somebody else is replaced by a new, empty one, and a
// link is never followed. Changing the owner and access list of the existing folder is not enough: Windows checks access when a handle is
// opened, so a handle its creator opened before keeps every right, and what the creator put in the folder would be read as trusted.

// systemDirSDDL is the protected access list of a directory for AccessSystem, inherited by what is created in it.
const systemDirSDDL = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"

// systemFileSDDL is the protected access list of a file that is taken over.
const systemFileSDDL = "D:P(A;;FA;;;SY)(A;;FA;;;BA)"

// dataDirSDDL is the protected access list of C:\ProgramData\Fleeto: SYSTEM and Administrators in full, users may read and pass through
// (the staging folders of jobs and remote control sessions below it give a user access of their own).
const dataDirSDDL = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)"

// errLink: the path is a link (junction or symbolic link), which a service never follows into a directory it protects.
var errLink = errors.New("it is a link, not a folder")

func ensureProtectedDir(dir string, access Access) error {
	if access != AccessSystem {
		if err := os.MkdirAll(dir, 0o700); err != nil {
			return fmt.Errorf("create directory %s: %w", dir, err)
		}
		return protect(dir, access, true)
	}
	dir = filepath.Clean(dir)
	// The folder that holds the agent and watchdog directories: whoever controls it can rename them away and put others in their place.
	if parent := filepath.Dir(dir); strings.EqualFold(parent, filepath.Clean(DataDir())) {
		if err := ProtectDataDir(); err != nil {
			return err
		}
	}
	if err := os.MkdirAll(filepath.Dir(dir), 0o755); err != nil {
		return fmt.Errorf("create directory %s: %w", filepath.Dir(dir), err)
	}
	// A new directory gets its owner and access list as it is created, so nothing can be put in it before it is protected.
	if err := createDirectory(dir, systemDirSDDL); err != nil && !errors.Is(err, windows.ERROR_ALREADY_EXISTS) {
		return fmt.Errorf("create directory %s: %w", dir, err)
	}
	trusted, err := systemOwnedDir(dir)
	if err != nil {
		return err
	}
	if trusted {
		return setNamedDACL(dir, systemDirSDDL)
	}
	if !IsElevated() {
		return fmt.Errorf("%s was created by another account and cannot be replaced. Remove it, then run the command again as administrator", dir)
	}
	_, err = replaceDirectory(dir, systemDirSDDL)
	return err
}

// NewDataDir gives an install a new, empty C:\ProgramData\Fleeto with a protected access list. Whatever has that name is moved aside and
// deleted, also when it belongs to the system: an account that made the folder once can still hold a handle to it, and what it put in it
// must never be read. The caller makes sure that no agent is installed. leftover names a folder that could not be deleted; nothing uses it.
func NewDataDir() (leftover string, err error) {
	dir := DataDir()
	if err := os.MkdirAll(filepath.Dir(dir), 0o755); err != nil {
		return "", fmt.Errorf("create directory %s: %w", filepath.Dir(dir), err)
	}
	return replaceDirectory(dir, dataDirSDDL)
}

// ProtectDataDir creates C:\ProgramData\Fleeto when needed, makes Administrators its owner and gives it a protected access list in which
// users may only read. Called before the agent or watchdog directory below it is protected. A folder of somebody else is taken over in
// place, because the state of an installed agent is in it; only an install starts with a new one (NewDataDir).
func ProtectDataDir() error {
	dir := DataDir()
	if err := os.MkdirAll(filepath.Dir(dir), 0o755); err != nil {
		return fmt.Errorf("create directory %s: %w", filepath.Dir(dir), err)
	}
	if err := createDirectory(dir, dataDirSDDL); err != nil && !errors.Is(err, windows.ERROR_ALREADY_EXISTS) {
		return fmt.Errorf("create directory %s: %w", dir, err)
	}
	trusted, err := systemOwnedDir(dir)
	if err != nil {
		return err
	}
	if trusted {
		return setNamedDACL(dir, dataDirSDDL)
	}
	restore := enableOwnershipPrivileges()
	defer restore()
	administrators, err := windows.CreateWellKnownSid(windows.WinBuiltinAdministratorsSid)
	if err != nil {
		return err
	}
	if _, err := takeOver(dir, administrators, dataDirSDDL, dataDirSDDL, true); err != nil {
		return fmt.Errorf("%s was created by another account and cannot be taken over (%w). Remove it, then run the command again as administrator", dir, err)
	}
	return nil
}

// systemOwnedDir reports whether the existing directory dir belongs to SYSTEM or Administrators; also false when even its owner cannot be
// read. A link, or something that is no folder, is an error.
func systemOwnedDir(dir string) (bool, error) {
	info, owner, err := inspect(dir)
	switch {
	case errors.Is(err, windows.ERROR_ACCESS_DENIED):
		return false, nil
	case err != nil:
		return false, fmt.Errorf("protect %s: %w", dir, err)
	case info.FileAttributes&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0:
		return false, fmt.Errorf("protect %s: %w", dir, errLink)
	case info.FileAttributes&windows.FILE_ATTRIBUTE_DIRECTORY == 0:
		return false, fmt.Errorf("protect %s: it is not a folder", dir)
	}
	return TrustedOwner(owner), nil
}

const (
	// replaceAttempts is how often replaceDirectory tries again when somebody takes the name before the new folder is there.
	replaceAttempts = 5
	// moveAsideWait is how long a folder that is in use for a moment (a virus scanner) may keep replaceDirectory waiting.
	moveAsideWait = 3 * time.Second
)

// replaceDirectory puts a new, empty directory with the access list sddl at dir. A directory that has the name is renamed away first and
// deleted afterwards. It is never reused: a new access list does not end the rights of a handle that was opened before. When the folder
// cannot be renamed the call fails and changes nothing. leftover names a renamed folder that could not be deleted.
func replaceDirectory(dir, sddl string) (leftover string, err error) {
	restore := enableOwnershipPrivileges()
	defer restore()
	var aside []string
	for range replaceAttempts {
		err = createDirectory(dir, sddl)
		if err == nil {
			for _, path := range aside {
				if removeTree(path) != nil {
					leftover = path
				}
			}
			return leftover, nil
		}
		if !errors.Is(err, windows.ERROR_ALREADY_EXISTS) {
			return "", fmt.Errorf("create directory %s: %w", dir, err)
		}
		if _, err := systemOwnedDir(dir); err != nil {
			return "", err
		}
		suffix := make([]byte, 8)
		if _, err := rand.Read(suffix); err != nil {
			return "", err
		}
		old := dir + ".replaced-" + hex.EncodeToString(suffix)
		if err := moveAside(dir, old); err != nil {
			return "", fmt.Errorf("%s exists already and cannot be replaced, probably because a program uses it (%w). Restart the endpoint or remove the folder, then run the command again as administrator", dir, err)
		}
		aside = append(aside, old)
	}
	return "", fmt.Errorf("%s is created again by another program each time it is replaced. Stop that program, then run the command again as administrator", dir)
}

func moveAside(from, to string) error {
	deadline := time.Now().Add(moveAsideWait)
	for {
		err := os.Rename(from, to)
		if err == nil || errors.Is(err, os.ErrNotExist) || time.Now().After(deadline) {
			if errors.Is(err, os.ErrNotExist) {
				return nil
			}
			return err
		}
		time.Sleep(200 * time.Millisecond)
	}
}

// removeTree deletes path with everything in it. It works through handles below the parent folder, so a link somebody puts in the tree
// meanwhile is deleted itself and never followed.
func removeTree(path string) error {
	root, err := os.OpenRoot(filepath.Dir(path))
	if err != nil {
		return err
	}
	defer root.Close()
	return root.RemoveAll(filepath.Base(path))
}

// WriteSystemFile writes a small file that CheckSystemOwned accepts: a new file, owned by Administrators whatever the policy for new
// files is.
func WriteSystemFile(path string, data []byte) error {
	if err := os.Remove(path); err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	if err := os.WriteFile(path, data, 0o600); err != nil {
		return err
	}
	restore := enableOwnershipPrivileges()
	defer restore()
	administrators, err := windows.CreateWellKnownSid(windows.WinBuiltinAdministratorsSid)
	if err != nil {
		return err
	}
	_, err = takeOver(path, administrators, systemDirSDDL, systemFileSDDL, false)
	return err
}

// TrustedOwner reports whether sid may own a directory of a service: SYSTEM or the built-in Administrators group.
func TrustedOwner(sid *windows.SID) bool {
	return sid != nil && (sid.IsWellKnown(windows.WinLocalSystemSid) || sid.IsWellKnown(windows.WinBuiltinAdministratorsSid))
}

// CheckSystemOwned returns an error unless path exists, is no link and is owned by SYSTEM or Administrators. For what a service takes
// from a location where another account can have put something, such as the state an uninstall reads.
func CheckSystemOwned(path string) error {
	info, owner, err := inspect(path)
	if err != nil {
		return err
	}
	if info.FileAttributes&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 {
		return fmt.Errorf("%s: %w", path, errLink)
	}
	if !TrustedOwner(owner) {
		name := owner.String()
		if account, domain, _, err := owner.LookupAccount(""); err == nil {
			name = domain + `\` + account
		}
		return fmt.Errorf("%s is owned by %s, not by SYSTEM or Administrators", path, name)
	}
	return nil
}

// inspect reads the attributes and owner of path itself, never of what a link points to.
func inspect(path string) (windows.ByHandleFileInformation, *windows.SID, error) {
	var info windows.ByHandleFileInformation
	h, err := openNoFollow(path, windows.READ_CONTROL)
	if err != nil {
		return info, nil, err
	}
	defer windows.CloseHandle(h)
	if err := windows.GetFileInformationByHandle(h, &info); err != nil {
		return info, nil, err
	}
	sd, err := windows.GetSecurityInfo(h, windows.SE_FILE_OBJECT, windows.OWNER_SECURITY_INFORMATION)
	if err != nil {
		return info, nil, err
	}
	owner, _, err := sd.Owner()
	if err != nil {
		return info, nil, err
	}
	return info, owner, nil
}

// takeOver makes owner the owner of path (when not nil) and gives it the access list dirSDDL or fileSDDL, through a handle to path
// itself; it reports whether path is a folder. A link is refused, and so is a file with more than one name (a hard link would carry the
// new access list to a file elsewhere).
func takeOver(path string, owner *windows.SID, dirSDDL, fileSDDL string, wantDir bool) (isDir bool, err error) {
	access := uint32(windows.READ_CONTROL | windows.WRITE_DAC)
	if owner != nil {
		access |= windows.WRITE_OWNER
	}
	h, err := openNoFollow(path, access)
	if err != nil {
		return false, err
	}
	defer windows.CloseHandle(h)
	var info windows.ByHandleFileInformation
	if err := windows.GetFileInformationByHandle(h, &info); err != nil {
		return false, err
	}
	isDir = info.FileAttributes&windows.FILE_ATTRIBUTE_DIRECTORY != 0
	switch {
	case info.FileAttributes&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0:
		return false, fmt.Errorf("%s: %w", path, errLink)
	case wantDir && !isDir:
		return false, fmt.Errorf("%s is not a folder", path)
	case !isDir && info.NumberOfLinks > 1:
		return false, fmt.Errorf("%s has more than one name (a hard link)", path)
	}
	sddl := fileSDDL
	if isDir {
		sddl = dirSDDL
	}
	sd, err := windows.SecurityDescriptorFromString(sddl)
	if err != nil {
		return false, fmt.Errorf("build security descriptor: %w", err)
	}
	dacl, _, err := sd.DACL()
	if err != nil {
		return false, fmt.Errorf("read DACL: %w", err)
	}
	information := windows.SECURITY_INFORMATION(windows.DACL_SECURITY_INFORMATION | windows.PROTECTED_DACL_SECURITY_INFORMATION)
	if owner != nil {
		information |= windows.OWNER_SECURITY_INFORMATION
	}
	if err := windows.SetSecurityInfo(h, windows.SE_FILE_OBJECT, information, owner, nil, dacl, nil); err != nil {
		return false, fmt.Errorf("restrict access to %s: %w", path, err)
	}
	return isDir, nil
}

// openNoFollow opens path itself (also a folder, also a link) for its security information. With the backup and restore privileges
// enabled the access list does not keep the process out.
func openNoFollow(path string, access uint32) (windows.Handle, error) {
	name, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return 0, err
	}
	return windows.CreateFile(name, access, windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE|windows.FILE_SHARE_DELETE, nil,
		windows.OPEN_EXISTING, windows.FILE_FLAG_BACKUP_SEMANTICS|windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
}

// createDirectory creates a directory with its access list in one step; it fails with ERROR_ALREADY_EXISTS when the name is taken. An
// elevated process makes Administrators the owner, also where a policy gives new folders to the administrator who creates them.
func createDirectory(dir, sddl string) error {
	if IsElevated() {
		sddl = "O:BA" + sddl
	}
	sd, err := windows.SecurityDescriptorFromString(sddl)
	if err != nil {
		return err
	}
	attributes := &windows.SecurityAttributes{SecurityDescriptor: sd}
	attributes.Length = uint32(unsafe.Sizeof(*attributes))
	name, err := windows.UTF16PtrFromString(dir)
	if err != nil {
		return err
	}
	return windows.CreateDirectory(name, attributes)
}

// setNamedDACL sets the protected access list sddl on path, propagated to what inherits it below.
func setNamedDACL(path, sddl string) error {
	sd, err := windows.SecurityDescriptorFromString(sddl)
	if err != nil {
		return fmt.Errorf("build security descriptor: %w", err)
	}
	dacl, _, err := sd.DACL()
	if err != nil {
		return fmt.Errorf("read DACL: %w", err)
	}
	if err := windows.SetNamedSecurityInfo(path, windows.SE_FILE_OBJECT,
		windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION, nil, nil, dacl, nil); err != nil {
		return fmt.Errorf("restrict access to %s: %w", path, err)
	}
	return nil
}

// enableOwnershipPrivileges enables the privileges that let the process take over a file whatever its access list says (SYSTEM and an
// elevated administrator hold them, disabled) and returns a function that puts them back as they were. A privilege the process does
// not hold stays off, and taking over then fails with access denied.
func enableOwnershipPrivileges() (restore func()) {
	var token windows.Token
	if err := windows.OpenProcessToken(windows.CurrentProcess(), windows.TOKEN_ADJUST_PRIVILEGES|windows.TOKEN_QUERY, &token); err != nil {
		return func() {}
	}
	var undo []windows.Tokenprivileges
	for _, name := range []string{"SeTakeOwnershipPrivilege", "SeRestorePrivilege", "SeBackupPrivilege"} {
		var luid windows.LUID
		if err := windows.LookupPrivilegeValue(nil, windows.StringToUTF16Ptr(name), &luid); err != nil {
			continue
		}
		enable := windows.Tokenprivileges{PrivilegeCount: 1}
		enable.Privileges[0] = windows.LUIDAndAttributes{Luid: luid, Attributes: windows.SE_PRIVILEGE_ENABLED}
		var previous windows.Tokenprivileges
		var size uint32
		if err := windows.AdjustTokenPrivileges(token, false, &enable, uint32(unsafe.Sizeof(previous)), &previous, &size); err != nil {
			continue
		}
		if previous.PrivilegeCount > 0 {
			undo = append(undo, previous)
		}
	}
	return func() {
		for i := range undo {
			_ = windows.AdjustTokenPrivileges(token, false, &undo[i], 0, nil, nil)
		}
		_ = token.Close()
	}
}
