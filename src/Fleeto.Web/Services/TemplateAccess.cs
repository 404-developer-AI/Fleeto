using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>What a template is that <see cref="TemplateAccess"/> judges.</summary>
public enum TemplateKind
{
    Policy,
    MonitoringTemplate,
    PatchPolicy,
    Task
}

/// <summary>
/// Who may change a policy, monitoring template or patch policy (0.6.0). They are linked, not copied, so a change applies to
/// every client, site and endpoint that uses one: a user whose groups give part of the instance may change one only when it
/// has access to everything it is used on. One of a client is of the client as a whole. Admins and users that see every
/// client may change every one.
/// </summary>
internal static class TemplateAccess
{
    public const string DefaultPolicyProblem =
        "The default policy applies to every endpoint without a policy of its own, also where your groups give you no access. Ask an admin to change it.";

    public static string UsedElsewhereProblem(string what) =>
        $"This {what} is also used where your groups give you no access, and a change would apply there too. Ask an admin to change it, or make a copy for your client.";

    public const string GlobalScriptProblem =
        "A script for every client can be run on clients your groups give you no access to. Ask an admin to change it, or make a script for your client.";

    /// <summary>
    /// Null when the caller may change the template, with <see cref="FleetoDbContext.AllowInstanceWideWrites"/> called on
    /// <paramref name="db"/> for an instance-wide one; otherwise why not.
    /// </summary>
    /// <param name="withHistory">For a task: the endpoints with a run or an unresolved alert of it count too, as the change removes those.</param>
    public static async Task<string?> ProblemAsync(FleetoDbContext db, Caller caller, TemplateKind kind, Guid id, Guid? ownerClientId,
        bool isDefault, CancellationToken cancellationToken, bool withHistory = false)
    {
        if (caller.Scope.AllClients)
        {
            return null;
        }

        if (ownerClientId is { } clientId)
        {
            return caller.HasWholeClient(clientId) ? null : ServiceResult.WholeClientProblem;
        }

        if (isDefault)
        {
            return DefaultPolicyProblem;
        }

        var what = kind switch
        {
            TemplateKind.Policy => "policy",
            TemplateKind.PatchPolicy => "patch policy",
            TemplateKind.Task => "task",
            _ => "monitoring template"
        };

        // Clients made from a client template later get it as well, and those are nobody's group yet.
        if ((await ClientTemplatesAsync(db, kind, id, cancellationToken)).Count > 0)
        {
            return InClientTemplateProblem(what);
        }

        var (clients, sites, endpoints) = await UsesAsync(db, kind, id, cancellationToken);
        if (withHistory && kind == TemplateKind.Task)
        {
            var target = id.ToString();
            endpoints.AddRange((await db.AutomationTaskRunTargets.IgnoreQueryFilters().Where(t => t.AutomationTaskId == id)
                    .Select(t => new { t.EndpointId, t.ClientId })
                    .Union(db.Alerts.IgnoreQueryFilters().Where(a => a.Kind == AlertKind.Task && a.Target == target && a.State != AlertState.Resolved)
                        .Select(a => new { a.EndpointId, a.ClientId }))
                    .ToListAsync(cancellationToken))
                .Select(t => (t.EndpointId, t.ClientId)));
        }

        var scope = caller.Scope;
        if (clients.All(scope.HasWholeClient) && sites.All(s => scope.HasWholeSite(s.ClientId, s.Id)) &&
            endpoints.All(e => scope.SeesEndpoint(e.ClientId, e.Id)))
        {
            db.AllowInstanceWideWrites();
            return null;
        }

        return UsedElsewhereProblem(what);
    }

    public static string InClientTemplateProblem(string what) =>
        $"This {what} is part of a client template, so clients made from it later would get the change too. Ask an admin to change it, or make a copy for your client.";

