using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Fleeto.StatusPages;

/// <summary>What the page says about the monitoring itself.</summary>
public enum PageNotice
{
    None,
    Updating,
    Interrupted,
}

/// <param name="Html">The whole page.</param>
/// <param name="StyleHash">The source for <c>style-src</c> in the content security policy, without quotes.</param>
public sealed record RenderedPage(string Html, string StyleHash);

/// <summary>
/// Makes a page: HTML and one style element, no script, no style attributes and nothing from another host. Every text goes through
/// <see cref="Encode"/>. The same code makes the preview in Fleeto.
/// </summary>
public static class PageRenderer
{
    /// <param name="content">Content that passed <see cref="StatusMessageRules.RefuseContent"/>.</param>
    /// <param name="lastChecked">When the instance last sent a snapshot, in UTC.</param>
    /// <param name="notice">What to say about the monitoring.</param>
    /// <param name="logoSource">Where the logo is served, or null without one. Chosen by the caller, never taken from the content.</param>
    /// <param name="now">In UTC.</param>
    public static RenderedPage Render(PageContent content, DateTime lastChecked, PageNotice notice, string? logoSource, DateTime now)
    {
        var view = new View(PageTexts.For(content.Language), TimeZoneInfo.FindSystemTimeZoneById(content.TimeZone), now);
        var texts = view.Texts;
        // The line breaks of the source file depend on the checkout; the hash must not.
        var style = Style.ReplaceLineEndings("\n").Replace("ACCENT", content.Look.Accent, StringComparison.Ordinal);
        var html = new StringBuilder(32 * 1024);

        html.Append("<!DOCTYPE html>\n<html lang=\"").Append(texts.Code).Append("\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n<meta name=\"robots\" content=\"noindex\">\n")
            .Append("<meta name=\"referrer\" content=\"no-referrer\">\n<meta http-equiv=\"refresh\" content=\"60\">\n<title>")
            .Append(Encode(content.Title)).Append("</title>\n<style>").Append(style).Append("</style>\n</head>\n<body>\n<header>");
        if (logoSource is not null)
        {
            html.Append("<img src=\"").Append(Encode(logoSource)).Append("\" alt=\"\">");
        }

        var layout = content.Layout is { Sections.Count: > 0 } arranged
            ? PageLayoutRules.Fit(arranged, [.. content.Components.Select(c => c.Id)]) : null;
        var sections = layout is null ? [] : Sections(layout, content.Components);
        var wide = sections.Any(s => s.Section.Columns > 1) ? " class=\"wide-page\"" : "";
        html.Append("<span>").Append(Encode(content.Look.Name)).Append("</span></header>\n<main").Append(wide).Append(">\n<h1>").Append(Encode(content.Title))
            .Append("</h1>\n");
        // A bundle counts as one service: that is what its visitors know.
        Summary(html, layout is null ? content.Components : [.. sections.SelectMany(s => s.Tiles).Select(t => t.Whole)], lastChecked, notice, view);
        if (layout is not null && notice != PageNotice.Interrupted)
        {
            Affected(html, content.Components, texts);
        }

        var planned = content.Events.Where(e => e.Kind == PageEventKind.Maintenance && e.StartsAt > now).OrderBy(e => e.StartsAt).ToList();
        if (planned.Count > 0)
        {
            html.Append("<section>\n<h2>").Append(Encode(texts.Planned)).Append("</h2>\n");
            planned.ForEach(item => Event(html, item, view));
            html.Append("</section>\n");
        }

        var past = content.Events.Where(e => e.StartsAt <= now).OrderByDescending(e => e.StartsAt).ToList();
        var anchors = past.Select(e => view.Day(e.StartsAt)).ToHashSet();

        if (layout is null)
        {
            html.Append("<section>\n");
            foreach (var component in content.Components)
            {
                html.Append("<article><div class=\"row\"><h2>").Append(Encode(component.Name)).Append("</h2>");
                Status(html, component, notice, view);
                html.Append("</div>");
                Bar(html, component, anchors, view);
                html.Append("</article>\n");
            }

            html.Append("</section>\n");
        }

        foreach (var section in sections.Where(s => s.Tiles.Count > 0))
        {
            Section(html, section, anchors, notice, view);
        }

        html.Append("<section>\n<h2>").Append(Encode(texts.History)).Append("</h2>\n");
        if (past.Count == 0)
        {
            html.Append("<p class=\"muted\">").Append(Encode(texts.NoEvents)).Append("</p>\n");
        }

        foreach (var day in past.GroupBy(e => view.Day(e.StartsAt)))
        {
            html.Append("<h3 id=\"").Append(Anchor(day.Key)).Append("\">")
                .Append(Encode(day.Key.ToString("d MMMM yyyy", texts.Culture))).Append("</h3>\n");
            foreach (var item in day)
            {
                Event(html, item, view);
            }
        }

        html.Append("</section>\n</main>\n<footer").Append(wide).Append('>').Append(Encode(string.Format(texts.Culture, texts.TimesIn, content.TimeZone)))
            .Append("</footer>\n</body>\n</html>\n");
        return new RenderedPage(html.ToString(), "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(style))));
    }

    /// <param name="Whole">The component itself, or the bundle as one service: without days, because those of its members do not add up.</param>
    private sealed record Tile(PageTile Place, PageComponent Whole, IReadOnlyList<PageComponent> Members);

    private sealed record ShownSection(PageSection Section, IReadOnlyList<Tile> Tiles);

    private static List<ShownSection> Sections(PageLayout layout, IReadOnlyList<PageComponent> components)
    {
        var known = components.ToDictionary(c => c.Id);
        return [.. layout.Sections.Select(section => new ShownSection(section, [.. section.Tiles.Select(tile =>
        {
            List<PageComponent> members = [.. tile.Components.Select(id => known[id])];
            return new Tile(tile, tile.Name is null ? members[0] : Bundle(tile, members), members);
        })]))];
    }

    private static PageComponent Bundle(PageTile tile, List<PageComponent> members)
    {
        var status = PageLayoutRules.Combine(tile.Rule, [.. members.Select(m => m.LastMeasuredAt is null ? m.Status : (ComponentStatus?)null)]);
        return new PageComponent
        {
            Id = members[0].Id,
            Name = tile.Name!,
            Status = status ?? Worst(members),
            // Only null when a member is not measured, so there is a time.
            LastMeasuredAt = status is null ? members.Min(m => m.LastMeasuredAt) : null,
            Days = [],
        };
    }

    /// <summary>What does not work, by its full name, so nobody has to look for it between the tiles.</summary>
    private static void Affected(StringBuilder html, IReadOnlyList<PageComponent> components, PageTexts texts)
    {
        var affected = components.Where(c => c is { LastMeasuredAt: null, Status: ComponentStatus.Down or ComponentStatus.Degraded })
            .OrderByDescending(c => c.Status == ComponentStatus.Down).ToList();
        if (affected.Count == 0)
        {
            return;
        }

        html.Append("<section class=\"affected\">\n<h2>").Append(Encode(texts.Affected)).Append("</h2>\n<ul>");
        foreach (var component in affected)
        {
            html.Append("<li class=\"row\"><span>").Append(Encode(component.Name)).Append("</span><span class=\"status ").Append(Class(component.Status))
                .Append("\">").Append(Icon(component.Status)).Append(' ').Append(Encode(texts.Of(component.Status))).Append("</span></li>");
        }

        html.Append("</ul>\n</section>\n");
    }

    private static void Section(StringBuilder html, ShownSection shown, HashSet<DateOnly> anchors, PageNotice notice, View view)
    {
        var section = shown.Section;
        html.Append("<section>\n<div class=\"row head\">").Append(section.Title is null ? "<span></span>" : $"<h2>{Encode(section.Title)}</h2>");
        // One tile says it itself.
        if (shown.Tiles.Count > 1)
        {
            Count(html.Append("<span class=\"muted\">"), [.. shown.Tiles.Select(t => t.Whole)], notice, view.Texts).Append("</span>");
        }

        html.Append("</div>\n");
        if (section.Description is { } description)
        {
            html.Append("<p class=\"muted\">").Append(Encode(description)).Append("</p>\n");
        }

        html.Append("<div class=\"grid c").Append(section.Columns).Append("\">\n");
        foreach (var tile in shown.Tiles)
        {
            var size = tile.Place.Size ?? section.Size;
            var bundle = tile.Place.Name is not null;
            html.Append("<article class=\"").Append(size switch { TileSize.Small => "small", TileSize.Large => "large", _ => "normal" })
                .Append(tile.Place.Wide && section.Columns > 1 ? " span" : "").Append("\"><div class=\"row\"><h3>").Append(Encode(tile.Whole.Name)).Append("</h3>");
            Status(html, tile.Whole, notice, view, !bundle);
            html.Append("</div>");
            if (!bundle)
            {
                Measured(html, tile.Whole, section, size == TileSize.Large || (size == TileSize.Normal && section.Columns <= 2), anchors, view);
                html.Append("</article>\n");
                continue;
            }

            if (tile.Place.Description is { } explanation)
            {
                html.Append("<p class=\"muted\">").Append(Encode(explanation)).Append("</p>");
            }

            Count(html.Append("<p class=\"muted\">"), tile.Members, notice, view.Texts).Append("</p>");
            foreach (var member in tile.Members)
            {
                html.Append("<div class=\"member\"><div class=\"row\"><h4>").Append(Encode(PageLayoutRules.MemberName(tile.Whole.Name, member.Name))).Append("</h4>");
                Status(html, member, notice, view);
                html.Append("</div>");
                Measured(html, member, section, false, anchors, view);
                html.Append("</div>");
            }

            html.Append("</article>\n");
        }

        html.Append("</div>\n</section>\n");
    }

    private static StringBuilder Count(StringBuilder html, IReadOnlyList<PageComponent> components, PageNotice notice, PageTexts texts) =>
        // Nothing is counted while something is not measured: "1 of 2 working" would say that the other one does not.
        notice == PageNotice.Interrupted || components.Any(c => c.LastMeasuredAt is not null) ? html
            : html.Append(Encode(string.Format(texts.Culture, texts.CountWorking, components.Count(c => c.Status == ComponentStatus.Working), components.Count)));

    /// <summary>The bar and the percentage, as far as the section shows them.</summary>
    private static void Measured(StringBuilder html, PageComponent component, PageSection section, bool roomy, HashSet<DateOnly> anchors, View view)
    {
        if (roomy && !section.HideBar)
        {
            Bar(html, section.HideUptime ? component with { UptimePercent = null } : component, anchors, view);
            return;
        }

        if (!section.HideBar)
        {
            Days(html, component, anchors, view);
        }

        if (!section.HideUptime && Percent(component, view.Texts, view.Texts.ShortUptime, view.Texts.ShortUptimeOneDay) is { } percent)
        {
            html.Append("<div class=\"muted\">").Append(Encode(percent)).Append("</div>");
        }
    }

    /// <param name="html">Where it is written.</param>
    /// <param name="component">The component or the bundle.</param>
    /// <param name="notice">While the monitoring is interrupted nobody knows the status, so none is shown.</param>
    /// <param name="view">The language and the clock.</param>
    /// <param name="lastKnown">Whether a component that is not measured has one last known status; a bundle has several.</param>
    private static void Status(StringBuilder html, PageComponent component, PageNotice notice, View view, bool lastKnown = true)
    {
        var texts = view.Texts;
        if (notice == PageNotice.Interrupted)
        {
            return;
        }

        if (component.LastMeasuredAt is { } measured)
        {
            html.Append("<span class=\"status maint\">").Append(Encode(string.Format(texts.Culture, texts.LastChecked, view.When(measured, view.Today))));
            if (lastKnown)
            {
                html.Append(": ").Append(Encode(texts.Of(component.Status).ToLower(texts.Culture)));
            }

            html.Append("</span>");
            return;
        }

        html.Append("<span class=\"status ").Append(Class(component.Status)).Append("\">").Append(Icon(component.Status)).Append(' ')
            .Append(Encode(texts.Of(component.Status))).Append("</span>");
    }

    /// <summary>The worst thing that happened on a day; null when nothing was measured, which is not shown as a problem.</summary>
    public static ComponentStatus? DayStatus(ComponentDay day) =>
        day.Down > 0 ? ComponentStatus.Down
        : day.Degraded > 0 ? ComponentStatus.Degraded
        : day.Maintenance > 0 ? ComponentStatus.Maintenance
        : day.Working > 0 ? ComponentStatus.Working
        : null;

    private static void Summary(StringBuilder html, IReadOnlyList<PageComponent> components, DateTime lastChecked, PageNotice notice, View view)
    {
        var texts = view.Texts;
        if (components.Count == 0 && notice == PageNotice.None)
        {
            // Nothing was measured, so there is nothing to call working.
            html.Append("<p class=\"summary notice\">").Append(Encode(texts.NoComponents)).Append("</p>\n");
            return;
        }

        var checkedAt = string.Format(texts.Culture, texts.LastChecked, view.When(lastChecked, view.Today));
        if (notice == PageNotice.None)
        {
            var measured = components.Where(component => component.LastMeasuredAt is null).ToList();
            var missed = components.Count - measured.Count;
            if (measured.Count > 0)
            {
                var worst = Worst(measured);
                // "All services" is only true when every one of them is measured.
                var text = missed > 0 && worst == ComponentStatus.Working ? texts.OthersWorking : texts.Summary(measured);
                html.Append("<p class=\"summary ").Append(Class(worst)).Append("\">").Append(Icon(worst)).Append(' ').Append(Encode(text)).Append("</p>\n");
            }

            if (missed > 0)
            {
                html.Append("<p class=\"summary notice\">").Append(Encode(missed == 1 ? texts.OneInterrupted
                    : string.Format(texts.Culture, texts.ManyInterrupted, missed))).Append("</p>\n");
            }

            html.Append("<p class=\"muted\">").Append(Encode(checkedAt)).Append("</p>\n");
            return;
        }

        var allWorking = components.Count > 0 && components.All(component => component is { Status: ComponentStatus.Working, LastMeasuredAt: null });
        html.Append("<p class=\"summary notice\">")
            .Append(Encode(notice == PageNotice.Updating ? texts.Updating : texts.Interrupted)).Append(' ')
            .Append(Encode(allWorking ? $"{checkedAt}: {texts.LastKnownAllWorking}." : $"{checkedAt}.")).Append("</p>\n");
    }

    private static void Event(StringBuilder html, PageEvent item, View view)
    {
        var texts = view.Texts;
        html.Append("<div class=\"event\"><strong>").Append(Encode(item.Title)).Append("</strong><p class=\"muted\">")
            .Append(Encode(item.Kind == PageEventKind.Incident ? texts.Incident : texts.Maintenance)).Append(" · ")
            .Append(Encode(view.When(item.StartsAt, view.Today)));
        if (item.EndsAt is { } ends)
        {
            html.Append(" – ").Append(Encode(view.When(ends, view.Day(item.StartsAt))))
                .Append(" (").Append(Encode(Duration(ends - item.StartsAt, texts))).Append(')');
        }
        else if (item.StartsAt <= view.Now)
        {
            html.Append(" · ").Append(Encode(texts.Ongoing));
        }

        html.Append("</p>");
        foreach (var text in item.Texts.OrderByDescending(text => text.At))
        {
            html.Append("<p><span class=\"muted\">").Append(Encode(view.When(text.At, view.Today))).Append("</span><br>")
                .Append(Encode(text.Text).Replace("\n", "<br>", StringComparison.Ordinal)).Append("</p>");
        }

        html.Append("</div>\n");
    }

    private static void Bar(StringBuilder html, PageComponent component, HashSet<DateOnly> anchors, View view)
    {
        var texts = view.Texts;
        Days(html, component, anchors, view);
        html.Append("<div class=\"row muted\"><span class=\"wide\">")
            .Append(Encode(string.Format(texts.Culture, texts.DaysAgo, 90))).Append("</span><span class=\"narrow\">")
            .Append(Encode(string.Format(texts.Culture, texts.DaysAgo, 30))).Append("</span>");
        if (Percent(component, texts, texts.Uptime, texts.UptimeOneDay) is { } percent)
        {
            html.Append("<span>").Append(Encode(percent)).Append("</span>");
        }

        html.Append("<span>").Append(Encode(texts.Today)).Append("</span></div>");
    }

    /// <summary>The percentage with the days it is about. Rounded down, so 100.00% is never shown for a period with downtime in it.</summary>
    private static string? Percent(PageComponent component, PageTexts texts, string many, string one)
    {
        if (component.UptimePercent is not { } percent || component.Days.Count == 0)
        {
            return null;
        }

        var shown = (Math.Floor(percent * 100) / 100).ToString("0.00", texts.Culture);
        return component.Days.Count == 1 ? string.Format(texts.Culture, one, shown) : string.Format(texts.Culture, many, shown, component.Days.Count);
    }

    private static void Days(StringBuilder html, PageComponent component, HashSet<DateOnly> anchors, View view)
    {
        var texts = view.Texts;
        var days = component.Days.ToDictionary(day => day.Day);
        html.Append("<div class=\"bar\">");
        for (var i = StatusProtocol.MaxDays - 1; i >= 0; i--)
        {
            var date = view.Today.AddDays(-i);
            var status = days.TryGetValue(date, out var day) ? DayStatus(day) : null;
            var css = status is { } known ? Class(known) : "empty";
            if (anchors.Contains(date))
            {
                var name = date.ToString("d MMMM", texts.Culture) + (status is { } s ? ": " + texts.Of(s) : "");
                html.Append("<a class=\"").Append(css).Append("\" href=\"#").Append(Anchor(date)).Append("\" aria-label=\"").Append(Encode(name))
                    .Append("\"></a>");
            }
            else
            {
                html.Append("<i class=\"").Append(css).Append("\"></i>");
            }
        }

        html.Append("</div>");
    }

    private static ComponentStatus Worst(IReadOnlyList<PageComponent> components) =>
        components.Count == 0 || components.All(c => c.Status is ComponentStatus.Working) ? ComponentStatus.Working
        : components.Any(c => c.Status == ComponentStatus.Down) ? ComponentStatus.Down
        : components.Any(c => c.Status == ComponentStatus.Degraded) ? ComponentStatus.Degraded
        : ComponentStatus.Maintenance;

    private static string Duration(TimeSpan duration, PageTexts texts)
    {
        var minutes = Math.Max(1, (long)Math.Ceiling(duration.TotalMinutes));
        return minutes < 60 ? $"{minutes} {texts.Minute}"
            : minutes % 60 == 0 ? $"{minutes / 60} {texts.Hour}"
            : $"{minutes / 60} {texts.Hour} {minutes % 60} {texts.Minute}";
    }

    private static string Anchor(DateOnly day) => "d" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    private static string Class(ComponentStatus status) => status switch
    {
        ComponentStatus.Working => "ok",
        ComponentStatus.Degraded => "warn",
        ComponentStatus.Down => "down",
        _ => "maint",
    };

    // A different shape per status, next to the word, so a status never depends on its color.
    private static string Icon(ComponentStatus status)
    {
        var path = status switch
        {
            ComponentStatus.Working => "M3 8.5l3.5 3.5L13 4.5",
            ComponentStatus.Degraded => "M8 2v7M8 12v2",
            ComponentStatus.Down => "M3.5 3.5l9 9M12.5 3.5l-9 9",
            _ => "M5.5 3v10M10.5 3v10",
        };
        return "<svg viewBox=\"0 0 16 16\" width=\"16\" height=\"16\" aria-hidden=\"true\"><path d=\"" + path
            + "\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\"/></svg>";
    }

    /// <summary>The language and the clock of the page.</summary>
    private sealed class View(PageTexts texts, TimeZoneInfo zone, DateTime now)
    {
        public PageTexts Texts { get; } = texts;

        public DateTime Now { get; } = now;

        public DateOnly Today { get; } = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));

