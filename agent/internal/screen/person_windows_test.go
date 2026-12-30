package screen

import (
	"io"
	"os"
	"testing"
	"time"

	"golang.org/x/sys/windows"

	"github.com/404-developer-AI/Fleeto/agent/internal/winproc"
)

func TestASessionThatCannotBeReadCountsAsSomebody(t *testing.T) {
	if got := SessionUser(0x7FFFFFF0); got != UnknownUser {
		t.Fatalf("a session that does not exist gives %q", got)
	}
	var session uint32
	if err := windows.ProcessIdToSessionId(windows.GetCurrentProcessId(), &session); err != nil {
		t.Fatal(err)
	}
	if got := SessionUser(session); got == UnknownUser {
		t.Fatal("the own session could not be read")
	}
	if got := SessionUser(0); got != "" {
		t.Fatalf("session 0 has the user %q", got)
	}
}

// A suspended process with a full pipe: closing it does not wait for the write.
func TestClosingASuspendedProcessWithAFullPipe(t *testing.T) {
	inherit := &windows.SecurityAttributes{InheritHandle: 1, Length: 24}
	inRead, inWrite, err := pipe(inherit, true)
	if err != nil {
		t.Fatal(err)
	}
	outRead, outWrite, err := pipe(inherit, false)
	if err != nil {
		t.Fatal(err)
	}
	var token windows.Token
	if err := windows.OpenProcessToken(windows.CurrentProcess(), windows.TOKEN_ALL_ACCESS, &token); err != nil {
		t.Fatal(err)
	}
	defer token.Close()
	info, err := winproc.CreateAsUser(winproc.Process{Token: token, CommandLine: `C:\Windows\System32\cmd.exe /c pause`, Flags: windows.CREATE_SUSPENDED,
		Startup: windows.StartupInfo{StdInput: inRead, StdOutput: outWrite, StdErr: outWrite}})
	_ = windows.CloseHandle(inRead)
	_ = windows.CloseHandle(outWrite)
	if err != nil {
		t.Fatal(err)
	}
	job, err := killOnCloseJob()
	if err != nil {
		t.Fatal(err)
	}
	if err := windows.AssignProcessToJobObject(job, info.Process); err != nil {
		t.Fatal(err)
	}
	_ = windows.CloseHandle(info.Thread)
	h := &windowsHelper{in: os.NewFile(uintptr(inWrite), "in"), out: os.NewFile(uintptr(outRead), "out"), process: info.Process, job: job}
	wrote := make(chan error, 1)
	go func() { _, err := h.In().Write(make([]byte, 1<<20)); wrote <- err }()
	go func() { _, _ = io.Copy(io.Discard, h.Out()) }()
	time.Sleep(100 * time.Millisecond)
	closed := make(chan struct{})
	go func() { _ = h.Close(); close(closed) }()
	for _, done := range []func() bool{
		func() bool { <-closed; return true },
		func() bool { return <-wrote != nil },
	} {
		result := make(chan bool, 1)
		go func() { result <- done() }()
		select {
		case ok := <-result:
			if !ok {
				t.Fatal("the write succeeded")
			}
		case <-time.After(10 * time.Second):
			t.Fatal("the suspended process holds the agent")
		}
	}
}
