using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Settings;
using Fleeto.StatusPages;

namespace Fleeto.Infrastructure.StatusPages;

/// <summary>The instance health problem of the status host (0.9.0).</summary>
public static class StatusHostHealth
{
    /// <summary>The pages say after 3 minutes that the monitoring is interrupted; a restart of the status host is shorter than this.</summary>
    public static readonly TimeSpan FailingAfter = TimeSpan.FromMinutes(15);

    public static HealthFinding? Finding(StatusHostSettings? settings, StatusHostState? state, DateTime now)
    {
        if (settings is not { IsComplete: true } || state is null || state.Fqdn != settings.Fqdn)
        {
            return null;
        }

        if (state.FailingSince is { } since && now - since >= FailingAfter)
        {
            return new HealthFinding("status-host", HealthComponent.StatusHost, AlertSeverity.Warning, "The status pages are not updated",
                $"Nothing was delivered since {state.LastSuccessAt ?? since:yyyy-MM-dd HH:mm} UTC, so the pages say that the monitoring is interrupted. "
                + (state.Problem ?? "The status host cannot be reached."));
        }

        return state.LastSuccessAt is not null && !state.Formats.Contains(StatusProtocol.Format)
            ? new HealthFinding("status-host", HealthComponent.StatusHost, AlertSeverity.Warning, "The status host needs an update",
                $"The pages keep working, but what is new in Fleeto is missing. {HowToUpdate}")
            : IsOutdated(state) ? new HealthFinding("status-host", HealthComponent.StatusHost, AlertSeverity.Warning, "A newer status host is available",
                $"It runs {state.Version}; {StatusProtocol.HostVersion} is available. The pages keep working. {HowToUpdate}")
            : null;
    }

    public const string HowToUpdate = "Run \"sudo status-host update\" on the status host.";

    /// <summary>The status host said a version that is older than the one that belongs to this release. What it says is only compared, never trusted.</summary>
    public static bool IsOutdated(StatusHostState state) =>
        SemanticVersion.TryParse(state.Version, out var running) && SemanticVersion.TryParse(StatusProtocol.HostVersion, out var current)
        && running.CompareTo(current) < 0;
}
