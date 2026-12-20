using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Web.Services;

namespace Fleeto.Web.Components.Shared;

/// <summary>Labels of the status pages in the UI of Fleeto (0.9.0). The public pages have their own, per language.</summary>
public static class StatusTexts
{
    public static string Label(ServiceStatus? status) => status switch
    {
        ServiceStatus.Working => "Working",
        ServiceStatus.Degraded => "Degraded",
        ServiceStatus.Down => "Down",
        ServiceStatus.Maintenance => "Maintenance",
        _ => "Not measured"
    };

    public static StatusKind Kind(ServiceStatus? status) => status switch
    {
        ServiceStatus.Working => StatusKind.Ok,
        ServiceStatus.Degraded => StatusKind.Warning,
        ServiceStatus.Down => StatusKind.Error,
        _ => StatusKind.Neutral
    };

    public static string Target(StatusTargetView target) => target.Kind switch
    {
        StatusTargetKind.Http => target.Address,
        StatusTargetKind.Tcp => $"{target.Address}, port {target.Port}",
        _ => $"{target.Address}, ping"
    };

    /// <summary>A time typed in the zone of the user, in UTC. An hour the clock skips becomes the next one.</summary>
    public static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        var time = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(time) ? time.AddHours(1) : time, zone);
    }
}
