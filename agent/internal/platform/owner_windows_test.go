//go:build windows

package platform

import (
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"

	"golang.org/x/sys/windows"
)

func securityOf(t *testing.T, path string) (owner *windows.SID, sddl string) {
	t.Helper()
	sd, err := windows.GetNamedSecurityInfo(path, windows.SE_FILE_OBJECT, windows.OWNER_SECURITY_INFORMATION|windows.DACL_SECURITY_INFORMATION)
	if err != nil {
		t.Fatalf("read the security of %s: %v", path, err)
	}
	owner, _, err = sd.Owner()
	if err != nil {
		t.Fatal(err)
	}
	return owner, sd.String()
}

func setDACL(t *testing.T, path, sddl string) {
	t.Helper()
	sd, err := windows.SecurityDescriptorFromString(sddl)
	if err != nil {
		t.Fatal(err)
	}
	dacl, _, _ := sd.DACL()
	if err := windows.SetNamedSecurityInfo(path, windows.SE_FILE_OBJECT,
		windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION, nil, nil, dacl, nil); err != nil {
		t.Fatal(err)
	}
}

func junction(t *testing.T, link, target string) {
	t.Helper()
	if out, err := exec.Command("cmd", "/c", "mklink", "/J", link, target).CombinedOutput(); err != nil {
		t.Fatalf("create junction: %v\n%s", err, out)
	}
}

func skipWhenElevated(t *testing.T) {
	t.Helper()
	if IsElevated() {
		t.Skip("an elevated process can take over the directory; this test needs a standard user")
	}
}

// A standard user can create folders in C:\ProgramData, and the owner of a folder can always change its access list again. A state or
// watchdog directory a standard user created before the install must therefore never be protected and used as it is: the service takes
// it over (see the elevated test) or, as here where the process cannot, refuses it. Before, the creator stayed its owner.
func TestEnsureProtectedDirRefusesADirectoryAnotherAccountOwns(t *testing.T) {
	skipWhenElevated(t)
	dir := filepath.Join(t.TempDir(), "Fleeto", "Agent")
	if err := os.MkdirAll(dir, 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "state.json"), []byte(`{"forged":true}`), 0o600); err != nil {
		t.Fatal(err)
	}
	err := EnsureProtectedDir(dir, AccessSystem)
	if err == nil || !strings.Contains(err.Error(), "created by another account") {
		t.Fatalf("expected a refusal of a directory this process cannot take over, got %v", err)
	}
	if owner, _ := securityOf(t, dir); TrustedOwner(owner) {
		t.Fatalf("a standard user cannot have made %s the owner", owner)
	}
}

// The same for a watchdog directory whose updates folder, where the agent binary is staged, the user gave an access list of its own.
func TestEnsureProtectedDirRefusesAWatchdogDirectoryWithAPlantedUpdatesFolder(t *testing.T) {
	skipWhenElevated(t)
	me, err := currentUserSID()
	if err != nil {
		t.Fatal(err)
	}
	watchdog := filepath.Join(t.TempDir(), "Fleeto", "Watchdog")
	updates := filepath.Join(watchdog, "updates")
	if err := os.MkdirAll(updates, 0o700); err != nil {
		t.Fatal(err)
	}
	setDACL(t, updates, "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;"+me+")")
	if err := EnsureProtectedDir(watchdog, AccessSystem); err == nil {
		t.Fatal("a watchdog directory another account owns was protected and kept its planted updates folder")
	}
	if err := os.WriteFile(filepath.Join(updates, "probe"), nil, 0o600); err != nil {
		t.Fatalf("the refused directory must be left as it was: %v", err)
	}
}

// A directory of a service that is a link is refused, and what it points to keeps its access list.
func TestEnsureProtectedDirRefusesALink(t *testing.T) {
	base := t.TempDir()
	target := filepath.Join(base, "elsewhere")
	if err := os.Mkdir(target, 0o700); err != nil {
		t.Fatal(err)
	}
	_, before := securityOf(t, target)
	link := filepath.Join(base, "Agent")
	junction(t, link, target)
	defer os.Remove(link)
	if err := EnsureProtectedDir(link, AccessSystem); !errors.Is(err, errLink) {
		t.Fatalf("expected a refusal of a link, got %v", err)
	}
	if _, after := securityOf(t, target); after != before {
		t.Fatalf("the access list of the link target changed:\nbefore %s\nafter  %s", before, after)
	}
}

