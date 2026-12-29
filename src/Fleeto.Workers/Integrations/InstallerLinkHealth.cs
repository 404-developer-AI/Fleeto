using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// The instance health problem of Action1 installer links nobody confirmed (0.9.1): until an admin does, Fleeto installs the Action1 agent on
/// no endpoint of those clients, also not by itself for a patch policy, and nothing else would say so.
/// </summary>
internal static class InstallerLinkHealth
{
    public const string Key = "integration.action1.installer";

    public static async Task<IReadOnlyList<HealthFinding>> FindingsAsync(FleetoDbContext db, CancellationToken cancellationToken)
    {
        var integration = await db.Integrations.AsNoTracking().Include(i => i.Mappings)
            .SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1 && i.Enabled, cancellationToken);
        if (integration is null || await PatchManagers.GetAsync(db, cancellationToken) == PatchManager.Fleeto)
        {
            return [];
        }

        var waiting = integration.Mappings.Count(m => Action1AgentInstall.IsValidInstallerUrl(m.AgentInstallerUrl) && !Action1AgentInstall.IsConfirmed(m));
        return waiting == 0
            ? []
            : [new HealthFinding(Key, HealthComponent.Workers, AlertSeverity.Warning, "Action1 installer links wait for confirmation",
                $"Fleeto does not install the Action1 agent for {waiting} client{(waiting == 1 ? "" : "s")}, because the installer link Action1 gave is new or changed. " +
                "Compare each link with the one in the Action1 console and confirm it in Settings, Integrations.")];
    }
}
