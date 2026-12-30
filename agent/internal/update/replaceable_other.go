//go:build !windows

package update

// checkReplaceable finds nothing on these platforms: a file that is open elsewhere can always be renamed and replaced.
func checkReplaceable(exe, previous, next string) error { return nil }

// fileHolders is only known on Windows, where an open file can keep others out.
func fileHolders(string) string { return "" }
