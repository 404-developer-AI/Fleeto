//go:build !windows && !linux

package jobs

// osNobodySignedIn is not known on platforms without a supported agent.
func osNobodySignedIn() (bool, error) { return false, ErrNoUserSignedIn }