    /// <summary>The client templates that name it, for the client itself or one of its sites; for a task through a monitoring template.</summary>
    public static async Task<IReadOnlyList<string>> ClientTemplatesAsync(FleetoDbContext db, TemplateKind kind, Guid id, CancellationToken cancellationToken)
    {
        var templates = db.ClientTemplates.AsNoTracking();
        templates = kind switch
        {
            TemplateKind.Policy => templates.Where(t => t.PolicyId == id || t.ServerPolicyId == id || t.WorkstationPolicyId == id ||
                t.Sites.Any(s => s.PolicyId == id || s.ServerPolicyId == id || s.WorkstationPolicyId == id)),
            TemplateKind.PatchPolicy => templates.Where(t => t.PatchPolicyId == id || t.ServerPatchPolicyId == id || t.WorkstationPatchPolicyId == id ||
                t.Sites.Any(s => s.PatchPolicyId == id || s.ServerPatchPolicyId == id || s.WorkstationPatchPolicyId == id)),
            TemplateKind.Task => templates.Where(t => db.MonitoringTemplateAutomationTasks.IgnoreQueryFilters().Any(l => l.AutomationTaskId == id &&
                (t.MonitoringTemplates.Any(m => m.MonitoringTemplateId == l.MonitoringTemplateId) ||
                 t.Sites.Any(s => s.MonitoringTemplates.Any(m => m.MonitoringTemplateId == l.MonitoringTemplateId))))),
            _ => templates.Where(t => t.MonitoringTemplates.Any(m => m.MonitoringTemplateId == id) ||
                t.Sites.Any(s => s.MonitoringTemplates.Any(m => m.MonitoringTemplateId == id)))
        };
        return await templates.OrderBy(t => t.Name).Select(t => t.Name).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Null when the caller may create an instance-wide template (it is used nowhere yet), with writes allowed on
    /// <paramref name="db"/>; a template of a client needs the whole client.
    /// </summary>
    public static string? CreateProblem(FleetoDbContext db, Caller caller, Guid? clientId)
    {
        if (caller.Scope.AllClients)
        {
            return null;
        }

        if (clientId is { } owner)
        {
            return caller.HasWholeClient(owner) ? null : ServiceResult.WholeClientProblem;
        }

        db.AllowInstanceWideWrites();
        return null;
    }

    /// <summary>
    /// Null when the caller may create or change a script of this owner: one for every client only for a caller that sees every
    /// client, as it can be run anywhere; one of a client with the whole client.
    /// </summary>
    public static string? ScriptProblem(Caller caller, Guid? clientId) =>
        caller.Scope.AllClients ? null
        : clientId is not { } owner ? GlobalScriptProblem
        : caller.HasWholeClient(owner) ? null
        : ServiceResult.WholeClientProblem;

    /// <summary>Every link of the template, whatever the scope of the context.</summary>
    private static async Task<(List<Guid> Clients, List<(Guid Id, Guid ClientId)> Sites, List<(Guid Id, Guid ClientId)> Endpoints)> UsesAsync(
        FleetoDbContext db, TemplateKind kind, Guid id, CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case TemplateKind.Policy:
                return (await db.ClientPolicies.IgnoreQueryFilters().Where(l => l.PolicyId == id).Select(l => l.ClientId).ToListAsync(cancellationToken),
                    (await db.SitePolicies.IgnoreQueryFilters().Where(l => l.PolicyId == id).Select(l => new { l.SiteId, l.ClientId })
                        .ToListAsync(cancellationToken)).Select(l => (l.SiteId, l.ClientId)).ToList(),
                    (await db.EndpointPolicies.IgnoreQueryFilters().Where(l => l.PolicyId == id).Select(l => new { l.EndpointId, l.ClientId })
                        .ToListAsync(cancellationToken)).Select(l => (l.EndpointId, l.ClientId)).ToList());
            case TemplateKind.PatchPolicy:
                return (await db.ClientPatchPolicies.IgnoreQueryFilters().Where(l => l.PatchPolicyId == id).Select(l => l.ClientId).ToListAsync(cancellationToken),
                    (await db.SitePatchPolicies.IgnoreQueryFilters().Where(l => l.PatchPolicyId == id).Select(l => new { l.SiteId, l.ClientId })
                        .ToListAsync(cancellationToken)).Select(l => (l.SiteId, l.ClientId)).ToList(),
                    (await db.EndpointPatchPolicies.IgnoreQueryFilters().Where(l => l.PatchPolicyId == id).Select(l => new { l.EndpointId, l.ClientId })
                        .ToListAsync(cancellationToken)).Select(l => (l.EndpointId, l.ClientId)).ToList());
            case TemplateKind.Task:
                // A task also runs wherever a monitoring template it is linked to is used.
                var (clients, sites, endpoints) = (
                    await db.ClientAutomationTasks.IgnoreQueryFilters().Where(l => l.AutomationTaskId == id).Select(l => l.ClientId)
                        .ToListAsync(cancellationToken),
                    (await db.SiteAutomationTasks.IgnoreQueryFilters().Where(l => l.AutomationTaskId == id).Select(l => new { l.SiteId, l.ClientId })
                        .ToListAsync(cancellationToken)).Select(l => (l.SiteId, l.ClientId)).ToList(),
                    (await db.EndpointAutomationTasks.IgnoreQueryFilters().Where(l => l.AutomationTaskId == id)
                        .Select(l => new { l.EndpointId, l.ClientId }).ToListAsync(cancellationToken)).Select(l => (l.EndpointId, l.ClientId)).ToList());
                foreach (var templateId in await db.MonitoringTemplateAutomationTasks.IgnoreQueryFilters().Where(l => l.AutomationTaskId == id)
                             .Select(l => l.MonitoringTemplateId).ToListAsync(cancellationToken))
                {
                    var uses = await UsesAsync(db, TemplateKind.MonitoringTemplate, templateId, cancellationToken);
                    clients.AddRange(uses.Clients);
                    sites.AddRange(uses.Sites);
                    endpoints.AddRange(uses.Endpoints);
                }

                return (clients, sites, endpoints);
            default:
                return (await db.ClientMonitoringTemplates.IgnoreQueryFilters().Where(l => l.MonitoringTemplateId == id).Select(l => l.ClientId)
                        .ToListAsync(cancellationToken),
                    (await db.SiteMonitoringTemplates.IgnoreQueryFilters().Where(l => l.MonitoringTemplateId == id).Select(l => new { l.SiteId, l.ClientId })
                        .ToListAsync(cancellationToken)).Select(l => (l.SiteId, l.ClientId)).ToList(),
                    (await db.EndpointMonitoringTemplates.IgnoreQueryFilters().Where(l => l.MonitoringTemplateId == id)
                        .Select(l => new { l.EndpointId, l.ClientId }).ToListAsync(cancellationToken)).Select(l => (l.EndpointId, l.ClientId)).ToList());
        }
    }
}
