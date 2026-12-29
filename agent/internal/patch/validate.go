package patch

import (
	"errors"
	"fmt"
	"regexp"
	"strings"
	"unicode"
	"unicode/utf8"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// The body of a PatchInstallJob is validated before anything runs (PATCHING.md section 11): what reaches apt, dnf or the Windows
// Update Agent is an identifier of a known form, passed as an argument, never through a shell.

const (
	// MaxSpecifiedUpdates is the most updates SCOPE_SPECIFIED may name.
	MaxSpecifiedUpdates = 100
	// MaxAllowedIDs is the most updates filter.allowed_ids may list (the most a scan reports).
	MaxAllowedIDs = 2000
	// MaxExcludedNames is the most names a filter may exclude.
	MaxExcludedNames = 20
	// MaxPasses is the most passes (a search and an installation) one job does.
	MaxPasses = 3
	// MinRestartNotice and MaxRestartNotice bound the seconds between the notice and the restart.
	MinRestartNotice = 60
	MaxRestartNotice = 86400

	maxFilterValues   = 20
	maxFilterValueLen = 100
	maxPatternLen     = 800
	maxRestartMessage = 2000
	// maxRestartText bounds the title and labels of the restart notice in bytes; the agent cuts them to their characters when it shows them.
	maxRestartText     = 400
	maxJobTitleLen     = 1000
	maxPackageIDLength = 300
)

var (
	// dpkgIDPattern is "name:arch" of a Debian package (Debian policy for the name).
	dpkgIDPattern = regexp.MustCompile(`^[a-z0-9][a-z0-9+.\-]*:[a-z0-9_]+$`)
	// rpmIDPattern is "name:arch" of an rpm package; rpm names also allow uppercase and "_".
	rpmIDPattern = regexp.MustCompile(`^[A-Za-z0-9_+][A-Za-z0-9_.+\-]*:[a-z0-9_]+$`)
	// wuaIDPattern is "UpdateID:RevisionNumber" as the scan reports it.
	wuaIDPattern = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}:\d{1,6}$`)
	// packageVersionPattern holds the characters dpkg and rpm allow in a version ("1:3.0.2-0ubuntu1.12", "3.0.7-25.el9_3").
	packageVersionPattern = regexp.MustCompile(`^[0-9A-Za-z.+~:_\-]{1,100}$`)
	// dpkgPackagePattern and rpmPackagePattern are a package name alone, as excluded names are given.
	dpkgPackagePattern = regexp.MustCompile(`^[a-z0-9][a-z0-9+.\-]*$`)
	// windowsVersion is a version of Windows as Microsoft names it.
	windowsVersion    = regexp.MustCompile(`^[0-9]{2}H[12]$`)
	rpmPackagePattern = regexp.MustCompile(`^[A-Za-z0-9_+][A-Za-z0-9_.+\-]*$`)
)

// validUpdateID reports whether an update id has the form of the engine.
func validUpdateID(engine, id string) bool {
	if len(id) > maxPackageIDLength {
		return false
	}
	switch engine {
	case EngineApt:
		return dpkgIDPattern.MatchString(id)
	case EngineDnf:
		return rpmIDPattern.MatchString(id)
	case EngineWindowsUpdate:
		return wuaIDPattern.MatchString(id)
	}
	return false
}

// validPackageName reports whether a package name alone has the form of the engine.
func validPackageName(engine, name string) bool {
	if len(name) > maxNameLen {
		return false
	}
	switch engine {
	case EngineApt:
		return dpkgPackagePattern.MatchString(name)
	case EngineDnf:
		return rpmPackagePattern.MatchString(name)
	}
	return false
}

// validVersion reports whether a version holds only what dpkg and rpm allow.
func validVersion(version string) bool { return packageVersionPattern.MatchString(version) }

// plainText reports whether s is valid UTF-8 of at most limit bytes without control characters.
func plainText(s string, limit int) bool {
	if len(s) > limit || !utf8.ValidString(s) {
		return false
	}
	return !strings.ContainsFunc(s, unicode.IsControl)
}

// ValidateInstallJob checks a job body for the engine of this endpoint (EngineApt, EngineDnf or EngineWindowsUpdate). A body that
// fails is refused with the reason, and nothing runs.
func ValidateInstallJob(job *agentv1.PatchInstallJob, engine string) error {
	if job == nil {
		return errors.New("the job carries no installation")
	}
	if engine != EngineApt && engine != EngineDnf && engine != EngineWindowsUpdate {
		return errors.New("no supported package manager was found on this endpoint")
	}
	windows := engine == EngineWindowsUpdate
	switch job.GetScope() {
	case agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED:
		n := len(job.GetUpdates())
		if n == 0 || n > MaxSpecifiedUpdates {
			return fmt.Errorf("the job names %d updates; it must name 1 to %d", n, MaxSpecifiedUpdates)
		}
		for _, u := range job.GetUpdates() {
			if !validUpdateID(engine, u.GetId()) {
				return fmt.Errorf("the update id %q is not of the form this endpoint uses", cut(u.GetId(), 100))
			}
			if !plainText(u.GetTitle(), maxJobTitleLen) {
				return fmt.Errorf("the title of update %s is not plain text", u.GetId())
			}
			if windows {
				if u.GetVersion() != "" {
					return fmt.Errorf("update %s carries a version, which a Windows update has not", u.GetId())
				}
			} else if !validVersion(u.GetVersion()) {
				return fmt.Errorf("the version of update %s is missing or holds characters a package version cannot have", u.GetId())
			}
		}
	case agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING:
		if len(job.GetUpdates()) > 0 {
			return errors.New("an installation of everything missing names no updates")
		}
	default:
		return errors.New("the job does not say what to install")
	}

	specified := job.GetScope() == agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED
	if n := job.GetMaxPasses(); n > MaxPasses {
		return fmt.Errorf("the job asks for %d passes; at most %d are allowed", n, MaxPasses)
	} else if n > 1 && (specified || !windows) {
		return errors.New("only an installation of everything missing on Windows searches again")
	}
	if job.GetFeatureUpdate() && (!specified || !windows || len(job.GetUpdates()) != 1) {
		return errors.New("a feature update is installed alone, chosen by name, on Windows")
	}
	if err := validateFilter(job.GetFilter(), engine); err != nil {
		return err
	}
	if err := validateFilter(job.GetRepeatFilter(), engine); err != nil {
		return err
	}
	if err := validateLimits(job, windows); err != nil {
		return err
	}

	switch job.GetRestart() {
	case agentv1.PatchRestart_PATCH_RESTART_IF_REQUIRED:
		if s := job.GetRestartNoticeSeconds(); s < MinRestartNotice || s > MaxRestartNotice {
			return fmt.Errorf("the restart notice of %d seconds is outside %d to %d", s, MinRestartNotice, MaxRestartNotice)
		}
	case agentv1.PatchRestart_PATCH_RESTART_NEVER:
		if s := job.GetRestartNoticeSeconds(); s != 0 && (s < MinRestartNotice || s > MaxRestartNotice) {
			return fmt.Errorf("the restart notice of %d seconds is outside %d to %d", s, MinRestartNotice, MaxRestartNotice)
		}
	default:
		return errors.New("the job does not say whether the endpoint may restart")
	}
	if len(job.GetRestartMessage()) > maxRestartMessage || !utf8.ValidString(job.GetRestartMessage()) {
		return errors.New("the restart message is too long or not valid text")
	}
	// Postponing (PATCHING.md section 17): the answer time plus the postpone limit never puts the restart off past a day.
	if limit := uint64(job.GetRestartPostponeLimitSeconds()); limit > 0 &&
		uint64(job.GetRestartNoticeSeconds())+limit > MaxRestartNotice {
		return fmt.Errorf("the restart can be postponed by %d seconds after a notice of %d seconds; together at most %d are allowed",
			limit, job.GetRestartNoticeSeconds(), MaxRestartNotice)
	}
	for _, text := range []string{job.GetRestartTitle(), job.GetRestartPostponeLabel(), job.GetRestartNowLabel()} {
		if len(text) > maxRestartText || !utf8.ValidString(text) {
			return errors.New("a text of the restart notice is too long or not valid text")
		}
	}
	return nil
}

// validateLimits checks the limits of a patch policy in a job; a job without them, as an earlier server signs it, is valid.
func validateLimits(job *agentv1.PatchInstallJob, windows bool) error {
	if l := job.GetLimits(); l != nil {
		if job.GetScope() != agentv1.PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING {
			return errors.New("the limits of a patch policy belong to an installation of everything missing")
		}
		if !windows && (len(l.GetClassifications()) > 0 || len(l.GetSeverities()) > 0 || l.GetReleasedBefore() != nil) {
			return errors.New("the limits of the patch policy are for Windows")
		}
		if err := validateFilterValues(l.GetClassifications(), l.GetSeverities()); err != nil {
			return err
		}
		if err := validatePatterns(l.GetExcludedPatterns()); err != nil {
			return err
		}
	}
	if l := job.GetFeatureUpdateLimits(); l != nil {
		if !job.GetFeatureUpdate() {
			return errors.New("the job limits a feature update and installs none")
		}
		if (l.GetProduct() != 10 && l.GetProduct() != 11) || !windowsVersion.MatchString(l.GetMaxVersion()) {
			return errors.New("the job does not say which versions of Windows are allowed")
		}
		return validatePatterns(l.GetExcludedPatterns())
	}
	return nil
}

// validatePatterns checks excluded names with wildcards.
func validatePatterns(patterns []string) error {
	if n := len(patterns); n > MaxExcludedNames {
		return fmt.Errorf("the job excludes %d titles; at most %d are allowed", n, MaxExcludedNames)
	}
	for _, p := range patterns {
		if strings.TrimSpace(p) == "" || !plainText(p, maxPatternLen) {
			return fmt.Errorf("the excluded title pattern %q is not plain text of at most %d characters", cut(p, 100), maxPatternLen)
		}
	}
	return nil
}

// validateFilterValues checks the classifications and severities a job names.
func validateFilterValues(classifications, severities []string) error {
	for what, values := range map[string][]string{"classifications": classifications, "severities": severities} {
		if len(values) > maxFilterValues {
			return fmt.Errorf("the filter names %d %s; at most %d are allowed", len(values), what, maxFilterValues)
		}
		for _, v := range values {
			if !plainText(v, maxFilterValueLen) {
				return fmt.Errorf("the filter holds %s that are not plain text", what)
			}
		}
	}
	return nil
}

// validateFilter checks a filter of an installation for the engine; a nil filter is valid.
func validateFilter(f *agentv1.PatchInstallFilter, engine string) error {
	windows := engine == EngineWindowsUpdate
	if n := len(f.GetExcludedNames()); n > MaxExcludedNames {
		return fmt.Errorf("the filter excludes %d names; at most %d are allowed", n, MaxExcludedNames)
	}
	for _, name := range f.GetExcludedNames() {
		if windows {
			if strings.TrimSpace(name) == "" || !plainText(name, maxFilterValueLen) {
				return fmt.Errorf("the excluded title %q is not plain text of at most %d characters", cut(name, 100), maxFilterValueLen)
			}
		} else if !validPackageName(engine, name) {
			return fmt.Errorf("the excluded name %q is not a package name", cut(name, 100))
		}
	}
	if n := len(f.GetAllowedIds()); n > MaxAllowedIDs {
		return fmt.Errorf("the filter allows %d updates; at most %d are allowed", n, MaxAllowedIDs)
	}
	for _, id := range f.GetAllowedIds() {
		if !validUpdateID(engine, id) {
			return fmt.Errorf("the allowed update id %q is not of the form this endpoint uses", cut(id, 100))
		}
	}
	if versions := f.GetAllowedVersions(); len(versions) > 0 {
		if windows || !f.GetRestrictToIds() || len(versions) != len(f.GetAllowedIds()) {
			return errors.New("the versions of the filter do not belong to its allowed updates")
		}
		for i, version := range versions {
			if !validVersion(version) {
				return fmt.Errorf("the allowed version of update %s is missing or holds characters a package version cannot have", f.GetAllowedIds()[i])
			}
		}
	}
	if err := validateFilterValues(f.GetClassifications(), f.GetSeverities()); err != nil {
		return err
	}
	if n := len(f.GetExcludedPatterns()); n > MaxExcludedNames {
		return fmt.Errorf("the filter excludes %d titles; at most %d are allowed", n, MaxExcludedNames)
	}
	for _, p := range f.GetExcludedPatterns() {
		if !windows || strings.TrimSpace(p) == "" || !plainText(p, maxPatternLen) {
			return fmt.Errorf("the excluded title pattern %q is not plain text of at most %d characters, or not for Windows", cut(p, 100), maxPatternLen)
		}
	}
	return nil
}
