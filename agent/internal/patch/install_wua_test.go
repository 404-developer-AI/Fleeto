package patch

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"slices"
	"strings"
	"testing"
	"time"

	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// fakeWUAInstall is a Windows Update Agent that installs: it records what it was asked and answers from its fields.
type fakeWUAInstall struct {
	fakeWUA
	collectErr  error
	notFound    []string
	download    wuaOperation
	downloaded  []bool // nil: all of them
	install     wuaOperation
	installErr  error
	busyLooks   int
	rebootFirst bool

	collected []string
	steps     []string
}

func (f *fakeWUAInstall) Collect(ids []string) ([]string, error) {
	f.steps = append(f.steps, "collect")
	if f.collectErr != nil {
		return nil, f.collectErr
	}
	if f.downloaded != nil {
		f.collected = nil
	}
	for _, id := range ids {
		if !slices.Contains(f.notFound, id) {
			f.collected = append(f.collected, id)
		}
	}
	return f.collected, nil
}

func (f *fakeWUAInstall) Forget() {}

func (f *fakeWUAInstall) Download() (wuaOperation, error) {
	f.steps = append(f.steps, "download")
	return f.download, nil
}

func (f *fakeWUAInstall) Downloaded() ([]bool, error) {
	if f.downloaded != nil {
		return f.downloaded, nil
	}
	return slices.Repeat([]bool{true}, len(f.collected)), nil
}

func (f *fakeWUAInstall) InstallerBusy() (bool, error) {
	if f.busyLooks > 0 {
		f.busyLooks--
		return true, nil
	}
	return false, nil
}

func (f *fakeWUAInstall) RebootRequiredBeforeInstallation() (bool, error) { return f.rebootFirst, nil }

func (f *fakeWUAInstall) Install() (wuaOperation, error) {
	f.steps = append(f.steps, "install")
	return f.install, f.installErr
}

const (
	cuID       = "0b6a4e2c-1d3f-4a5b-8c7d-9e0f1a2b3c4d"
	defenderID = "6f1d3c1e-5a4b-4f7e-9a31-2b8f0c1d2e3f"
)

func wuaWithTwoUpdates() *fakeWUAInstall {
	f := &fakeWUAInstall{}
	f.result = wuaSearchResult{ResultCode: wuaResultSucceeded, Updates: []wuaUpdate{
		{UpdateID: cuID, RevisionNumber: 200, Title: "2026-10 Cumulative Update for Windows 11 (KB5031354)", KBArticleIDs: []string{"5031354"},
			RebootBehavior: 1, Categories: []wuaCategory{{ID: "0fa1201d-4330-4fa8-8ae9-b877473b6441", Type: "UpdateClassification"}}},
		{UpdateID: defenderID, RevisionNumber: 1, Title: "Security Intelligence Update for Microsoft Defender Antivirus",
			Categories: []wuaCategory{{ID: "e0789628-ce08-4437-be74-2495b842f43b", Type: "UpdateClassification"}}},
	}}
	f.download = wuaOperation{ResultCode: wuaResultSucceeded, Updates: []wuaUpdateResult{{ResultCode: 2}, {ResultCode: 2}}}
	f.install = wuaOperation{ResultCode: wuaResultSucceededWithErrors, RebootRequired: true,
		Updates: []wuaUpdateResult{{ResultCode: 2, RebootRequired: true}, {ResultCode: 4, HResult: 0x80242016}}}
	return f
}

func runWUA(t *testing.T, f *fakeWUAInstall, job *agentv1.PatchInstallJob) (InstallResult, string, []time.Duration) {
	t.Helper()
	var buf bytes.Buffer
	var waits []time.Duration
	result := installWUA(context.Background(), f, fakeRegistry{}, job, false, newInstallOutput(&buf, &buf), func(d time.Duration) { waits = append(waits, d) })
	return result, buf.String(), waits
}

