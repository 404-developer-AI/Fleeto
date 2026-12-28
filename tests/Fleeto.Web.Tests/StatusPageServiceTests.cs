using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Settings;
using Fleeto.StatusPages;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>The public status pages in Fleeto (0.9.0): who may change what, what may be behind a component, and what is recorded.</summary>
[Collection(WebCollection.Name)]
public class StatusPageServiceTests
{
    private static readonly StatusPageInput Input = new("Status of our services", StatusPageLanguage.Dutch, "Europe/Brussels");
    private static readonly StatusTargetView Web = new(StatusTargetKind.Http, "https://www.example.be/", null);

    private readonly WebFixture _fixture;

    public StatusPageServiceTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private StatusPageService Pages => _fixture.Services.GetRequiredService<StatusPageService>();
    [Fact]
    public void The_install_line_verifies_the_script_before_it_runs_it()
    {
        Assert.Null(StatusHostService.InstallLine("status.example.net", []));
        var line = StatusHostService.InstallLine("status.example.net", [new byte[32]])!;
        Assert.DoesNotContain('\n', line);
        Assert.Contains("'-----BEGIN PUBLIC KEY-----' ", line);
        Assert.True(line.IndexOf("&& openssl pkeyutl -verify", StringComparison.Ordinal) < line.IndexOf($"&& sudo bash status-host.sh install --version {StatusProtocol.HostVersion} --fqdn status.example.net", StringComparison.Ordinal));
        Assert.EndsWith($" install --version {StatusProtocol.HostVersion}", StatusHostService.InstallLine(string.Empty, [new byte[32]])!);
    }

    private StatusHostService Host => _fixture.Services.GetRequiredService<StatusHostService>();
    private SettingsStore Settings => _fixture.Services.GetRequiredService<SettingsStore>();
    private DateTime Now => _fixture.Database.Time.GetUtcNow().UtcDateTime;

    private static Caller WithClient(Guid clientId, params string[] roles) => WebFixtureBase.CallerWith(new RestrictedClientScope([clientId]), roles);

