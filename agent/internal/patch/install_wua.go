package patch

import (
	"context"
	"fmt"
	"slices"
	"strings"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// The Windows installation through the Windows Update Agent. Everything but the COM calls lives here, so it is tested with a fake
// session on every platform; install_windows.go only makes the calls.

const (
	// OperationResultCode of IDownloadResult, IInstallationResult and IUpdateInstallationResult.
	wuaResultFailed  = 4
	wuaResultAborted = 5

	// installerBusyWait is how long the agent waits for another installation of the Windows Update Agent to end.
	installerBusyWait = 5 * time.Minute
	installerBusyPoll = 15 * time.Second

	problemRestartFirst  = "Restart the endpoint first: Windows has to finish earlier updates with a restart before it installs more."
	problemInstallerBusy = "The Windows Update Agent was busy with another installation for 5 minutes, so nothing was installed. " +
		"It is tried again at the next round."
)

// wuaUpdateResult is one IUpdateDownloadResult or IUpdateInstallationResult.
type wuaUpdateResult struct {
	ResultCode     int64
	HResult        uint32
	RebootRequired bool
}

// wuaOperation is one IDownloadResult or IInstallationResult; Updates are in the order of the collection.
type wuaOperation struct {
	ResultCode     int64
	HResult        uint32
	RebootRequired bool
	Updates        []wuaUpdateResult
}

// wuaInstallSession is what an installation needs of the Windows Update Agent, on top of the search of a scan.
type wuaInstallSession interface {
	wuaSession
	// Forget drops the results of earlier searches, before the search of a new pass.
	Forget()
	// Collect puts the updates of the last Search with these ids ("UpdateID:RevisionNumber") in the collection of the installation
	// and accepts their license terms. It returns the ids it took, in the order of the collection.
	Collect(ids []string) ([]string, error)
	// Download runs IUpdateDownloader.Download for the collection.
	Download() (wuaOperation, error)
	// Downloaded is IUpdate.IsDownloaded of every update of the collection, in its order: whether Windows really has the files.
	Downloaded() ([]bool, error)
	// InstallerBusy is IUpdateInstaller.IsBusy.
	InstallerBusy() (bool, error)
	// RebootRequiredBeforeInstallation is IUpdateInstaller.RebootRequiredBeforeInstallation.
	RebootRequiredBeforeInstallation() (bool, error)
	// Install runs IUpdateInstaller.Install for the collection.
	Install() (wuaOperation, error)
}

// resultName is an OperationResultCode in words.
func resultName(code int64) string {
	switch code {
	case 0:
		return "Not started"
	case 1:
		return "In progress"
	case wuaResultSucceeded:
		return "Succeeded"
	case wuaResultSucceededWithErrors:
		return "Succeeded with errors"
	case wuaResultFailed:
		return "Failed"
	case wuaResultAborted:
		return "Aborted"
	}
	return fmt.Sprintf("Result %d", code)
}

// succeeded: a result of 2 or 3 is an installed update.
func succeeded(code int64) bool {
	return code == wuaResultSucceeded || code == wuaResultSucceededWithErrors
}

const (
	// repeatSearchTries and repeatSearchWait: after a restart the network or the update service may not answer at once.
	repeatSearchTries = 3
	repeatSearchWait  = time.Minute

	productOptionsKey = `SYSTEM\CurrentControlSet\Control\ProductOptions`

	problemFeatureUpdate = "A feature update replaces the version of Windows. This job does not say that it may, so it was not installed. " +
		"Start a deployment with the feature update alone."
	problemFeatureUpdateLimits = "The Windows Update Agent describes this update otherwise than the last scan did, and the patch policy does not " +
		"allow that, so it was not installed. Scan the endpoint again; a version the policy does not allow can be deployed by hand."
	problemFeatureUpdateServer = "A feature update replaces the version of Windows. Fleeto never installs one on Windows Server, where it is " +
		"another product version with its own license."
)

// windowsServer reports whether this is an edition of Windows Server; an endpoint that cannot say so counts as one.
func windowsServer(reg registryReader) bool {
	product, ok := reg.String(productOptionsKey, "ProductType")
	return !ok || !strings.EqualFold(strings.TrimSpace(product), "WinNT")
}

// installWUAPasses runs the passes of a job: a search and an installation, and again while a pass installed something, the job has passes
// left, no restart is needed first and its time is not up. After a restart the job continues here from opts.Progress. A search that fails
// in a later pass fails nothing: what was installed stays installed, and the next round finds the rest.
func installWUAPasses(ctx context.Context, sess wuaInstallSession, reg registryReader, job *agentv1.PatchInstallJob, opts InstallOptions,
	out *installOutput, wait func(time.Duration)) InstallResult {
	total := InstallResult{Progress: opts.Progress}
	for {
		var result InstallResult
		if total.Progress.Passes == 0 {
			result = installWUA(ctx, sess, reg, job, opts.Drivers, out, wait)
		} else {
			result = repeatWUA(ctx, sess, reg, job, opts, total.Progress, out, wait)
		}
		total.Installed += result.Installed
		total.RestartRequired = result.RestartRequired
		total.ExitCode = max(total.ExitCode, result.ExitCode)
		total.Error = firstNonEmpty(total.Error, result.Error)
		total.ShuttingDown = result.ShuttingDown
		total.Progress.Passes++
		total.Progress.Tried = append(total.Progress.Tried, result.Progress.Tried...)
		if result.Installed == 0 || result.RestartRequired || result.ShuttingDown || !SearchesAgain(job, total.Progress) || ctx.Err() != nil ||
			(!opts.Deadline.IsZero() && !time.Now().Before(opts.Deadline)) {
			return total
		}
	}
}

// repeatWUA is a pass after the first: what the filter selects of a new search and this job did not try yet.
func repeatWUA(ctx context.Context, sess wuaInstallSession, reg registryReader, job *agentv1.PatchInstallJob, opts InstallOptions,
	progress Progress, out *installOutput, wait func(time.Duration)) InstallResult {
	filter := job.GetFilter()
	if job.GetRepeatFilter() != nil {
		filter = job.GetRepeatFilter()
	}
	out.say("Searching again for updates that appeared after the installation (pass %d of %d).", progress.Passes+1, min(job.GetMaxPasses(), MaxPasses))
	var report *agentv1.PatchScanReport
	for try := 1; ; try++ {
		sess.Forget()
		var failed bool
		report, failed = scanWUAChecked(sess, reg, opts.Drivers || filter.GetIncludeDrivers())
		if report.GetProblem() != "" {
			out.say("The search reported: %s", report.GetProblem())
		}
		if !failed {
			break
		}
		if try >= repeatSearchTries || ctx.Err() != nil {
			out.say("The search failed, so this installation ends here; the next one installs what is still missing.")
			return InstallResult{RestartRequired: report.GetRestartRequired()}
		}
		wait(repeatSearchWait)
	}
	sel := Select(&agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING, Filter: filter}, report)
	tried := map[string]bool{}
	for _, id := range progress.Tried {
		tried[id] = true
	}
	var targets []Target
	for _, t := range sel.Targets {
		if !tried[t.ID] {
			targets = append(targets, t)
		}
	}
	// The updates left out were reported by the first pass.
	return installSelected(ctx, sess, reg, Selection{Targets: targets}, report, "No further updates appeared.", out, wait)
}

