using Fleeto.Core.Domain;
using Fleeto.Core.Entities;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Feature updates of Windows by a patch policy (0.9.0, PATCHING.md section 18.6): off unless the policy names the highest version, never
/// on a server, never to another Windows, and with a wait that counts from the release of the version.
/// </summary>
public sealed class FeatureUpdateRuleTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 20, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlyDictionary<string, DateOnly> Dates = FeatureUpdateRules.ReleaseDates(
    [
        Release("11-26h2-e", new DateOnly(2026, 9, 30)), Release("11-26h2-w", new DateOnly(2026, 9, 29)),
        Release("11-25h2-w", new DateOnly(2025, 9, 30)), Release("10-1909", new DateOnly(2019, 11, 12)), Release("11-24h2-w", null)
    ]);

    private static EndOfLifeRelease Release(string name, DateOnly? on) => new(EndOfLifeProduct.Windows, name, name, null, null, null, on);

    private static PatchPolicy Policy(Action<PatchPolicy>? configure = null)
    {
        var policy = new PatchPolicy
        {
            Name = "Pilot", Engine = PatchEngine.Fleeto, Enabled = true, WeekDays = WeekDays.Wednesday, FeatureUpdateMaxVersion = "26H2"
        };
        configure?.Invoke(policy);
        return policy;
    }

    private static EndpointMissingUpdate Update(string name = "Windows 11, version 26H2", Action<EndpointMissingUpdate>? configure = null)
    {
        var update = new EndpointMissingUpdate
        {
            ExternalUpdateId = name, Name = name, IsFeatureUpdate = true, ReleaseDate = DateOnly.FromDateTime(Now), FirstSeenAt = Now, UpdatedAt = Now
        };
        configure?.Invoke(update);
        return update;
    }

    private static FeatureUpdateVerdict Judge(PatchPolicy? policy, EndpointMissingUpdate? update = null, string osName = "Windows 11 Pro",
        EndpointClass endpointClass = EndpointClass.Workstation) =>
        FeatureUpdateRules.Judge(policy, endpointClass, "windows", osName, update ?? Update(), Dates, Now);

    [Theory]
    [InlineData("Windows 11, version 26H2", 11, "26H2")]
    [InlineData("Functie-update voor Windows 10, versie 22h2", 10, "22H2")]
    [InlineData("Upgrade to Windows 11 (business editions), version 24H2, en-us x64", 11, "24H2")]
    [InlineData("Windows Server 2025", null, null)]
    [InlineData("Windows 11, version 25H2 or 26H2", 11, null)]
    [InlineData("Windows 10 to Windows 11", null, null)]
    [InlineData("", null, null)]
    public void The_product_and_version_are_read_from_the_title(string title, int? product, string? version) =>
        Assert.Equal((product, version), (FeatureUpdateRules.ProductOf(title), FeatureUpdateRules.VersionOf(title)));

    [Fact]
    public void A_round_installs_one_only_when_the_policy_names_a_version()
    {
        Assert.True(Judge(Policy()).Allowed);
        Assert.False(Judge(null).Allowed);
        Assert.False(Judge(Policy(p => p.FeatureUpdateMaxVersion = null)).Allowed);
        Assert.False(Judge(Policy(p => p.Enabled = false)).Allowed);
        Assert.False(Judge(Policy(p => p.Engine = PatchEngine.Action1)).Allowed);
        Assert.Contains("up to 25H2", Judge(Policy(p => p.FeatureUpdateMaxVersion = "25H2")).Note);
        Assert.Contains("leaves out", Judge(Policy(p => (p.Scope, p.ExcludedNames) = (PatchUpdateScope.Filtered, ["Windows 11*"]))).Note);
        // Never as one of "all missing updates".
        Assert.False(PatchRounds.Allows(Policy(), Update(), "windows", Now));
    }

    [Fact]
    public void Never_on_a_server_to_another_Windows_or_without_a_readable_version()
    {
        Assert.False(Judge(Policy(), endpointClass: EndpointClass.Server).Allowed);
        Assert.False(Judge(Policy(), osName: "Windows Server 2022 Standard").Allowed);
        Assert.Contains("another Windows", Judge(Policy(), osName: "Windows 10 Pro").Note);
        Assert.False(Judge(Policy(), osName: "Windows 11 Enterprise LTSC").Allowed);
        Assert.Contains("cannot read", Judge(Policy(), Update("Windows, new version")).Note);
        Assert.False(Judge(Policy(), Update(configure: u => u.IsFeatureUpdate = false)).Allowed);
    }

    [Fact]
    public void The_wait_counts_from_the_release_of_the_version_and_else_from_the_update()
    {
        // Published again today, but 26H2 came out on 2026-09-29.
        Assert.True(Judge(Policy(p => p.FeatureUpdateDelayDays = 76)).Allowed);
        Assert.Contains("from 2026-12-15", Judge(Policy(p => p.FeatureUpdateDelayDays = 77)).Note);

        // 24H2 has no known date: the date of the update counts.
        Assert.False(Judge(Policy(p => p.FeatureUpdateDelayDays = 1), Update("Windows 11, version 24H2")).Allowed);
        Assert.True(Judge(Policy(p => p.FeatureUpdateDelayDays = 0), Update("Windows 11, version 24H2")).Allowed);
    }

    [Fact]
    public void The_newest_allowed_version_is_chosen()
    {
        EndpointMissingUpdate[] offered = [Update("Windows 11, version 25H2"), Update(), Update("KB", u => u.IsFeatureUpdate = false)];
        string? Choose(PatchPolicy policy) => FeatureUpdateRules.Choose(policy, EndpointClass.Workstation, "windows", "Windows 11 Pro", offered, Dates, Now)?.Name;
        Assert.Equal("Windows 11, version 26H2", Choose(Policy()));
        Assert.Equal("Windows 11, version 25H2", Choose(Policy(p => p.FeatureUpdateMaxVersion = "25H2")));
        Assert.Null(Choose(Policy(p => p.FeatureUpdateMaxVersion = "24H2")));
    }

    [Fact]
    public void The_options_are_validated()
    {
        Assert.Null(PatchPolicyRules.Validate(Policy()));
        Assert.Contains("such as 26H2", PatchPolicyRules.Validate(Policy(p => p.FeatureUpdateMaxVersion = string.Empty)));
        Assert.Contains("such as 26H2", PatchPolicyRules.Validate(Policy(p => p.FeatureUpdateMaxVersion = "26H3")));
        Assert.Contains("only on workstations", PatchPolicyRules.Validate(Policy(p => p.AppliesTo = CheckAppliesTo.Server)));
        Assert.Contains("only for patching by Fleeto", PatchPolicyRules.Validate(Policy(p => p.Engine = PatchEngine.Action1)));
        Assert.Contains("between 0 and 365", PatchPolicyRules.Validate(Policy(p => p.FeatureUpdateDelayDays = 366)));
        Assert.Equal("26H2", FeatureUpdateRules.Normalize(" 26h2 "));
        Assert.Null(FeatureUpdateRules.Normalize(null));
    }
}
