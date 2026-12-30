package winproc

import (
	"fmt"

	"golang.org/x/sys/windows"
)

// StartContained puts a process that was created suspended in a job object and lets it run, so the job always ends it and everything it
// starts. A process that cannot be put in the job never runs: it is ended, and its handles are closed. The thread handle is always closed.
func StartContained(job windows.Handle, process windows.ProcessInformation) error {
	err := windows.AssignProcessToJobObject(job, process.Process)
	if err != nil {
		err = fmt.Errorf("contain the process: %w", err)
	} else if _, err = windows.ResumeThread(process.Thread); err != nil {
		err = fmt.Errorf("start the process: %w", err)
	}
	_ = windows.CloseHandle(process.Thread)
	if err != nil {
		_ = windows.TerminateProcess(process.Process, 1)
		_ = windows.CloseHandle(process.Process)
	}
	return err
}