func TestWindowsInstallsDownloadsAndReportsPerUpdate(t *testing.T) {
	f := wuaWithTwoUpdates()
	result, out, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if !slices.Equal(f.steps, []string{"collect", "download", "install"}) {
		t.Fatalf("steps %v", f.steps)
	}
	if !slices.Equal(f.collected, []string{cuID + ":200", defenderID + ":1"}) {
		t.Fatalf("collected %v", f.collected)
	}
	for _, want := range []string{
		"Installed 2026-10 Cumulative Update for Windows 11 (KB5031354) — Succeeded",
		"Not installed Security Intelligence Update for Microsoft Defender Antivirus — Failed (0x80242016)",
		"fleeto-patch: installed " + cuID + ":200 2026-10 Cumulative Update for Windows 11 (KB5031354)\n",
		"fleeto-patch: failed " + defenderID + ":1 Security Intelligence Update",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("output lacks %q:\n%s", want, out)
		}
	}
	if result.ExitCode != 1 || result.Installed != 1 || !result.RestartRequired {
		t.Fatalf("result %+v", result)
	}
}

// The captured failure of LP-DW-05 on 2026-12-14: Windows restarted during the installation (PATCHING.md section 20).
func TestWindowsRecognisesAShutdownByItsErrorOnly(t *testing.T) {
	codes := map[uint32]bool{hrShutdownInProgress: true, hrServiceStop: false, 0x80242016: false}
	for code, want := range codes {
		f := wuaWithTwoUpdates()
		f.install = wuaOperation{ResultCode: 4, Updates: []wuaUpdateResult{{ResultCode: 4, HResult: code}, {ResultCode: 4, HResult: code}}}
		result, _, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
		if result.ShuttingDown != want || result.ExitCode != 1 {
			t.Errorf("0x%08X: shutting down %v, exit %d", code, result.ShuttingDown, result.ExitCode)
		}
	}
	f := wuaWithTwoUpdates()
	f.installErr = &wuaError{Code: hrShutdownInProgress}
	if result, _, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING}); !result.ShuttingDown {
		t.Error("an installation that fails as a whole says so too")
	}
}

func TestWindowsRefusesWhileARestartMustComeFirst(t *testing.T) {
	f := wuaWithTwoUpdates()
	f.rebootFirst = true
	result, out, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if slices.Contains(f.steps, "install") || result.ExitCode != 1 || result.Error != problemRestartFirst || !result.RestartRequired {
		t.Fatalf("steps %v, result %+v", f.steps, result)
	}
	if !strings.Contains(out, "Restart the endpoint first") || strings.Contains(out, "fleeto-patch: installed") {
		t.Fatalf("output:\n%s", out)
	}
}

func TestWindowsWaitsForABusyInstallerAndGivesUpAfterFiveMinutes(t *testing.T) {
	f := wuaWithTwoUpdates()
	f.busyLooks = 2
	result, _, waits := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if len(waits) != 2 || !slices.Contains(f.steps, "install") || result.Installed != 1 {
		t.Fatalf("waits %v, steps %v, result %+v", waits, f.steps, result)
	}

	stuck := wuaWithTwoUpdates()
	stuck.busyLooks = 1000
	result, out, waits := runWUA(t, stuck, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if slices.Contains(stuck.steps, "install") || result.Error != problemInstallerBusy || len(waits) != int(installerBusyWait/installerBusyPoll) {
		t.Fatalf("waits %d, steps %v, result %+v", len(waits), stuck.steps, result)
	}
	if !strings.Contains(out, "fleeto-patch: failed "+cuID+":200") {
		t.Fatalf("output:\n%s", out)
	}
}

func TestWindowsNamedUpdatesThatAreNotMissingOrNotFoundAgain(t *testing.T) {
	f := wuaWithTwoUpdates()
	f.notFound = []string{defenderID + ":1"}
	other := "11111111-2222-3333-4444-555555555555:7"
	f.install = wuaOperation{ResultCode: 2, Updates: []wuaUpdateResult{{ResultCode: 2}}}
	result, out, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED,
		Updates: []*agentv1.PatchInstallUpdate{{Id: cuID + ":200", Title: "KB5031354"}, {Id: defenderID + ":1", Title: "Defender"},
			{Id: other, Title: "Older update"}}})
	for _, want := range []string{"fleeto-patch: installed " + cuID + ":200 KB5031354\n", "fleeto-patch: failed " + defenderID + ":1 Defender\n",
		"fleeto-patch: not-missing " + other + " Older update\n"} {
		if !strings.Contains(out, want) {
			t.Errorf("output lacks %q:\n%s", want, out)
		}
	}
	if result.ExitCode != 1 || result.RestartRequired {
		t.Fatalf("result %+v", result)
	}
}

