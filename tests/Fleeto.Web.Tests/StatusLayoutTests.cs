using Fleeto.Core.Domain;
using Fleeto.StatusPages;
using Fleeto.Web.Services;
using Xunit;

namespace Fleeto.Web.Tests;

/// <summary>The changes of the layout editor: whatever happens, every component stays on the page exactly once.</summary>
public class StatusLayoutTests
{
    private static readonly Guid[] C = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid())];

    private static readonly Dictionary<Guid, string> Names = new()
    {
        [C[0]] = "Cluster 00 [NODE A]", [C[1]] = "Cluster 00 [NODE B]", [C[2]] = "Server 1", [C[3]] = "Server 2", [C[4]] = "Web",
    };

    private static PageTile One(int i) => new() { Components = [C[i]] };

    private static PageLayout Start() => new()
    {
        Sections = [new PageSection { Title = "First", Tiles = [One(0), One(1), One(2)] }, new PageSection { Title = "Second", Tiles = [One(3), One(4)] }]
    };

    private static string Shape(PageLayout layout)
    {
        Assert.Null(PageLayoutRules.Refuse(layout));
        Assert.Equal(C.Order(), PageLayoutRules.Order(layout).Order());
        return string.Join(" | ", layout.Sections.Select(s => string.Join(" ", s.Tiles.Select(t =>
            t.Name is null ? Index(t.Components[0]) : $"{t.Name}({string.Join(",", t.Components.Select(Index))})"))));
        static string Index(Guid id) => Array.IndexOf(C, id).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void A_tile_moves_before_another_one_or_to_the_end()
    {
        Assert.Equal("0 1 | 3 2 4", Shape(StatusLayoutChanges.Move(Start(), C[2], false, 1, C[4])));
        Assert.Equal("1 2 | 3 4 0", Shape(StatusLayoutChanges.Move(Start(), C[0], false, 1, null)));
        Assert.Equal("0 1 2 | 3 4", Shape(StatusLayoutChanges.Move(Start(), C[0], false, 0, C[0])));
        Assert.Equal("0 1 2 | 3 4", Shape(StatusLayoutChanges.Move(Start(), C[0], false, 7, null)));
        Assert.Equal("0 1 2 | 3 4", Shape(StatusLayoutChanges.Move(Start(), Guid.NewGuid(), false, 0, null)));
    }

    [Fact]
    public void Dropping_on_a_tile_makes_a_bundle_with_the_name_they_share_and_a_member_can_leave_it()
    {
        var bundled = StatusLayoutChanges.Bundle(Start(), C[1], false, C[0], Names);
        Assert.Equal("Cluster 00(0,1) 2 | 3 4", Shape(bundled));
        Assert.Equal("Cluster 00(0,1) 2 | 3 4", Shape(StatusLayoutChanges.Bundle(bundled, C[0], false, C[1], Names)));
        Assert.Equal("Cluster 00(0,1,4) 2 | 3", Shape(StatusLayoutChanges.Bundle(bundled, C[4], false, C[1], Names)));
        Assert.Equal("2 | 3 Cluster 00(4,0,1)", Shape(StatusLayoutChanges.Bundle(bundled, C[0], false, C[4], Names)));
        Assert.Equal("Cluster 00(1,0) 2 | 3 4", Shape(StatusLayoutChanges.Shift(bundled, C[0], true, 1)));
        Assert.Equal("0 1 2 | 3 4", Shape(StatusLayoutChanges.Unbundle(bundled, C[1])));

        var taken = StatusLayoutChanges.Move(bundled, C[0], true, 1, C[3]);
        Assert.Equal("Cluster 00(1) 2 | 0 3 4", Shape(taken));
        Assert.Equal("2 | 0 3 4 1", Shape(StatusLayoutChanges.Move(taken, C[1], true, 1, null)));
    }

    [Fact]
    public void Several_tiles_are_bundled_or_moved_at_once()
    {
        Assert.Equal("0 1 Server(2,3) | 4", Shape(StatusLayoutChanges.BundleAll(Start(), [C[3], C[2]], Names)));
        Assert.Equal("New bundle(0,4) 1 2 | 3", Shape(StatusLayoutChanges.BundleAll(Start(), [C[0], C[4]], Names)));
        Assert.Equal("1 | 3 4 0 2", Shape(StatusLayoutChanges.MoveAll(Start(), [C[2], C[0]], 1)));
    }

    [Fact]
    public void The_components_of_a_removed_section_stay_on_the_page()
    {
        Assert.Equal("0 1 2 3 4", Shape(StatusLayoutChanges.RemoveSection(Start(), 1)));
        var one = StatusLayoutChanges.RemoveSection(Start(), 0);
        Assert.Equal("0 1 2 3 4", Shape(one));
        Assert.Equal("0 1 2 3 4", Shape(StatusLayoutChanges.RemoveSection(one, 0)));
        Assert.Equal("3 4 | 0 1 2", Shape(StatusLayoutChanges.ShiftSection(Start(), 0, 1)));
        Assert.Equal("0 1 2 | 3 4 | ", Shape(StatusLayoutChanges.AddSection(Start(), "New")));
    }

    [Fact]
    public void A_bundle_follows_the_rule_of_a_component_with_several_sources()
    {
        ServiceStatus?[] all = [null, ServiceStatus.Working, ServiceStatus.Degraded, ServiceStatus.Down, ServiceStatus.Maintenance];
        static ComponentStatus? On(ServiceStatus? status) => status is { } known ? Enum.Parse<ComponentStatus>(known.ToString()) : null;
        foreach (var (rule, bundle) in new[] { (ComponentDownRule.AnySource, BundleRule.AllNeeded), (ComponentDownRule.AllSources, BundleRule.AnyWorks) })
        {
            foreach (var members in from a in all from b in all from c in all select new[] { a, b, c })
            {
                Assert.Equal(On(StatusPageRules.Combine(rule, members)), PageLayoutRules.Combine(bundle, [.. members.Select(On)]));
            }
        }
    }

    [Theory]
    [InlineData("Virtual Machine {number}", "LS-ALM-07.SYNGUARD.CLOUD", "Virtual Machine 07")]
    [InlineData("Node {NUMBER}", "PVE-C-00-bench", "Node 00")]
    [InlineData("Server {number}", "mail.example24.be", "")]
    [InlineData(" Mail ", "srv-1", "Mail")]
    public void A_name_follows_the_number_in_the_host_name(string pattern, string hostname, string expected) =>
        Assert.Equal(expected, StatusPageService.NameFor(pattern, hostname));
}
