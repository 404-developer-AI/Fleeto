//go:build windows

package svcctl

import "testing"

// Kill compares the process image with the binary of the service command line (0.9.0), so it must read that binary right.
func TestExecutableOfReadsTheBinaryOfACommandLine(t *testing.T) {
	cases := map[string]string{
		`"C:\Program Files\Fleeto\fleeto-agent.exe" run`: `C:\Program Files\Fleeto\fleeto-agent.exe`,
		`C:\Fleeto\fleeto-watchdog.exe run`:              `C:\Fleeto\fleeto-watchdog.exe`,
		`C:\Fleeto\fleeto-agent.exe`:                     `C:\Fleeto\fleeto-agent.exe`,
	}
	for commandLine, want := range cases {
		if got := ExecutableOf(commandLine); got != want {
			t.Errorf("ExecutableOf(%q) = %q, want %q", commandLine, got, want)
		}
	}
}