func TestWindowsSearchFailureInstallsNothing(t *testing.T) {
	f := wuaWithTwoUpdates()
	f.searchErr = &wuaError{Op: "Search", Code: hrNoConnection, Err: errors.New("no connection")}
	result, _, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if len(f.steps) != 0 || result.ExitCode != 1 || !strings.Contains(result.Error, "could not be reached") {
		t.Fatalf("steps %v, result %+v", f.steps, result)
	}
}

func TestWindowsNothingMissingSucceedsAndReportsAPendingRestart(t *testing.T) {
	f := &fakeWUAInstall{}
	f.reboot = true
	result, out, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if len(f.steps) != 0 || result.ExitCode != 0 || !result.RestartRequired || !strings.Contains(out, "Nothing to install") {
		t.Fatalf("steps %v, result %+v", f.steps, result)
	}
}

func TestWindowsInstallationSearchesDriversWhenTheJobOrTheConfigurationIncludesThem(t *testing.T) {
	driverID := "77777777-1d3f-4a5b-8c7d-9e0f1a2b3c4d"
	newFake := func() *fakeWUAInstall {
		f := wuaWithTwoUpdates()
		f.driverResult = wuaSearchResult{ResultCode: wuaResultSucceeded, Updates: []wuaUpdate{{UpdateID: driverID, RevisionNumber: 4,
			Title: "Intel - Display - 31.0.101", Type: 2}}}
		f.download.Updates = append(f.download.Updates, wuaUpdateResult{ResultCode: 2})
		f.install.Updates = append(f.install.Updates, wuaUpdateResult{ResultCode: 2})
		return f
	}
	all := agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING
	cases := []struct {
		name          string
		filter        *agentv1.PatchInstallFilter
		configDrivers bool
		searches      int
		driver        bool
	}{
		{"neither", nil, false, 1, false},
		{"the job's filter", &agentv1.PatchInstallFilter{IncludeDrivers: true}, false, 2, true},
		// The configuration scans drivers, so they are found; the filter of the job still decides whether one is installed.
		{"the configuration only", nil, true, 2, false},
		{"both", &agentv1.PatchInstallFilter{IncludeDrivers: true}, true, 2, true},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			f := newFake()
			var buf bytes.Buffer
			installWUA(context.Background(), f, fakeRegistry{}, &agentv1.PatchInstallJob{Scope: all, Filter: c.filter}, c.configDrivers,
				newInstallOutput(&buf, &buf), func(time.Duration) {})
			if len(f.searches) != c.searches {
				t.Fatalf("searches %v", f.searches)
			}
			if got := slices.Contains(f.collected, driverID+":4"); got != c.driver {
				t.Fatalf("driver collected %v, want %v (%v)", got, c.driver, f.collected)
			}
		})
	}

	// A driver named by a deployment is found when the configuration scans drivers.
	f := newFake()
	var buf bytes.Buffer
	result := installWUA(context.Background(), f, fakeRegistry{}, &agentv1.PatchInstallJob{
		Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED, Updates: []*agentv1.PatchInstallUpdate{{Id: driverID + ":4"}}},
		true, newInstallOutput(&buf, &buf), func(time.Duration) {})
	if !slices.Equal(f.collected, []string{driverID + ":4"}) || result.Installed != 1 {
		t.Fatalf("collected %v, result %+v\n%s", f.collected, result, buf.String())
	}
}

// passesWUA is a Windows Update Agent whose missing updates change with every search.
type passesWUA struct {
	fakeWUAInstall
	found   [][]wuaUpdate
	errs    []error
	forgets int
	done    []string
}

func (f *passesWUA) Forget() { f.forgets++ }

func (f *passesWUA) Search(criteria string, selection int32, serviceID string) (wuaSearchResult, error) {
	n := len(f.searches)
	f.searches = append(f.searches, criteria)
	if n < len(f.errs) && f.errs[n] != nil {
		return wuaSearchResult{}, f.errs[n]
	}
	return wuaSearchResult{ResultCode: wuaResultSucceeded, Updates: f.found[min(n, len(f.found)-1)]}, nil
}

func (f *passesWUA) Collect(ids []string) ([]string, error) { f.collected = ids; return ids, nil }