// The owner and access list of a folder can be changed, but a handle its creator opened before keeps its rights. So the folder is replaced:
// what the old handle still controls is no longer the folder at that path, and nothing the creator put in it is there.
func TestReplaceDirectoryLeavesNothingToAHandleFromBefore(t *testing.T) {
	me, err := currentUserSID()
	if err != nil {
		t.Fatal(err)
	}
	dir := filepath.Join(t.TempDir(), "Agent")
	elsewhere := t.TempDir()
	kept := filepath.Join(elsewhere, "kept")
	for _, path := range []string{filepath.Join(dir, "updates", "planted"), kept} {
		if err := os.MkdirAll(filepath.Dir(path), 0o700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, []byte("x"), 0o600); err != nil {
			t.Fatal(err)
		}
	}
	junction(t, filepath.Join(dir, "link"), elsewhere)
	old, err := openNoFollow(dir, windows.READ_CONTROL|windows.WRITE_DAC)
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(old)

	if _, err := replaceDirectory(dir, "D:P(A;OICI;FA;;;"+me+")"); err != nil {
		t.Fatal(err)
	}
	if entries, err := os.ReadDir(dir); err != nil || len(entries) != 0 {
		t.Fatalf("expected a new, empty folder, got %v, %v", entries, err)
	}
	if _, err := os.Stat(kept); err != nil {
		t.Fatalf("a link in the old folder was followed: %v", err)
	}
	// Whatever the old handle can still do, it does not reach the new folder.
	sd, err := windows.SecurityDescriptorFromString("D:P(A;OICI;FA;;;WD)(A;OICI;FA;;;" + me + ")")
	if err != nil {
		t.Fatal(err)
	}
	dacl, _, _ := sd.DACL()
	_ = windows.SetSecurityInfo(old, windows.SE_FILE_OBJECT, windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION, nil, nil, dacl, nil)
	if _, sddl := securityOf(t, dir); strings.Contains(sddl, ";WD)") {
		t.Fatalf("a handle from before changed the access list of the new folder: %s", sddl)
	}
}

// A folder that cannot be renamed away is never reused: the call fails and leaves it as it was.
func TestReplaceDirectoryFailsWhenTheFolderIsInUse(t *testing.T) {
	me, err := currentUserSID()
	if err != nil {
		t.Fatal(err)
	}
	dir := filepath.Join(t.TempDir(), "Agent")
	if err := os.Mkdir(dir, 0o700); err != nil {
		t.Fatal(err)
	}
	file, err := os.Create(filepath.Join(dir, "open"))
	if err != nil {
		t.Fatal(err)
	}
	defer file.Close()
	if _, err := replaceDirectory(dir, "D:P(A;OICI;FA;;;"+me+")"); err == nil || !strings.Contains(err.Error(), "cannot be replaced") {
		t.Fatalf("expected a refusal, got %v", err)
	}
	if _, err := os.Stat(filepath.Join(dir, "open")); err != nil {
		t.Fatalf("the folder must stay as it was: %v", err)
	}
}

func TestTrustedOwnerIsSystemOrAdministrators(t *testing.T) {
	for sidType, want := range map[windows.WELL_KNOWN_SID_TYPE]bool{
		windows.WinLocalSystemSid:           true,
		windows.WinBuiltinAdministratorsSid: true,
		windows.WinBuiltinUsersSid:          false,
		windows.WinWorldSid:                 false,
		windows.WinAuthenticatedUserSid:     false,
	} {
		sid, err := windows.CreateWellKnownSid(sidType)
		if err != nil {
			t.Fatal(err)
		}
		if got := TrustedOwner(sid); got != want {
			t.Errorf("TrustedOwner(%s) = %v, want %v", sid, got, want)
		}
	}
	me, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		t.Fatal(err)
	}
	if !me.User.Sid.IsWellKnown(windows.WinLocalSystemSid) && TrustedOwner(me.User.Sid) {
		t.Errorf("the user %s is not a trusted owner", me.User.Sid)
	}
}

