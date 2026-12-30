using System.Text.Json;
using System.Text.RegularExpressions;

namespace Fleeto.Core.Domain;

/// <summary>The severity of a vulnerability on one scale for every distribution (VULNERABILITIES.md §7). Stored by name.</summary>
public enum VulnerabilitySeverity
{
    Unknown,
    Low,
    Medium,
    High,
    Critical
}

/// <summary>What a distribution says of a CVE on one package of one release. Stored by name.</summary>
public enum VulnerabilityRecordStatus
{
    /// <summary>A fixed version is released (it may need Ubuntu Pro, see <see cref="VulnerabilityRecord.ProService"/>).</summary>
    Fixed,

    /// <summary>Affected, no fix yet.</summary>
    NoFix,

    /// <summary>
    /// Not open on purpose: the distribution decided not to fix it (Debian's unimportant and end-of-life) or has not decided yet
    /// (Debian's undetermined). Shown apart, never counted as open.
    /// </summary>
    NotOpen
}

/// <summary>How an endpoint stands with a finding. Stored by name.</summary>
public enum VulnerabilityFixState
{
    /// <summary>A fix the endpoint can install.</summary>
    Fixable,

    /// <summary>No fix yet.</summary>
    NoFix,

    /// <summary>The fix is only in Ubuntu Pro, and the endpoint does not have the service that ships it.</summary>
    ProOnly,

    /// <summary>The distribution does not count it as open (<see cref="VulnerabilityRecordStatus.NotOpen"/>).</summary>
    NotOpen
}

/// <summary>Why a finding ended. Only <see cref="Fixed"/> counts as remediated. Stored by name.</summary>
public enum VulnerabilityEndReason
{
    /// <summary>A later inventory has the fixed version (or Livepatch patched the running kernel).</summary>
    Fixed,

    /// <summary>The package is gone from the endpoint.</summary>
    Removed,

    /// <summary>The feed no longer lists it for this package, or the endpoint is no longer matched (agent-only, release not covered).</summary>
    Withdrawn
}

/// <summary>Whether the packages of an endpoint can be judged at all. Stored by name.</summary>
public enum VulnerabilityCoverage
{
    /// <summary>Matched against the feeds of its distribution.</summary>
    Covered,

    /// <summary>The agent is older than 0.8.0 and reports no package details.</summary>
    AgentTooOld,

    /// <summary>A distribution Fleeto has no feed for.</summary>
    DistributionNotCovered,

    /// <summary>A release past its support (or past standard support without the Ubuntu Pro service that extends it).</summary>
    ReleaseNotSupported,

    /// <summary>
    /// Not judged now: the feeds hold nothing for its release yet, or its packages could not be read. <see cref="VulnerabilityNotChecked"/>
    /// says which.
    /// </summary>
    FeedsPending
}

/// <summary>
/// What of an endpoint could not be checked at its last match. While it lasts the findings it concerns are kept, neither ended nor
/// refreshed, and the endpoint is never shown as clean. Stored by name, next to <see cref="VulnerabilityCoverage"/> rather than in it, so
/// the previous release can still read the coverage.
/// </summary>
public enum VulnerabilityNotChecked
{
    /// <summary>The feeds hold no records for the release of the endpoint yet.</summary>
    Records,

    /// <summary>The endpoint reported no list of packages Fleeto can use: the agent could not read it, or it is empty.</summary>
    Packages,

    /// <summary>The packages were checked, the running kernel was not: it was not recognised, or the feed has no records for it yet.</summary>
    Kernel
}

/// <summary>
/// One statement of a feed: a CVE on one package of one release (VULNERABILITIES.md §5, §8). <see cref="Package"/> is the source
/// package on Ubuntu and Debian and the binary package on AlmaLinux. A kernel of Ubuntu is one record per CVE and kernel flavour,
/// with the pattern of <c>uname -r</c> that flavour runs as.
/// </summary>
public sealed record VulnerabilityRecord(
    string Distribution,
    string Release,
    string Package,
    string Cve,
    VulnerabilityRecordStatus Status,
    string? FixedVersion,
    string? ProService,
    VulnerabilitySeverity Severity,
    string? SourceSeverity,
    decimal? Cvss,
    string? Advisory,
    DateTime? PublishedAt,
    bool IsKernel = false,
    string? KernelPattern = null,
    string? ModuleStreams = null);

/// <summary>One finding of an endpoint: one CVE on one source package.</summary>
public sealed record VulnerabilityFinding(
    string Cve,
    string Package,
    string InstalledVersion,
    string? FixedVersion,
    VulnerabilityFixState State,
    VulnerabilitySeverity Severity,
    string? SourceSeverity,
    decimal? Cvss,
    string? Advisory,
    IReadOnlyList<string> Binaries,
    bool IsKernel);

/// <summary>A package of an endpoint the feeds do not cover, as the Vulnerabilities tab lists it.</summary>
public sealed record UncoveredPackage(string Name, string Version, string? Origin);

/// <summary>The outcome of matching one endpoint.</summary>
public sealed record VulnerabilityMatch(
    VulnerabilityCoverage Coverage,
    string? Distribution,
    string? Release,
    IReadOnlyList<VulnerabilityFinding> Findings,
    IReadOnlyList<InstalledPackage> NotCovered,
    VulnerabilityNotChecked? NotChecked = null)
{
    /// <summary>Whether an open finding that is not in <see cref="Findings"/> stays open, because what it is about was not checked.</summary>
    public bool Keeps(bool isKernel) => NotChecked switch
    {
        null => false,
        VulnerabilityNotChecked.Kernel => isKernel,
        _ => true
    };
}

/// <summary>The state of a feed as the health rules judge it.</summary>
/// <param name="DataDate">The date the source gives its data, where it gives one.</param>
public sealed record VulnerabilityFeedState(string Key, DateTime? LastSuccessAt, DateTime? FailingSince, string? Problem, DateTime? LastChangedAt = null,
    DateTime? DataDate = null);

/// <summary>The support of one release: until when it gets security fixes, and how long Ubuntu Pro extends that.</summary>
public sealed record ReleaseSupport(string Distribution, string Release, string Codename, DateOnly StandardUntil, DateOnly? ExtendedUntil,
    string? ExtendedService);

/// <summary>
/// The distributions and releases vulnerability reporting covers (0.8.0, VULNERABILITIES.md §1), the severity scale, and the
/// matching of an endpoint against the records of its release (§7). Pure, so every rule is tested without a database.
/// </summary>
public static partial class Vulnerabilities
{
    public const string Ubuntu = "ubuntu";
    public const string Debian = "debian";
    public const string AlmaLinux = "almalinux";

    /// <summary>The apt origins whose packages the feeds of Ubuntu and Debian cover; anything else is not covered.</summary>
    public static readonly IReadOnlySet<string> DistributionOrigins = new HashSet<string>(StringComparer.Ordinal)
    {
        "Ubuntu", "UbuntuESM", "UbuntuESMApps", "Debian"
    };

