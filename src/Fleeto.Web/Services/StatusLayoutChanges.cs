using Fleeto.StatusPages;

namespace Fleeto.Web.Services;

/// <summary>
/// The changes of the layout editor (0.9.0, STATUS-PAGES.md §6), each from one layout to the next. A tile is named by any component in it, so
/// nothing needs an id of its own. Every change keeps each component on the page exactly once.
/// </summary>
public static class StatusLayoutChanges
{
    /// <summary>The section and the place in it of the tile that holds this component, or null.</summary>
    public static (int Section, int Tile)? Find(PageLayout layout, Guid component)
    {
        for (var s = 0; s < layout.Sections.Count; s++)
        {
            for (var t = 0; t < layout.Sections[s].Tiles.Count; t++)
            {
                if (layout.Sections[s].Tiles[t].Components.Contains(component))
                {
                    return (s, t);
                }
            }
        }

        return null;
    }

    public static PageTile? TileOf(PageLayout layout, Guid component) =>
        Find(layout, component) is var (section, tile) ? layout.Sections[section].Tiles[tile] : null;

    /// <summary>Puts a tile, or one member of a bundle, in a section: before the tile that holds <paramref name="before"/>, or last.</summary>
    public static PageLayout Move(PageLayout layout, Guid component, bool member, int section, Guid? before)
    {
        if (section < 0 || section >= layout.Sections.Count || Take(layout, component, member) is not var (moved, rest))
        {
            return layout;
        }

        if (before is { } own && moved.Components.Contains(own))
        {
            return layout;
        }

        var index = before is { } next && Find(rest, next) is var (found, tile) && found == section ? tile : rest.Sections[section].Tiles.Count;
        return WithSection(rest, section, s => s with { Tiles = [.. s.Tiles.Take(index), moved, .. s.Tiles.Skip(index)] });
    }

    /// <summary>Puts a tile, or one member of a bundle, in the tile that holds <paramref name="target"/>, which becomes a bundle when it was none.</summary>
    public static PageLayout Bundle(PageLayout layout, Guid component, bool member, Guid target, IReadOnlyDictionary<Guid, string> names)
    {
        if (Take(layout, component, member) is not var (moved, rest) || moved.Components.Contains(target) || Find(rest, target) is not var (section, tile))
        {
            return layout;
        }

        return WithTile(rest, section, tile, t =>
        {
            IReadOnlyList<Guid> components = [.. t.Components, .. moved.Components];
            // A bundle that is dropped on a single component keeps the name somebody gave it.
            return t with { Components = components, Name = t.Name ?? moved.Name ?? NameOf(components, names), Description = t.Description ?? moved.Description };
        });
    }

    /// <summary>Makes one bundle of these tiles, at the place of the first one.</summary>
    public static PageLayout BundleAll(PageLayout layout, IReadOnlyCollection<Guid> components, IReadOnlyDictionary<Guid, string> names)
    {
        var chosen = PageLayoutRules.Order(layout).Where(components.Contains).ToList();
        // Named from all of them at once, not from the first two.
        return chosen.Count == 0 || Find(layout, chosen[0]) is not var (section, tile) ? layout
            : chosen.Skip(1).Aggregate(
                WithTile(layout, section, tile, t => t with
                {
                    Name = t.Name ?? NameOf([.. chosen.Select(c => TileOf(layout, c)!).SelectMany(x => x.Components).Distinct()], names)
                }),
                (current, next) => Bundle(current, next, false, chosen[0], names));
    }

    /// <summary>Puts these tiles last in a section, in the order they have now.</summary>
    public static PageLayout MoveAll(PageLayout layout, IReadOnlyCollection<Guid> components, int section) =>
        PageLayoutRules.Order(layout).Where(components.Contains).Aggregate(layout, (current, next) => Move(current, next, false, section, null));