func giveToUsers(t *testing.T, paths ...string) {
	t.Helper()
	restore := enableOwnershipPrivileges()
	defer restore()
	users, err := windows.CreateWellKnownSid(windows.WinBuiltinUsersSid)
	if err != nil {
		t.Fatal(err)
	}
	for _, path := range paths {
		if err := windows.SetNamedSecurityInfo(path, windows.SE_FILE_OBJECT, windows.OWNER_SECURITY_INFORMATION, users, nil, nil, nil); err != nil {
			t.Fatal(err)
		}
	}
}

// Elevated (as the install and the service run), a directory another account owns is replaced by a new, empty one of Administrators.
func TestEnsureProtectedDirReplacesADirectoryAnotherAccountOwns(t *testing.T) {
	if !IsElevated() {
		t.Skip("replacing a directory of another account needs an elevated process")
	}
	dir := filepath.Join(t.TempDir(), "Watchdog")
	updates := filepath.Join(dir, "updates")
	if err := os.MkdirAll(updates, 0o700); err != nil {
		t.Fatal(err)
	}
	giveToUsers(t, updates, dir)
	// Not even SYSTEM is let in.
	setDACL(t, updates, "D:P(D;OICI;FA;;;SY)(D;OICI;FA;;;BA)(A;OICI;FA;;;BU)")

	if err := EnsureProtectedDir(dir, AccessSystem); err != nil {
		t.Fatal(err)
	}
	owner, sddl := securityOf(t, dir)
	if !owner.IsWellKnown(windows.WinBuiltinAdministratorsSid) || strings.Contains(sddl, ";BU)") {
		t.Errorf("%s is not a folder of the system: %s", dir, sddl)
	}
	if siblings, err := os.ReadDir(filepath.Dir(dir)); err != nil || len(siblings) != 1 {
		t.Errorf("the old folder was left behind: %v, %v", siblings, err)
	}
	if entries, err := os.ReadDir(dir); err != nil || len(entries) != 0 {
		t.Errorf("the new folder is not empty: %v, %v", entries, err)
	}
	// Its own folder is kept with what is in it.
	if err := os.WriteFile(filepath.Join(dir, "state.json"), nil, 0o600); err != nil {
		t.Fatal(err)
	}
	if err := EnsureProtectedDir(dir, AccessSystem); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(dir, "state.json")); err != nil {
		t.Errorf("a folder of the system was replaced: %v", err)
	}
}

// An install starts with a new data folder, whoever owned the one before; a running agent keeps its state when the folder is taken over.
func TestAnInstallStartsWithANewDataFolder(t *testing.T) {
	if !IsElevated() {
		t.Skip("creating a folder of the system needs an elevated process")
	}
	t.Setenv("ProgramData", t.TempDir())
	marker := filepath.Join(DataDir(), "uninstalling")
	journal := filepath.Join(WatchdogStateDir(), "update-journal.json")
	for _, foreign := range []bool{true, false} {
		if err := os.MkdirAll(WatchdogStateDir(), 0o755); err != nil {
			t.Fatal(err)
		}
		for _, path := range []string{marker, journal} {
			if err := os.WriteFile(path, nil, 0o600); err != nil {
				t.Fatal(err)
			}
		}
		if foreign {
			giveToUsers(t, marker, journal, WatchdogStateDir(), DataDir())
			if CheckSystemOwned(marker) == nil {
				t.Fatal("a marker of another account counts as one of the system")
			}
		}
		if err := ProtectDataDir(); err != nil {
			t.Fatal(err)
		}
		if _, err := os.Stat(journal); err != nil {
			t.Fatalf("protecting the folder of an installed agent must keep its content: %v", err)
		}
		leftover, err := NewDataDir()
		if err != nil || leftover != "" {
			t.Fatalf("new data folder: %q, %v", leftover, err)
		}
		if entries, err := os.ReadDir(DataDir()); err != nil || len(entries) != 0 {
			t.Fatalf("the data folder is not empty: %v, %v", entries, err)
		}
		if err := CheckSystemOwned(DataDir()); err != nil {
			t.Fatal(err)
		}
	}
	if err := WriteSystemFile(marker, nil); err != nil {
		t.Fatal(err)
	}
	if err := CheckSystemOwned(marker); err != nil {
		t.Fatal(err)
	}
}
