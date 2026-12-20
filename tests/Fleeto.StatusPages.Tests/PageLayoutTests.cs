using System.Text;
using Xunit;

namespace Fleeto.StatusPages.Tests;

public class PageLayoutTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 13, 2, 0, DateTimeKind.Utc);

    private static PageComponent Component(string name, ComponentStatus status = ComponentStatus.Working, DateTime? lastMeasured = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Status = status,
        LastMeasuredAt = lastMeasured,
        UptimePercent = 99.5m,
        Days = [new ComponentDay { Day = new DateOnly(2026, 12, 18), Working = 100 }, new ComponentDay { Day = new DateOnly(2026, 12, 19), Working = 100 }],
    };

    private static PageTile One(PageComponent component) => new() { Components = [component.Id] };

    private static PageTile Bundle(string name, params PageComponent[] components) => new() { Name = name, Components = [.. components.Select(c => c.Id)] };

    private static string Html(PageLayout? layout, PageComponent[] components, PageNotice notice = PageNotice.None) =>
        PageRenderer.Render(StatusMessageTests.Content(components) with { Layout = layout }, Now, notice, null, Now).Html;

    private static PageLayout Layout(params PageSection[] sections) => new() { Sections = sections };

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public void A_page_without_a_layout_stays_one_list()
    {
        var html = Html(null, [Component("Mail")]);
        Assert.Contains("<h2>Mail</h2>", html);
        Assert.DoesNotContain("class=\"grid", html);
        Assert.DoesNotContain("class=\"wide-page", html);
    }

    [Fact]
    public void A_cluster_with_one_node_down_is_disrupted_and_each_node_keeps_its_own_status()
    {
        var a = Component("Cluster 00 [NODE A]");
        var b = Component("Cluster 00 [NODE B]", ComponentStatus.Down);
        var html = Html(Layout(new PageSection { Title = "Proxmox", Columns = 3, Tiles = [Bundle("Cluster 00", a, b)] }), [a, b]);

        Assert.Contains("1 service is disrupted", html);
        Assert.DoesNotContain("1 service is not available", html);
        Assert.Contains("<h3>Cluster 00</h3><span class=\"status warn\">", html);
        Assert.Contains("1 of 2 working", html);
        Assert.Contains("<h4>NODE A</h4><span class=\"status ok\">", html);
        Assert.Contains("<h4>NODE B</h4><span class=\"status down\">", html);
        Assert.Equal(2, Count(html, "99.50% over 2 days"));
        // What does not work is on top, under its full name.
        Assert.True(html.IndexOf("<span>Cluster 00 [NODE B]</span>", StringComparison.Ordinal) is > 0 and var top && top < html.IndexOf("<h2>Proxmox</h2>", StringComparison.Ordinal));
    }

    [Fact]
    public void A_bundle_never_looks_better_than_is_known()
    {
        var a = Component("A");
        var b = Component("B", lastMeasured: Now.AddHours(-1));
        var needed = Html(Layout(new PageSection { Tiles = [Bundle("Both", a, b) with { Rule = BundleRule.AllNeeded }] }), [a, b]);
        Assert.DoesNotContain("summary ok", needed);
        Assert.DoesNotContain("of 2 working", needed);
        Assert.Contains("<h3>Both</h3><span class=\"status maint\">Last checked at 13:02</span>", needed);

        var interrupted = Html(Layout(new PageSection { Tiles = [Bundle("Both", a, b)] }), [a, b], PageNotice.Interrupted);
        Assert.DoesNotContain("class=\"status", interrupted);
        Assert.DoesNotContain("working</p>", interrupted);
    }

    [Fact]
    public void A_component_without_a_place_is_still_shown_and_one_that_is_gone_is_not()
    {
        var known = Component("Known");
        var forgotten = Component("Forgotten", ComponentStatus.Down);
        var html = Html(Layout(new PageSection { Title = "First", Tiles = [One(known), new PageTile { Components = [Guid.NewGuid()] }] }, new PageSection { Title = "Empty" }),
            [known, forgotten]);
        Assert.Contains("<h3>Forgotten</h3>", html);
        Assert.Equal(2, Count(html, "<article"));
    }

    [Fact]
    public void The_size_the_columns_and_what_is_hidden_follow_the_section()
    {
        var a = Component("A");
        var b = Component("B");
        var html = Html(Layout(new PageSection
        {
            Columns = 4, Size = TileSize.Small, HideBar = true, HideUptime = true, Description = "What <b>it</b> is",
            Tiles = [One(a), One(b) with { Size = TileSize.Large, Wide = true }],
        }), [a, b]);
        Assert.Contains("class=\"grid c4\"", html);
        Assert.Contains("<article class=\"small\">", html);
        Assert.Contains("<article class=\"large span\">", html);
        Assert.Contains("What &lt;b&gt;it&lt;/b&gt; is", html);
        Assert.DoesNotContain("class=\"bar\"", html);
        Assert.DoesNotContain("99.50%", html);
        Assert.DoesNotContain("style=\"", html);
    }

    public static TheoryData<PageLayout> Invalid()
    {
        var id = Guid.NewGuid();
        return
        [
            Layout(new PageSection { Columns = 0 }),
            Layout(new PageSection { Columns = 5 }),
            Layout(new PageSection { Title = " " }),
            Layout(new PageSection { Description = "two\nlines" }),
            Layout(new PageSection { Tiles = [new PageTile()] }),
            Layout(new PageSection { Tiles = [new PageTile { Components = [id, Guid.NewGuid()] }] }),
            Layout(new PageSection { Tiles = [new PageTile { Name = "", Components = [id] }] }),
            Layout(new PageSection { Tiles = [new PageTile { Components = [id] }, new PageTile { Components = [id] }] }),
            Layout([.. Enumerable.Range(0, PageLayout.MaxSections + 1).Select(_ => new PageSection())]),
        ];
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    public void A_layout_that_cannot_be_shown_is_refused_with_its_message(PageLayout layout)
    {
        Assert.NotNull(PageLayoutRules.Refuse(layout));
        Assert.NotNull(StatusMessageRules.RefuseContent(StatusMessageTests.Content() with { Layout = layout }));
    }

    [Fact]
    public void A_layout_survives_the_journey_and_a_page_without_one_has_no_trace_of_it()
    {
        var layout = Layout(new PageSection { Title = "Proxmox", Columns = 3, Tiles = [new PageTile { Name = "Cluster", Rule = BundleRule.AllNeeded, Components = [Guid.NewGuid(), Guid.NewGuid()] }] });
        var read = StatusProtocol.Deserialize<PageContent>(StatusProtocol.Serialize(StatusMessageTests.Content() with { Layout = layout }));
        Assert.Equal(StatusProtocol.Serialize(layout), StatusProtocol.Serialize(read!.Layout!));
        Assert.DoesNotContain("layout", Encoding.UTF8.GetString(StatusProtocol.Serialize(StatusMessageTests.Content())));
    }

    [Theory]
    [InlineData("Cluster 00", "Cluster 00 [NODE A]", "NODE A")]
    [InlineData("Web", "Web - Ghent", "Ghent")]
    [InlineData("Web", "Webshop", "Webshop")]
    [InlineData("Cluster 00", "Cluster 00", "Cluster 00")]
    [InlineData("Cluster 00", "Node A", "Node A")]
    public void Inside_a_bundle_a_name_does_not_repeat_the_bundle(string bundle, string component, string expected) =>
        Assert.Equal(expected, PageLayoutRules.MemberName(bundle, component));

    [Theory]
    [InlineData("Cluster 00", "Cluster 00 [NODE A]", "Cluster 00 [NODE B]")]
    [InlineData("Server", "Server 10", "Server 11")]
    [InlineData("Mail", "Mail", "Mail backup")]
    [InlineData("", "Mail", "Web")]
    public void The_shared_name_is_never_half_a_word(string expected, params string[] names) => Assert.Equal(expected, PageLayoutRules.SharedName(names));
}
