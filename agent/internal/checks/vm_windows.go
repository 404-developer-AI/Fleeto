//go:build windows

package checks

import (
	"context"
	"errors"

	"github.com/yusufpapurcu/wmi"
)

func virtualMachineState(_ context.Context, name string) []Measurement {
	return virtualMachine(name, func() ([]VirtualMachine, error) {
		var rows []struct {
			Name         string
			ElementName  string
			EnabledState uint16
		}
		if err := wmi.QueryNamespace("SELECT Name, ElementName, EnabledState FROM Msvm_ComputerSystem", &rows, `root\virtualization\v2`); err != nil {
			return nil, errors.New("the virtual machines of Hyper-V could not be read; is this endpoint a Hyper-V host? " + err.Error())
		}
		var machines []VirtualMachine
		for _, row := range rows {
			if vm, ok := HyperVMachine(row.Name, row.ElementName, row.EnabledState); ok {
				machines = append(machines, vm)
			}
		}
		return machines, nil
	})
}
