using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Guarantees notes (managed endpoints only, author edits, admin deletes, another client's notes unreachable, body never in
/// the audit log, markdown rendered without script or unsafe links) and alert holds (bounds, left out of open counts and
/// lists, ended early).
/// </summary>
[Collection(WebCollection.Name)]
public sealed class NoteAndHoldTests
{
    private readonly WebFixture _fixture;

    public NoteAndHoldTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private NoteService Notes => _fixture.Services.GetRequiredService<NoteService>();
    private AlertService Alerts => _fixture.Services.GetRequiredService<AlertService>();
    private DateTime Now => _fixture.Database.Time.GetUtcNow().UtcDateTime;

    private async Task<(Client Client, Endpoint Endpoint)> EndpointAsync(EndpointTier tier = EndpointTier.Managed)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        return (client, await _fixture.Database.CreateEndpointAsync(site, tier, "WS-NOTES"));
    }

    [Fact]
    public async Task Notes_are_listed_newest_first_edited_by_their_author_and_deleted_by_an_admin()
    {
        var (_, endpoint) = await EndpointAsync();
        var author = WebFixture.Technician();
        var colleague = WebFixture.Technician();
        var admin = WebFixture.Admin();
        const string secret = "Local admin password is in the vault, ticket 4711";

        var first = await Notes.CreateAsync(author, endpoint.Id, "Replaced the disk.");
        _fixture.Database.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await Notes.CreateAsync(author, endpoint.Id, secret);
        Assert.True(first.Success && second.Success);
        Assert.False((await Notes.CreateAsync(author, endpoint.Id, "   ")).Success);
        Assert.False((await Notes.CreateAsync(author, endpoint.Id, new string('x', Note.MaxBodyLength + 1))).Success);

        var page = await Notes.ListAsync(WebFixture.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly), endpoint.Id);
        Assert.Equal([second.Value, first.Value], page!.Items.Select(n => n.Id).ToArray());

        Assert.False((await Notes.UpdateAsync(colleague, first.Value, "Changed by someone else")).Success);
        Assert.False((await Notes.UpdateAsync(admin, first.Value, "Changed by an admin")).Success);
        Assert.True((await Notes.UpdateAsync(author, first.Value, "Replaced the disk and the fan.")).Success);
        var edited = (await Notes.ListAsync(author, endpoint.Id))!.Items.Single(n => n.Id == first.Value);
        Assert.Equal("Replaced the disk and the fan.", edited.Body);
        Assert.NotNull(edited.EditedAt);

        Assert.False((await Notes.DeleteAsync(author, second.Value)).Success);
        Assert.True((await Notes.DeleteAsync(admin, second.Value)).Success);
        Assert.Single((await Notes.ListAsync(author, endpoint.Id))!.Items);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var id = endpoint.Id.ToString();
        var audit = await db.AuditEntries.AsNoTracking().Where(a => a.TargetId == id && a.Action.StartsWith("note.")).ToListAsync();
        Assert.Equal(4, audit.Count);
        Assert.All(audit, a => Assert.DoesNotContain("vault", a.DetailsJson));
        Assert.All(audit, a => Assert.DoesNotContain("disk", a.DetailsJson));
    }

    [Fact]
    public async Task Notes_are_refused_on_agent_only_endpoints_and_for_another_client()
    {
        var (_, agentOnly) = await EndpointAsync(EndpointTier.AgentOnly);
        var (clientA, _) = await EndpointAsync();
        var (_, endpointB) = await EndpointAsync();
        var admin = WebFixture.Admin();

        Assert.False((await Notes.CreateAsync(admin, agentOnly.Id, "Not allowed")).Success);
        Assert.False((await Notes.ListAsync(admin, agentOnly.Id))!.Managed);

        var noteB = await Notes.CreateAsync(admin, endpointB.Id, "Client B only");
        var restricted = WebFixture.CallerWith(new RestrictedClientScope([clientA.Id]), FleetoRoles.Admin);
        Assert.Null(await Notes.ListAsync(restricted, endpointB.Id));
        Assert.False((await Notes.CreateAsync(restricted, endpointB.Id, "Injected")).Success);
        Assert.False((await Notes.DeleteAsync(restricted, noteB.Value)).Success);

        // Switched back to agent-only: kept, but not shown or changeable.
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpointB.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Tier, EndpointTier.AgentOnly));
        }

        Assert.Empty((await Notes.ListAsync(admin, endpointB.Id))!.Items);
        Assert.False((await Notes.DeleteAsync(admin, noteB.Value)).Success);
        await using var check = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(1, await check.Notes.CountAsync(n => n.EndpointId == endpointB.Id));
    }

    [Theory]
    [InlineData("<script>alert(1)</script>", "<script")]
    [InlineData("<img src=x onerror=alert(1)>", "<img")]
    [InlineData("[click](javascript:alert(1))", "href=\"javascript")]
    [InlineData("[click](JaVaScRiPt:alert(1))", "href=")]
    [InlineData("[click](data:text/html;base64,PHNjcmlwdD4=)", "href=")]
    [InlineData("![pixel](https://tracker.example/p.png)", "<img")]
    [InlineData("<javascript:alert(1)>", "href=")]
    [InlineData("[ref][1]\n\n[1]: javascript:alert(1)", "href=")]
    [InlineData("[relative](/settings/users)", "href=")]
    public void Markdown_never_renders_script_images_or_unsafe_links(string markdown, string forbidden)
    {
        var html = NoteMarkdown.ToHtml(markdown).Value;
        Assert.DoesNotContain(forbidden, html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Markdown_keeps_safe_links_with_rel_attributes_and_formatting()
    {
        var html = NoteMarkdown.ToHtml("**Ticket** [SD-12](https://servicedesk.example/tickets/12) and https://example.com").Value;
        Assert.Contains("<strong>Ticket</strong>", html);
        Assert.Contains("href=\"https://servicedesk.example/tickets/12\"", html);
        Assert.Contains("noopener", html);
        Assert.Contains("href=\"https://example.com\"", html);
    }

    [Fact]
    public async Task A_held_alert_is_left_out_of_open_counts_and_lists_until_its_hold_ends()
    {
        var (_, endpoint) = await EndpointAsync();
        var alertId = Guid.NewGuid();
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.Alerts.Add(new Alert
            {
                Id = alertId, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Kind = AlertKind.Offline, Severity = AlertSeverity.Critical,
                Title = "WS-NOTES has been offline", OpenedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var tech = WebFixture.Technician();
        var endpoints = _fixture.Services.GetRequiredService<EndpointService>();
        Assert.Equal(1, (await endpoints.GetAsync(tech, endpoint.Id))!.OpenAlertCount);

        Assert.False((await Alerts.HoldAsync(tech, alertId, Now.AddSeconds(10), "Waiting for parts")).Success);
        Assert.False((await Alerts.HoldAsync(tech, alertId, Now.AddDays(8), "Waiting for parts")).Success);
        Assert.False((await Alerts.HoldAsync(WebFixture.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly), alertId, Now.AddHours(1), "Waiting for parts")).Success);
        Assert.True((await Alerts.HoldAsync(tech, alertId, Now.AddHours(4), "Waiting for parts")).Success);

        var detail = await endpoints.GetAsync(tech, endpoint.Id);
        Assert.Equal(0, detail!.OpenAlertCount);
        Assert.Equal(1, detail.HeldAlertCount);
        Assert.DoesNotContain((await Alerts.ListAsync(tech, new AlertQuery(AlertStateFilter.Open, null, endpoint.ClientId))).Items, a => a.Id == alertId);
        var held = Assert.Single((await Alerts.ListAsync(tech, new AlertQuery(AlertStateFilter.OnHold, null, endpoint.ClientId))).Items);
        Assert.True(held.IsHeld(Now));
        var dashboard = _fixture.Services.GetRequiredService<DashboardService>();
        Assert.DoesNotContain(await dashboard.GetOpenAlertsAsync(tech, null, null, null, false, 50), a => a.Id == alertId);
        Assert.Contains(await dashboard.GetOpenAlertsAsync(tech, null, null, null, true, 50), a => a.Id == alertId);

        // A hold whose time passed counts as ended even before the workers clear it.
        _fixture.Database.Time.Advance(TimeSpan.FromHours(5));
        Assert.Equal(1, (await endpoints.GetAsync(tech, endpoint.Id))!.OpenAlertCount);

        Assert.True((await Alerts.HoldAsync(tech, alertId, Now.AddHours(1), "Waiting for parts")).Success);
        Assert.True((await Alerts.EndHoldAsync(tech, alertId)).Success);
        Assert.False((await Alerts.EndHoldAsync(tech, alertId)).Success);
        Assert.Equal(1, (await endpoints.GetAsync(tech, endpoint.Id))!.OpenAlertCount);

        await using var check = _fixture.Database.DbFactory.CreateSystem();
        var id = alertId.ToString();
        Assert.Equal(2, await check.AuditEntries.CountAsync(a => a.TargetId == id && a.Action == AuditActions.AlertHeld));
        Assert.Equal(1, await check.AuditEntries.CountAsync(a => a.TargetId == id && a.Action == AuditActions.AlertHoldEnded));
    }

    [Fact]
    public async Task Acknowledge_hold_and_resolve_need_a_comment_kept_with_the_alert_and_out_of_the_audit_log()
    {
        var (_, endpoint) = await EndpointAsync();
        var alertId = Guid.NewGuid();
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.Alerts.Add(new Alert
            {
                Id = alertId, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Kind = AlertKind.Offline, Severity = AlertSeverity.Critical,
                Title = "WS-NOTES has been offline", OpenedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var tech = WebFixture.Technician();
        Assert.False((await Alerts.AcknowledgeAsync(tech, alertId, null)).Success);
        Assert.False((await Alerts.AcknowledgeAsync(tech, alertId, "   ")).Success);
        Assert.False((await Alerts.AcknowledgeAsync(tech, alertId, new string('x', AlertActivity.MaxCommentLength + 1))).Success);
        Assert.False((await Alerts.HoldAsync(tech, alertId, Now.AddHours(1), null)).Success);
        Assert.False((await Alerts.ResolveAsync(tech, alertId, "")).Success);

        Assert.True((await Alerts.AcknowledgeAsync(tech, alertId, "  Looking into it, customer contact Jan  ")).Success);
        _fixture.Database.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await Alerts.HoldAsync(tech, alertId, Now.AddHours(2), "Waiting for a replacement switch")).Success);
        _fixture.Database.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await Alerts.EndHoldAsync(tech, alertId)).Success);
        _fixture.Database.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await Alerts.ResolveAsync(tech, alertId, "Switch replaced")).Success);

        var activities = (await Alerts.GetActivitiesAsync(tech, [alertId]))[alertId];
        Assert.Equal([AlertActivityKind.Acknowledged, AlertActivityKind.Held, AlertActivityKind.HoldEnded, AlertActivityKind.Resolved],
            activities.Select(a => a.Kind).ToArray());
        Assert.Equal("Looking into it, customer contact Jan", activities[0].Comment);
        Assert.Equal("Waiting for a replacement switch", activities[1].Comment);
        Assert.NotNull(activities[1].HeldUntil);
        Assert.Equal(string.Empty, activities[2].Comment);
        Assert.All(activities, a => Assert.Equal(tech.Name, a.UserName));

        // Another client sees none of it.
        var other = await _fixture.Database.CreateClientAsync();
        var otherCaller = WebFixture.CallerWith(new RestrictedClientScope([other.Id]), FleetoRoles.Technician);
        Assert.Empty(await Alerts.GetActivitiesAsync(otherCaller, [alertId]));

        // The audit log has the actions with the length of the comment, never its text.
        await using var check = _fixture.Database.DbFactory.CreateSystem();
        var audit = await check.AuditEntries.AsNoTracking().Where(a => a.TargetId == alertId.ToString()).ToListAsync();
        Assert.Equal(4, audit.Count);
        Assert.DoesNotContain(audit, a => a.DetailsJson.Contains("Jan", StringComparison.Ordinal) || a.DetailsJson.Contains("switch", StringComparison.Ordinal));
        Assert.All(audit, a => Assert.Contains("commentLength", a.DetailsJson, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Acknowledging_tells_the_slack_and_teams_channels_who_picked_the_alert_up()
    {
        var (_, endpoint) = await EndpointAsync();
        var alertId = Guid.NewGuid();
        var heldId = Guid.NewGuid();
        var teamsId = Guid.NewGuid();
        var genericId = Guid.NewGuid();
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            // One open alert per kind and endpoint: the held one is of another kind.
            foreach (var (id, kind, held) in new[] { (alertId, AlertKind.Offline, (DateTime?)null), (heldId, AlertKind.AgentStopped, Now.AddHours(1)) })
            {
                db.Alerts.Add(new Alert
                {
                    Id = id, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Kind = kind, Severity = AlertSeverity.Critical,
                    Title = "WS-NOTES has been offline", OpenedAt = Now, UpdatedAt = Now, HeldUntil = held, HeldAt = held is null ? null : Now
                });
            }

            foreach (var (id, format) in new[] { (teamsId, WebhookFormat.Teams), (genericId, WebhookFormat.Generic) })
            {
                db.NotificationChannels.Add(new NotificationChannel
                {
                    Id = id, Name = "Chat " + id.ToString("N")[..6], Type = NotificationChannelType.Webhook, WebhookFormat = format,
                    WebhookHost = "example.com", EncryptedWebhook = "not-used-here", AllClients = false, NotifyOnResolve = false,
                    CreatedAt = Now, UpdatedAt = Now
                });
                db.NotificationChannelClients.Add(new NotificationChannelClient { NotificationChannelId = id, ClientId = endpoint.ClientId });
            }

            await db.SaveChangesAsync();
        }

        var tech = WebFixture.Technician();
        Assert.True((await Alerts.AcknowledgeAsync(tech, alertId, "Calling the customer about the private details")).Success);
        Assert.True((await Alerts.AcknowledgeAsync(tech, heldId, "Seen")).Success);

        await using var check = _fixture.Database.DbFactory.CreateSystem();
        var queued = await check.OutboxWebhooks.AsNoTracking()
            .Where(w => w.NotificationChannelId == teamsId || w.NotificationChannelId == genericId)
            .ToListAsync();
        // One message, to Teams only (a generic webhook never gets it), not for the alert on hold, without the comment.
        var message = Assert.Single(queued);
        Assert.Equal(teamsId, message.NotificationChannelId);
        Assert.Equal("alert.acknowledged", message.Category);
        Assert.Contains($"Acknowledged by {tech.Name}: WS-NOTES has been offline", message.Payload);
        Assert.DoesNotContain("private details", message.Payload);
        Assert.NotNull(message.DigestLine);

        // The Acknowledge link of a later message says who was first.
        var target = await Alerts.GetAcknowledgeTargetAsync(tech, alertId);
        Assert.NotNull(target);
        Assert.Equal(AlertState.Acknowledged, target.Alert.State);
        Assert.Equal(tech.Name, target.AcknowledgedBy);

        var other = await _fixture.Database.CreateClientAsync();
        Assert.Null(await Alerts.GetAcknowledgeTargetAsync(WebFixture.CallerWith(new RestrictedClientScope([other.Id]), FleetoRoles.Technician), alertId));
    }
}
