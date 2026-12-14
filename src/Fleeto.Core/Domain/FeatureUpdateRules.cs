using System.Globalization;
using System.Text.RegularExpressions;
using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>What a patch policy does with a new version of Windows an endpoint is offered, with the reason in words for the Patches tab.</summary>
/// <param name="Allowed">A round may install it now.</param>
public sealed record FeatureUpdateVerdict(bool Allowed, string Note);

/// <summary>
/// Feature updates of Windows (a new version, such as 25H2 to 26H2) by a patch policy of engine Fleeto (0.9.0, <c>PATCHING.md</c> §18.6).
/// Off by default and never implied by "all missing updates": the policy names the highest version, with its own wait after the release of
/// that version. Only on workstations, only within the same Windows (10 stays 10), and only a version Fleeto can read from the title.
/// Shared by the workers (writing the round), fleeto-signer (judging it again before signing) and web (the note on the tab).
/// </summary>
public static partial class FeatureUpdateRules
{
    public const int MaxDelayDays = 365;
    public const int DefaultDelayDays = 30;
    public const int MaxVersionLength = 4;

    /// <summary>
    /// How often the rounds of a policy try a feature update on one endpoint within <see cref="AttemptWindow"/>. An upgrade that fails
    /// often does so after the restart and rolls back for an hour, which must not repeat in every round.
    /// </summary>
    public const int MaxAttempts = 3;

    public static readonly TimeSpan AttemptWindow = TimeSpan.FromDays(90);

    public const string OrdinaryOpenMessage = "The other updates of this round were not installed, so the new version of Windows waits for the next round.";
    public const string RestartFirstMessage = "The endpoint needs a restart first, so the new version of Windows waits for the next round.";

    public static readonly string AttemptsNote =
        $"The rounds of its patch policy tried this {MaxAttempts} times in {(int)AttemptWindow.TotalDays} days without success and stopped for now. Read the output of the last attempt, or deploy it by hand.";