// installWUA runs one installation against a session. The search before it includes drivers when the job's filter includes them
// or the applied configuration scans them (configDrivers), so a driver the Patches tab lists can be installed by name. wait sleeps
// between the looks at a busy installer.
func installWUA(ctx context.Context, sess wuaInstallSession, reg registryReader, job *agentv1.PatchInstallJob, configDrivers bool,
	out *installOutput, wait func(time.Duration)) InstallResult {
	out.say("Searching for missing updates with the Windows Update Agent.")
	report, failed := scanWUAChecked(sess, reg, configDrivers || job.GetFilter().GetIncludeDrivers())
	if report.GetProblem() != "" {
		out.say("The search reported: %s", report.GetProblem())
	}
	if failed {
		return failAll(out, job, "The search before the installation failed, so nothing was installed: "+report.GetProblem())
	}
	if ctx.Err() != nil {
		return failAll(out, job, "The agent stopped before the installation started; nothing was installed.")
	}
	if job.GetFeatureUpdate() && windowsServer(reg) {
		return failAll(out, job, problemFeatureUpdateServer)
	}
	sel := Select(job, report)
	if len(sel.Refused) > 0 {
		out.say("%s", sel.RefusedReason)
	}
	return installSelected(ctx, sess, reg, sel, report, "Nothing to install: no selected update is missing.", out, wait)
}

