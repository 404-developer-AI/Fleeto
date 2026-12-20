using System.Globalization;

namespace Fleeto.StatusPages;

/// <summary>The fixed texts of a page in the three languages (STATUS-PAGES.md §1). What a user writes is never translated.</summary>
public sealed class PageTexts
{
    public required string Code { get; init; }
    public required CultureInfo Culture { get; init; }
    public required string Working { get; init; }
    public required string Degraded { get; init; }
    public required string Down { get; init; }
    public required string Maintenance { get; init; }
    public required string AllWorking { get; init; }
    public required string LastKnownAllWorking { get; init; }
    public required string OthersWorking { get; init; }
    public required string OneInterrupted { get; init; }
    public required string ManyInterrupted { get; init; }
    public required string OneDown { get; init; }
    public required string ManyDown { get; init; }
    public required string OneDegraded { get; init; }
    public required string ManyDegraded { get; init; }
    public required string OneMaintenance { get; init; }
    public required string ManyMaintenance { get; init; }
    public required string NoComponents { get; init; }
    public required string Updating { get; init; }
    public required string Interrupted { get; init; }
    public required string LastChecked { get; init; }
    public required string Uptime { get; init; }
    public required string UptimeOneDay { get; init; }
    /// <summary>For a small tile, under its bar.</summary>
    public required string ShortUptime { get; init; }
    public required string ShortUptimeOneDay { get; init; }
    /// <summary>How many tiles of a section, or members of a bundle, work.</summary>
    public required string CountWorking { get; init; }
    public required string Affected { get; init; }
    public required string History { get; init; }
    public required string Planned { get; init; }
    public required string NoEvents { get; init; }
    public required string Incident { get; init; }
    public required string Ongoing { get; init; }
    public required string Today { get; init; }
    public required string DaysAgo { get; init; }
    public required string TimesIn { get; init; }
    public required string NotReachable { get; init; }
    public required string Disrupted { get; init; }
    public required string Hour { get; init; }
    public required string Minute { get; init; }

    public string Of(ComponentStatus status) => status switch
    {
        ComponentStatus.Working => Working,
        ComponentStatus.Degraded => Degraded,
        ComponentStatus.Down => Down,
        _ => Maintenance,
    };

    /// <summary>The title of an incident Fleeto opens: only the name the user chose, never the output of a check.</summary>
    public string IncidentTitle(ComponentStatus status, string component) =>
        string.Format(Culture, status == ComponentStatus.Down ? NotReachable : Disrupted, component);

    /// <summary>One sentence about all components; the worst status decides what it is about.</summary>
    public string Summary(IReadOnlyList<PageComponent> components)
    {
        if (components.Count == 0)
        {
            return NoComponents;
        }

        foreach (var (status, one, many) in new[]
        {
            (ComponentStatus.Down, OneDown, ManyDown),
            (ComponentStatus.Degraded, OneDegraded, ManyDegraded),
            (ComponentStatus.Maintenance, OneMaintenance, ManyMaintenance),
        })
        {
            var count = components.Count(component => component.Status == status);
            if (count > 0)
            {
                return count == 1 ? one : string.Format(Culture, many, count);
            }
        }

        return AllWorking;
    }

    public static PageTexts For(PageLanguage language) => language switch
    {
        PageLanguage.Dutch => Dutch,
        PageLanguage.French => French,
        _ => English,
    };

    private static readonly PageTexts English = new()
    {
        Code = "en",
        Culture = CultureInfo.GetCultureInfo("en-GB"),
        Working = "Working",
        Degraded = "Disrupted",
        Down = "Not available",
        Maintenance = "Maintenance",
        AllWorking = "All services are working",
        LastKnownAllWorking = "all services working",
        OthersWorking = "The other services are working",
        OneInterrupted = "Our monitoring of 1 service is temporarily interrupted. This says nothing about the service.",
        ManyInterrupted = "Our monitoring of {0} services is temporarily interrupted. This says nothing about the services.",
        OneDown = "1 service is not available",
        ManyDown = "{0} services are not available",
        OneDegraded = "1 service is disrupted",
        ManyDegraded = "{0} services are disrupted",
        OneMaintenance = "1 service is under maintenance",
        ManyMaintenance = "{0} services are under maintenance",
        NoComponents = "No services are shown on this page yet",
        Updating = "Our monitoring is being updated. This does not affect your services.",
        Interrupted = "Our monitoring is temporarily interrupted. This says nothing about your services.",
        LastChecked = "Last checked at {0}",
        Uptime = "{0}% available over {1} days",
        UptimeOneDay = "{0}% available over 1 day",
        ShortUptime = "{0}% over {1} days",
        ShortUptimeOneDay = "{0}% over 1 day",
        CountWorking = "{0} of {1} working",
        Affected = "Affected now",
        History = "Incidents and maintenance",
        Planned = "Planned maintenance",
        NoEvents = "No incidents in this period",
        Incident = "Incident",
        Ongoing = "ongoing",
        Today = "Today",
        DaysAgo = "{0} days ago",
        TimesIn = "All times are in {0}",
        NotReachable = "{0} is not reachable",
        Disrupted = "{0} is disrupted",
        Hour = "h",
        Minute = "min",
    };