    /// <summary>Every member of a bundle becomes a tile of its own, at its place.</summary>
    public static PageLayout Unbundle(PageLayout layout, Guid component) =>
        Find(layout, component) is not var (section, index) ? layout
            : WithSection(layout, section, s => s with
            {
                Tiles = [.. s.Tiles.Take(index), .. s.Tiles[index].Components.Select(c => new PageTile { Components = [c], Size = s.Tiles[index].Size }), .. s.Tiles.Skip(index + 1)]
            });

    /// <summary>One place earlier (-1) or later (1): a tile in its section, a member in its bundle.</summary>
    public static PageLayout Shift(PageLayout layout, Guid component, bool member, int by)
    {
        if (Find(layout, component) is not var (section, tile))
        {
            return layout;
        }

        return member
            ? WithTile(layout, section, tile, t => t with { Components = Swap(t.Components, t.Components.ToList().IndexOf(component), by) })
            : WithSection(layout, section, s => s with { Tiles = Swap(s.Tiles, tile, by) });
    }

    public static PageLayout ChangeTile(PageLayout layout, Guid component, Func<PageTile, PageTile> change) =>
        Find(layout, component) is var (section, tile) ? WithTile(layout, section, tile, change) : layout;

    public static PageLayout ChangeSection(PageLayout layout, int section, Func<PageSection, PageSection> change) =>
        section < 0 || section >= layout.Sections.Count ? layout : WithSection(layout, section, change);

    public static PageLayout AddSection(PageLayout layout, string title) =>
        layout.Sections.Count >= PageLayout.MaxSections ? layout : new PageLayout { Sections = [.. layout.Sections, new PageSection { Title = title, Columns = 2 }] };

    public static PageLayout ShiftSection(PageLayout layout, int section, int by) => new() { Sections = Swap(layout.Sections, section, by) };

    /// <summary>The tiles of a section that goes move to the one before it, or after it for the first one. The last section stays.</summary>
    public static PageLayout RemoveSection(PageLayout layout, int section)
    {
        if (layout.Sections.Count < 2 || section < 0 || section >= layout.Sections.Count)
        {
            return layout;
        }

        var tiles = layout.Sections[section].Tiles;
        var heir = section == 0 ? 1 : section - 1;
        var kept = WithSection(layout, heir, s => s with { Tiles = section == 0 ? [.. tiles, .. s.Tiles] : [.. s.Tiles, .. tiles] });
        return new PageLayout { Sections = [.. kept.Sections.Where((_, i) => i != section)] };
    }

    private static string NameOf(IReadOnlyList<Guid> components, IReadOnlyDictionary<Guid, string> names) =>
        PageLayoutRules.SharedName([.. components.Select(c => names.GetValueOrDefault(c, string.Empty))]) is { Length: > 0 } shared ? shared : "New bundle";

    private static (PageTile Moved, PageLayout Remaining)? Take(PageLayout layout, Guid component, bool member)
    {
        if (Find(layout, component) is not var (section, index))
        {
            return null;
        }

        var tile = layout.Sections[section].Tiles[index];
        return member && tile.Components.Count > 1
            ? (new PageTile { Components = [component] }, WithTile(layout, section, index, t => t with { Components = [.. t.Components.Where(c => c != component)] }))
            : (member ? new PageTile { Components = [component] } : tile, WithSection(layout, section, s => s with { Tiles = [.. s.Tiles.Where((_, i) => i != index)] }));
    }

    private static IReadOnlyList<T> Swap<T>(IReadOnlyList<T> items, int index, int by)
    {
        var to = index + by;
        if (index < 0 || index >= items.Count || to < 0 || to >= items.Count)
        {
            return items;
        }

        List<T> result = [.. items];
        (result[index], result[to]) = (result[to], result[index]);
        return result;
    }

    private static PageLayout WithSection(PageLayout layout, int section, Func<PageSection, PageSection> change) =>
        new() { Sections = [.. layout.Sections.Select((s, i) => i == section ? change(s) : s)] };

    private static PageLayout WithTile(PageLayout layout, int section, int tile, Func<PageTile, PageTile> change) =>
        WithSection(layout, section, s => s with { Tiles = [.. s.Tiles.Select((t, i) => i == tile ? change(t) : t)] });
}
