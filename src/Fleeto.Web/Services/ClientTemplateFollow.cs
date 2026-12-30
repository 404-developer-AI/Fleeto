using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>A link of a client or site of its own that differs from what the client template sets in the same place.</summary>
/// <param name="Where">"Client" or "Site {name}".</param>
/// <param name="What">For example "Policy for servers" or "Patch policy".</param>
public sealed record FollowTemplateLink(string Where, string What, string Own, string Template);

/// <summary>
/// What following a client template changes on a client that follows none (0.9.0): the sites it adopts by name, the sites it
/// creates, the sites it leaves alone, how many links of the client's own become links of the template because they are the same,
/// and the links of its own that differ, which stay and win unless they are replaced.
/// </summary>
/// <param name="Fingerprint">Of the template and the links of the client this was made from: following is refused when either changed.</param>
public sealed record FollowTemplatePreview(Guid TemplateId, string TemplateName, IReadOnlyList<string> AdoptedSites, IReadOnlyList<string> NewSites,
    IReadOnlyList<string> UntouchedSites, int SameLinks, IReadOnlyList<FollowTemplateLink> DifferentLinks, string Fingerprint = "");

/// <summary>
/// The plan of a client that starts to follow a client template (0.9.0). Built from tracked entities, so <see cref="Prepare"/> can turn the
/// links of the client's own into links of the template before <see cref="ClientTemplateSync"/> applies the template.
/// <list type="bullet">
/// <item>A site of the client with the name of a template site (case-insensitive) is adopted, the others are created, and a site the
/// template does not name stays as it is.</item>
/// <item>A link of the client's own (client or adopted site, per class slot for a policy and a patch policy) that is the same as the
/// template's becomes a link of the template, so it follows later changes of the template.</item>
/// <item>One that differs stays the client's own and wins, as a link of its own always does, unless the user chose to replace them: then
/// it becomes a link of the template, which the sync replaces by the template's choice.</item>
/// <item>A monitoring template linked by the client itself that the template links in the same place becomes one of the template; the
/// other monitoring templates add up and stay.</item>
/// </list>
/// </summary>
internal sealed class ClientTemplateFollow
{
    private readonly List<Action> _same = [];
    private readonly List<Action> _different = [];

    public FollowTemplatePreview Preview { get; private set; } = null!;

    /// <summary>Monitoring templates the template links where the client or its sites do not have them yet.</summary>
    public IReadOnlyCollection<Guid> AddedMonitoringTemplates { get; private set; } = [];

    /// <summary>Turns the links that are the same, and with <paramref name="replaceDifferent"/> the ones that differ, into links of the template.</summary>
    public void Prepare(bool replaceDifferent)
    {
        _same.ForEach(a => a());
        if (replaceDifferent)
        {
            _different.ForEach(a => a());
        }
    }

