//go:build !linux && !windows

package checks

import "context"

func virtualMachineState(context.Context, string) []Measurement {
	return []Measurement{{Error: "this check runs on Hyper-V and Proxmox VE hosts only"}}
}