    private static readonly PageTexts Dutch = new()
    {
        Code = "nl",
        Culture = CultureInfo.GetCultureInfo("nl-BE"),
        Working = "Werkt",
        Degraded = "Verstoord",
        Down = "Niet beschikbaar",
        Maintenance = "Onderhoud",
        AllWorking = "Alle diensten werken",
        LastKnownAllWorking = "alle diensten werkten",
        OthersWorking = "De andere diensten werken",
        OneInterrupted = "Onze monitoring van 1 dienst is tijdelijk onderbroken. Dit zegt niets over de dienst.",
        ManyInterrupted = "Onze monitoring van {0} diensten is tijdelijk onderbroken. Dit zegt niets over de diensten.",
        OneDown = "1 dienst is niet beschikbaar",
        ManyDown = "{0} diensten zijn niet beschikbaar",
        OneDegraded = "1 dienst is verstoord",
        ManyDegraded = "{0} diensten zijn verstoord",
        OneMaintenance = "1 dienst is in onderhoud",
        ManyMaintenance = "{0} diensten zijn in onderhoud",
        NoComponents = "Er staan nog geen diensten op deze pagina",
        Updating = "Onze monitoring wordt bijgewerkt. Dit heeft geen invloed op uw diensten.",
        Interrupted = "Onze monitoring is tijdelijk onderbroken. Dit zegt niets over uw diensten.",
        LastChecked = "Laatst gecontroleerd om {0}",
        Uptime = "{0}% beschikbaar over {1} dagen",
        UptimeOneDay = "{0}% beschikbaar over 1 dag",
        ShortUptime = "{0}% over {1} dagen",
        ShortUptimeOneDay = "{0}% over 1 dag",
        CountWorking = "{0} van {1} werken",
        Affected = "Nu verstoord of niet beschikbaar",
        History = "Incidenten en onderhoud",
        Planned = "Gepland onderhoud",
        NoEvents = "Geen incidenten in deze periode",
        Incident = "Incident",
        Ongoing = "nog bezig",
        Today = "Vandaag",
        DaysAgo = "{0} dagen geleden",
        TimesIn = "Alle tijden zijn in {0}",
        NotReachable = "{0} is niet bereikbaar",
        Disrupted = "{0} is verstoord",
        Hour = "u",
        Minute = "min",
    };

    private static readonly PageTexts French = new()
    {
        Code = "fr",
        Culture = CultureInfo.GetCultureInfo("fr-BE"),
        Working = "Fonctionne",
        Degraded = "Perturbé",
        Down = "Indisponible",
        Maintenance = "Maintenance",
        AllWorking = "Tous les services fonctionnent",
        LastKnownAllWorking = "tous les services fonctionnaient",
        OthersWorking = "Les autres services fonctionnent",
        OneInterrupted = "Notre surveillance de 1 service est temporairement interrompue. Cela ne dit rien sur le service.",
        ManyInterrupted = "Notre surveillance de {0} services est temporairement interrompue. Cela ne dit rien sur les services.",
        OneDown = "1 service est indisponible",
        ManyDown = "{0} services sont indisponibles",
        OneDegraded = "1 service est perturbé",
        ManyDegraded = "{0} services sont perturbés",
        OneMaintenance = "1 service est en maintenance",
        ManyMaintenance = "{0} services sont en maintenance",
        NoComponents = "Aucun service n'est encore affiché sur cette page",
        Updating = "Notre surveillance est en cours de mise à jour. Cela n'affecte pas vos services.",
        Interrupted = "Notre surveillance est temporairement interrompue. Cela ne dit rien sur vos services.",
        LastChecked = "Dernière vérification à {0}",
        Uptime = "Disponible à {0} % sur {1} jours",
        UptimeOneDay = "Disponible à {0} % sur 1 jour",
        ShortUptime = "{0} % sur {1} jours",
        ShortUptimeOneDay = "{0} % sur 1 jour",
        CountWorking = "{0} sur {1} en service",
        Affected = "Perturbé ou indisponible actuellement",
        History = "Incidents et maintenance",
        Planned = "Maintenance planifiée",
        NoEvents = "Aucun incident durant cette période",
        Incident = "Incident",
        Ongoing = "en cours",
        Today = "Aujourd'hui",
        DaysAgo = "Il y a {0} jours",
        TimesIn = "Toutes les heures sont en {0}",
        NotReachable = "{0} n'est pas joignable",
        Disrupted = "{0} est perturbé",
        Hour = "h",
        Minute = "min",
    };
}
