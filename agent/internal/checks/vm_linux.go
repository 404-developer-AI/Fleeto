//go:build linux

package checks

import (
	"context"
	"errors"
	"os/exec"
	"time"
)

const pveshTimeout = 30 * time.Second

func virtualMachineState(ctx context.Context, name string) []Measurement {
	return virtualMachine(name, func() ([]VirtualMachine, error) {
		tool, err := exec.LookPath("pvesh")
		if err != nil {
			return nil, errors.New("this endpoint is not a Proxmox VE host")
		}
		runCtx, cancel := context.WithTimeout(ctx, pveshTimeout)
		defer cancel()
		// #nosec G204 -- pvesh with fixed arguments.
		output, err := exec.CommandContext(runCtx, tool, "get", "/cluster/resources", "--type", "vm", "--output-format", "json").Output()
		if err != nil {
			return nil, errors.New("pvesh could not list the virtual machines: " + err.Error())
		}
		return ParseProxmoxMachines(output)
	})
}
