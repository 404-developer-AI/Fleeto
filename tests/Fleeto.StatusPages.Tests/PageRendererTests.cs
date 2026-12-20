using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Fleeto.StatusPages.Tests;

public class PageRendererTests
{
    /// <summary>14:02 in Brussels.</summary>
    private static readonly DateTime Now = new(2026, 12, 19, 13, 2, 0, DateTimeKind.Utc);

    private static PageComponent Component(ComponentStatus status, string name = "Mail server") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Status = status,
        UptimePercent = 99.999m,
        Days =
        [
            new ComponentDay { Day = new DateOnly(2026, 12, 18), Working = 86_390, Down = 10 },
            new ComponentDay { Day = new DateOnly(2026, 12, 19), Working = 100 },
        ],
    };

    private static PageEvent Incident(string title, DateTime start, DateTime? end = null, params PageEventText[] texts) => new()
    {
        Id = Guid.NewGuid(),
        Kind = PageEventKind.Incident,
        Title = title,
        StartsAt = start,
        EndsAt = end,
        Texts = texts,
    };

    private static string Html(PageContent content, PageNotice notice = PageNotice.None) =>
        PageRenderer.Render(content, Now, notice, null, Now).Html;

    [Fact]
    public void A_page_without_components_is_never_green()
    {
        var html = PageRenderer.Render(StatusMessageTests.Content(), Now, PageNotice.None, null, Now).Html;
        Assert.Contains("No services are shown on this page yet", html);
        Assert.DoesNotContain("summary ok", html);
    }

    [Fact]
    public void Text_of_a_user_is_never_html()
    {
        const string attack = "<script>alert(1)</script>\"'";
        var html = Html(StatusMessageTests.Content(Component(ComponentStatus.Working, attack)) with
        {
            Title = attack,
            Look = new PageLook { Name = attack, Accent = "#0F766E" },
            Events = [Incident(attack, Now.AddHours(-1), null, new PageEventText { At = Now, Text = attack + "\nnext" })],
        });
        Assert.DoesNotContain("<script", html);
        Assert.Contains("<br>next", html);
    }

    [Fact]
    public void The_page_needs_no_script_no_style_attribute_and_no_other_host()
    {
        var page = PageRenderer.Render(StatusMessageTests.Content(Component(ComponentStatus.Down)), Now, PageNotice.None, "logo", Now);
        Assert.DoesNotContain("style=\"", page.Html);
        Assert.DoesNotContain("://", page.Html);
        Assert.DoesNotContain("Fleeto", page.Html);
        Assert.Contains("noindex", page.Html);
        var style = Regex.Match(page.Html, "<style>(.*?)</style>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Equal("sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(style))), page.StyleHash);
    }

    [Fact]
    public void Interrupted_monitoring_shows_no_status_and_an_update_keeps_the_last_known_one()
    {
        var content = StatusMessageTests.Content(Component(ComponentStatus.Working));
        var interrupted = Html(content, PageNotice.Interrupted);
        Assert.Contains("temporarily interrupted", interrupted);
        Assert.Contains("Last checked at 14:02: all services working.", interrupted);
        Assert.DoesNotContain("class=\"status", interrupted);
        Assert.DoesNotContain("All services are working", interrupted);
        Assert.Contains("class=\"status ok\"", Html(content, PageNotice.Updating));
    }

    [Fact]
    public void A_component_that_is_not_measured_now_is_never_shown_as_working()
    {
        var missed = Component(ComponentStatus.Working) with { LastMeasuredAt = Now.AddMinutes(-30) };
        var html = Html(StatusMessageTests.Content(missed, Component(ComponentStatus.Working)));
        Assert.Contains("Last checked at 13:32: working", html);
        Assert.Contains("Our monitoring of 1 service is temporarily interrupted", html);
        Assert.Contains("The other services are working", html);
        Assert.DoesNotContain("All services are working", html);

        var alone = Html(StatusMessageTests.Content(missed));
        Assert.DoesNotContain("class=\"summary ok\"", alone);
        Assert.DoesNotContain("class=\"status ok\"", alone);
    }

    [Theory]
    [InlineData(PageLanguage.English, "1 service is not available", "Not available")]
    [InlineData(PageLanguage.Dutch, "1 dienst is niet beschikbaar", "Niet beschikbaar")]
    [InlineData(PageLanguage.French, "1 service est indisponible", "Indisponible")]
    public void The_worst_status_is_summed_up_in_the_language_of_the_page(PageLanguage language, string summary, string word)
    {
        var html = Html(StatusMessageTests.Content(Component(ComponentStatus.Down), Component(ComponentStatus.Degraded)) with { Language = language });
        Assert.Contains(summary, html);
        Assert.Contains(word, html);
    }

    [Fact]
    public void Uptime_is_rounded_down_and_says_over_how_many_days()
    {
        var html = Html(StatusMessageTests.Content(Component(ComponentStatus.Working)));
        Assert.Contains("99.99% available over 2 days", html);
        Assert.DoesNotContain("100.00%", html);
    }

    [Fact]
    public void A_day_with_an_incident_links_to_it_and_a_day_without_measurements_is_empty()
    {
        var html = Html(StatusMessageTests.Content(Component(ComponentStatus.Working)) with
        {
            Events = [Incident("Mail server is not reachable", Now.AddDays(-1), Now.AddDays(-1).AddMinutes(75))],
        });
        Assert.Contains("<a class=\"down\" href=\"#d20261218\"", html);
        Assert.Contains("<h3 id=\"d20261218\">", html);
        Assert.Contains("1 h 15 min", html);
        Assert.Equal(88, Regex.Count(html, "<i class=\"empty\">"));
        Assert.Null(PageRenderer.DayStatus(new ComponentDay { Day = new DateOnly(2026, 12, 1) }));
    }
}
