using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.Notifications;

/// <summary>
/// "Acknowledged by …" in Slack and Teams (0.9.0): when several technicians share a chat, the chat shows who picked an alert up.
/// Web calls it while acknowledging, in the same transaction, so the message is queued with the acknowledgement or not at all;
/// the workers deliver it like any webhook. Only Slack and Teams channels that receive the alert under
/// <see cref="NotificationRouting"/> get it; not while the alert is on hold, never by email and never to a generic webhook.
/// The comment of the acknowledgement stays in Fleeto.
/// </summary>
public static class AlertAcknowledgedNotifications
{
    /// <summary>
    /// Adds one <see cref="OutboxWebhook"/> per receiving channel to <paramref name="db"/> (not saved). <paramref name="alert"/> was
    /// loaded through the caller's scope, which is what allows it: the names of its site and client are read without the scope
    /// filters, so a user limited to part of a client still gets the message out. <paramref name="endpoint"/> is the endpoint of the
    /// alert. Returns the number added.
    /// </summary>
    public static async Task<int> AddAsync(FleetoDbContext db, Alert alert, Endpoint endpoint, string acknowledgedBy, DateTime now,
        CancellationToken cancellationToken)
    {
        if (alert.HeldUntil is { } heldUntil && heldUntil > now)
        {
            return 0;
        }

        var channels = await db.NotificationChannels.AsNoTracking()
            .Where(c => c.Enabled && c.Type == NotificationChannelType.Webhook &&
                        (c.WebhookFormat == WebhookFormat.Slack || c.WebhookFormat == WebhookFormat.Teams))
            .Include(c => c.Clients)
            .ToListAsync(cancellationToken);
        var receiving = channels
            .Where(c => NotificationRouting.Receives(c, c.Clients.Select(x => x.ClientId).ToHashSet(), alert.ClientId, alert.Severity,
                NotificationEvent.Acknowledged))
            .ToList();
        if (receiving.Count == 0)
        {
            return 0;
        }

        var place = await db.Sites.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == endpoint.SiteId && s.ClientId == alert.ClientId)
            .Select(s => new { s.Id, s.Name, ClientCode = s.Client!.Code, ClientName = s.Client.Name })
            .SingleOrDefaultAsync(cancellationToken);
        if (place is null)
        {
            return 0;
        }

        var instance = await InstanceQueries.GetInstanceAsync(db, cancellationToken);
        var notification = new AlertNotification(NotificationEvent.Acknowledged, alert.Id, alert.Title, alert.Detail, alert.Severity, alert.OpenedAt,
            null, null, alert.EndpointId, endpoint.Hostname, place.Id, place.Name, alert.ClientId, place.ClientCode, place.ClientName,
            instance.EndpointUrl(alert.EndpointId), AcknowledgedBy: acknowledgedBy, AcknowledgedAt: now);
        var digestLine = NotificationDigest.Serialize(NotificationDigest.Line(notification));
        foreach (var channel in receiving)
        {
            var id = Guid.NewGuid();
            db.OutboxWebhooks.Add(new OutboxWebhook
            {
                Id = id,
                NotificationChannelId = channel.Id,
                Category = NotificationRouting.EventName(NotificationEvent.Acknowledged),
                Payload = WebhookPayloads.Alert(channel.WebhookFormat!.Value, id, instance.Fqdn, notification, now),
                NextAttemptAt = now,
                CreatedAt = now,
                DigestLine = digestLine
            });
        }

        return receiving.Count;
    }
}
