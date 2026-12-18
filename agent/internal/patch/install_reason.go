package patch

import (
	"fmt"
	"strings"
)

// The HRESULTs an update commonly fails with, next to those of a search (wua.go).
const (
	hrNotDownloaded       = 0x80246007 // WU_E_DM_NOTDOWNLOADED
	hrHandlerCancelled    = 0x80242008 // WU_E_UH_OPERATIONCANCELLED
	hrNotApplicable       = 0x80240017 // WU_E_NOT_APPLICABLE
	hrSharingViolation    = 0x80070020 // ERROR_SHARING_VIOLATION
	hrDiskFull            = 0x80070070 // ERROR_DISK_FULL
	hrInstallFailure      = 0x80070643 // ERROR_INSTALL_FAILURE
	hrStoreCorrupt        = 0x80073712 // ERROR_SXS_COMPONENT_STORE_CORRUPT
	hrStoreSourceMissing  = 0x800F081F // CBS_E_SOURCE_MISSING
	hrStorePackageMissing = 0x800F0831 // CBS_E_STORE_CORRUPTION
)

// maxReasons bounds how many different causes the error of a job names; the output has them all.
const maxReasons = 2

// updateReason states in words why an update was not installed, with the next step. Empty for a code Fleeto does not know: the output
// has the code, and a guess would send a technician the wrong way. restart: the endpoint waits for a restart.
func updateReason(code uint32, restart bool) string {
	var text string
	switch code {
	case hrNotDownloaded:
		text = "Windows does not have the files of the update, also when it reported the download as succeeded (%s). Install it again; " +
			"when that fails too, renew the download folder of Windows Update (SoftwareDistribution)."
	case hrSharingViolation:
		text = "Another program kept the files of the update open, often a virus scanner (%s). Check whether two virus scanners run on the " +
			"endpoint, then install it again."
	case hrDiskFull:
		text = "The disk is full (%s). Free up space on the system drive, then install it again."
	case hrStoreCorrupt, hrStoreSourceMissing, hrStorePackageMissing:
		text = "The component store of Windows is damaged (%s). Repair it with DISM /Online /Cleanup-Image /RestoreHealth, then install the " +
			"update again."
	case hrNotApplicable:
		text = "Windows says the update does not apply to this endpoint (%s)."
	case hrInstallFailure:
		text = "The installer of the update itself failed (%s). The log of that product on the endpoint says why."
	case hrAccessDenied:
		text = "Windows refused access to a file or a setting the update needs (%s). Check whether security software blocks it."
	case hrServiceStop:
		text = "The Windows Update service stopped during the installation (%s). Install the update again."
	case hrCallCancelled, hrHandlerCancelled:
		// Hercules on 2026-12-18: SQL Server setup refuses to start while an earlier update waits for a restart.
		text = "Windows cancelled the installation (%s). Install the update again."
		if restart {
			text = "Restart the endpoint first: Windows cancelled the installation while the endpoint waits for a restart (%s). SQL Server " +
				"updates, for example, do not start before it. Install the update again after the restart."
		}
	case hrShutdownInProgress:
		text = "Windows was shutting down (%s). Install the update again."
	case hrNameNotResolved, hrInetNameNotResolved, hrInetCannotConnect, hrInetConnectionAborted, hrInetConnectionReset, hrEndpointUnreachable,
		hrNoConnection, hrInetTimeout, hrRequestTimeout, hrGatewayTimeout:
		text = "The update could not be downloaded, because the endpoint did not reach the update server (%s). Check its network, DNS and proxy."
	default:
		return ""
	}
	return fmt.Sprintf(text, fmt.Sprintf("0x%08X", code))
}

// failureCauses collects why the updates of one installation failed, in the order they failed.
type failureCauses struct {
	codes []uint32
	// restart: the endpoint waits for a restart.
	restart bool
	count   map[uint32]int
}

func (f *failureCauses) add(code uint32) {
	if f.count == nil {
		f.count = map[uint32]int{}
	}
	if f.count[code] == 0 {
		f.codes = append(f.codes, code)
	}
	f.count[code]++
}

// say writes every cause Fleeto knows once to the output, with the number of updates it holds for.
func (f *failureCauses) say(out *installOutput) {
	for _, code := range f.codes {
		if reason := updateReason(code, f.restart); reason != "" {
			noun := "updates"
			if f.count[code] == 1 {
				noun = "update"
			}
			out.say("Why %d %s failed: %s", f.count[code], noun, reason)
		}
	}
}

// summary is the error of the job: the causes in words, or empty when Fleeto knows none, so the server points to the output.
func (f *failureCauses) summary() string {
	var reasons []string
	for _, code := range f.codes {
		// Both codes of a cancelled installation say the same: one is enough.
		if code == hrHandlerCancelled && f.count[hrCallCancelled] > 0 {
			continue
		}
		if reason := updateReason(code, f.restart); reason != "" && len(reasons) < maxReasons {
			reasons = append(reasons, reason)
		}
	}
	return strings.Join(reasons, " ")
}
