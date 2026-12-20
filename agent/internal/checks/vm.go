package checks

import (
	"encoding/json"
	"fmt"
	"regexp"
	"strconv"
	"strings"
	"unicode"
)

// The state of a virtual machine as its host sees it (0.9.0, MD-Files/STATUS-PAGES.md): Hyper-V through WMI, Proxmox VE through pvesh. The
// judgement here has no platform; reading the hosts is in vm_windows.go and vm_linux.go.

// The values of a virtual machine check: higher is worse, so a warning threshold of 1 and a critical one of 2 are the defaults.
const (
	VMRunning    = 0
	VMPaused     = 1 // paused, or between two states
	VMNotRunning = 2
)

// VirtualMachine is one virtual machine or container of a host. Value is -1 when the host itself does not know the state.
type VirtualMachine struct {
	ID    string
	Name  string
	Value int
	State string
}

// vmGUID is the Name of a virtual machine in Msvm_ComputerSystem. The host is in the same class, under its own computer name, and the class
// tells them apart only by texts Windows translates.
var vmGUID = regexp.MustCompile(`^[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}$`)

// HyperVMachine judges one row of Msvm_ComputerSystem; ok is false for the host itself.
func HyperVMachine(name, elementName string, enabledState uint16) (vm VirtualMachine, ok bool) {
	if !vmGUID.MatchString(name) {
		return VirtualMachine{}, false
	}
	vm = VirtualMachine{ID: name, Name: elementName}
	switch enabledState {
	case 2:
		vm.Value, vm.State = VMRunning, "running"
	case 3:
		vm.Value, vm.State = VMNotRunning, "off"
	case 6, 32769:
		vm.Value, vm.State = VMNotRunning, "saved"
	case 9, 32768:
		vm.Value, vm.State = VMPaused, "paused"
	case 4, 10, 32770, 32771, 32773, 32774, 32776, 32777:
		vm.Value, vm.State = VMPaused, "starting, stopping or saving"
	default:
		vm.Value, vm.State = -1, fmt.Sprintf("state %d", enabledState)
	}
	return vm, true
}

// ParseProxmoxMachines reads pvesh get /cluster/resources --type vm --output-format json: every virtual machine and container of the whole
// cluster, so one that moved to another node is still found. Templates are left out.
func ParseProxmoxMachines(output []byte) ([]VirtualMachine, error) {
	var rows []struct {
		VMID     int64  `json:"vmid"`
		Name     string `json:"name"`
		Node     string `json:"node"`
		Status   string `json:"status"`
		Template int    `json:"template"`
	}
	if err := json.Unmarshal(output, &rows); err != nil {
		return nil, fmt.Errorf("the output of pvesh cannot be read: %w", err)
	}
	var machines []VirtualMachine
	for _, row := range rows {
		if row.Template != 0 {
			continue
		}
		vm := VirtualMachine{ID: strconv.FormatInt(row.VMID, 10), Name: row.Name, State: row.Status + " on node " + row.Node}
		switch row.Status {
		case "running":
			vm.Value = VMRunning
		case "paused", "suspended", "prelaunch":
			vm.Value = VMPaused
		case "stopped":
			vm.Value = VMNotRunning
		default:
			// "unknown": the node it runs on does not answer the cluster, which says nothing about the virtual machine.
			vm.Value = -1
		}
		machines = append(machines, vm)
	}
	return machines, nil
}

// VMName says whether a name may be in the vm parameter. It is only compared, never passed to a command.
func VMName(name string) bool {
	return name != "" && len([]rune(name)) <= 100 && strings.IndexFunc(name, unicode.IsControl) < 0
}

// VMMeasurement answers a virtual machine check for the name or id the parameter names. A name wins over an id. Of several with one name the
// worst counts. One that is not there is an error, not a stopped one: it may have moved to another host.
func VMMeasurement(machines []VirtualMachine, wanted string) Measurement {
	var found []VirtualMachine
	for _, byName := range []bool{true, false} {
		for _, vm := range machines {
			if (byName && strings.EqualFold(vm.Name, wanted)) || (!byName && strings.EqualFold(vm.ID, wanted)) {
				found = append(found, vm)
			}
		}
		if len(found) > 0 {
			break
		}
	}
	if len(found) == 0 {
		return Measurement{Target: wanted, Error: fmt.Sprintf("virtual machine %s is not on this host", wanted)}
	}
	worst := found[0]
	for _, vm := range found {
		if vm.Value < 0 {
			return Measurement{Target: wanted, Error: fmt.Sprintf("the host does not know the state of virtual machine %s (%s)", wanted, vm.State)}
		}
		if vm.Value > worst.Value {
			worst = vm
		}
	}
	detail := worst.State
	if len(found) > 1 {
		detail += fmt.Sprintf("; %d virtual machines have this name", len(found))
	}
	return Measurement{Target: wanted, Value: float64(worst.Value), Detail: detail}
}

func virtualMachine(wanted string, read func() ([]VirtualMachine, error)) []Measurement {
	wanted = strings.TrimSpace(wanted)
	if !VMName(wanted) {
		return []Measurement{{Error: "the vm parameter must be the name of a virtual machine, at most 100 characters"}}
	}
	machines, err := read()
	if err != nil {
		return []Measurement{{Target: wanted, Error: err.Error()}}
	}
	return []Measurement{VMMeasurement(machines, wanted)}
}
