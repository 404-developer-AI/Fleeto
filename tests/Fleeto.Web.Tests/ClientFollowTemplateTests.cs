using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// A client that follows no client template can follow one afterwards (0.9.0): its sites are adopted by name or created, its own links
/// that are the same as the template's follow the template, the ones that differ stay its own unless replaced, and the same checks as
/// linking by hand apply.
/// </summary>
[Collection(WebCollection.Name)]
public class ClientFollowTemplateTests
{
    private readonly WebFixture _fixture;

    public ClientFollowTemplateTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private ClientService Clients => _fixture.Services.GetRequiredService<ClientService>();
    private ClientTemplateService Templates => _fixture.Services.GetRequiredService<ClientTemplateService>();
    private LinkService Links => _fixture.Services.GetRequiredService<LinkService>();
    private PolicyService Policies => _fixture.Services.GetRequiredService<PolicyService>();

    private async Task<Guid> PolicyAsync(string name, bool approval = false)
    {
        var created = await Policies.CreateAsync(WebFixtureBase.Admin(), null,
            new PolicyInput(name + " " + Guid.NewGuid().ToString("N")[..6], null, 60, 3600, 10, AlertSeverity.Critical, ScriptApprovalRequired: approval));
        Assert.True(created.Success, created.Problem);
        return created.Value;
    }