        public DateOnly Day(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));

        /// <summary>The time, with its date when that is not the day the reader expects.</summary>
        public string When(DateTime utc, DateOnly expected) =>
            TimeZoneInfo.ConvertTimeFromUtc(utc, zone).ToString(Day(utc) == expected ? "HH:mm" : "d MMMM yyyy HH:mm", Texts.Culture);
    }

    private const string Style = """
        :root{color-scheme:light dark;--bg:#fafaf9;--card:#fff;--text:#1c1917;--muted:#57534e;--line:#e7e5e4;--empty:#d6d3d1;--ok:#15803d;--warn:#b45309;--down:#dc2626;--maint:#1d4ed8}
        @media(prefers-color-scheme:dark){:root{--bg:#1c1917;--card:#292524;--text:#fafaf9;--muted:#d6d3d1;--line:#44403c;--empty:#57534e;--ok:#4ade80;--warn:#fbbf24;--down:#fca5a5;--maint:#93c5fd}}
        *{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:16px/1.5 system-ui,sans-serif;overflow-wrap:anywhere}
        header{display:flex;align-items:center;gap:12px;padding:16px 24px;background:var(--card);border-top:4px solid ACCENT;border-bottom:1px solid var(--line);font-weight:600}
        header img{max-height:40px;max-width:200px}main,footer{max-width:860px;margin:0 auto;padding:16px}
        h1{font-size:24px}h2{font-size:17px;margin:0}h3{font-size:15px;margin:24px 0 8px}section{margin:24px 0}
        .summary{padding:16px;border-radius:8px;border:1px solid currentColor;background:var(--card);font-weight:600}.summary.notice{color:var(--maint)}
        article,.event{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:16px;margin:8px 0}
        .row{display:flex;justify-content:space-between;gap:12px}.row.muted{overflow-wrap:normal}.muted,footer{color:var(--muted);font-size:14px}.status{font-weight:600;white-space:nowrap}
        svg{vertical-align:-2px}.summary.ok,.status.ok{color:var(--ok)}.summary.warn,.status.warn{color:var(--warn)}.summary.down,.status.down{color:var(--down)}.summary.maint,.status.maint{color:var(--maint)}
        .bar{display:flex;gap:2px;height:32px;margin:12px 0 4px}.bar>*{flex:1;border-radius:2px;background:var(--empty)}
        .bar>.ok{background:var(--ok)}.bar>.warn{background:var(--warn)}.bar>.down{background:var(--down)}.bar>.maint{background:var(--maint)}
        .narrow{display:none}@media(max-width:600px){.bar>:nth-child(-n+60),.wide{display:none}.narrow{display:inline}}
        .wide-page{max-width:1200px}.head{align-items:baseline;margin:0 0 8px}.head h2{font-size:19px}section>p.muted{margin:0 0 8px}
        .grid{display:grid;gap:12px;align-items:start}.grid>article{margin:0;min-width:0}.c2{grid-template-columns:repeat(2,1fr)}.c3{grid-template-columns:repeat(3,1fr)}.c4{grid-template-columns:repeat(4,1fr)}.span{grid-column:span 2}
        .grid h3{margin:0;font-size:17px}.grid h4{margin:0;font-size:15px}.grid p{margin:4px 0 0}.small{padding:12px}.small h3{font-size:15px}.small .bar{height:12px}.small .bar,.member .bar{gap:1px;margin:8px 0 4px}.large .bar{height:44px}.member .bar{height:18px}
        .member{border-top:1px solid var(--line);margin-top:12px;padding-top:12px}.affected ul{list-style:none;margin:8px 0 0;padding:8px 16px;background:var(--card);border:1px solid var(--line);border-radius:8px}.affected li{padding:6px 0}
        .grid .status.maint{white-space:normal;text-align:right}
        @media(max-width:900px){.c3,.c4{grid-template-columns:repeat(2,1fr)}}@media(max-width:600px){.c2,.c3,.c4{grid-template-columns:1fr}.span{grid-column:auto}}
        """;
}