    [GeneratedRegex(@"\bWindows (10|11)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex ProductPattern();

    [GeneratedRegex(@"\b[0-9]{2}H[12]\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[0-9]{2}H[12]\z", RegexOptions.CultureInvariant, 100)]
    private static partial Regex ExactVersionPattern();

    /// <summary>True for a version as Windows names it, such as 26H2.</summary>
    public static bool IsVersion(string? value) => value is not null && ExactVersionPattern().IsMatch(value);

    /// <summary>
    /// The version as stored: trimmed, upper case. Null means no round installs a feature update; an empty one stays empty, so
    /// <see cref="Validate"/> asks for it instead of the option going off unseen.
    /// </summary>
    public static string? Normalize(string? value) => value?.Trim().ToUpperInvariant();

    /// <summary>True when the rounds of the policy install feature updates at all.</summary>
    public static bool Enabled(PatchPolicy policy) => policy.Engine == PatchEngine.Fleeto && IsVersion(policy.FeatureUpdateMaxVersion);

    /// <summary>10 or 11 from a name or title; null when it names none, or both.</summary>
    public static int? ProductOf(string? text)
    {
        var found = ProductPattern().Matches(text ?? string.Empty)
            .Select(m => m.Value.EndsWith("11", StringComparison.Ordinal) ? 11 : 10).Distinct().ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>The version a feature update brings, from its title in any language; null when the title names none, or more than one.</summary>
    public static string? VersionOf(string? title)
    {
        var found = VersionPattern().Matches(title ?? string.Empty).Select(m => m.Value.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>The release date per version ("11-26H2") from the releases of Windows the workers fetch for the end-of-life report.</summary>
    public static IReadOnlyDictionary<string, DateOnly> ReleaseDates(IEnumerable<EndOfLifeRelease> releases) =>
        releases.Where(r => r is { Product: EndOfLifeProduct.Windows, ReleasedOn: not null })
            .Select(r => (Parts: r.Release.Split('-'), On: r.ReleasedOn!.Value))
            .Where(r => r.Parts.Length >= 2 && r.Parts[0] is "10" or "11" && IsVersion(r.Parts[1].ToUpperInvariant()))
            .GroupBy(r => $"{r.Parts[0]}-{r.Parts[1].ToUpperInvariant()}", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(r => r.On), StringComparer.Ordinal);

    /// <summary>
    /// Judges one feature update. The wait counts from the release of the version itself; Microsoft publishes the same version again with
    /// newer contents, so the date of the update would move along. Without that date the update's own, or when Fleeto first saw it.
    /// </summary>
    public static FeatureUpdateVerdict Judge(PatchPolicy? policy, EndpointClass endpointClass, string? osPlatform, string? osName,
        EndpointMissingUpdate update, IReadOnlyDictionary<string, DateOnly> releaseDates, DateTime nowUtc)
    {
        static FeatureUpdateVerdict No(string note) => new(false, note);
        if (PatchRules.FeatureUpdateProblem(endpointClass, osName, 1, 1) is { } problem)
        {
            return No(problem);
        }

        if (!string.Equals(osPlatform, "windows", StringComparison.OrdinalIgnoreCase) || !update.IsFeatureUpdate || update.Held || update.Removal)
        {
            return No("This is not a new version of Windows a round can install.");
        }

        if (policy is not { Enabled: true } || !Enabled(policy))
        {
            return No("No round installs it. Deploy it by hand, or allow feature updates in the patch policy.");
        }

        var max = policy.FeatureUpdateMaxVersion!;
        if (VersionOf(update.Name) is not { } version || ProductOf(update.Name) is not { } product)
        {
            return No("Fleeto cannot read the version from its title, so no round installs it. Deploy it by hand.");
        }

        if (ProductOf(osName) != product || osName!.Contains("LTS", StringComparison.OrdinalIgnoreCase))
        {
            return No($"A round never moves an endpoint to another Windows, such as from 10 to 11. Deploy Windows {product} by hand.");
        }

        if (string.CompareOrdinal(version, max) > 0)
        {
            return No($"The patch policy {policy.Name} allows versions up to {max}, so no round installs {version}.");
        }

        if (policy.Scope == PatchUpdateScope.Filtered && policy.ExcludedNames.Any(pattern => PatchRounds.Matches(pattern, update.Name)))
        {
            return No($"The patch policy {policy.Name} leaves out updates with this name.");
        }

        var released = releaseDates.TryGetValue($"{product}-{version}", out var on)
            ? on.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
            : update.ReleaseDate is { } date
                ? date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
                : update.FirstSeenAt ?? update.UpdatedAt;
        var from = released.AddDays(policy.FeatureUpdateDelayDays);
        return from > nowUtc
            ? No($"The rounds of the patch policy {policy.Name} install it from {from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.")
            : new FeatureUpdateVerdict(true, $"The next round of the patch policy {policy.Name} installs it, after the other updates.");
    }

    /// <summary>The feature update a round installs on an endpoint: the newest version the policy allows; null when there is none.</summary>
    public static EndpointMissingUpdate? Choose(PatchPolicy policy, EndpointClass endpointClass, string? osPlatform, string? osName,
        IEnumerable<EndpointMissingUpdate> missing, IReadOnlyDictionary<string, DateOnly> releaseDates, DateTime nowUtc) =>
        missing.Where(u => u.IsFeatureUpdate && Judge(policy, endpointClass, osPlatform, osName, u, releaseDates, nowUtc).Allowed)
            .OrderByDescending(u => VersionOf(u.Name), StringComparer.Ordinal)
            .ThenBy(u => u.ExternalUpdateId, StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>The time a feature update may take: that of the policy, never less than a deployment by hand gets.</summary>
    public static int TimeoutSeconds(PatchPolicy policy) => Math.Max(PatchRounds.TimeoutSeconds(policy), PatchRules.InstallTimeoutSeconds);

    /// <summary>Null when the options of the policy are valid; otherwise the problem, stated for the person who filled it in.</summary>
    public static string? Validate(PatchPolicy policy)
    {
        if (policy.FeatureUpdateDelayDays is < 0 or > MaxDelayDays)
        {
            return $"The wait after the release of a Windows version must be between 0 and {MaxDelayDays} days.";
        }

        if (policy.FeatureUpdateMaxVersion is null)
        {
            return null;
        }

        if (policy.Engine != PatchEngine.Fleeto)
        {
            return "Feature updates up to a Windows version exist only for patching by Fleeto.";
        }

        if (!IsVersion(policy.FeatureUpdateMaxVersion))
        {
            return "Enter the highest Windows version as Microsoft names it, such as 26H2.";
        }

        return policy.AppliesTo == CheckAppliesTo.Server
            ? "Fleeto installs a new version of Windows only on workstations, and this patch policy is for servers."
            : null;
    }
}
