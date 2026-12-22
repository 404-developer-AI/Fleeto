using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Settings;
using Fleeto.StatusPages;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.StatusPages;

/// <summary>
/// Makes the content of status pages from the database (0.9.0): what the workers send and what the preview in web shows, so both are the same.
/// Only names and texts a user wrote for the page are in it, never a host name, an address, a site or an alert.
/// </summary>
public static class StatusPageContents
{
    /// <summary>
    /// A component that is not measured keeps its last status this long: an endpoint that went away is not measured until its alert opens.
    /// After that the page says that it is not measured.
    /// </summary>
    public static readonly TimeSpan NotMeasuredAfter = TimeSpan.FromMinutes(10);

    /// <param name="db">The scope of this context decides which pages can be read.</param>
    /// <param name="pages">The pages to make.</param>
    /// <param name="look">The look of the instance.</param>
    /// <param name="now">In UTC.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    public static async Task<IReadOnlyDictionary<Guid, PageContent>> BuildAsync(FleetoDbContext db, IReadOnlyCollection<StatusPage> pages, StatusPageLook look,
        DateTime now, CancellationToken cancellationToken)
    {
        var ids = pages.Select(p => p.Id).ToList();
        // A component without a source is not on the page; Fleeto marks it.
        var components = (await db.StatusComponents.AsNoTracking()
                .Where(c => ids.Contains(c.StatusPageId) && c.RemovedAt == null
                    && (db.StatusComponentEndpoints.Any(s => s.StatusComponentId == c.Id) || db.StatusTargets.Any(t => t.StatusComponentId == c.Id)))
                .OrderBy(c => c.Position).ThenBy(c => c.AddedAt).ThenBy(c => c.Id).ToListAsync(cancellationToken))
            .ToLookup(c => c.StatusPageId);
        var componentIds = components.SelectMany(c => c).Select(c => c.Id).ToList();

        // One row per component: the period that lasts, or the last one that ended.
        var latest = await db.StatusPeriods.AsNoTracking().Where(p => componentIds.Contains(p.StatusComponentId))
            .GroupBy(p => p.StatusComponentId)
            .Select(g => g.OrderByDescending(p => p.EndedAt == null).ThenByDescending(p => p.EndedAt).ThenByDescending(p => p.Id).First())
            .ToDictionaryAsync(p => p.StatusComponentId, cancellationToken);
        var oldest = DateOnly.FromDateTime(now).AddDays(-StatusProtocol.MaxDays - 1);
        var days = (await db.StatusComponentDays.AsNoTracking().Where(d => componentIds.Contains(d.StatusComponentId) && d.Day >= oldest)
            .OrderBy(d => d.Day).ToListAsync(cancellationToken)).ToLookup(d => d.StatusComponentId);

        var since = now.AddDays(-StatusProtocol.MaxDays);
        var events = (await db.StatusEvents.AsNoTracking()
                .Where(e => ids.Contains(e.StatusPageId) && e.CorrectedAt == null
                    // What belongs to a component that is not on the page is not on it either: its title names the component.
                    && (e.StatusComponentId == null || componentIds.Contains(e.StatusComponentId.Value)) && (e.EndsAt == null || e.EndsAt >= since))
                .OrderByDescending(e => e.StartsAt).ToListAsync(cancellationToken))
            .ToLookup(e => e.StatusPageId);
        // Marked as a measurement error by a user: that time counts neither as up nor as down, and undoing it brings the time back.
        var corrected = (await db.StatusEvents.AsNoTracking()
                .Where(e => ids.Contains(e.StatusPageId) && e.CorrectedByUserId != null && e.StatusComponentId != null && e.EndsAt >= since)
                .ToListAsync(cancellationToken))
            .ToLookup(e => e.StatusComponentId!.Value);
        var eventIds = events.SelectMany(e => e.Take(StatusProtocol.MaxEvents)).Select(e => e.Id).ToList();
        var texts = (await db.StatusEventTexts.AsNoTracking().Where(t => eventIds.Contains(t.StatusEventId))
            .OrderByDescending(t => t.WrittenAt).ToListAsync(cancellationToken)).ToLookup(t => t.StatusEventId);

        var result = new Dictionary<Guid, PageContent>();
        foreach (var page in pages)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(page.TimeZone);
            var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone)).AddDays(1 - StatusProtocol.MaxDays);
            // A component that was never measured yet has no status to show.
            var shown = components[page.Id].Where(c => latest.ContainsKey(c.Id)).Take(StatusProtocol.MaxComponents).ToList();
            result[page.Id] = new PageContent
            {
                Language = LanguageOf(page.Language),
                TimeZone = page.TimeZone,
                Title = page.Title,
                Layout = LayoutOf(page) is { } layout ? PageLayoutRules.Fit(layout, [.. shown.Select(c => c.Id)]) : null,
                Look = new PageLook { Name = look.Name.Length > 0 ? look.Name : page.Title[..Math.Min(page.Title.Length, StatusProtocol.MaxName)], Accent = look.Accent, Logo = look.Logo },
                Components = [.. shown.Select(c => Component(c, latest[c.Id],
                    Without(corrected[c.Id], days[c.Id].Where(d => d.Day >= first).TakeLast(StatusProtocol.MaxDays), zone, now), now))],
                Events = [.. events[page.Id].Take(StatusProtocol.MaxEvents).Select(e => new PageEvent
                {
                    Id = e.Id,
                    Kind = e.Kind == StatusEventKind.Incident ? PageEventKind.Incident : PageEventKind.Maintenance,
                    Title = e.Title,
                    StartsAt = Utc(e.StartsAt),
                    EndsAt = e.EndsAt is { } ends ? Utc(ends) : null,
                    Texts = [.. texts[e.Id].Take(StatusProtocol.MaxTextsPerEvent).Select(t => new PageEventText { At = Utc(t.WrittenAt), Text = t.Text })]
                })]
            };
        }

        return result;
    }

    /// <summary>The stored layout, or null for one list: also when it cannot be read, because a page without its layout beats no page.</summary>
    public static PageLayout? LayoutOf(StatusPage page) =>
        page.Layout is { } json && StatusProtocol.Deserialize<PageLayout>(Encoding.UTF8.GetBytes(json)) is { } layout && PageLayoutRules.Refuse(layout) is null ? layout : null;

    private static List<StatusDay> Without(IEnumerable<StatusEvent> corrected, IEnumerable<StatusComponentDay> days, TimeZoneInfo zone, DateTime now)
    {
        var errors = StatusPageRules.PerDay(corrected.Select(e => new StatusPeriodSpan(ServiceStatus.Down, Utc(e.StartsAt), Utc(e.EndsAt!.Value))), zone, now)
            .ToDictionary(d => d.Day, d => d.Down);
        return [.. days.Select(d => new StatusDay(d.Day, d.Working, d.Degraded, Math.Max(0, d.Down - errors.GetValueOrDefault(d.Day)), d.Maintenance))];
    }

    private static PageComponent Component(StatusComponent component, StatusPeriod period, List<StatusDay> list, DateTime now)
    {
        return new PageComponent
        {
            Id = component.Id,
            Name = component.Name,
            Status = period.Status switch
            {
                ServiceStatus.Working => ComponentStatus.Working,
                ServiceStatus.Degraded => ComponentStatus.Degraded,
                ServiceStatus.Down => ComponentStatus.Down,
                _ => ComponentStatus.Maintenance
            },
            LastMeasuredAt = period.EndedAt is { } ended && now - Utc(ended) > NotMeasuredAfter ? Utc(ended) : null,
            Days = [.. list.Select(d => new ComponentDay { Day = d.Day, Working = d.Working, Degraded = d.Degraded, Down = d.Down, Maintenance = d.Maintenance })],
            UptimePercent = StatusPageRules.UptimePercent(list)
        };
    }

    public static PageLanguage LanguageOf(StatusPageLanguage language) => language switch
    {
        StatusPageLanguage.Dutch => PageLanguage.Dutch,
        StatusPageLanguage.French => PageLanguage.French,
        _ => PageLanguage.English
    };

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
