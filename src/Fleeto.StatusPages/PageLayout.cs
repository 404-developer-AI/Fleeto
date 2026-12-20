namespace Fleeto.StatusPages;

public enum TileSize
{
    Small,
    Normal,
    Large,
}

/// <summary>What one member that is down means for its bundle.</summary>
public enum BundleRule
{
    /// <summary>The members stand in for each other, like the nodes of a cluster: disrupted while one is down, down when none works.</summary>
    AnyWorks,

    /// <summary>The bundle needs every member: one that is down takes it down.</summary>
    AllNeeded,
}

/// <summary>
/// How a page is arranged (STATUS-PAGES.md §6). An addition to format 1: a status host that does not know it shows the components as one
/// list, in their order. It never holds a status, and a component that is missing from it is still shown.
/// </summary>
public sealed record PageLayout
{
    public const int MaxSections = 20;
    public const int MaxColumns = 4;
    public const int MaxDescription = 300;

    public IReadOnlyList<PageSection> Sections { get; init; } = [];
}

public sealed record PageSection
{
    /// <summary>Null for a section without a heading.</summary>
    public string? Title { get; init; }

    public string? Description { get; init; }
    public int Columns { get; init; } = 1;
    public TileSize Size { get; init; } = TileSize.Normal;
    public bool HideBar { get; init; }
    public bool HideUptime { get; init; }
    public IReadOnlyList<PageTile> Tiles { get; init; } = [];
}

/// <summary>One component, or a bundle of components that belong together: that one has a <see cref="Name"/>.</summary>
public sealed record PageTile
{
    public string? Name { get; init; }

    /// <summary>Only for a bundle; a component explains itself with its name.</summary>
    public string? Description { get; init; }

    public BundleRule Rule { get; init; } = BundleRule.AnyWorks;

    /// <summary>Null to follow the section.</summary>
    public TileSize? Size { get; init; }

    /// <summary>Two columns wide, where the section has them.</summary>
    public bool Wide { get; init; }

    public IReadOnlyList<Guid> Components { get; init; } = [];
}

/// <summary>The rules of a layout, shared by the editor, the page and both sides of a message.</summary>
public static class PageLayoutRules
{
    private static readonly char[] Separators = [' ', '-', '–', '_', ':', '·', '.', ',', '/', '|', '[', ']', '(', ')'];