    private async Task<Guid> GlobalMonitoringTemplateAsync()
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.MonitoringTemplates.Where(t => t.ClientId == null && t.ForSites && t.ForClients
                && !t.Checks.Any(c => c.Type == CheckType.Script))
            .Select(t => t.Id).FirstAsync();
    }

    /// <summary>
    /// A template with a client policy and two sites: "Patching" with a policy and a monitoring template, and "Agent Only" without links.
    /// </summary>
    private async Task<(Guid Template, Guid ClientPolicy, Guid SitePolicy, Guid MonitoringTemplate)> TemplateAsync(Guid? sitePolicy = null)
    {
        var clientPolicy = await PolicyAsync("Client");
        var patchingPolicy = sitePolicy ?? await PolicyAsync("Patching");
        var monitoringTemplate = await GlobalMonitoringTemplateAsync();
        var template = await Templates.SaveAsync(WebFixtureBase.Admin(), null, new ClientTemplateInput("Follow " + Guid.NewGuid().ToString("N")[..8], null,
        [
            new ClientTemplateSiteInput(null, "Patching", null, patchingPolicy, [monitoringTemplate]),
            new ClientTemplateSiteInput(null, "Agent Only", null, null, [])
        ], new ClientTemplateClientLinks(clientPolicy, ClassChoice.None, [])));
        Assert.True(template.Success, template.Problem);
        return (template.Value, clientPolicy, patchingPolicy, monitoringTemplate);
    }

    private async Task<string?> FingerprintAsync(Guid clientId, Guid templateId) =>
        (await Clients.PreviewFollowTemplateAsync(WebFixtureBase.Admin(), clientId, templateId)).Value?.Fingerprint;

    [Fact]
    public async Task Following_adopts_sites_by_name_turns_the_same_links_into_template_links_and_keeps_the_different_ones()
    {
        var admin = WebFixtureBase.Admin();
        var (templateId, clientPolicy, _, monitoringTemplate) = await TemplateAsync();
        var client = await _fixture.Database.CreateClientAsync();
        var patching = await _fixture.Database.CreateSiteAsync(client.Id, "patching");
        var main = await _fixture.Database.CreateSiteAsync(client.Id, "Main site");
        var own = await PolicyAsync("Own");
        Assert.True((await Links.SetAsync(admin, LinkLevel.Client, client.Id, new LinksInput(clientPolicy, null, []))).Success);
        Assert.True((await Links.SetAsync(admin, LinkLevel.Site, patching.Id, new LinksInput(own, null, [monitoringTemplate]))).Success);

        var preview = await Clients.PreviewFollowTemplateAsync(admin, client.Id, templateId);
        Assert.True(preview.Success, preview.Problem);
        Assert.Equal(["patching"], preview.Value!.AdoptedSites);
        Assert.Equal(["Agent Only"], preview.Value.NewSites);
        Assert.Equal(["Main site"], preview.Value.UntouchedSites);
        Assert.Equal(2, preview.Value.SameLinks);
        var different = Assert.Single(preview.Value.DifferentLinks);
        Assert.Equal("Site patching", different.Where);
        Assert.Equal("Policy", different.What);

        var followed = await Clients.FollowTemplateAsync(admin, client.Id, templateId, replaceDifferent: false, preview.Value.Fingerprint);
        Assert.True(followed.Success, followed.Problem);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(templateId, (await db.Clients.SingleAsync(c => c.Id == client.Id)).ClientTemplateId);
        var clientLink = await db.ClientPolicies.SingleAsync(l => l.ClientId == client.Id);
        Assert.Equal((clientPolicy, LinkSource.ClientTemplate), (clientLink.PolicyId, clientLink.Source));

        var sites = await db.Sites.Include(s => s.Policies).Include(s => s.MonitoringTemplates).Where(s => s.ClientId == client.Id).ToListAsync();
        Assert.Equal(3, sites.Count);
        var adopted = sites.Single(s => s.Id == patching.Id);
        Assert.NotNull(adopted.ClientTemplateSiteId);
        var sitePolicyLink = Assert.Single(adopted.Policies);
        Assert.Equal((own, LinkSource.Manual), (sitePolicyLink.PolicyId, sitePolicyLink.Source));
        Assert.Equal(LinkSource.ClientTemplate, Assert.Single(adopted.MonitoringTemplates).Source);
        Assert.NotNull(sites.Single(s => s.Name == "Agent Only").ClientTemplateSiteId);
        Assert.Null(sites.Single(s => s.Id == main.Id).ClientTemplateSiteId);
        Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.ClientFollowedTemplate && a.TargetId == client.Id.ToString()));

        // It now follows the template like a client created from it.
        Assert.Contains(await Templates.ListClientsAsync(admin, templateId), c => c.Id == client.Id);
        Assert.DoesNotContain(await Templates.ListClientsAsync(admin, null), c => c.Id == client.Id);
    }

    [Fact]
    public async Task Replacing_puts_the_template_choice_in_place_of_the_different_links()
    {
        var admin = WebFixtureBase.Admin();
        var (templateId, _, sitePolicy, _) = await TemplateAsync();
        var client = await _fixture.Database.CreateClientAsync();
        var patching = await _fixture.Database.CreateSiteAsync(client.Id, "Patching");
        Assert.True((await Links.SetAsync(admin, LinkLevel.Site, patching.Id, new LinksInput(await PolicyAsync("Own"), null, []))).Success);

        var followed = await Clients.FollowTemplateAsync(admin, client.Id, templateId, replaceDifferent: true, await FingerprintAsync(client.Id, templateId));
        Assert.True(followed.Success, followed.Problem);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var link = await db.SitePolicies.SingleAsync(l => l.SiteId == patching.Id);
        Assert.Equal((sitePolicy, LinkSource.ClientTemplate), (link.PolicyId, link.Source));
    }

    [Fact]
    public async Task A_client_that_follows_a_template_already_and_a_read_only_user_are_refused()
    {
        var admin = WebFixtureBase.Admin();
        var (templateId, _, _, _) = await TemplateAsync();
        var created = await Clients.CreateAsync(admin, "F" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), "Follower", templateId);
        Assert.True(created.Success, created.Problem);

        var again = await Clients.FollowTemplateAsync(admin, created.Value, templateId, false, null);
        Assert.False(again.Success);
        Assert.Contains("already follows", again.Problem);

        var client = await _fixture.Database.CreateClientAsync();
        var readOnly = WebFixtureBase.CallerWith(Infrastructure.Data.SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Clients.FollowTemplateAsync(readOnly, client.Id, templateId, false, null)).Problem);
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Clients.PreviewFollowTemplateAsync(readOnly, client.Id, templateId)).Problem);
    }

    [Fact]
    public async Task Taking_endpoints_out_from_under_script_approval_needs_the_permission_to_approve_scripts()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var admin = WebFixtureBase.Admin();
        var (templateId, _, _, _) = await TemplateAsync();
        var client = await _fixture.Database.CreateClientAsync();
        var patching = await _fixture.Database.CreateSiteAsync(client.Id, "Patching");
        await _fixture.Database.CreateEndpointAsync(patching, EndpointTier.Managed, "FOLLOW-WS");
        Assert.True((await Links.SetAsync(admin, LinkLevel.Site, patching.Id, new LinksInput(await PolicyAsync("Approval", approval: true), null, []))).Success);

        var technician = WebFixtureBase.Technician();
        Assert.False(technician.Has(Permissions.ScriptsApprove));
        var refused = await Clients.FollowTemplateAsync(technician, client.Id, templateId, replaceDifferent: true, await FingerprintAsync(client.Id, templateId));
        Assert.Equal(ScriptApprovalGuard.Problem, refused.Problem);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            Assert.Null((await db.Clients.SingleAsync(c => c.Id == client.Id)).ClientTemplateId);
        }

        // Keeping the client's own policy keeps the approval, so that is allowed.
        var kept = await Clients.FollowTemplateAsync(technician, client.Id, templateId, replaceDifferent: false, await FingerprintAsync(client.Id, templateId));
        Assert.True(kept.Success, kept.Problem);
    }
}