func (f *passesWUA) Install() (wuaOperation, error) {
	op := wuaOperation{ResultCode: wuaResultSucceeded, RebootRequired: f.install.RebootRequired}
	for _, id := range f.collected {
		f.done = append(f.done, id)
		op.Updates = append(op.Updates, wuaUpdateResult{ResultCode: wuaResultSucceeded})
	}
	return op, nil
}

func guid(n int) string { return fmt.Sprintf("%08d-0000-0000-0000-000000000000", n) }

func update(n int, title, classification string) wuaUpdate {
	u := wuaUpdate{UpdateID: guid(n), RevisionNumber: 1, Title: title,
		LastDeploymentChangeTime: time.Date(2013, 9, 10, 17, 0, 0, 0, time.UTC)}
	if classification != "" {
		u.Categories = []wuaCategory{{ID: classification, Type: "UpdateClassification"}}
	}
	return u
}

const (
	securityClass = "0fa1201d-4330-4fa8-8ae9-b877473b6441"
	upgradesClass = "3689bdc8-b205-4af4-8d4a-a63924c5e9d5"
)

func allMissing(passes uint32) *agentv1.PatchInstallJob {
	return &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING, MaxPasses: passes}
}

func runPasses(f *passesWUA, reg fakeRegistry, job *agentv1.PatchInstallJob, opts InstallOptions) (InstallResult, string) {
	var buf bytes.Buffer
	result := installWUAPasses(context.Background(), f, reg, job, opts, newInstallOutput(&buf, &buf), func(time.Duration) {})
	return result, buf.String()
}

func TestWindowsSearchesAgainUntilNothingNewAppearsAndNeverTriesAnUpdateTwice(t *testing.T) {
	sp, a, b := update(1, "Office 2007 Service Pack 3", ""), update(2, "Security Update for Office", securityClass), update(3, "Another", securityClass)
	// The service pack keeps being reported: it is not installed again.
	f := &passesWUA{found: [][]wuaUpdate{{sp}, {sp, a}, {sp, a}}}
	result, out := runPasses(f, fakeRegistry{}, allMissing(3), InstallOptions{})
	if !slices.Equal(f.done, []string{guid(1) + ":1", guid(2) + ":1"}) || result.Installed != 2 || result.ExitCode != 0 || result.Progress.Passes != 3 {
		t.Fatalf("installed %v, result %+v\n%s", f.done, result, out)
	}
	if strings.Count(out, linePrefix+StatusInstalled) != 2 || !strings.Contains(out, "No further updates appeared.") {
		t.Fatalf("output:\n%s", out)
	}

	// New updates keep appearing: the job stops after its passes.
	f = &passesWUA{found: [][]wuaUpdate{{sp}, {a}, {b}, {update(4, "Never reached", securityClass)}}}
	if result, _ = runPasses(f, fakeRegistry{}, allMissing(3), InstallOptions{}); len(f.done) != 3 || result.Progress.Passes != 3 {
		t.Fatalf("installed %v, result %+v", f.done, result)
	}

	// A job of an older server does one pass, and so does one whose time is up.
	for _, c := range []struct {
		passes uint32
		opts   InstallOptions
	}{{0, InstallOptions{}}, {3, InstallOptions{Deadline: time.Now().Add(-time.Second)}}} {
		f = &passesWUA{found: [][]wuaUpdate{{sp}, {a}}}
		if runPasses(f, fakeRegistry{}, allMissing(c.passes), c.opts); len(f.searches) != 1 {
			t.Fatalf("passes %d: %d searches", c.passes, len(f.searches))
		}
	}
}