    private async Task<(Client Client, Site Site, Guid PageId)> PageAsync()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var created = await Pages.CreateAsync(WebFixtureBase.Technician(), client.Id, Input);
        Assert.True(created.Success, created.Problem);
        return (client, site, created.Value);
    }

    private async Task<StatusComponentView> ComponentAsync(Guid pageId, StatusComponentInput input)
    {
        var saved = await Pages.SaveComponentAsync(WebFixtureBase.Technician(), pageId, null, input);
        Assert.True(saved.Success, saved.Problem);
        return (await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Components.Single(c => c.Name == input.Name);
    }

    private static StatusComponentInput Component(string name, params StatusTargetView[] targets) => new(name, ComponentDownRule.AnySource, [], targets);

    [Fact]
    public async Task A_page_is_a_draft_with_a_secret_address_and_there_is_one_per_client()
    {
        var (client, _, pageId) = await PageAsync();

        Assert.False((await Pages.CreateAsync(WebFixtureBase.Technician(), client.Id, Input)).Success);
        var page = (await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!;
        Assert.Null(page.PublishedAt);
        Assert.Equal(client.Code, page.ClientCode);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var before = (await db.StatusPages.AsNoTracking().SingleAsync(p => p.Id == pageId)).Path;
        Assert.True(before.Length > 20);
        Assert.True((await Pages.RenewAddressAsync(WebFixtureBase.Technician(), pageId)).Success);
        var after = (await db.StatusPages.AsNoTracking().SingleAsync(p => p.Id == pageId)).Path;
        Assert.NotEqual(before, after);
        // The audit log says that the address changed, never what it is.
        var entries = await db.AuditEntries.AsNoTracking().Where(a => a.TargetId == pageId.ToString()).ToListAsync();
        Assert.Contains(entries, a => a.Action == AuditActions.StatusPageAddressRenewed);
        Assert.DoesNotContain(entries, a => a.DetailsJson?.Contains(after) == true || a.DetailsJson?.Contains(before) == true);
    }

    [Fact]
    public async Task A_page_needs_the_whole_client_and_the_general_page_every_client()
    {
        var (client, site, pageId) = await PageAsync();
        var (other, _, _) = await PageAsync();
        var part = WebFixtureBase.CallerWith(new AccessScope(false, false, [client.Id], [], [], [site.Id], []), FleetoRoles.Technician);

        foreach (var caller in new[] { WithClient(other.Id, FleetoRoles.Technician), part })
        {
            Assert.Null(await Pages.GetAsync(caller, pageId));
            Assert.Null(await Pages.PreviewAsync(caller, pageId));
            Assert.DoesNotContain(await Pages.ListAsync(caller), p => p.Id == pageId);
            Assert.Empty(await Pages.ListSourcesAsync(caller, pageId, null));
            Assert.False((await Pages.SaveComponentAsync(caller, pageId, null, Component("Web", Web))).Success);
            Assert.False((await Pages.DeleteAsync(caller, pageId)).Success);
            Assert.False((await Pages.CreateAsync(caller, null, Input)).Success);
        }

        Assert.NotNull(await Pages.GetAsync(WithClient(client.Id, FleetoRoles.ReadOnly), pageId));
        Assert.False((await Pages.UpdateAsync(WithClient(client.Id, FleetoRoles.ReadOnly), pageId, Input)).Success);
        Assert.DoesNotContain(await Pages.ListWithoutPageAsync(WithClient(other.Id, FleetoRoles.Technician)), c => c.ClientId is null);
    }

    [Fact]
    public async Task Only_managed_endpoints_of_the_client_can_be_behind_a_component()
    {
        var (_, site, pageId) = await PageAsync();
        var (_, elsewhere, _) = await PageAsync();
        var managed = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-MAIL");
        var agentOnly = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.AgentOnly, "SRV-OLD");
        var foreign = await _fixture.Database.CreateEndpointAsync(elsewhere, EndpointTier.Managed, "SRV-OTHER");

        Assert.Equal(["SRV-MAIL"], (await Pages.ListSourcesAsync(WebFixtureBase.Technician(), pageId, null)).Select(o => o.Hostname));
        foreach (var endpoint in new[] { agentOnly, foreign })
        {
            Assert.False((await Pages.SaveComponentAsync(WebFixtureBase.Technician(), pageId, null,
                new StatusComponentInput("Mail", ComponentDownRule.AnySource, [new StatusSourceInput(endpoint.Id, null)], []))).Success);
        }

        // A check that never reported on the endpoint is refused too.
        Assert.False((await Pages.SaveComponentAsync(WebFixtureBase.Technician(), pageId, null,
            new StatusComponentInput("Mail", ComponentDownRule.AnySource, [new StatusSourceInput(managed.Id, Guid.NewGuid())], []))).Success);

        var component = await ComponentAsync(pageId, new StatusComponentInput("Mail", ComponentDownRule.AnySource, [new StatusSourceInput(managed.Id, null)], [Web]));
        Assert.Equal("SRV-MAIL", Assert.Single(component.Endpoints).Hostname);
        Assert.Contains("\"Mail\"", await Pages.DescribeUseAsync(WebFixtureBase.Technician(), [managed.Id]));

        // Back to agent-only takes the endpoint out from behind the component, in the same step.
        Assert.True((await _fixture.Services.GetRequiredService<EndpointService>().SetTierAsync(WebFixtureBase.Technician(), [managed.Id], EndpointTier.AgentOnly)).Success);
        Assert.Empty((await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Components.Single().Endpoints);
        Assert.Null(await Pages.DescribeUseAsync(WebFixtureBase.Technician(), [managed.Id]));
    }

    [Fact]
    public async Task A_layout_is_saved_shown_and_never_overwrites_the_work_of_somebody_else()
    {
        var (client, _, pageId) = await PageAsync();
        var mail = await ComponentAsync(pageId, Component("Mail", Web));
        var shop = await ComponentAsync(pageId, Component("Shop", Web));
        var layout = new PageLayout { Sections = [new PageSection { Title = "Important", Columns = 2, Tiles = [new PageTile { Name = "Sales", Components = [shop.Id, mail.Id] }] }] };

        Assert.False((await Pages.SaveLayoutAsync(WithClient(client.Id, FleetoRoles.ReadOnly), pageId, layout, null)).Success);
        Assert.False((await Pages.SaveLayoutAsync(WithClient(Guid.NewGuid(), FleetoRoles.Technician), pageId, layout, null)).Success);
        Assert.Null(await Pages.GetLayoutAsync(WithClient(Guid.NewGuid(), FleetoRoles.Technician), pageId));
        Assert.False((await Pages.SaveLayoutAsync(WebFixtureBase.Technician(), pageId, new PageLayout { Sections = [new PageSection { Columns = 9 }] }, null)).Success);
        var saved = await Pages.SaveLayoutAsync(WebFixtureBase.Technician(), pageId, layout, null);
        Assert.True(saved.Success, saved.Problem);

        var edit = (await Pages.GetLayoutAsync(WebFixtureBase.Technician(), pageId))!;
        Assert.Equal("Sales", Assert.Single(edit.Stored!.Sections[0].Tiles).Name);
        // A status host that does not know layouts shows the same order.
        Assert.Equal(["Shop", "Mail"], edit.Components.Select(c => c.Name));
        Assert.False((await Pages.OrderComponentsAsync(WebFixtureBase.Technician(), pageId, [mail.Id, shop.Id])).Success);

        // Somebody who started from the page without a layout.
        Assert.False((await Pages.SaveLayoutAsync(WebFixtureBase.Technician(), pageId, null, null)).Success);
        Assert.True((await Pages.SaveLayoutAsync(WebFixtureBase.Technician(), pageId, null, edit.Stored)).Success);
        Assert.Null((await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Layout);
    }

    [Fact]
    public async Task Several_endpoints_are_added_at_once_or_not_at_all()
    {
        var (_, site, pageId) = await PageAsync();
        var (_, elsewhere, _) = await PageAsync();
        var first = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "VM-01");
        var second = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "VM-02");
        var agentOnly = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.AgentOnly, "VM-03");
        var foreign = await _fixture.Database.CreateEndpointAsync(elsewhere, EndpointTier.Managed, "VM-04");
        var web = await ComponentAsync(pageId, Component("Web", Web));
        var layout = new PageLayout { Sections = [new PageSection { Title = "Servers" }, new PageSection { Title = "Web", Tiles = [new PageTile { Components = [web.Id] }] }] };
        Assert.True((await Pages.SaveLayoutAsync(WebFixtureBase.Technician(), pageId, layout, null)).Success);

        foreach (var wrong in new StatusEndpointInput[][]
        {
            [], [new(first.Id, "VM 1"), new(agentOnly.Id, "VM 3")], [new(first.Id, "VM 1"), new(foreign.Id, "VM 4")], [new(first.Id, "VM"), new(second.Id, "vm")],
            [new(first.Id, "Web")], [new(first.Id, " ")], [new(first.Id, "VM 1"), new(first.Id, "VM 2")]
        })
        {
            Assert.False((await Pages.AddEndpointsAsync(WebFixtureBase.Technician(), pageId, wrong, 0)).Success);
        }

        Assert.Single((await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Components);
        var added = await Pages.AddEndpointsAsync(WebFixtureBase.Technician(), pageId, [new(first.Id, "VM 1"), new(second.Id, "VM 2")], 0);
        Assert.True(added.Success, added.Problem);
        var page = (await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!;
        Assert.Equal(["VM 1", "VM 2", "Web"], page.Components.Select(c => c.Name));
        Assert.Equal("VM-01", Assert.Single(page.Components[0].Endpoints).Hostname);
        Assert.Equal(2, page.Layout!.Sections[0].Tiles.Count);
    }

    [Theory]
    [InlineData(StatusTargetKind.Http, "http://127.0.0.1/", null)]
    [InlineData(StatusTargetKind.Http, "https://[::1]/", null)]
    [InlineData(StatusTargetKind.Http, "file:///etc/passwd", null)]
    [InlineData(StatusTargetKind.Http, "www.example.be", null)]
    [InlineData(StatusTargetKind.Tcp, "10.0.0.5", 443)]
    [InlineData(StatusTargetKind.Tcp, "mail.example.be", null)]
    [InlineData(StatusTargetKind.Ping, "169.254.169.254", null)]
    [InlineData(StatusTargetKind.Ping, "localhost", null)]
    public void An_address_that_is_not_public_is_refused(StatusTargetKind kind, string address, int? port) =>
        Assert.NotNull(StatusPageService.TargetProblem(new StatusTargetView(kind, address, port)));

    [Fact]
    public async Task Changing_a_component_keeps_the_address_that_stays_and_what_was_measured_on_it()
    {
        var (_, _, pageId) = await PageAsync();
        var component = await ComponentAsync(pageId, Component("Web shop", Web, new StatusTargetView(StatusTargetKind.Ping, "shop.example.be", null)));
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var id = await db.StatusTargets.Where(t => t.StatusComponentId == component.Id && t.Kind == StatusTargetKind.Http).Select(t => t.Id).SingleAsync();

        Assert.True((await Pages.SaveComponentAsync(WebFixtureBase.Technician(), pageId, component.Id,
            Component("Shop", Web, new StatusTargetView(StatusTargetKind.Tcp, "shop.example.be", 443)))).Success);

        var targets = await db.StatusTargets.AsNoTracking().Where(t => t.StatusComponentId == component.Id).ToListAsync();
        Assert.Equal(2, targets.Count);
        Assert.Contains(targets, t => t.Id == id);
        Assert.DoesNotContain(targets, t => t.Kind == StatusTargetKind.Ping);
        Assert.False((await Pages.SaveComponentAsync(WebFixtureBase.Technician(), pageId, component.Id, Component("Shop"))).Success);
        Assert.False((await Pages.SaveComponentAsync(WebFixtureBase.Technician(), pageId, component.Id, Component("two\nlines", Web))).Success);
    }

    [Fact]
    public async Task Maintenance_is_never_planned_or_extended_in_the_past()
    {
        var (_, _, pageId) = await PageAsync();
        await ComponentAsync(pageId, Component("Web", Web));
        StatusMaintenanceInput At(DateTime from, DateTime to) => new("Server move", "We move a server.", null, from, to);

        Assert.False((await Pages.PlanMaintenanceAsync(WebFixtureBase.Technician(), pageId, At(Now.AddHours(-3), Now.AddHours(1)))).Success);
        Assert.False((await Pages.PlanMaintenanceAsync(WebFixtureBase.Technician(), pageId, At(Now.AddHours(1), Now.AddHours(1)))).Success);
        Assert.False((await Pages.PlanMaintenanceAsync(WebFixtureBase.Technician(), pageId, At(Now.AddHours(1), Now.AddDays(9)))).Success);
        Assert.True((await Pages.PlanMaintenanceAsync(WebFixtureBase.Technician(), pageId, At(Now.AddHours(1), Now.AddHours(2)))).Success);

        var planned = (await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Events.Single();
        Assert.Equal("We move a server.", Assert.Single(planned.Texts).Text);
        Assert.False((await Pages.ChangeMaintenanceEndAsync(WebFixtureBase.Technician(), pageId, planned.Id, Now.AddHours(-1))).Success);
        Assert.True((await Pages.ChangeMaintenanceEndAsync(WebFixtureBase.Technician(), pageId, planned.Id, Now.AddHours(3))).Success);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            // It is over: nothing can make it longer afterwards.
            await db.StatusEvents.Where(e => e.Id == planned.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.StartsAt, Now.AddHours(-2)).SetProperty(e => e.EndsAt, Now.AddHours(-1)));
        }

        Assert.False((await Pages.ChangeMaintenanceEndAsync(WebFixtureBase.Technician(), pageId, planned.Id, Now.AddHours(3))).Success);
        Assert.False((await Pages.EndMaintenanceAsync(WebFixtureBase.Technician(), pageId, planned.Id)).Success);

        Assert.True((await Pages.PlanMaintenanceAsync(WebFixtureBase.Technician(), pageId, At(Now.AddHours(1), Now.AddHours(2)))).Success);
        var next = (await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Events.Single(e => e.Id != planned.Id);
        Assert.True((await Pages.EndMaintenanceAsync(WebFixtureBase.Technician(), pageId, next.Id)).Success);
        Assert.DoesNotContain((await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Events, e => e.Id == next.Id);
    }

    [Fact]
    public async Task Only_who_may_correct_marks_a_closed_incident_and_the_comment_is_audited()
    {
        var (client, _, pageId) = await PageAsync();
        var component = await ComponentAsync(pageId, Component("Web", Web));
        var automatic = new StatusEvent
        {
            Id = Guid.NewGuid(), StatusPageId = pageId, ClientId = client.Id, StatusComponentId = component.Id, Kind = StatusEventKind.Incident, Title = "Web",
            StartsAt = Now.AddHours(-2), CreatedAt = Now.AddHours(-2)
        };
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.StatusEvents.Add(automatic);
            await db.SaveChangesAsync();
        }

        Assert.False((await Pages.EndIncidentAsync(WebFixtureBase.Technician(), pageId, automatic.Id)).Success);
        Assert.False((await Pages.CorrectAsync(WebFixtureBase.Admin(), pageId, automatic.Id, "Still open")).Success);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.StatusEvents.Where(e => e.Id == automatic.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.EndsAt, Now.AddHours(-1)));
        }

        Assert.False((await Pages.CorrectAsync(WebFixtureBase.Technician(), pageId, automatic.Id, "The probe was wrong")).Success);
        Assert.False((await Pages.CorrectAsync(WebFixtureBase.Admin(), pageId, automatic.Id, " ")).Success);
        Assert.True((await Pages.CorrectAsync(WebFixtureBase.Admin(), pageId, automatic.Id, "The probe was wrong")).Success);
        Assert.True((await Pages.GetAsync(WebFixtureBase.Admin(), pageId))!.Events.Single().CorrectedByUser);
        Assert.DoesNotContain("The probe was wrong", (await Pages.PreviewAsync(WebFixtureBase.Admin(), pageId))!.Value.Page.Html);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var entry = await db.AuditEntries.SingleAsync(a => a.Action == AuditActions.StatusIncidentCorrected && a.TargetId == pageId.ToString());
            Assert.Contains("The probe was wrong", entry.DetailsJson);
        }

        Assert.True((await Pages.CorrectAsync(WebFixtureBase.Admin(), pageId, automatic.Id, null)).Success);
        Assert.Null((await Pages.GetAsync(WebFixtureBase.Admin(), pageId))!.Events.Single().CorrectedAt);
    }

    [Fact]
    public async Task A_text_of_a_user_is_public_as_plain_text_and_never_as_markup()
    {
        var (_, site, pageId) = await PageAsync();
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-SECRET-01");
        await ComponentAsync(pageId, new StatusComponentInput("Mail", ComponentDownRule.AnySource, [new StatusSourceInput(endpoint.Id, null)], []));

        Assert.True((await Pages.WriteIncidentAsync(WebFixtureBase.Technician(), pageId, "Slow <b>mail</b>", "<script>alert(1)</script> We look into it.", null)).Success);

        var html = (await Pages.PreviewAsync(WebFixtureBase.Technician(), pageId))!.Value.Page.Html;
        Assert.Contains("We look into it.", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<b>", html);
        Assert.DoesNotContain("SRV-SECRET-01", html);

        var incident = (await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Events.Single();
        Assert.True((await Pages.AddTextAsync(WebFixtureBase.Technician(), pageId, incident.Id, "Solved.")).Success);
        Assert.True((await Pages.EndIncidentAsync(WebFixtureBase.Technician(), pageId, incident.Id)).Success);
        Assert.Equal(2, (await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.Events.Single().Texts.Count);
    }

    [Fact]
    public async Task Publishing_needs_a_status_host_and_a_component()
    {
        var (_, _, pageId) = await PageAsync();
        Assert.False((await Host.SaveHostAsync(WebFixtureBase.Technician(), "status.example.net", "uptime.example.be")).Success);
        Assert.False((await Host.SaveHostAsync(WebFixtureBase.Admin(), "https://status.example.net", "uptime.example.be")).Success);
        Assert.False((await Host.SaveHostAsync(WebFixtureBase.Admin(), "same.example.net", "same.example.net")).Success);
        Assert.False((await Host.SaveHostAsync(WebFixtureBase.Admin(), "x.example.net; rm -rf /", "uptime.example.be")).Success);
        Assert.True((await Host.SaveHostAsync(WebFixtureBase.Admin(), " Status.Example.net ", "uptime.example.be")).Success);
        try
        {
            Assert.False((await Pages.PublishAsync(WebFixtureBase.Technician(), pageId)).Success);
            await ComponentAsync(pageId, Component("Web", Web));
            Assert.True((await Pages.PublishAsync(WebFixtureBase.Technician(), pageId)).Success);

            var page = (await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!;
            Assert.NotNull(page.PublishedAt);
            Assert.StartsWith("https://uptime.example.be/", page.Address);
            Assert.Equal("status.example.net", (await Host.GetAsync(WebFixtureBase.Admin())).Settings.Fqdn);

            Assert.True((await Pages.UnpublishAsync(WebFixtureBase.Technician(), pageId)).Success);
            Assert.Null((await Pages.GetAsync(WebFixtureBase.Technician(), pageId))!.PublishedAt);
        }
        finally
        {
            Assert.True((await Host.SaveHostAsync(WebFixtureBase.Admin(), "", "")).Success);
            Assert.False((await Host.RenewKeyAsync(WebFixtureBase.Technician())).Success);
            var settings = _fixture.Services.GetRequiredService<SettingsStore>();
            Assert.Equal("status.example.net", (await settings.GetAsync<LeftStatusHost>(SettingKeys.StatusHostLeftFor("status.example.net")))!.Fqdn);
            await settings.SetStringAsync(SettingKeys.StatusHostLeftFor("status.example.net"), "", false, null);
        }

        Assert.False((await Pages.PublishAsync(WebFixtureBase.Technician(), pageId)).Success);
    }

    [Fact]
    public async Task Every_status_host_that_is_left_is_remembered_until_it_is_chosen_again()
    {
        var settings = _fixture.Services.GetRequiredService<SettingsStore>();
        async Task<List<string>> LeftAsync()
        {
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            return [.. (await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(SettingKeys.StatusHostLeft) && s.Value != "").Select(s => s.Value).ToListAsync())
                .Select(v => v.Contains("one.example.net") ? "one" : v.Contains("two.example.net") ? "two" : v).Order()];
        }

        Task<ServiceResult> SaveAsync(string fqdn) => Host.SaveHostAsync(WebFixtureBase.Admin(), fqdn, fqdn.Length == 0 ? "" : "uptime.example.be");
        try
        {
            Assert.True((await SaveAsync("one.example.net")).Success);
            Assert.True((await SaveAsync("two.example.net")).Success);
            Assert.True((await SaveAsync("")).Success);
            Assert.Equal(["one", "two"], await LeftAsync());

            // Back on the first: its pages stay. One that 0.9.0 remembered is forgotten in the same way.
            await settings.SetStringAsync(SettingKeys.StatusHostLeft, "one.example.net", false, null);
            Assert.True((await SaveAsync("one.example.net")).Success);
            Assert.Equal(["two"], await LeftAsync());
        }
        finally
        {
            await SaveAsync("");
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            await db.Settings.Where(s => s.Key.StartsWith(SettingKeys.StatusHostLeft)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task The_logo_is_packed_again_and_the_look_takes_one_color()
    {
        Assert.False((await Host.SaveLookAsync(WebFixtureBase.Admin(), "Example IT", "red;}body{display:none", null, false)).Success);
        Assert.False((await Host.SaveLookAsync(WebFixtureBase.Admin(), "Example IT", "#0f766e", "<svg onload=alert(1)>"u8.ToArray(), false)).Success);
        var logo = Png(40, 20, ("tEXt", "Author\0Somebody private"u8.ToArray()));
        Assert.True((await Host.SaveLookAsync(WebFixtureBase.Admin(), "Example IT", "#0F766E", logo, false)).Success);

        var look = (await Settings.GetAsync<StatusPageLook>(SettingKeys.StatusPageLook))!;
        Assert.Equal("#0f766e", look.Accent);
        Assert.DoesNotContain("private", Encoding.Latin1.GetString(Convert.FromBase64String(look.Logo!)));
        Assert.True((await Host.SaveLookAsync(WebFixtureBase.Admin(), "Example IT", "#0f766e", null, false)).Success);
        Assert.NotNull((await Settings.GetAsync<StatusPageLook>(SettingKeys.StatusPageLook))!.Logo);
        Assert.True((await Host.SaveLookAsync(WebFixtureBase.Admin(), "Example IT", "#0f766e", null, true)).Success);
        Assert.Null((await Settings.GetAsync<StatusPageLook>(SettingKeys.StatusPageLook))!.Logo);
    }

    [Fact]
    public void A_logo_outside_the_limits_or_with_something_hidden_is_refused()
    {
        Assert.NotNull(LogoImage.Encode(Png(400, 160)));
        Assert.Null(LogoImage.Encode(Png(401, 10)));
        Assert.Null(LogoImage.Encode(Png(10, 10)[..^20]));
        var broken = Png(10, 10);
        broken[^20] ^= 0xFF;
        Assert.Null(LogoImage.Encode(broken));
        // Data that unpacks to far more than the image is refused without reading it.
        Assert.Null(LogoImage.Encode(Png(10, 10, rows: 50_000)));
        // Encoding is stable: what comes out goes in again.
        var once = LogoImage.Encode(Png(40, 20))!;
        Assert.Equal(once, LogoImage.Encode(once));
        // What follows the end of the image is dropped.
        Assert.Equal(once, LogoImage.Encode([.. Png(40, 20), .. "hidden"u8]));
    }

    private static byte[] Png(int width, int height, (string Type, byte[] Data)? extra = null, int? rows = null)
    {
        using var packed = new MemoryStream();
        using (var pack = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + (width * 4)];
            Array.Fill(row, (byte)0x7F, 1, width * 4);
            for (var i = 0; i < (rows ?? height); i++)
            {
                pack.Write(row);
            }
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 6);
        List<byte> file = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        void Add(string type, byte[] data)
        {
            var number = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            file.AddRange(number);
            byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
            file.AddRange(body);
            BinaryPrimitives.WriteUInt32BigEndian(number, Crc(body));
            file.AddRange(number);
        }

        Add("IHDR", header);
        if (extra is { } more)
        {
            Add(more.Type, more.Data);
        }

        Add("IDAT", packed.ToArray());
        Add("IEND", []);
        return [.. file];
    }

    private static uint Crc(byte[] data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