    /// <summary>
    /// The vendors of the packages of AlmaLinux itself: the early AlmaLinux 8 builds came out of the build system of CloudLinux and
    /// carry its name (322 of 814 packages on the AlmaLinux 8.5 test endpoint, 2026-10-26).
    /// </summary>
    public static readonly IReadOnlySet<string> AlmaLinuxVendors = new HashSet<string>(StringComparer.Ordinal) { "AlmaLinux", "CloudLinux" };

    /// <summary>
    /// The releases with their end of standard support and, for Ubuntu, of Ubuntu Pro (Expanded Security Maintenance). Debian counts
    /// its LTS years as standard: the security tracker follows them. Checked against the published life cycles on 2026-10-26.
    /// </summary>
    public static readonly IReadOnlyList<ReleaseSupport> Releases =
    [
        new(Ubuntu, "18.04", "bionic", new DateOnly(2023, 5, 31), new DateOnly(2028, 4, 30), "esm-infra"),
        new(Ubuntu, "20.04", "focal", new DateOnly(2025, 5, 31), new DateOnly(2030, 4, 30), "esm-infra"),
        new(Ubuntu, "22.04", "jammy", new DateOnly(2027, 6, 1), new DateOnly(2032, 4, 30), "esm-infra"),
        new(Ubuntu, "24.04", "noble", new DateOnly(2029, 5, 31), new DateOnly(2034, 4, 30), "esm-infra"),
        new(Ubuntu, "26.04", "resolute", new DateOnly(2031, 5, 31), new DateOnly(2036, 4, 30), "esm-infra"),
        new(Debian, "12", "bookworm", new DateOnly(2028, 6, 30), null, null),
        new(Debian, "13", "trixie", new DateOnly(2030, 6, 30), null, null),
        new(AlmaLinux, "8", "8", new DateOnly(2029, 3, 1), null, null),
        new(AlmaLinux, "9", "9", new DateOnly(2032, 5, 31), null, null),
        new(AlmaLinux, "10", "10", new DateOnly(2035, 5, 31), null, null),
    ];

    /// <summary>The release of an endpoint as the feeds name it: "22.04", "12", or the major version on AlmaLinux ("9.4" is "9").</summary>
    public static (string? Distribution, string? Release) ReleaseOf(PackageState state)
    {
        var id = state.DistributionId.Trim().ToLowerInvariant();
        var version = state.DistributionVersion.Trim();
        return id switch
        {
            Ubuntu => (Ubuntu, version),
            Debian => (Debian, version.Split('.')[0]),
            AlmaLinux => (AlmaLinux, version.Split('.')[0]),
            _ => (null, null)
        };
    }

    public static ReleaseSupport? Support(string distribution, string release) =>
        Releases.FirstOrDefault(r => r.Distribution == distribution && r.Release == release);

    /// <summary>
    /// Whether a release still gets security fixes on a day: within standard support, or within Ubuntu Pro when the endpoint has the
    /// service that extends it.
    /// </summary>
    public static bool IsSupported(ReleaseSupport support, IReadOnlyCollection<string> proServices, DateOnly today) =>
        today <= support.StandardUntil ||
        (support.ExtendedUntil is { } extended && today <= extended && support.ExtendedService is { } service && proServices.Contains(service));

    /// <summary>A feed that cannot be fetched for this long is an instance health problem; its findings stay and show their age.</summary>
    public static readonly TimeSpan FeedStaleAfter = TimeSpan.FromHours(48);

    /// <summary>Months ended findings are kept for the history, unless Settings, Vulnerabilities says otherwise (0.8.0).</summary>
    public const int DefaultEndedRetentionMonths = 13;

    public const int MinEndedRetentionMonths = 1;
    public const int MaxEndedRetentionMonths = 60;

    /// <summary>The retention of ended findings from its setting: the default when it is missing or unreadable, within the bounds otherwise.</summary>
    public static int EndedRetentionMonths(string? setting) =>
        int.TryParse(setting, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var months)
            ? Math.Clamp(months, MinEndedRetentionMonths, MaxEndedRetentionMonths)
            : DefaultEndedRetentionMonths;

    /// <summary>The feed of actively exploited CVEs (step 3): CISA's KEV catalog, or ENISA's EUVD while CISA's cannot be fetched.</summary>
    public const string KevFeed = "kev";

    /// <summary>The feed of EPSS scores (step 3).</summary>
    public const string EpssFeed = "epss";

    /// <summary>KEV and EPSS say something per CVE, whatever the distribution; they are not matched with, so no endpoint is matched again for them.</summary>
    public static bool IsExploitFeed(string key) => key is KevFeed or EpssFeed;

    /// <summary>A CVE identifier as the feeds write it ("CVE-2024-6387"); anything else from a feed is skipped or never linked.</summary>
    public static bool IsCve(string? text) => text is not null && CvePattern().IsMatch(text);

    /// <summary>The name of a feed as Settings, Vulnerabilities shows it: "Ubuntu 22.04 (OVAL)".</summary>
    public static string FeedName(string key) => key switch
    {
        "debian" => "Debian security tracker",
        "almalinux" => "AlmaLinux errata (OSV)",
        KevFeed => "Actively exploited (CISA KEV)",
        EpssFeed => "Exploit prediction (EPSS)",
        _ when key.StartsWith("ubuntu:", StringComparison.Ordinal) => $"Ubuntu {key["ubuntu:".Length..]} (OVAL)",
        _ => key
    };

    /// <summary>The feeds an endpoint of a release is matched with: a Debian endpoint borrows the priorities of the Ubuntu feeds.</summary>
    public static bool FeedServes(string key, string distribution, string release) => distribution switch
    {
        Ubuntu => key == $"ubuntu:{release}",
        Debian => key == "debian" || key.StartsWith("ubuntu:", StringComparison.Ordinal),
        AlmaLinux => key == "almalinux",
        _ => false
    };

    /// <summary>The packages "not covered" lists on the Vulnerabilities tab; the summary counts every one of them.</summary>
    public const int MaxNotCoveredListed = 500;

    private static readonly JsonSerializerOptions NotCoveredJson = new(JsonSerializerDefaults.Web);

    /// <summary>The packages a match left uncovered, by name, at most <see cref="MaxNotCoveredListed"/>; null when there are none.</summary>
    public static string? SerializeNotCovered(IReadOnlyList<InstalledPackage> packages) =>
        packages.Count == 0
            ? null
            : JsonSerializer.Serialize(packages.OrderBy(p => p.Name, StringComparer.Ordinal).Take(MaxNotCoveredListed)
                .Select(p => new UncoveredPackage(Cap(p.Name), Cap(p.Version), p.Origin is null ? null : Cap(p.Origin))), NotCoveredJson);