    public static async Task<ClientTemplateFollow?> PlanAsync(FleetoDbContext db, Guid clientId, Guid templateId, CancellationToken cancellationToken)
    {
        var template = await db.ClientTemplates.AsNoTracking()
            .Include(t => t.Sites).ThenInclude(s => s.MonitoringTemplates)
            .Include(t => t.MonitoringTemplates)
            .SingleOrDefaultAsync(t => t.Id == templateId, cancellationToken);
        if (template is null)
        {
            return null;
        }

        var sites = await db.Sites
            .Include(s => s.MonitoringTemplates)
            .Include(s => s.Policies)
            .Include(s => s.PatchPolicies)
            .Where(s => s.ClientId == clientId)
            .ToListAsync(cancellationToken);
        var clientPolicies = await db.ClientPolicies.Where(l => l.ClientId == clientId).ToListAsync(cancellationToken);
        var clientPatchPolicies = await db.ClientPatchPolicies.Where(l => l.ClientId == clientId).ToListAsync(cancellationToken);
        var clientTemplates = await db.ClientMonitoringTemplates.Where(l => l.ClientId == clientId).ToListAsync(cancellationToken);

        var policyNames = await db.Policies.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);
        var patchPolicyNames = await db.PatchPolicies.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);

        var plan = new ClientTemplateFollow();
        var different = new List<FollowTemplateLink>();
        var added = new HashSet<Guid>();
        var sameCount = 0;

        void Slots<T>(string where, string kind, IEnumerable<T> links, Func<T, CheckAppliesTo> slotOf, Func<T, Guid> idOf, Action<T> toTemplate,
            ClassChoice wanted, IReadOnlyDictionary<Guid, string> names)
        {
            foreach (var link in links)
            {
                if (wanted[slotOf(link)] is not { } templateChoice)
                {
                    continue;
                }

                if (idOf(link) == templateChoice)
                {
                    sameCount++;
                    plan._same.Add(() => toTemplate(link));
                }
                else
                {
                    different.Add(new FollowTemplateLink(where, What(kind, slotOf(link)), Name(names, idOf(link)), Name(names, templateChoice)));
                    plan._different.Add(() => toTemplate(link));
                }
            }
        }

        void Templates<T>(IEnumerable<T> links, Func<T, Guid> idOf, Action<T> toTemplate, IReadOnlyCollection<Guid> wanted)
        {
            var own = links.ToList();
            foreach (var link in own.Where(l => wanted.Contains(idOf(l))))
            {
                sameCount++;
                plan._same.Add(() => toTemplate(link));
            }

            added.UnionWith(wanted.Where(w => own.All(l => idOf(l) != w)));
        }

        // Only links of the client's own count: a client that follows no template has no others.
        Slots("Client", "Policy", clientPolicies.Where(l => l.Source == LinkSource.Manual), l => l.AppliesTo, l => l.PolicyId,
            l => l.Source = LinkSource.ClientTemplate, new ClassChoice(template.PolicyId, template.ServerPolicyId, template.WorkstationPolicyId),
            policyNames);
        Slots("Client", "Patch policy", clientPatchPolicies.Where(l => l.Source == LinkSource.Manual), l => l.AppliesTo, l => l.PatchPolicyId,
            l => l.Source = LinkSource.ClientTemplate,
            new ClassChoice(template.PatchPolicyId, template.ServerPatchPolicyId, template.WorkstationPatchPolicyId), patchPolicyNames);
        Templates(clientTemplates.Where(l => l.Source == LinkSource.Manual), l => l.MonitoringTemplateId, l => l.Source = LinkSource.ClientTemplate,
            template.MonitoringTemplates.Select(m => m.MonitoringTemplateId).ToList());

        var adopted = new List<string>();
        var created = new List<string>();
        var matched = new HashSet<Guid>();
        foreach (var templateSite in template.Sites.OrderBy(s => s.SortOrder).ThenBy(s => s.Name))
        {
            var wantedTemplates = templateSite.MonitoringTemplates.Select(m => m.MonitoringTemplateId).ToList();
            var site = sites.FirstOrDefault(s => !matched.Contains(s.Id) && string.Equals(s.Name, templateSite.Name, StringComparison.OrdinalIgnoreCase));
            if (site is null)
            {
                created.Add(templateSite.Name);
                added.UnionWith(wantedTemplates);
                continue;
            }

            matched.Add(site.Id);
            adopted.Add(site.Name);
            var where = "Site " + site.Name;
            Slots(where, "Policy", site.Policies.Where(l => l.Source == LinkSource.Manual), l => l.AppliesTo, l => l.PolicyId,
                l => l.Source = LinkSource.ClientTemplate,
                new ClassChoice(templateSite.PolicyId, templateSite.ServerPolicyId, templateSite.WorkstationPolicyId), policyNames);
            Slots(where, "Patch policy", site.PatchPolicies.Where(l => l.Source == LinkSource.Manual), l => l.AppliesTo, l => l.PatchPolicyId,
                l => l.Source = LinkSource.ClientTemplate,
                new ClassChoice(templateSite.PatchPolicyId, templateSite.ServerPatchPolicyId, templateSite.WorkstationPatchPolicyId),
                patchPolicyNames);
            Templates(site.MonitoringTemplates.Where(l => l.Source == LinkSource.Manual), l => l.MonitoringTemplateId,
                l => l.Source = LinkSource.ClientTemplate, wantedTemplates);
        }

        plan.Preview = new FollowTemplatePreview(template.Id, template.Name, adopted, created,
            sites.Where(s => !matched.Contains(s.Id)).Select(s => s.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
            sameCount, different, Fingerprint(template, sites, clientPolicies, clientPatchPolicies, clientTemplates));
        plan.AddedMonitoringTemplates = added;
        return plan;
    }

    /// <summary>Everything the plan is made of, in a fixed order, as one hash: which links and sites the template names, and those of the client.</summary>
    private static string Fingerprint(ClientTemplate template, IEnumerable<Site> sites, IEnumerable<ClientPolicy> policies,
        IEnumerable<ClientPatchPolicy> patchPolicies, IEnumerable<ClientMonitoringTemplate> monitoringTemplates)
    {
        var parts = new
        {
            template.Id, template.Name, template.PolicyId, template.ServerPolicyId, template.WorkstationPolicyId, template.PatchPolicyId,
            template.ServerPatchPolicyId, template.WorkstationPatchPolicyId,
            Monitoring = template.MonitoringTemplates.Select(m => m.MonitoringTemplateId).Order(),
            Sites = template.Sites.OrderBy(s => s.Id).Select(s => new
            {
                s.Id, s.Name, s.PolicyId, s.ServerPolicyId, s.WorkstationPolicyId, s.PatchPolicyId, s.ServerPatchPolicyId, s.WorkstationPatchPolicyId,
                Monitoring = s.MonitoringTemplates.Select(m => m.MonitoringTemplateId).Order()
            }),
            OwnPolicies = policies.Select(l => $"{l.AppliesTo}:{l.PolicyId}:{l.Source}").Order(StringComparer.Ordinal),
            OwnPatchPolicies = patchPolicies.Select(l => $"{l.AppliesTo}:{l.PatchPolicyId}:{l.Source}").Order(StringComparer.Ordinal),
            OwnMonitoring = monitoringTemplates.Select(l => $"{l.MonitoringTemplateId}:{l.Source}").Order(StringComparer.Ordinal),
            OwnSites = sites.OrderBy(s => s.Id).Select(s => new
            {
                s.Id, s.Name,
                Policies = s.Policies.Select(l => $"{l.AppliesTo}:{l.PolicyId}:{l.Source}").Order(StringComparer.Ordinal),
                PatchPolicies = s.PatchPolicies.Select(l => $"{l.AppliesTo}:{l.PatchPolicyId}:{l.Source}").Order(StringComparer.Ordinal),
                Monitoring = s.MonitoringTemplates.Select(l => $"{l.MonitoringTemplateId}:{l.Source}").Order(StringComparer.Ordinal)
            })
        };
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(parts)));
    }

    private static string What(string kind, CheckAppliesTo slot) => slot switch
    {
        CheckAppliesTo.Server => kind + " for servers",
        CheckAppliesTo.Workstation => kind + " for workstations",
        _ => kind
    };

    private static string Name(IReadOnlyDictionary<Guid, string> names, Guid id) => names.TryGetValue(id, out var name) ? name : "(removed)";
}
