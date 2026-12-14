//go:build !windows

package patch

import (
	"fmt"
	"io"
)

// SearchMain exists on Windows only: elsewhere a scan runs the package manager, which is a process of its own already.
func SearchMain(_ []string, _ io.Reader, _, stderr io.Writer) int {
	fmt.Fprintln(stderr, "This command exists on Windows only.")
	return 2
}
