package checks

import (
	"strings"
	"testing"
)

const proxmoxResources = `[
 {"id":"qemu/100","type":"qemu","vmid":100,"name":"mail","node":"pve1","status":"running","template":0,"uptime":12},
 {"id":"lxc/101","type":"lxc","vmid":101,"name":"web","node":"pve2","status":"stopped","template":0},
 {"id":"qemu/102","type":"qemu","vmid":102,"name":"db","node":"pve3","status":"unknown","template":0},
 {"id":"qemu/103","type":"qemu","vmid":103,"name":"twin","node":"pve1","status":"running"},
 {"id":"qemu/104","type":"qemu","vmid":104,"name":"twin","node":"pve1","status":"stopped"},
 {"id":"qemu/105","type":"qemu","vmid":105,"name":"100","node":"pve1","status":"stopped"},
 {"id":"qemu/900","type":"qemu","vmid":900,"name":"golden","node":"pve1","status":"stopped","template":1}]`

func TestProxmoxVirtualMachines(t *testing.T) {
	machines, err := ParseProxmoxMachines([]byte(proxmoxResources))
	if err != nil {
		t.Fatal(err)
	}
	for _, test := range []struct {
		wanted string
		value  float64
		failed bool
	}{
		{"mail", VMRunning, false},
		{"MAIL", VMRunning, false},
		{"web", VMNotRunning, false},
		{"101", VMNotRunning, false},
		{"twin", VMNotRunning, false}, // the worst of two with one name
		{"100", VMNotRunning, false},  // a name wins over an id
		{"db", 0, true},               // its node does not answer: nothing is known about it
		{"golden", 0, true},           // a template never runs
		{"gone", 0, true},             // moved or deleted: not the same as stopped
	} {
		m := VMMeasurement(machines, test.wanted)
		if (m.Error != "") != test.failed || (!test.failed && m.Value != test.value) || m.Target != test.wanted {
			t.Errorf("%s: got %+v", test.wanted, m)
		}
	}
	if _, err := ParseProxmoxMachines([]byte("no quorum")); err == nil {
		t.Error("output that is not JSON was accepted")
	}
}

func TestHyperVVirtualMachines(t *testing.T) {
	const id = "0B5F6F1C-6B6D-4F5B-9F8E-1B2C3D4E5F60"
	if _, ok := HyperVMachine("HV-01", "HV-01", 2); ok {
		t.Error("the host itself was taken for a virtual machine")
	}
	for state, value := range map[uint16]int{2: VMRunning, 3: VMNotRunning, 6: VMNotRunning, 9: VMPaused, 10: VMPaused, 32768: VMPaused, 32769: VMNotRunning, 0: -1, 5: -1} {
		vm, ok := HyperVMachine(id, "Mail server", state)
		if !ok || vm.Value != value || vm.Name != "Mail server" {
			t.Errorf("state %d: got %+v", state, vm)
		}
	}
}

func TestVirtualMachineParameter(t *testing.T) {
	read := func() ([]VirtualMachine, error) { return []VirtualMachine{{Name: "Mail server", State: "running"}}, nil }
	if m := virtualMachine(" Mail server ", read); len(m) != 1 || m[0].Error != "" || m[0].Target != "Mail server" {
		t.Errorf("got %+v", m)
	}
	for _, name := range []string{"", "a\nb", strings.Repeat("x", 101)} {
		if m := virtualMachine(name, read); m[0].Error == "" {
			t.Errorf("%q was accepted", name)
		}
	}
}
