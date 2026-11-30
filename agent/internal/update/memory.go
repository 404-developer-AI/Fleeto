package update

import (
	"encoding/json"
	"os"
	"path/filepath"
	"sync"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
)

// MemoryFileName remembers failed versions and retry times across restarts, in the installer's state directory.
const MemoryFileName = "update-state.json"

// Memory is what an installer remembers per component: a version that was rolled back is never tried again (a newer release is), and
// after a failure the next attempt waits. A user can roll a release out again (0.9.0): the installer then forgets both for that version and
// installs it regardless of the update ring until it is installed or rolled back again, and handles each retry id once.
type Memory struct {
	path   string
	access platform.Access
	mu     sync.Mutex
	data   memoryData
}

type memoryData struct {
	RolledBack  map[string]string    `json:"rolledBack,omitempty"`
	NextAttempt map[string]time.Time `json:"nextAttempt,omitempty"`
	// Retrying is the version per component a user rolled out again; it is installed regardless of the update ring.
	Retrying map[string]string `json:"retrying,omitempty"`
	// HandledRetries are the retry ids already acted on, newest last.
	HandledRetries []string `json:"handledRetries,omitempty"`
}

// maxHandledRetries bounds the remembered retry ids; a retry is valid for a day, so a few are plenty.
const maxHandledRetries = 20

// OpenMemory loads the memory of dir; a missing or damaged file starts empty.
func OpenMemory(dir string, access platform.Access) *Memory {
	m := &Memory{path: filepath.Join(dir, MemoryFileName), access: access}
	if data, err := os.ReadFile(m.path); err == nil && len(data) < 64*1024 {
		_ = json.Unmarshal(data, &m.data)
	}
	return m
}

// RolledBack reports whether version of component was rolled back before.
func (m *Memory) RolledBack(component, version string) bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.data.RolledBack[component] == version
}

// MayAttempt reports whether the retry wait of component has passed.
func (m *Memory) MayAttempt(component string, now time.Time) bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	return !now.Before(m.data.NextAttempt[component])
}

// NextAttempt is the earliest next attempt for component; the zero time when there is no wait.
func (m *Memory) NextAttempt(component string) time.Time {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.data.NextAttempt[component]
}

// RecordRollback remembers a rolled back version; a retry of it ends with it.
func (m *Memory) RecordRollback(component, version string) {
	m.update(func(d *memoryData) {
		if d.RolledBack == nil {
			d.RolledBack = map[string]string{}
		}
		d.RolledBack[component] = version
		if d.Retrying[component] == version {
			delete(d.Retrying, component)
		}
	})
}

// Retrying reports whether a user rolled version of component out again and it has not been installed or rolled back since.
func (m *Memory) Retrying(component, version string) bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	return version != "" && m.data.Retrying[component] == version
}

// StartRetry acts on a retry id once: for version of component it forgets a rollback and the wait for the next attempt, and marks the
// version as rolled out again. Returns false when the id was handled before.
func (m *Memory) StartRetry(id, component, version string) bool {
	m.mu.Lock()
	for _, handled := range m.data.HandledRetries {
		if handled == id {
			m.mu.Unlock()
			return false
		}
	}
	m.mu.Unlock()
	m.update(func(d *memoryData) {
		d.HandledRetries = append(d.HandledRetries, id)
		if len(d.HandledRetries) > maxHandledRetries {
			d.HandledRetries = append([]string(nil), d.HandledRetries[len(d.HandledRetries)-maxHandledRetries:]...)
		}
		if d.RolledBack[component] == version {
			delete(d.RolledBack, component)
		}
		delete(d.NextAttempt, component)
		if d.Retrying == nil {
			d.Retrying = map[string]string{}
		}
		d.Retrying[component] = version
	})
	return true
}

// RetryAt sets the earliest next attempt for component.
func (m *Memory) RetryAt(component string, at time.Time) {
	m.update(func(d *memoryData) {
		if d.NextAttempt == nil {
			d.NextAttempt = map[string]time.Time{}
		}
		d.NextAttempt[component] = at.UTC()
	})
}

// Clear forgets the retry wait and a retry of component after a successful installation.
func (m *Memory) Clear(component string) {
	m.update(func(d *memoryData) {
		delete(d.NextAttempt, component)
		delete(d.Retrying, component)
	})
}

func (m *Memory) update(fn func(*memoryData)) {
	m.mu.Lock()
	defer m.mu.Unlock()
	fn(&m.data)
	if data, err := json.Marshal(m.data); err == nil {
		_ = platform.WriteFileAtomic(m.path, data, m.access)
	}
}