// installSelected downloads and installs a selection of the last search and reports every update. Its result names what it tried.
func installSelected(ctx context.Context, sess wuaInstallSession, reg registryReader, sel Selection, report *agentv1.PatchScanReport,
	nothing string, out *installOutput, wait func(time.Duration)) InstallResult {
	result := installTargets(ctx, sess, reg, sel, report, nothing, out, wait)
	for _, t := range sel.Targets {
		result.Progress.Tried = append(result.Progress.Tried, t.ID)
	}
	return result
}

func installTargets(ctx context.Context, sess wuaInstallSession, reg registryReader, sel Selection, report *agentv1.PatchScanReport,
	nothing string, out *installOutput, wait func(time.Duration)) InstallResult {
	targets, invalid := validWindowsTargets(sel.Targets)
	invalid = append(invalid, sel.Refused...)
	if len(targets) == 0 {
		if len(invalid) == 0 {
			out.say("%s", nothing)
		}
		out.report(invalid, nil, sel.Outcomes)
		return finish(invalid, nil, "", report.GetRestartRequired())
	}

	ids := make([]string, len(targets))
	for i, t := range targets {
		ids[i] = t.ID
	}
	all := append(append([]Target(nil), targets...), invalid...)
	taken, err := sess.Collect(ids)
	if err != nil {
		reason := "The updates could not be prepared for installation: " + err.Error()
		out.say("%s", reason)
		out.report(all, nil, sel.Outcomes)
		return finish(all, nil, reason, report.GetRestartRequired())
	}
	byID := map[string]Target{}
	for _, t := range targets {
		byID[t.ID] = t
	}
	if len(taken) == 0 {
		reason := "None of the selected updates was found again in the search."
		out.say("%s", reason)
		out.report(all, nil, sel.Outcomes)
		return finish(all, nil, reason, report.GetRestartRequired())
	}

	out.say("Downloading %d updates.", len(taken))
	download, err := sess.Download()
	if err != nil {
		reason := "The updates could not be downloaded: " + err.Error()
		out.say("%s", reason)
		out.report(all, nil, sel.Outcomes)
		return finish(all, nil, reason, report.GetRestartRequired())
	}
	for i, r := range download.Updates {
		if i < len(taken) && !succeeded(r.ResultCode) {
			out.say("Download of %s: %s (0x%08X)", describe(byID[taken[i]]), resultName(r.ResultCode), r.HResult)
		}
	}
	out.say("Download: %s.", resultName(download.ResultCode))

	// An update Windows has no files of is left out: in the collection it fails, and Windows then does not start the updates after it.
	var causes failureCauses
	ready := downloadedOnly(sess, taken, download)
	if len(ready) < len(taken) {
		for i, id := range taken {
			if !slices.Contains(ready, id) {
				code := downloadCode(download, i)
				causes.add(code)
				out.say("Not installed %s — not downloaded (0x%08X)", describe(byID[id]), code)
			}
		}
		if len(ready) > 0 {
			taken, err = sess.Collect(ready)
		} else {
			taken = nil
		}
		if err != nil || len(taken) == 0 {
			if err != nil {
				out.say("The updates could not be prepared for installation: %s", err.Error())
			}
			causes.say(out)
			out.report(all, nil, sel.Outcomes)
			return finish(all, nil, causes.summary(), report.GetRestartRequired())
		}
	}

	busySince := 0 * time.Second
	for {
		busy, err := sess.InstallerBusy()
		if err != nil || !busy {
			break
		}
		if busySince >= installerBusyWait {
			out.say("%s", problemInstallerBusy)
			out.report(all, nil, sel.Outcomes)
			return finish(all, nil, problemInstallerBusy, report.GetRestartRequired())
		}
		if busySince == 0 {
			out.say("The Windows Update Agent is busy with another installation; waiting up to 5 minutes.")
		}
		wait(installerBusyPoll)
		busySince += installerBusyPoll
	}
	if first, err := sess.RebootRequiredBeforeInstallation(); err == nil && first {
		out.say("%s", problemRestartFirst)
		out.report(all, nil, sel.Outcomes)
		return finish(all, nil, problemRestartFirst, true)
	}
	if ctx.Err() != nil {
		out.say("The agent stopped before the installation started; the updates were downloaded, nothing was installed.")
		out.report(all, nil, sel.Outcomes)
		return finish(all, nil, "The agent stopped before the installation started.", report.GetRestartRequired())
	}

	out.say("Installing %d updates.", len(taken))
	install, err := sess.Install()
	installed := map[string]bool{}
	var toolError string
	shuttingDown := errorCode(err) == hrShutdownInProgress || install.HResult == hrShutdownInProgress
	if err != nil {
		toolError = "The installation failed: " + err.Error()
		out.say("%s", toolError)
	} else {
		for i, id := range taken {
			t := byID[id]
			if i >= len(install.Updates) {
				out.say("%s — no result", describe(t))
				continue
			}
			r := install.Updates[i]
			if succeeded(r.ResultCode) {
				installed[id] = true
				out.say("Installed %s — %s", describe(t), resultName(r.ResultCode))
			} else {
				shuttingDown = shuttingDown || r.HResult == hrShutdownInProgress
				out.say("Not installed %s — %s (0x%08X)", describe(t), resultName(r.ResultCode), r.HResult)
				causes.add(r.HResult)
			}
		}
		out.say("Installation: %s.", resultName(install.ResultCode))
	}
	restart := install.RebootRequired || restartPending(sess, reg)
	causes.restart = restart
	causes.say(out)
	toolError = firstNonEmpty(toolError, causes.summary())
	out.report(all, installed, sel.Outcomes)
	result := finish(all, installed, toolError, restart)
	result.ShuttingDown = shuttingDown && result.ExitCode != 0
	return result
}