    /// <summary>Null when the layout can be used.</summary>
    public static string? Refuse(PageLayout layout)
    {
        if (layout.Sections.Count > PageLayout.MaxSections)
        {
            return $"A page holds at most {PageLayout.MaxSections} sections.";
        }

        var seen = new HashSet<Guid>();
        foreach (var section in layout.Sections)
        {
            if (section is null || (section.Title is { } title && !StatusMessageRules.IsLine(title, StatusProtocol.MaxName)))
            {
                return $"The title of a section is one line of at most {StatusProtocol.MaxName} characters.";
            }

            if (section.Columns is < 1 or > PageLayout.MaxColumns)
            {
                return $"A section has 1 to {PageLayout.MaxColumns} columns.";
            }

            if (!IsDescription(section.Description) || section.Tiles.Any(t => t is not null && !IsDescription(t.Description)))
            {
                return $"An explanation is one line of at most {PageLayout.MaxDescription} characters.";
            }

            foreach (var tile in section.Tiles)
            {
                if (tile is null || tile.Components.Count == 0 || (tile.Name is null && tile.Components.Count != 1) || !tile.Components.All(seen.Add))
                {
                    return "Every component has one place on the page, and only a bundle holds more than one.";
                }

                if (tile.Name is { } name && !StatusMessageRules.IsLine(name, StatusProtocol.MaxName))
                {
                    return $"Give every bundle a name of at most {StatusProtocol.MaxName} characters on one line.";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The layout for exactly these components: what is gone leaves it, with a bundle that lost all its members, and a component without a
    /// place comes last, in the last section.
    /// </summary>
    public static PageLayout Fit(PageLayout layout, IReadOnlyList<Guid> components)
    {
        var left = components.ToHashSet();
        var sections = layout.Sections.Select(section => section with
        {
            Tiles = [.. section.Tiles.Select(tile => tile with { Components = [.. tile.Components.Where(left.Remove)] }).Where(tile => tile.Components.Count > 0)],
        }).ToList();
        var missing = components.Where(left.Contains).Select(id => new PageTile { Components = [id] }).ToList();
        if (missing.Count > 0)
        {
            if (sections.Count == 0)
            {
                sections.Add(new PageSection());
            }

            sections[^1] = sections[^1] with { Tiles = [.. sections[^1].Tiles, .. missing] };
        }

        return new PageLayout { Sections = sections };
    }

    public static IEnumerable<Guid> Order(PageLayout layout) => layout.Sections.SelectMany(s => s.Tiles).SelectMany(t => t.Components);

    /// <summary>
    /// The status of a bundle, by the rule of a component with several sources. Null for a member that is not measured, and for a bundle about
    /// which nothing certain can be said: it never looks better than is known.
    /// </summary>
    public static ComponentStatus? Combine(BundleRule rule, IReadOnlyCollection<ComponentStatus?> members)
    {
        var unknown = members.Contains(null);
        var down = members.Contains(ComponentStatus.Down);
        var degraded = members.Contains(ComponentStatus.Degraded);
        var working = members.Contains(ComponentStatus.Working);
        if (members.Count == 0)
        {
            return null;
        }

        if (rule == BundleRule.AllNeeded)
        {
            return down ? ComponentStatus.Down
                : degraded ? ComponentStatus.Degraded
                : unknown ? null
                : members.Contains(ComponentStatus.Maintenance) ? ComponentStatus.Maintenance
                : ComponentStatus.Working;
        }

        if (down)
        {
            return working || degraded ? ComponentStatus.Degraded : unknown ? null : ComponentStatus.Down;
        }

        return degraded ? ComponentStatus.Degraded : working ? ComponentStatus.Working : unknown ? null : ComponentStatus.Maintenance;
    }

    /// <summary>
    /// The name of a component inside its bundle: "Cluster 00 [NODE A]" reads "NODE A" under "Cluster 00". The full name stays the name
    /// everywhere else, so an incident always says which one it is about.
    /// </summary>
    public static string MemberName(string bundle, string component)
    {
        if (component.Length <= bundle.Length || !component.StartsWith(bundle, StringComparison.OrdinalIgnoreCase) || !Separators.Contains(component[bundle.Length]))
        {
            return component;
        }

        var rest = component[bundle.Length..].Trim(Separators);
        return rest.Length == 0 || rest.IndexOfAny(['[', ']', '(', ')']) >= 0 ? component : rest;
    }

    /// <summary>The name these components share, as the first proposal for a bundle: empty when they share none.</summary>
    public static string SharedName(IReadOnlyList<string> names)
    {
        if (names.Count == 0)
        {
            return string.Empty;
        }

        var length = names.Min(n => n.Length);
        var shared = 0;
        while (shared < length && names.All(n => char.ToUpperInvariant(n[shared]) == char.ToUpperInvariant(names[0][shared])))
        {
            shared++;
        }

        var text = names[0][..shared];
        // Never half a word: "Server 10" and "Server 11" share "Server", not "Server 1".
        if (names.Any(n => n.Length > shared && !Separators.Contains(n[shared])))
        {
            text = text[..(text.LastIndexOfAny(Separators) + 1)];
        }

        var open = Math.Max(text.LastIndexOf('['), text.LastIndexOf('('));
        if (open >= 0 && text.IndexOfAny([']', ')'], open) < 0)
        {
            text = text[..open];
        }

        return text.Trim(Separators);
    }

    private static bool IsDescription(string? text) => text is null || StatusMessageRules.IsLine(text, PageLayout.MaxDescription);
}
