using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>What happened to an alert, as far as notifications are concerned.</summary>
public enum NotificationEvent
{
    Opened,
    /// <summary>The severity went up (warning to critical).</summary>
    Escalated,
    Resolved,
    /// <summary>The hold on an alert ended while the alert is still unresolved.</summary>
    HoldEnded,
    /// <summary>
    /// A user acknowledged the alert (0.9.0). Sent to Slack and Teams channels only, so the people in a chat see who picked it up;
    /// never by email and never to a generic webhook.
    /// </summary>
    Acknowledged
}

/// <summary>
/// Routing rules (decided 2026-09-15): a notification channel receives an alert when it is enabled, the alert belongs to one
/// of its clients (or the channel takes all clients), the alert's severity is at least the channel's minimum, and, for a
/// resolve, the channel wants resolves. There is no time-based escalation. An acknowledgement (0.9.0) follows the same rules as
/// the opening of the alert.
/// </summary>
public static class NotificationRouting
{
    public static bool Receives(NotificationChannel channel, IReadOnlySet<Guid> channelClientIds, Guid alertClientId, AlertSeverity severity,
        NotificationEvent notificationEvent) =>
        channel.Enabled &&
        (channel.AllClients || channelClientIds.Contains(alertClientId)) &&
        channel.MinimumSeverity <= severity &&
        (notificationEvent != NotificationEvent.Resolved || channel.NotifyOnResolve);

    /// <summary>Event name used in webhook payloads and outbox categories.</summary>
    public static string EventName(NotificationEvent notificationEvent) => notificationEvent switch
    {
        NotificationEvent.Opened => "alert.opened",
        NotificationEvent.Escalated => "alert.escalated",
        NotificationEvent.Resolved => "alert.resolved",
        NotificationEvent.Acknowledged => "alert.acknowledged",
        _ => "alert.hold_ended"
    };
}