func TestWindowsWaitsForTheRestartBeforeItSearchesAgainAndContinuesAfterIt(t *testing.T) {
	sp, a := update(1, "Office 2007 Service Pack 3", ""), update(2, "Security Update for Office", securityClass)
	f := &passesWUA{found: [][]wuaUpdate{{sp}, {a}}}
	f.install.RebootRequired = true
	job := allMissing(3)
	result, _ := runPasses(f, fakeRegistry{}, job, InstallOptions{})
	if len(f.searches) != 1 || !result.RestartRequired || !SearchesAgain(job, result.Progress) || !slices.Equal(result.Progress.Tried, []string{guid(1) + ":1"}) {
		t.Fatalf("searches %d, result %+v", len(f.searches), result)
	}

	// After the restart the search fails at first, then the update that needed the service pack is there.
	after := &passesWUA{found: [][]wuaUpdate{nil, {sp, a}, {a}}, errs: []error{&wuaError{Op: "Search", Code: hrNoConnection}}}
	result, out := runPasses(after, fakeRegistry{}, job, InstallOptions{Progress: result.Progress})
	if !slices.Equal(after.done, []string{guid(2) + ":1"}) || result.Installed != 1 || result.ExitCode != 0 || after.forgets == 0 {
		t.Fatalf("installed %v, result %+v\n%s", after.done, result, out)
	}

	// A search that keeps failing after the restart does not turn the installation into a failure.
	dead := &wuaError{Op: "Search", Code: hrNoConnection}
	broken := &passesWUA{found: [][]wuaUpdate{nil}, errs: []error{dead, dead, dead, dead}}
	result, _ = runPasses(broken, fakeRegistry{}, job, InstallOptions{Progress: Progress{Passes: 1}})
	if result.ExitCode != 0 || result.Error != "" || len(broken.searches) != repeatSearchTries {
		t.Fatalf("searches %d, result %+v", len(broken.searches), result)
	}
}

func TestARepeatedPassFollowsTheFilterOfThePolicyInsteadOfTheListOfTheLastScan(t *testing.T) {
	first := update(1, "Service pack", securityClass)
	recent := update(5, "Too new", securityClass)
	recent.LastDeploymentChangeTime = time.Date(2026, 12, 13, 0, 0, 0, 0, time.UTC)
	f := &passesWUA{found: [][]wuaUpdate{{first}, {update(2, "Old security update", securityClass), update(3, "Silverlight 5 Runtime", securityClass),
		update(4, "Windows 11, version 26H2", upgradesClass), recent, update(6, "Not a security update", "")}}}
	job := allMissing(2)
	job.Filter = &agentv1.PatchInstallFilter{RestrictToIds: true, AllowedIds: []string{guid(1) + ":1"}}
	job.RepeatFilter = &agentv1.PatchInstallFilter{Classifications: []string{"Security Updates"}, ExcludedPatterns: []string{"silverlight*"},
		ReleasedBefore: timestamppb.New(time.Date(2026, 12, 1, 0, 0, 0, 0, time.UTC))}
	if err := ValidateInstallJob(withRestart(job), EngineWindowsUpdate); err != nil {
		t.Fatal(err)
	}
	runPasses(f, fakeRegistry{}, job, InstallOptions{})
	if !slices.Equal(f.done, []string{guid(1) + ":1", guid(2) + ":1"}) {
		t.Fatalf("installed %v", f.done)
	}
}

func withRestart(job *agentv1.PatchInstallJob) *agentv1.PatchInstallJob {
	job.Restart = agentv1.PatchRestart_PATCH_RESTART_NEVER
	return job
}

func TestAFeatureUpdateIsInstalledOnlyByAJobThatSaysSoAndNeverOnAServer(t *testing.T) {
	workstation := fakeRegistry{strings: map[string]string{productOptionsKey + `\ProductType`: "WinNT"}}
	server := fakeRegistry{strings: map[string]string{productOptionsKey + `\ProductType`: "ServerNT"}}
	id := guid(4) + ":1"
	cases := []struct {
		name    string
		reg     fakeRegistry
		allowed bool
		want    string
	}{
		{"a workstation and a job for it", workstation, true, ""},
		{"a workstation without permission", workstation, false, problemFeatureUpdate},
		{"a server", server, true, problemFeatureUpdateServer},
		{"an edition that cannot be read", fakeRegistry{}, true, problemFeatureUpdateServer},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			f := &passesWUA{found: [][]wuaUpdate{{update(4, "Windows 11, version 26H2", upgradesClass)}}}
			result, out := runPasses(f, c.reg, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED,
				Updates: []*agentv1.PatchInstallUpdate{{Id: id, Title: "26H2"}}, FeatureUpdate: c.allowed}, InstallOptions{})
			if c.want == "" {
				if len(f.done) != 1 || result.ExitCode != 0 {
					t.Fatalf("installed %v, result %+v\n%s", f.done, result, out)
				}
				return
			}
			if len(f.done) != 0 || result.ExitCode != 1 || !strings.Contains(out, c.want) || !strings.Contains(out, "fleeto-patch: failed "+id) {
				t.Fatalf("installed %v, result %+v\n%s", f.done, result, out)
			}
		})
	}
}

