using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Notifications;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Endpoints that wait for approval in the workers (0.9.0): every endpoint that starts waiting is announced once, in one message per
/// channel that chose it and routes its client, never to a channel that did not choose it.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class EndpointApprovalLoopTests
{
    private readonly WorkersFixture _fixture;

    public EndpointApprovalLoopTests(WorkersFixture fixture) => _fixture = fixture;

    private EndpointApprovalLoop Loop() => new(_fixture.Db.DbFactory, new EndpointApprovalService(_fixture.Db.DbFactory, _fixture.Db.Bus, _fixture.Db.Time),
        _fixture.Clock(), _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<EndpointApprovalLoop>.Instance);

    [Fact]
    public async Task Waiting_endpoints_are_announced_once_to_the_channels_that_chose_it()
    {
        var first = await _fixture.Db.CreateClientAsync();
        var second = await _fixture.Db.CreateClientAsync();
        var firstSite = await _fixture.Db.CreateSiteAsync(first.Id);
        var secondSite = await _fixture.Db.CreateSiteAsync(second.Id);
        var a = await _fixture.Db.CreateEndpointAsync(firstSite, EndpointTier.AgentOnly, "WS-WAIT-A");
        var b = await _fixture.Db.CreateEndpointAsync(secondSite, EndpointTier.AgentOnly, "WS-WAIT-B");
        var approved = await _fixture.Db.CreateEndpointAsync(firstSite, EndpointTier.AgentOnly, "WS-APPROVED");

        var all = $"all-{Guid.NewGuid():N}@test.example";
        var onlyFirst = $"first-{Guid.NewGuid():N}@test.example";
        var notChosen = $"none-{Guid.NewGuid():N}@test.example";
        var now = _fixture.Now;
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == a.Id || e.Id == b.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.ApprovalState, EndpointApprovalState.Pending));
            var routed = new NotificationChannel
            {
                Id = Guid.NewGuid(), Name = "Approvals first", Recipients = onlyFirst, AllClients = false, PendingApprovals = true, CreatedAt = now, UpdatedAt = now
            };
            routed.Clients.Add(new NotificationChannelClient { NotificationChannelId = routed.Id, ClientId = first.Id });
            db.NotificationChannels.AddRange(
                new NotificationChannel { Id = Guid.NewGuid(), Name = "Approvals all", Recipients = all, PendingApprovals = true, CreatedAt = now, UpdatedAt = now },
                new NotificationChannel { Id = Guid.NewGuid(), Name = "Alerts only", Recipients = notChosen, CreatedAt = now, UpdatedAt = now },
                routed);
            await db.SaveChangesAsync();
        }

        Assert.True(await Loop().NotifyAsync(CancellationToken.None) >= 2);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var toAll = await db.OutboxEmails.AsNoTracking().SingleAsync(e => e.ToAddress == all);
            Assert.Equal(WebhookPayloads.PendingApprovalsEventName, toAll.Category);
            Assert.Contains("WS-WAIT-A", toAll.TextBody);
            Assert.Contains("WS-WAIT-B", toAll.TextBody);
            Assert.DoesNotContain("WS-APPROVED", toAll.TextBody);
            var toFirst = await db.OutboxEmails.AsNoTracking().SingleAsync(e => e.ToAddress == onlyFirst);
            Assert.Contains("WS-WAIT-A", toFirst.TextBody);
            Assert.DoesNotContain("WS-WAIT-B", toFirst.TextBody);
            Assert.False(await db.OutboxEmails.AnyAsync(e => e.ToAddress == notChosen));
            Assert.All(await db.Endpoints.AsNoTracking().Where(e => e.Id == a.Id || e.Id == b.Id).ToListAsync(), e => Assert.NotNull(e.ApprovalNotifiedAt));
            Assert.Null(await db.Endpoints.Where(e => e.Id == approved.Id).Select(e => e.ApprovalNotifiedAt).SingleAsync());
        }

        // Announced once: a second pass sends nothing more.
        await Loop().NotifyAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(1, await db.OutboxEmails.CountAsync(e => e.ToAddress == all));
        }
    }
}
