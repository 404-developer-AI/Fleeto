using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Email;
using Fleeto.Infrastructure.Notifications;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Endpoints;

/// <summary>
/// Endpoints that enrolled with a deployment token and wait for approval (0.9.0), every minute: rejects those that waited longer than
/// <see cref="EndpointApprovalRules.AutoRejectAfter"/> (deleted with their certificates, audited with the system as actor), and tells
/// the notification channels that chose it about the endpoints that started waiting since the last pass, one message per channel
/// for the clients it routes. An endpoint counts as told once the pass that saw it commits, whether a channel routes it or not.
/// </summary>
public sealed class EndpointApprovalLoop : WorkerLoop
{
    /// <summary>At most this many newly waiting endpoints are told about per pass; more wait for the next pass.</summary>
    public const int NotifyBatch = 500;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly EndpointApprovalService _approvals;
    private readonly ClockGuard _clock;

    public EndpointApprovalLoop(IFleetoDbContextFactory dbFactory, EndpointApprovalService approvals, ClockGuard clock, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<EndpointApprovalLoop> logger)
        : base("endpoint-approval", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _approvals = approvals;
        _clock = clock;
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override Task<bool> RunOnceAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

    /// <summary>One pass, as the loop runs it.</summary>
    internal async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        // Rejecting deletes the endpoint for good, so not on the word of a clock that suddenly is days later.
        var rejected = (await _clock.CheckAsync(cancellationToken)).Trusted ? await _approvals.RejectExpiredAsync(cancellationToken) : 0;
        if (rejected > 0)
        {
            Logger.LogInformation("Rejected {Count} endpoint(s) that waited for approval longer than {Days} days", rejected,
                EndpointApprovalRules.AutoRejectAfter.TotalDays);
        }

        var told = await NotifyAsync(cancellationToken);
        return told >= NotifyBatch;
    }

    /// <summary>Queues the messages about endpoints that started waiting; returns how many endpoints were handled.</summary>
    public async Task<int> NotifyAsync(CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var waiting = await db.Endpoints
            .FromSql($"""
                SELECT * FROM "Endpoints" WHERE "ApprovalState" = 'Pending' AND "ApprovalNotifiedAt" IS NULL
                ORDER BY "EnrolledAt" LIMIT {NotifyBatch} FOR UPDATE SKIP LOCKED
                """)
            .IgnoreQueryFilters()
            .ToListAsync(cancellationToken);
        if (waiting.Count == 0)
        {
            return 0;
        }

        var clientIds = waiting.Select(e => e.ClientId).Distinct().ToList();
        var siteIds = waiting.Select(e => e.SiteId).Distinct().ToList();
        var clients = await db.Clients.AsNoTracking().Where(c => clientIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => new { c.Code, c.Name }, cancellationToken);
        var sites = await db.Sites.AsNoTracking().Where(s => siteIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);
        var items = waiting.OrderBy(e => e.EnrolledAt)
            .Select(e => (e.ClientId, Item: new PendingApprovalItem(e.Id, e.Hostname, clients.GetValueOrDefault(e.ClientId)?.Code ?? string.Empty,
                clients.GetValueOrDefault(e.ClientId)?.Name ?? string.Empty, sites.GetValueOrDefault(e.SiteId) ?? string.Empty, e.EnrolledAt)))
            .ToList();

        var channels = await db.NotificationChannels.AsNoTracking().Include(c => c.Clients).Where(c => c.Enabled && c.PendingApprovals)
            .ToListAsync(cancellationToken);
        var queued = 0;
        if (channels.Count > 0)
        {
            var instance = await InstanceQueries.GetInstanceAsync(db, cancellationToken);
            foreach (var channel in channels)
            {
                var routed = channel.AllClients ? null : channel.Clients.Select(c => c.ClientId).ToHashSet();
                var listed = items.Where(i => routed is null || routed.Contains(i.ClientId)).Select(i => i.Item).ToList();
                if (listed.Count == 0)
                {
                    continue;
                }

                var notice = new PendingApprovalNotice(listed);
                if (channel is { Type: NotificationChannelType.Webhook, WebhookFormat: { } format })
                {
                    var id = Guid.NewGuid();
                    db.OutboxWebhooks.Add(new OutboxWebhook
                    {
                        Id = id,
                        NotificationChannelId = channel.Id,
                        Category = WebhookPayloads.PendingApprovalsEventName,
                        Payload = WebhookPayloads.PendingApprovals(format, id, instance.Fqdn, notice, instance.ApprovalsUrl, now),
                        NextAttemptAt = now,
                        CreatedAt = now
                    });
                    queued++;
                    continue;
                }

                if (channel.Type != NotificationChannelType.Email)
                {
                    continue;
                }

                var content = EmailTemplates.PendingApprovals(instance.Fqdn, notice, instance.ApprovalsUrl);
                foreach (var recipient in EmailAddresses.Split(channel.Recipients).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    db.OutboxEmails.Add(OutboxEmails.Create(recipient, content, WebhookPayloads.PendingApprovalsEventName, now));
                    queued++;
                }
            }
        }

        foreach (var endpoint in waiting)
        {
            endpoint.ApprovalNotifiedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (queued > 0)
        {
            Logger.LogInformation("Queued {Messages} message(s) about {Endpoints} endpoint(s) that wait for approval", queued, waiting.Count);
        }

        return waiting.Count;
    }
}