func TestExcludedPatterns(t *testing.T) {
	for _, c := range []struct {
		pattern, title string
		want           bool
	}{
		{"*silverlight*", "Microsoft Silverlight (KB1)", true}, {"silverlight", "Microsoft Silverlight", false},
		{"Microsoft Silverlight", "microsoft silverlight", true}, {"a*b*c", "aXbYc", true}, {"a*b", "abc", false},
		{"a*a", "a", false}, {"*", "anything", true}, {"  ", "x", false}, {"a**b", "ab", true},
	} {
		if got := matchesPattern(c.pattern, c.title); got != c.want {
			t.Errorf("%q against %q: %v", c.pattern, c.title, got)
		}
	}
}

func TestValidateRefusesPassesAndFeatureUpdatesThatDoNotFit(t *testing.T) {
	named := func(n int) *agentv1.PatchInstallJob {
		job := &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED}
		for i := range n {
			job.Updates = append(job.Updates, &agentv1.PatchInstallUpdate{Id: guid(i+1) + ":1"})
		}
		return withRestart(job)
	}
	feature := func(job *agentv1.PatchInstallJob) *agentv1.PatchInstallJob { job.FeatureUpdate = true; return job }
	repeats := named(1)
	repeats.MaxPasses = 2
	limited := func(job *agentv1.PatchInstallJob, l *agentv1.PatchInstallLimits) *agentv1.PatchInstallJob {
		job.Limits = l
		return job
	}
	upTo := func(product uint32, version string) *agentv1.PatchInstallJob {
		job := feature(named(1))
		job.FeatureUpdateLimits = &agentv1.FeatureUpdateLimits{Product: product, MaxVersion: version}
		return job
	}
	ordinary := upTo(11, "26H2")
	ordinary.FeatureUpdate = false
	for name, c := range map[string]struct {
		job    *agentv1.PatchInstallJob
		engine string
		ok     bool
	}{
		"three passes":                        {withRestart(allMissing(3)), EngineWindowsUpdate, true},
		"four passes":                         {withRestart(allMissing(4)), EngineWindowsUpdate, false},
		"passes on Linux":                     {withRestart(allMissing(2)), EngineApt, false},
		"passes of named updates":             {repeats, EngineWindowsUpdate, false},
		"one feature update":                  {feature(named(1)), EngineWindowsUpdate, true},
		"a feature update with another":       {feature(named(2)), EngineWindowsUpdate, false},
		"limits on Windows":                   {limited(withRestart(allMissing(1)), &agentv1.PatchInstallLimits{Severities: []string{"Low"}}), EngineWindowsUpdate, true},
		"limits of Windows on Linux":          {limited(withRestart(allMissing(1)), &agentv1.PatchInstallLimits{Severities: []string{"Low"}}), EngineApt, false},
		"limits of named updates":             {limited(named(1), &agentv1.PatchInstallLimits{}), EngineWindowsUpdate, false},
		"an empty name in the limits":         {limited(withRestart(allMissing(1)), &agentv1.PatchInstallLimits{ExcludedPatterns: []string{" "}}), EngineApt, false},
		"a feature update up to 26H2":         {upTo(11, "26H2"), EngineWindowsUpdate, true},
		"a feature update of no Windows":      {upTo(0, "26H2"), EngineWindowsUpdate, false},
		"a feature update up to nothing":      {upTo(11, ""), EngineWindowsUpdate, false},
		"feature limits without one":          {ordinary, EngineWindowsUpdate, false},
		"a feature update of all that misses": {feature(withRestart(allMissing(1))), EngineWindowsUpdate, false},
	} {
		if err := ValidateInstallJob(c.job, c.engine); (err == nil) != c.ok {
			t.Errorf("%s: %v", name, err)
		}
	}
}