    public static IReadOnlyList<UncoveredPackage> ParseNotCovered(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<UncoveredPackage>>(json, NotCoveredJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Cap(string value) => SafeText.Cut(value, 200);

    [GeneratedRegex(@"^USN-[0-9]{1,6}-[0-9]{1,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsnPattern();

    [GeneratedRegex(@"^D[SL]A-[0-9]{1,6}-[0-9]{1,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex DebianAdvisoryPattern();

    [GeneratedRegex(@"^ALSA-([0-9]{4}):([0-9]{1,7})$", RegexOptions.CultureInvariant)]
    private static partial Regex AlsaPattern();

    [GeneratedRegex(@"^CVE-[0-9]{4}-[0-9]{4,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex CvePattern();

    /// <summary>
    /// The page of the distribution about an advisory (USN, DSA, DLA, ALSA), or null when it does not look like one. Only these
    /// fixed hosts: a feed is untrusted input and never chooses where a link goes.
    /// </summary>
    public static string? AdvisoryUrl(string distribution, string release, string? advisory)
    {
        if (advisory is null)
        {
            return null;
        }

        if (distribution == Ubuntu && UsnPattern().IsMatch(advisory))
        {
            return "https://ubuntu.com/security/notices/" + advisory;
        }

        if (distribution == Debian && DebianAdvisoryPattern().IsMatch(advisory))
        {
            return "https://security-tracker.debian.org/tracker/" + advisory;
        }

        return distribution == AlmaLinux && AlsaPattern().Match(advisory) is { Success: true } alsa && release.All(char.IsAsciiDigit) && release.Length is > 0 and < 4
            ? $"https://errata.almalinux.org/{release}/ALSA-{alsa.Groups[1].Value}-{alsa.Groups[2].Value}.html"
            : null;
    }

    /// <summary>The page of the distribution about a CVE, or null where it has none (AlmaLinux: its errata name the CVEs).</summary>
    public static string? CveUrl(string distribution, string cve) =>
        !CvePattern().IsMatch(cve)
            ? null
            : distribution switch
            {
                Ubuntu => "https://ubuntu.com/security/" + cve,
                Debian => "https://security-tracker.debian.org/tracker/" + cve,
                _ => null
            };

    /// <summary>
    /// How long the data of a feed may stay the same before it is an instance health problem, by how often its source publishes: Ubuntu,
    /// Debian and EPSS change every day; AlmaLinux publishes its errata a few times a week, with quiet weeks around holidays; CISA adds
    /// to its catalog when there is something to add, mostly weekly.
    /// </summary>
    public static TimeSpan FeedUnchangedAfter(string key) => key switch
    {
        "almalinux" => TimeSpan.FromDays(14),
        KevFeed => TimeSpan.FromDays(21),
        _ => TimeSpan.FromDays(7)
    };

    /// <summary>
    /// The instance health problems of the vulnerability feeds, at most one per feed: it failed for 48 hours, or no attempt of the last three
    /// days succeeded (also when none was recorded as failed); its stored time lies in the future; or it is fetched but its data no longer
    /// changes.
    /// </summary>
    public static IReadOnlyList<HealthFinding> HealthFindings(IEnumerable<VulnerabilityFeedState> feeds, DateTime now)
    {
        var findings = new List<HealthFinding>();
        foreach (var f in feeds)
        {
            var name = FeedName(f.Key);
            HealthFinding Finding(string suffix, string title, string detail) => new($"vulnerabilities:{f.Key}{suffix}",
                Entities.HealthComponent.Vulnerabilities, Entities.AlertSeverity.Warning, title, detail);

            if (f.LastSuccessAt is { } ahead && StoredTimes.IsInFuture(ahead, now))
            {
                findings.Add(Finding(":clock", $"The vulnerability feed {name} was last fetched at a time that lies in the future",
                    $"Its last fetch is recorded at {ahead:yyyy-MM-dd HH:mm} UTC, so the clock of the server was ahead then. Fleeto fetches it again now; " +
                    "check that the clock of the server is right."));
                continue;
            }

            var failing = f.FailingSince is { } since && (StoredTimes.IsInFuture(since, now) || now - since >= FeedStaleAfter);
            if (failing || (f.LastSuccessAt is { } last && now - last >= FeedStaleAfter + TimeSpan.FromDays(1)))
            {
                findings.Add(Finding(string.Empty, $"The vulnerability feed {name} could not be fetched for 48 hours",
                    (IsExploitFeed(f.Key)
                        ? f.LastSuccessAt is { } fetched
                            ? $"What it says of the vulnerabilities of endpoints dates from {fetched:yyyy-MM-dd HH:mm} UTC. "
                            : "Vulnerabilities are shown without it. "
                        : f.LastSuccessAt is { } success
                            ? $"The vulnerabilities of its endpoints date from {success:yyyy-MM-dd HH:mm} UTC. "
                            : "Its endpoints are not checked yet. ") +
                    (f.Problem ?? "The feed could not be reached.") + " Check that the workers can reach the internet."));
                continue;
            }

            if (IsUnchangedTooLong(f, now) && DataSince(f, now) is { } data)
            {
                findings.Add(Finding(":unchanged", $"The data of the vulnerability feed {name} has not changed for {FeedUnchangedAfter(f.Key).Days} days",
                    $"Fleeto fetches the feed, but its data dates from {data:yyyy-MM-dd} UTC, so vulnerabilities published since then may be missing. " +
                    "Check whether its source is still updated."));
            }
        }

        return findings;
    }

    /// <summary>Whether the data of a feed has not changed for longer than is normal for its source.</summary>
    public static bool IsUnchangedTooLong(VulnerabilityFeedState feed, DateTime now) =>
        DataSince(feed, now) is { } data && now - data >= FeedUnchangedAfter(feed.Key);

    /// <summary>Since when the data of a feed is what it is: the date the source gives it, or else the last time it changed.</summary>
    private static DateTime? DataSince(VulnerabilityFeedState feed, DateTime now) =>
        // A problem without a failure means another source stands in for it, whose data has no date.
        feed.Problem is null && feed.DataDate is { } date && !StoredTimes.IsInFuture(date, now)
            ? date
            : feed.LastChangedAt is { } changed && !StoredTimes.IsInFuture(changed, now) ? changed : null;

    /// <summary>Ubuntu's priority on the Fleeto scale.</summary>
    public static VulnerabilitySeverity FromUbuntuPriority(string? priority) => priority?.Trim().ToLowerInvariant() switch
    {
        "critical" => VulnerabilitySeverity.Critical,
        "high" => VulnerabilitySeverity.High,
        "medium" => VulnerabilitySeverity.Medium,
        "low" or "negligible" => VulnerabilitySeverity.Low,
        _ => VulnerabilitySeverity.Unknown
    };

    /// <summary>Debian's urgency on the Fleeto scale; "not yet assigned" and an empty urgency are Unknown.</summary>
    public static VulnerabilitySeverity FromDebianUrgency(string? urgency)
    {
        var text = urgency?.Trim().ToLowerInvariant().TrimEnd('*') ?? string.Empty;
        return text switch
        {
            "high" => VulnerabilitySeverity.High,
            "medium" => VulnerabilitySeverity.Medium,
            "low" or "unimportant" => VulnerabilitySeverity.Low,
            _ => VulnerabilitySeverity.Unknown
        };
    }

    /// <summary>The severity of an AlmaLinux errata, the first word of its summary ("Important: openssh security update").</summary>
    public static (VulnerabilitySeverity Severity, string? Word) FromAlmaLinuxSummary(string? summary)
    {
        var word = summary?.Split(':', 2)[0].Trim();
        return word?.ToLowerInvariant() switch
        {
            "critical" => (VulnerabilitySeverity.Critical, word),
            "important" => (VulnerabilitySeverity.High, word),
            "moderate" => (VulnerabilitySeverity.Medium, word),
            "low" => (VulnerabilitySeverity.Low, word),
            _ => (VulnerabilitySeverity.Unknown, null)
        };
    }

    /// <summary>The severity of a CVSS base score, used where the distribution gives no word of its own.</summary>
    public static VulnerabilitySeverity FromCvss(decimal? score) => score switch
    {
        >= 9.0m => VulnerabilitySeverity.Critical,
        >= 7.0m => VulnerabilitySeverity.High,
        >= 4.0m => VulnerabilitySeverity.Medium,
        > 0m => VulnerabilitySeverity.Low,
        _ => VulnerabilitySeverity.Unknown
    };

    /// <summary>Whether a package is covered by the feeds of its distribution, by the origin the agent reported.</summary>
    public static bool IsCovered(InstalledPackage package, PackageState state) =>
        state.PackageManager == PackageInventory.Rpm
            ? package.Origin is { } vendor && AlmaLinuxVendors.Contains(vendor)
            // Without apt lists the agent sends no origin; the tab then says the lists are missing rather than "not covered".
            : string.IsNullOrEmpty(package.Origin) || DistributionOrigins.Contains(package.Origin);

    /// <summary>
    /// Matches the packages of one endpoint against the records of its release (VULNERABILITIES.md §7). <paramref name="records"/>
    /// gives the records of a package name of the release; <paramref name="ubuntuPriority"/> the priority Ubuntu gave a CVE, the
    /// severity a Debian record falls back to. <paramref name="architecture"/> is the one the agent reports (amd64, arm64,
    /// riscv64): it tells kernel flavours apart that run under the same name. <paramref name="kernelRecords"/> is false while the feed was
    /// not fetched for the running kernel yet. What could not be checked is said in <see cref="VulnerabilityMatch.NotChecked"/>. The packages
    /// are the word of the endpoint, so <paramref name="cancellationToken"/> can end a match that takes too long.
    /// </summary>
    public static VulnerabilityMatch Match(PackageState? state, IReadOnlyList<InstalledPackage> packages, string? runningKernel, DateOnly today,
        Func<string, IReadOnlyList<VulnerabilityRecord>>? records, Func<string, VulnerabilitySeverity>? ubuntuPriority = null, string? architecture = null,
        bool kernelRecords = true, CancellationToken cancellationToken = default)
    {
        if (state is null)
        {
            // An endpoint that has findings reported its packages before; not reporting them now does not withdraw one of them.
            return new VulnerabilityMatch(VulnerabilityCoverage.AgentTooOld, null, null, [], [], VulnerabilityNotChecked.Packages);
        }

        var (distribution, release) = ReleaseOf(state);
        if (distribution is null || release is null)
        {
            return new VulnerabilityMatch(VulnerabilityCoverage.DistributionNotCovered, state.DistributionId, state.DistributionVersion, [], []);
        }

        if (Support(distribution, release) is not { } support || !IsSupported(support, state.UbuntuProServices, today))
        {
            return new VulnerabilityMatch(VulnerabilityCoverage.ReleaseNotSupported, distribution, release, [], []);
        }

        if (records is null)
        {
            return new VulnerabilityMatch(VulnerabilityCoverage.FeedsPending, distribution, release, [], [], VulnerabilityNotChecked.Records);
        }

        // No supported distribution runs without a single package: an empty list is one that could not be read, also from an agent that
        // does not say so.
        if (state.PackagesUnreadable == true || packages.Count == 0)
        {
            return new VulnerabilityMatch(VulnerabilityCoverage.FeedsPending, distribution, release, [], [], VulnerabilityNotChecked.Packages);
        }

        var enabledStreams = (state.ModuleStreams ?? []).ToHashSet(StringComparer.Ordinal);
        var covered = new List<InstalledPackage>();
        var notCovered = new List<InstalledPackage>();
        foreach (var package in packages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isCovered = IsCovered(package, state) &&
                            (distribution != AlmaLinux || !StreamUnknown(package, records(package.Name), enabledStreams));
            (isCovered ? covered : notCovered).Add(package);
        }

        var (findings, kernelChecked) = distribution switch
        {
            AlmaLinux => MatchRpm(covered, runningKernel, records, enabledStreams, cancellationToken),
            _ => MatchDpkg(distribution, covered, runningKernel, architecture, state, records, ubuntuPriority, kernelRecords, cancellationToken)
        };

        // A fix Livepatch applied to the running kernel counts as fixed.
        if (state.LivepatchActive && state.LivepatchFixes.Count > 0)
        {
            var patched = state.LivepatchFixes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            findings = findings.Where(f => !(f.IsKernel && patched.Contains(f.Cve))).ToList();
        }

        // A kernel whose package is listed as not covered (Proxmox VE, one that is in no list) is named there already.
        var kernelNamed = !kernelChecked && runningKernel is { Length: > 0 } && notCovered.Any(p => IsRunningKernelPackage(p, runningKernel));
        return new VulnerabilityMatch(VulnerabilityCoverage.Covered, distribution, release, findings, notCovered,
            kernelChecked || kernelNamed ? null : VulnerabilityNotChecked.Kernel);
    }

    private static bool IsRunningKernelPackage(InstalledPackage package, string runningKernel) =>
        IsRpmKernel(package.Name) && package.Version == RunningRpmKernel(runningKernel) ||
        (package.Name.StartsWith("linux-image-", StringComparison.Ordinal) || package.Name.StartsWith("proxmox-kernel-", StringComparison.Ordinal) ||
         package.Name.StartsWith("pve-kernel-", StringComparison.Ordinal)) &&
        KernelImageRelease(package.Name) == runningKernel;

    /// <summary>The <c>uname -r</c> a kernel image package installs: "linux-image-6.1.0-18-amd64-unsigned" is "6.1.0-18-amd64".</summary>
    private static string KernelImageRelease(string package)
    {
        var name = package[(package.IndexOf("-kernel-", StringComparison.Ordinal) is >= 0 and var kernel ? kernel + "-kernel-".Length : "linux-image-".Length)..];
        if (name.StartsWith("unsigned-", StringComparison.Ordinal))
        {
            name = name["unsigned-".Length..];
        }

        foreach (var suffix in new[] { "-unsigned", "-signed" })
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return name[..^suffix.Length];
            }
        }

        return name;
    }

    /// <summary>
    /// The source package Debian's tracker knows a package by. A signed kernel image is built from a source of its own
    /// ("linux-signed-amd64", version "6.1.76+1") out of the source "linux", whose version its own package version is ("6.1.76-1").
    /// </summary>
    private static (string Name, string Version) TrackedSourceOf(InstalledPackage package, string distribution)
    {
        var source = SourceOf(package);
        return distribution == Debian && source.Name.StartsWith("linux-signed-", StringComparison.Ordinal) ? ("linux", package.Version) : source;
    }

    /// <summary>
    /// The version a source package is judged by: the lowest installed one of the newest upstream version. Binaries of one source differ when
    /// one of them is on hold, and then the held one is what is still vulnerable; a library an earlier release left behind has another
    /// upstream version, to which the records of this release do not apply. Of a kernel source several versions are installed at once by
    /// design, so there the newest counts.
    /// </summary>
    private static string JudgedDpkgVersion(string source, IEnumerable<string> versions)
    {
        var all = versions.Distinct(StringComparer.Ordinal).ToList();
        var newest = all.Aggregate((a, b) => PackageVersions.CompareDpkg(a, b) >= 0 ? a : b);
        if (all.Count == 1 || source == "linux" || source.StartsWith("linux-", StringComparison.Ordinal))
        {
            return newest;
        }

        return all.Where(v => Upstream(v) == Upstream(newest)).Aggregate((a, b) => PackageVersions.CompareDpkg(a, b) <= 0 ? a : b);

        static string Upstream(string version) => version.LastIndexOf('-') is > 0 and var dash ? version[..dash] : version;
    }

    /// <summary>
    /// Ubuntu and Debian: per source package with its source version. Also says whether the running kernel was checked.
    /// </summary>
    private static (List<VulnerabilityFinding> Findings, bool KernelChecked) MatchDpkg(string distribution, IReadOnlyList<InstalledPackage> packages,
        string? runningKernel, string? architecture, PackageState state, Func<string, IReadOnlyList<VulnerabilityRecord>> records,
        Func<string, VulnerabilitySeverity>? ubuntuPriority, bool kernelRecords, CancellationToken cancellationToken)
    {
        var kernelChecked = false;
        var findings = new List<VulnerabilityFinding>();
        var proServices = state.UbuntuProServices.ToHashSet(StringComparer.Ordinal);

        // The kernel source package of Debian is "linux"; several versions are installed at once, and only the running one counts.
        var runningKernelPackage = RunningDebianKernel(packages, runningKernel, distribution);
        foreach (var group in packages.GroupBy(p => TrackedSourceOf(p, distribution).Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = group.Key;
            string version;
            if (distribution == Debian && source == "linux")
            {
                if (runningKernelPackage is null)
                {
                    continue;
                }

                version = TrackedSourceOf(runningKernelPackage, distribution).Version;
                kernelChecked = true;
            }
            else
            {
                version = JudgedDpkgVersion(source, group.Select(p => TrackedSourceOf(p, distribution).Version));
            }

            var binaries = group.Select(p => p.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            foreach (var record in records(source).Where(r => !r.IsKernel))
            {
                if (Judge(record, version, proServices, PackageVersions.CompareDpkg) is { } state2)
                {
                    var (severity, word) = Severity(record, distribution, ubuntuPriority);
                    findings.Add(new VulnerabilityFinding(record.Cve, source, version, record.FixedVersion, state2, severity, word, record.Cvss, record.Advisory,
                        binaries, distribution == Debian && source == "linux"));
                }
            }
        }

        // Ubuntu: the running kernel, by the one flavour whose pattern its release matches. The RISC-V flavours run under the same
        // name as the generic one ("-generic"), so they count only on riscv64.
        if (distribution == Ubuntu && kernelRecords && runningKernel is { Length: > 0 } && KernelAbi(runningKernel) is { } abi)
        {
            var flavour = RunningFlavour(records, runningKernel, architecture);
            if (flavour is not null)
            {
                kernelChecked = true;
                foreach (var record in flavour)
                {
                    var fixedAbi = record.FixedVersion is null ? null : KernelAbi(record.FixedVersion);
                    var state2 = record.Status switch
                    {
                        VulnerabilityRecordStatus.Fixed when fixedAbi is not null && PackageVersions.CompareDpkg(abi, fixedAbi) >= 0 => (VulnerabilityFixState?)null,
                        VulnerabilityRecordStatus.Fixed => record.ProService is { } service && !proServices.Contains(service)
                            ? VulnerabilityFixState.ProOnly
                            : VulnerabilityFixState.Fixable,
                        VulnerabilityRecordStatus.NoFix => VulnerabilityFixState.NoFix,
                        _ => VulnerabilityFixState.NotOpen
                    };
                    if (state2 is { } fixState)
                    {
                        findings.Add(new VulnerabilityFinding(record.Cve, record.Package, runningKernel, record.FixedVersion, fixState,
                            record.Severity, record.SourceSeverity, record.Cvss, record.Advisory, [], true));
                    }
                }
            }
        }

        return (findings, kernelChecked);
    }

    private static InstalledPackage? RunningDebianKernel(IReadOnlyList<InstalledPackage> packages, string? runningKernel, string distribution) =>
        string.IsNullOrEmpty(runningKernel) || distribution != Debian
            ? null
            : packages.FirstOrDefault(p => p.Name.StartsWith("linux-image-", StringComparison.Ordinal) && IsRunningKernelPackage(p, runningKernel) &&
                                           TrackedSourceOf(p, distribution).Name == "linux");

    /// <summary>The records of the one Ubuntu kernel flavour that runs; a pattern is evaluated once, not for every record that carries it.</summary>
    private static List<VulnerabilityRecord>? RunningFlavour(Func<string, IReadOnlyList<VulnerabilityRecord>> records, string runningKernel,
        string? architecture)
    {
        var riscv = string.Equals(architecture, "riscv64", StringComparison.OrdinalIgnoreCase);
        var outcomes = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool Matches(string pattern) =>
            outcomes.TryGetValue(pattern, out var known) ? known : outcomes[pattern] = KernelMatches(pattern, runningKernel);

        return records(KernelRecordsKey)
            .Where(r => r.KernelPattern is { } p && r.Package.Contains("riscv", StringComparison.Ordinal) == riscv && Matches(p))
            .GroupBy(r => r.Package, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .FirstOrDefault()?.ToList();
    }

    /// <summary>How one finding ended; for more than one of an endpoint, ask one <see cref="EndReasons"/>.</summary>
    public static VulnerabilityEndReason EndReason(string cve, string package, bool isKernel, string? fixedVersion, IReadOnlyCollection<string> binaries,
        VulnerabilityMatch match, PackageState? state, IReadOnlyList<InstalledPackage> packages, string? runningKernel,
        Func<string, IReadOnlyList<VulnerabilityRecord>>? records, string? architecture = null) =>
        new EndReasons(match, state, packages, runningKernel, records, architecture).Of(cve, package, isKernel, fixedVersion, binaries);

    /// <summary>
    /// How the open findings ended that a match no longer gives. Only a version that is compared and is at or above the fixed one counts as
    /// fixed, by the rules of the distribution; a finding that is gone for any other reason (the distribution withdrew it, the package now
    /// comes from somewhere else, another kernel flavour runs) was never remediated. What all findings of an endpoint need is worked out once:
    /// thousands can end together, and the number of packages is the word of the endpoint.
    /// </summary>
    public sealed class EndReasons(VulnerabilityMatch match, PackageState? state, IReadOnlyList<InstalledPackage> packages, string? runningKernel,
        Func<string, IReadOnlyList<VulnerabilityRecord>>? records, string? architecture = null)
    {
        private readonly Lazy<HashSet<string>> _livepatched = new(() => (state?.LivepatchFixes ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase));
        private readonly Lazy<HashSet<string>> _streams = new(() => (state?.ModuleStreams ?? []).ToHashSet(StringComparer.Ordinal));
        private readonly Lazy<List<VulnerabilityRecord>?> _flavour = new(() =>
            string.IsNullOrEmpty(runningKernel) || records is null ? null : RunningFlavour(records, runningKernel, architecture));
        private readonly Lazy<string?> _debianKernel = new(() => RunningDebianKernel(packages.Except(match.NotCovered).ToList(), runningKernel, match.Distribution ?? string.Empty) is { } image
            ? TrackedSourceOf(image, match.Distribution!).Version : null);
        private readonly Lazy<Dictionary<string, Source>> _sources = new(() =>
        {
            var notCovered = match.NotCovered.ToHashSet();
            return packages.GroupBy(p => TrackedSourceOf(p, match.Distribution!).Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new Source(g.Select(p => p.Name).ToHashSet(StringComparer.Ordinal), g.Where(p => !notCovered.Contains(p)).ToList()),
                    StringComparer.Ordinal);
        });

        /// <summary>The installed packages of one source: their names, the ones that are covered, and the version they are judged by.</summary>
        private sealed record Source(HashSet<string> Names, List<InstalledPackage> Covered)
        {
            public string? JudgedVersion { get; set; }
        }

        public VulnerabilityEndReason Of(string cve, string package, bool isKernel, string? fixedVersion, IReadOnlyCollection<string> binaries)
        {
            if (match.Coverage != VulnerabilityCoverage.Covered || state is null || records is null || match.Distribution is not { } distribution)
            {
                return VulnerabilityEndReason.Withdrawn;
            }

            if (isKernel && state.LivepatchActive && _livepatched.Value.Contains(cve))
            {
                return VulnerabilityEndReason.Fixed;
            }

            var source = _sources.Value.GetValueOrDefault(package);
            if (!isKernel && (source is null || distribution == AlmaLinux && binaries.Count > 0 && !binaries.Any(source.Names.Contains)))
            {
                return VulnerabilityEndReason.Removed;
            }

            var isFixed = distribution switch
            {
                AlmaLinux => RpmIsFixed(cve, isKernel, fixedVersion, source?.Covered ?? [], _streams.Value, runningKernel, records),
                Ubuntu when isKernel => UbuntuKernelIsFixed(cve, package, fixedVersion, runningKernel, _flavour.Value),
                _ => DpkgIsFixed()
            };
            return isFixed ? VulnerabilityEndReason.Fixed : VulnerabilityEndReason.Withdrawn;

            bool DpkgIsFixed()
            {
                string? installed;
                if (isKernel)
                {
                    installed = _debianKernel.Value;
                }
                else
                {
                    installed = source is not { Covered.Count: > 0 } ? null
                        : source.JudgedVersion ??= JudgedDpkgVersion(package, source.Covered.Select(p => TrackedSourceOf(p, distribution).Version));
                }

                // What the feed says now decides: a finding without a fix can have got one that is installed already.
                var record = records(package).FirstOrDefault(r => r.Cve == cve && !r.IsKernel);
                var target = record is null ? fixedVersion : record.Status == VulnerabilityRecordStatus.Fixed ? record.FixedVersion : null;
                return installed is not null && target is not null && PackageVersions.CompareDpkg(installed, target) >= 0;
            }
        }
    }

    private static bool UbuntuKernelIsFixed(string cve, string package, string? fixedVersion, string? runningKernel, List<VulnerabilityRecord>? flavour)
    {
        // Another flavour that runs now says nothing of the one the finding was about.
        if (string.IsNullOrEmpty(runningKernel) || flavour is null || flavour[0].Package != package)
        {
            return false;
        }

        var record = flavour.FirstOrDefault(r => r.Cve == cve);
        var target = record is null ? fixedVersion : record.Status == VulnerabilityRecordStatus.Fixed ? record.FixedVersion : null;
        return KernelAbi(runningKernel) is { } abi && target is not null && KernelAbi(target) is { } fixedAbi && PackageVersions.CompareDpkg(abi, fixedAbi) >= 0;
    }

    private static bool RpmIsFixed(string cve, bool isKernel, string? fixedVersion, IReadOnlyList<InstalledPackage> covered, IReadOnlySet<string> streams,
        string? runningKernel, Func<string, IReadOnlyList<VulnerabilityRecord>> records)
    {
        var running = RunningRpmKernel(runningKernel);
        var installed = covered.Where(p => IsRpmKernel(p.Name) == isKernel && (!isKernel || p.Version == running)).ToList();
        var judged = installed
            .Select(p => (Package: p, Fixes: records(p.Name).Where(r => r.Cve == cve && r.FixedVersion is not null && SameStream(p, r, streams))
                .Select(r => r.FixedVersion!).ToList()))
            .Where(p => p.Fixes.Count > 0)
            .ToList();
        // Without a record of the CVE any more only the fix the finding named is left to compare with.
        return judged.Count > 0
            ? judged.All(p => RpmFixed(RpmEvr(p.Package), p.Fixes))
            : fixedVersion is not null && installed.Count > 0 && installed.All(p => PackageVersions.CompareRpm(RpmEvr(p), fixedVersion) >= 0);
    }

    /// <summary>The key under which the kernel records of an Ubuntu release are looked up.</summary>
    public const string KernelRecordsKey = "*kernel*";

    /// <summary>AlmaLinux: per installed binary package against the errata that name it, grouped by source package.</summary>
    private static (List<VulnerabilityFinding> Findings, bool KernelChecked) MatchRpm(IReadOnlyList<InstalledPackage> packages, string? runningKernel,
        Func<string, IReadOnlyList<VulnerabilityRecord>> records, IReadOnlySet<string> enabledStreams, CancellationToken cancellationToken)
    {
        var running = RunningRpmKernel(runningKernel);
        var hits = new List<(InstalledPackage Package, string Version, VulnerabilityRecord Record)>();
        foreach (var group in packages.GroupBy(p => p.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isKernel = IsRpmKernel(group.Key);
            InstalledPackage? package;
            if (isKernel)
            {
                // Several kernels are installed; only the running one counts.
                package = running is null ? null : group.FirstOrDefault(p => p.Version == running);
            }
            else
            {
                package = group.Aggregate((a, b) => PackageVersions.CompareRpm(RpmEvr(a), RpmEvr(b)) >= 0 ? a : b);
            }

            if (package is null)
            {
                continue;
            }

            var evr = RpmEvr(package);
            var applicable = records(package.Name).Where(r => r.FixedVersion is not null && SameStream(package, r, enabledStreams));
            foreach (var errata in applicable.GroupBy(r => r.Cve, StringComparer.Ordinal))
            {
                if (!RpmFixed(evr, errata.Select(r => r.FixedVersion!).ToList()))
                {
                    hits.AddRange(errata.Where(r => PackageVersions.CompareRpm(evr, r.FixedVersion!) < 0).Select(r => (package, package.Version, r)));
                }
            }
        }

        var findings = hits.GroupBy(h => (h.Record.Cve, Source: SourceOf(h.Package).Name))
            .Select(g =>
            {
                var first = g.OrderBy(h => h.Record.Severity).Last();
                var binaries = g.Select(h => h.Package.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                var fixedVersion = g.Select(h => h.Record.FixedVersion!).Aggregate((a, b) => PackageVersions.CompareRpm(a, b) >= 0 ? a : b);
                return new VulnerabilityFinding(g.Key.Cve, g.Key.Source, first.Version, fixedVersion, VulnerabilityFixState.Fixable, first.Record.Severity,
                    first.Record.SourceSeverity, first.Record.Cvss, first.Record.Advisory, binaries, g.Any(h => IsRpmKernel(h.Package.Name)));
            })
            .ToList();
        return (findings, running is not null && packages.Any(p => IsRpmKernel(p.Name) && p.Version == running));
    }

    /// <summary>
    /// Whether an installed rpm version has the fix of a CVE that several errata name. AlmaLinux lists a CVE in the errata of every minor
    /// branch it was fixed in: once for 9.8 (<c>2.9.13-14.el9_8.4</c>) and again in the rebase of 9.9 (<c>2.9.13-18.el9_9.1</c>), and a
    /// version of 9.8 sorts below every version of 9.9. Only the fixes of the branch of the installed version and of later branches count,
    /// and the lowest of those decides: a version of 9.8 at or above the fix of 9.8 is fixed, while a version of 9.5 above the fix of 9.4
    /// is not (the 9.5 kernel that came out before the backport). A version without a branch (<c>.el9</c>) counts as the newest branch;
    /// when no fix is of its branch or a later one, the newest fix decides.
    /// </summary>
    public static bool RpmFixed(string installed, IReadOnlyCollection<string> fixedVersions)
    {
        if (fixedVersions.Count == 0)
        {
            return true;
        }

        var branch = RpmBranch(installed);
        var candidates = fixedVersions.Where(f => RpmBranch(f) >= branch).ToList();
        var decisive = candidates.Count > 0
            ? candidates.Aggregate((a, b) => PackageVersions.CompareRpm(a, b) <= 0 ? a : b)
            : fixedVersions.Aggregate((a, b) => PackageVersions.CompareRpm(a, b) >= 0 ? a : b);
        return PackageVersions.CompareRpm(installed, decisive) >= 0;
    }

    /// <summary>
    /// The minor branch of an rpm version: 8 for <c>.el9_8.4</c> and <c>.module_el9.8.0+12+ab</c>; <see cref="int.MaxValue"/> for a version
    /// without one (<c>.el9</c>), which is a build of the newest branch.
    /// </summary>
    public static int RpmBranch(string version)
    {
        var match = RpmBranchPattern().Match(version);
        return match.Success && int.TryParse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value,
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minor)
            ? minor
            : int.MaxValue;
    }

    [GeneratedRegex(@"\.el\d+_(\d+)|\.module[_+]el\d+\.(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex RpmBranchPattern();

    /// <summary>How a record stands for an installed version, or null when it does not apply (fixed already, or not affected).</summary>
    private static VulnerabilityFixState? Judge(VulnerabilityRecord record, string installed, IReadOnlySet<string> proServices, Func<string, string, int> compare) =>
        record.Status switch
        {
            VulnerabilityRecordStatus.Fixed when record.FixedVersion is null || compare(installed, record.FixedVersion) >= 0 => null,
            VulnerabilityRecordStatus.Fixed when record.ProService is { } service && !proServices.Contains(service) => VulnerabilityFixState.ProOnly,
            VulnerabilityRecordStatus.Fixed => VulnerabilityFixState.Fixable,
            VulnerabilityRecordStatus.NoFix => VulnerabilityFixState.NoFix,
            _ => VulnerabilityFixState.NotOpen
        };

    private static (VulnerabilitySeverity Severity, string? Word) Severity(VulnerabilityRecord record, string distribution,
        Func<string, VulnerabilitySeverity>? ubuntuPriority)
    {
        if (record.Severity != VulnerabilitySeverity.Unknown || distribution != Debian)
        {
            return (record.Severity, record.SourceSeverity);
        }

        // Debian has no urgency for most CVEs: Ubuntu's priority for the same CVE, named as such.
        var borrowed = ubuntuPriority?.Invoke(record.Cve) ?? VulnerabilitySeverity.Unknown;
        return borrowed == VulnerabilitySeverity.Unknown
            ? (FromCvss(record.Cvss), record.SourceSeverity)
            : (borrowed, $"Ubuntu: {borrowed.ToString().ToLowerInvariant()}");
    }

    /// <summary>The source package of a binary, or the binary itself when the agent named none.</summary>
    public static (string Name, string Version) SourceOf(InstalledPackage package) =>
        (string.IsNullOrEmpty(package.SourceName) ? package.Name : package.SourceName,
            string.IsNullOrEmpty(package.SourceVersion) ? package.Version : package.SourceVersion);

    /// <summary>The ABI of an Ubuntu kernel: "5.15.0-125-generic" and "5.15.0-125.135" are both "5.15.0-125".</summary>
    public static string? KernelAbi(string version)
    {
        var match = KernelAbiPattern().Match(version);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^(?:\d+:)?(\d+\.\d+\.\d+-\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex KernelAbiPattern();

    /// <summary>The longest kernel pattern that is stored; one that is longer is refused rather than cut.</summary>
    public const int MaxKernelPattern = 500;

    /// <summary>
    /// The pattern of a kernel flavour, or null when it cannot be used. A feed is untrusted input, so only patterns the engine without
    /// backtracking takes are used: their time grows with the length of the text and never explodes.
    /// </summary>
    private static Regex? KernelRegex(string pattern)
    {
        if (pattern.Length is 0 or > MaxKernelPattern)
        {
            return null;
        }

        try
        {
            return new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(50));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Whether one of the running kernels is of the flavour a pattern describes; the pattern is read once.</summary>
    public static bool AnyKernelMatches(string pattern, IEnumerable<string> runningKernels)
    {
        if (KernelRegex(pattern) is not { } regex)
        {
            return false;
        }

        foreach (var kernel in runningKernels)
        {
            try
            {
                if (regex.IsMatch(kernel))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // This kernel is not matched; the endpoint then shows its kernel as not checked.
            }
        }

        return false;
    }

    /// <summary>Whether the running kernel is of the flavour a pattern of the feed describes. A pattern that cannot be used matches nothing.</summary>
    public static bool KernelMatches(string pattern, string runningKernel) => AnyKernelMatches(pattern, [runningKernel]);

    [GeneratedRegex(@"^([0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5})-[0-9]{1,6}(-[a-z][a-z0-9]{0,15}(?:-[a-z0-9]{1,15}){0,3})\z", RegexOptions.CultureInvariant)]
    private static partial Regex KernelSeriesPattern();

    /// <summary>
    /// The series and flavour of an Ubuntu kernel: "5.15.0-125-generic" is "5.15.0-generic", so a new kernel of the same flavour does not
    /// change what is needed. Null for any other text: it is the word of an agent, and what is needed is shared by every client.
    /// </summary>
    public static string? KernelSeries(string? uname) =>
        uname is not null && KernelSeriesPattern().Match(uname) is { Success: true } match ? match.Groups[1].Value + match.Groups[2].Value : null;

    /// <summary>
    /// Whether the records of a feed were made for a release: the feed of an Ubuntu release always is, the ones of Debian and AlmaLinux hold
    /// the releases that were in use when they were fetched.
    /// </summary>
    public static bool ScopeHasRelease(string distribution, string? scope, string release) =>
        distribution == Ubuntu || (scope ?? string.Empty).Split(',').Contains(release, StringComparer.Ordinal);

    /// <summary>Whether the records of an Ubuntu feed were made for the running kernel of an endpoint.</summary>
    public static bool ScopeHasKernel(string? scope, string? runningKernel, string? architecture)
    {
        var parts = (scope ?? string.Empty).Split(';');
        return KernelSeries(runningKernel) is { } series && parts[0].Split(',').Contains(series, StringComparer.Ordinal) &&
               (!string.Equals(architecture, "riscv64", StringComparison.OrdinalIgnoreCase) || parts.Contains("riscv", StringComparer.Ordinal));
    }

    private static bool IsRpmKernel(string name) => name is "kernel" || name.StartsWith("kernel-", StringComparison.Ordinal) &&
        !name.StartsWith("kernel-tools", StringComparison.Ordinal) && !name.StartsWith("kernel-headers", StringComparison.Ordinal) &&
        name != "kernel-srpm-macros";

    /// <summary>
    /// "5.14.0-427.13.1.el9_4.x86_64" is the kernel package version "5.14.0-427.13.1.el9_4". A variant names itself behind the architecture:
    /// "...el9_4.x86_64+rt", "...el9_4.aarch64+64k", "...el9_4.x86_64+debug".
    /// </summary>
    private static string? RunningRpmKernel(string? uname)
    {
        if (string.IsNullOrEmpty(uname))
        {
            return null;
        }

        var plus = uname.LastIndexOf('+');
        if (plus > 0 && uname[(plus + 1)..] is "rt" or "64k" or "debug" or "rt-debug" or "64k-debug" or "rt-64k" or "rt-64k-debug")
        {
            uname = uname[..plus];
        }

        var dot = uname.LastIndexOf('.');
        return dot > 0 && uname[(dot + 1)..] is "x86_64" or "x86_64_v2" or "aarch64" or "ppc64le" or "s390x" ? uname[..dot] : uname;
    }

    private static string RpmEvr(InstalledPackage package) => package.Epoch > 0 ? $"{package.Epoch}:{package.Version}" : package.Version;

    /// <summary>Whether an rpm version is a build of a module stream ("3.3.1-9.module_el8.5.0+2586+018f24d7").</summary>
    public static bool IsModuleBuild(string version) =>
        version.Contains(".module_el", StringComparison.Ordinal) || version.Contains(".module+el", StringComparison.Ordinal);

    [GeneratedRegex(@"(?<![\w.+-])([A-Za-z0-9_.+-]+):([A-Za-z0-9_.+-]+)(?![\w.+-])", RegexOptions.CultureInvariant)]
    private static partial Regex ModuleStreamPattern();

    /// <summary>
    /// The module streams an AlmaLinux errata names in its summary, as "name:stream" separated by commas: "Important: virt:rhel and
    /// virt-devel:rhel security update" gives "virt:rhel,virt-devel:rhel". Null when it names none.
    /// </summary>
    public static string? ModuleStreamsOf(string? summary)
    {
        if (string.IsNullOrEmpty(summary))
        {
            return null;
        }

        var streams = ModuleStreamPattern().Matches(summary).Select(m => m.Value).Distinct(StringComparer.Ordinal).ToList();
        return streams.Count == 0 ? null : string.Join(',', streams);
    }

    private static IEnumerable<string> StreamsOf(VulnerabilityRecord record) =>
        record.ModuleStreams is { } streams ? streams.Split(',', StringSplitOptions.RemoveEmptyEntries) : [];

    private static string ModuleOf(string stream) => stream.Split(':')[0];

    /// <summary>
    /// A module build without %{MODULARITYLABEL} (every module package on the AlmaLinux 8.5 test endpoint) whose module has no stream
    /// enabled on the endpoint, or whose streams the agent did not report: which errata apply is unknown, so the package is not
    /// covered rather than shown clean.
    /// </summary>
    private static bool StreamUnknown(InstalledPackage package, IReadOnlyList<VulnerabilityRecord> records, IReadOnlySet<string> enabledStreams)
    {
        if (!string.IsNullOrEmpty(package.ModuleStream) || !IsModuleBuild(package.Version))
        {
            return false;
        }

        var modules = records.SelectMany(StreamsOf).Select(ModuleOf).ToHashSet(StringComparer.Ordinal);
        return modules.Count > 0 && !enabledStreams.Any(s => modules.Contains(ModuleOf(s)));
    }

    /// <summary>
    /// Whether an errata applies to the stream of an installed package (VULNERABILITIES.md §5): a package outside streams only to fixed
    /// versions outside module builds; a module build to the errata of its stream, from %{MODULARITYLABEL} or else from the streams
    /// enabled on the endpoint, as the errata names them in its summary.
    /// </summary>
    private static bool SameStream(InstalledPackage package, VulnerabilityRecord record, IReadOnlySet<string> enabledStreams)
    {
        var fixedVersion = record.FixedVersion!;
        if (!IsModuleBuild(package.Version) && string.IsNullOrEmpty(package.ModuleStream))
        {
            return !IsModuleBuild(fixedVersion);
        }

        if (!IsModuleBuild(fixedVersion))
        {
            return false;
        }

        var streams = StreamsOf(record).ToList();
        if (!string.IsNullOrEmpty(package.ModuleStream))
        {
            // "nginx:1.20:8040020210610090125:9edba152" is the stream "nginx:1.20".
            var parts = package.ModuleStream.Split(':');
            return streams.Count > 0 && parts.Length >= 2
                ? streams.Contains($"{parts[0]}:{parts[1]}", StringComparer.Ordinal)
                : SameStream(package.ModuleStream, fixedVersion);
        }

        return streams.Any(enabledStreams.Contains);
    }

    /// <summary>
    /// AlmaLinux 8 module streams by version, for an errata whose summary names no stream: a package of a stream is compared only
    /// with fixed versions of a module build of the same stream version, a package outside streams only with fixed versions outside
    /// module builds (VULNERABILITIES.md §5).
    /// </summary>
    public static bool SameStream(string? moduleStream, string fixedVersion)
    {
        var fixedIsModule = fixedVersion.Contains(".module_el", StringComparison.Ordinal) || fixedVersion.Contains(".module+el", StringComparison.Ordinal);
        if (string.IsNullOrEmpty(moduleStream))
        {
            return !fixedIsModule;
        }

        if (!fixedIsModule)
        {
            return false;
        }

        var parts = moduleStream.Split(':');
        if (parts.Length < 2 || parts[1].Length == 0)
        {
            return true;
        }

        var (_, version, _) = PackageVersions.SplitRpm(fixedVersion);
        return version == parts[1] || version.StartsWith(parts[1] + ".", StringComparison.Ordinal);
    }
}