// downloadedOnly returns the updates of the collection Windows has the files of. All of them when Windows does not say, and when the
// update service stopped or Windows shuts down: the installation then fails with the code that tells so (PATCHING.md section 20).
func downloadedOnly(sess wuaInstallSession, taken []string, download wuaOperation) []string {
	for _, r := range download.Updates {
		if r.HResult == hrServiceStop || r.HResult == hrShutdownInProgress {
			return taken
		}
	}
	downloaded, err := sess.Downloaded()
	if err != nil || len(downloaded) != len(taken) {
		return taken
	}
	var ready []string
	for i, id := range taken {
		if downloaded[i] {
			ready = append(ready, id)
		}
	}
	return ready
}

// downloadCode is why update i was not downloaded: the code of its download, or "not downloaded" when Windows reported none.
func downloadCode(download wuaOperation, i int) uint32 {
	if i < len(download.Updates) && !succeeded(download.Updates[i].ResultCode) && download.Updates[i].HResult != 0 {
		return download.Updates[i].HResult
	}
	return hrNotDownloaded
}

// validWindowsTargets keeps the targets with an update identity of the scan's form.
func validWindowsTargets(targets []Target) (valid, invalid []Target) {
	for _, t := range targets {
		if validUpdateID(EngineWindowsUpdate, t.ID) {
			valid = append(valid, t)
		} else {
			invalid = append(invalid, t)
		}
	}
	return valid, invalid
}

// describe names an update in the output: its KB number and title.
func describe(t Target) string {
	title := cut(t.Title, maxTitleLen)
	if t.KB != "" && !strings.Contains(title, t.KB) {
		return t.KB + " " + title
	}
	if title == "" {
		return t.ID
	}
	return title
}