// OK-MGT on 2026-12-16: the download of the cumulative update failed on a locked file, and Windows did not start the updates after it.
func TestWindowsInstallsTheOtherUpdatesWhenOneWasNotDownloaded(t *testing.T) {
	f := wuaWithTwoUpdates()
	f.download = wuaOperation{ResultCode: wuaResultSucceededWithErrors, Updates: []wuaUpdateResult{{ResultCode: 4, HResult: hrSharingViolation}, {ResultCode: 2}}}
	f.downloaded = []bool{false, true}
	f.install = wuaOperation{ResultCode: wuaResultSucceeded, Updates: []wuaUpdateResult{{ResultCode: 2}}}
	result, out, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if !slices.Equal(f.steps, []string{"collect", "download", "collect", "install"}) || !slices.Equal(f.collected, []string{defenderID + ":1"}) {
		t.Fatalf("steps %v, collected %v", f.steps, f.collected)
	}
	if result.Installed != 1 || result.ExitCode != 1 || !strings.Contains(result.Error, "virus scanner (0x80070020)") {
		t.Fatalf("result %+v", result)
	}
	for _, want := range []string{"not downloaded (0x80070020)", "Why 1 update failed: Another program", "fleeto-patch: failed " + cuID, "fleeto-patch: installed " + defenderID} {
		if !strings.Contains(out, want) {
			t.Errorf("output lacks %q:\n%s", want, out)
		}
	}
}

// OK-MGT on 2026-12-18: the download succeeded according to Windows, which had no files of any of the updates.
func TestWindowsSaysSoWhenADownloadThatSucceededLeftNoFiles(t *testing.T) {
	f := wuaWithTwoUpdates()
	f.downloaded = []bool{false, false}
	result, out, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if slices.Contains(f.steps, "install") || result.ExitCode != 1 || !strings.Contains(result.Error, "SoftwareDistribution") {
		t.Fatalf("steps %v, result %+v", f.steps, result)
	}
	if strings.Count(out, "Why 2 updates failed:") != 1 || strings.Count(out, "fleeto-patch: failed ") != 2 {
		t.Errorf("the cause is named once, every update reported:\n%s", out)
	}
}

// A service that stops during the download is how a shutdown begins: the installation must still run into the code that says so.
func TestWindowsStillRecognisesAShutdownThatBeganDuringTheDownload(t *testing.T) {
	f := wuaWithTwoUpdates()
	stopped := wuaUpdateResult{ResultCode: 4, HResult: hrServiceStop}
	f.download = wuaOperation{ResultCode: 4, Updates: []wuaUpdateResult{stopped, stopped}}
	f.downloaded = []bool{false, false}
	shutdown := wuaUpdateResult{ResultCode: 4, HResult: hrShutdownInProgress}
	f.install = wuaOperation{ResultCode: 4, Updates: []wuaUpdateResult{shutdown, shutdown}}
	if result, _, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING}); !result.ShuttingDown {
		t.Fatalf("result %+v", result)
	}
}

func TestAnUnknownCodeGetsNoGuess(t *testing.T) {
	f := wuaWithTwoUpdates()
	result, out, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
	if result.Error != "" || strings.Contains(out, "Why ") || !strings.Contains(out, "0x80242016") {
		t.Fatalf("result %+v:\n%s", result, out)
	}
}

// Hercules on 2026-12-18: SQL Server setup refused to start until the endpoint restarted, and Windows cancelled the rest with it.
func TestWindowsSaysRestartFirstWhenACancelledInstallationWaitsForOne(t *testing.T) {
	for _, restart := range []bool{true, false} {
		f := wuaWithTwoUpdates()
		f.reboot = restart
		f.install = wuaOperation{ResultCode: wuaResultFailed, Updates: []wuaUpdateResult{{ResultCode: wuaResultAborted, HResult: hrCallCancelled},
			{ResultCode: wuaResultFailed, HResult: hrHandlerCancelled}}}
		result, out, _ := runWUA(t, f, &agentv1.PatchInstallJob{Scope: agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING})
		if result.ExitCode != 1 || result.RestartRequired != restart || strings.Count(result.Error, "Restart the endpoint first") != map[bool]int{true: 1}[restart] {
			t.Errorf("restart %v: result %+v", restart, result)
		}
		if strings.Contains(out, "Why 1 update failed: Restart the endpoint first") != restart {
			t.Errorf("restart %v:\n%s", restart, out)
		}
	}
}
