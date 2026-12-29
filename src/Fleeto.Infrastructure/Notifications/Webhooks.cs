using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Security;

namespace Fleeto.Infrastructure.Notifications;

/// <summary>Where a webhook channel posts to. Stored encrypted: Slack and Teams URLs are secrets themselves.</summary>
public sealed record WebhookTarget(string Url, string? SigningSecret);

/// <summary>
/// Webhook channel rules shared by web (validation, storage) and workers (delivery): URL validation, encryption bound to the
/// channel, and the request signature.
/// <para>
/// Signature (generic format): header <c>X-Fleeto-Signature: t=&lt;unix seconds&gt;,v1=&lt;hex&gt;</c>, where the hex value is
/// HMAC-SHA256 over <c>"&lt;t&gt;.&lt;body&gt;"</c> (UTF-8) with the signing secret (UTF-8, including its <c>whsec_</c> prefix)
/// as key. Receivers compare in constant time and refuse a timestamp older than five minutes.
/// </para>
/// </summary>
public static class WebhookTargets
{
    public const int MaxUrlLength = 2000;

    /// <summary>Delivery attempts before the workers give up on a webhook.</summary>
    public const int MaxDeliveryAttempts = 10;

    public const string SignatureHeader = "X-Fleeto-Signature";
    public const string EventHeader = "X-Fleeto-Event";
    public const string DeliveryHeader = "X-Fleeto-Delivery";
    private const string SecretPrefix = "whsec_";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Checks an admin-entered URL: absolute https, no user name or password in it, and not aimed at the instance's own
    /// network by name or address. Host names are checked again on every delivery against the address they resolve to.
    /// Returns the problem (cause and next step), or null with the parsed URL.
    /// </summary>
    public static string? ValidateUrl(string? text, out Uri? uri)
    {
        uri = null;
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return "Enter the webhook URL.";
        }

        if (value.Length > MaxUrlLength)
        {
            return $"The webhook URL is longer than {MaxUrlLength} characters.";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(parsed.Host))
        {
            return "Enter the webhook URL as an https address, for example https://hooks.slack.com/services/....";
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            return "The webhook URL contains a user name or password. Remove it; Fleeto signs generic webhooks instead.";
        }

        var host = parsed.IdnHost.TrimEnd('.');
        if (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            if (!IPAddress.TryParse(host.Trim('[', ']'), out var address) || !NetworkAddressPolicy.IsPublic(address))
            {
                return "The webhook URL points to a private or local address. Fleeto only sends webhooks to public addresses.";
            }
        }
        else if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || !host.Contains('.') ||
                 host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
                 host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return "The webhook URL points to a local host name. Fleeto only sends webhooks to public addresses.";
        }

        uri = parsed;
        return null;
    }

    public static string Protect(ISecretProtector protector, Guid channelId, WebhookTarget target) =>
        protector.Protect(SecretPurposes.Settings, JsonSerializer.Serialize(target, JsonOptions), AssociatedData(channelId));

    public static WebhookTarget Unprotect(ISecretProtector protector, Guid channelId, string stored) =>
        JsonSerializer.Deserialize<WebhookTarget>(protector.Unprotect(SecretPurposes.Settings, stored, AssociatedData(channelId)), JsonOptions)
        ?? throw new InvalidOperationException("The stored webhook target is empty.");

    private static string AssociatedData(Guid channelId) => "NotificationChannels|" + channelId.ToString("D");

    /// <summary>A new signing secret: <c>whsec_</c> and 256 random bits, base64url.</summary>
    public static string NewSigningSecret() =>
        SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The value of <see cref="SignatureHeader"/> for a body sent at <paramref name="timestamp"/>.</summary>
    public static string Sign(string secret, DateTimeOffset timestamp, string body)
    {
        var seconds = timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(seconds + "." + body));
        return $"t={seconds},v1={Convert.ToHexStringLower(mac)}";
    }
}

/// <summary>The alert facts a webhook carries. Hostnames and client names only; never check output or event log text.</summary>
public sealed record AlertNotification(
    NotificationEvent Event,
    Guid AlertId,
    string Title,
    string Detail,
    AlertSeverity Severity,
    DateTime OpenedAt,
    DateTime? ResolvedAt,
    string? ResolvedReason,
    Guid EndpointId,
    string Hostname,
    Guid SiteId,
    string SiteName,
    Guid ClientId,
    string ClientCode,
    string ClientName,
    string EndpointUrl,
    string? AcknowledgeUrl = null,
    string? AcknowledgedBy = null,
    DateTime? AcknowledgedAt = null);

/// <summary>Request bodies per <see cref="WebhookFormat"/>. Built when the notification is queued and stored as is.</summary>
public static class WebhookPayloads
{
    private const int MaxDetailLength = 2000;

    public static string Headline(AlertNotification alert) => alert.Event switch
    {
        NotificationEvent.Escalated => $"Now {alert.Severity.ToString().ToLowerInvariant()}: {alert.Title}",
        NotificationEvent.Resolved => $"Resolved: {alert.Title}",
        NotificationEvent.HoldEnded => $"Still open after hold: {alert.Title}",
        NotificationEvent.Acknowledged => $"Acknowledged by {alert.AcknowledgedBy}: {alert.Title}",
        _ => alert.Title
    };

    /// <summary>
    /// An alert notification. Slack and Teams get a link to the endpoint and, while the alert is open, a link that opens the
    /// acknowledge dialog in Fleeto (0.9.0): following it changes nothing, the user acknowledges there with a comment. An
    /// acknowledgement goes to Slack and Teams only.
    /// </summary>
    public static string Alert(WebhookFormat format, Guid deliveryId, string instanceFqdn, AlertNotification alert, DateTime now) => format switch
    {
        WebhookFormat.Slack => Slack(Headline(alert), Facts(alert), AlertText(alert), AlertLinks(alert)),
        WebhookFormat.Teams => Teams(Headline(alert), Facts(alert), AlertText(alert), AlertLinks(alert), alert.Event switch
        {
            NotificationEvent.Resolved => "Good",
            NotificationEvent.Acknowledged => "Accent",
            _ => alert.Severity == AlertSeverity.Critical ? "Attention" : "Warning"
        }),
        _ when alert.Event == NotificationEvent.Acknowledged =>
            throw new ArgumentOutOfRangeException(nameof(format), format, "An acknowledgement goes to Slack and Teams only."),
        _ => Serialize(new JsonObject
        {
            ["id"] = deliveryId,
            ["type"] = NotificationRouting.EventName(alert.Event),
            ["version"] = 1,
            ["createdAt"] = Utc(now),
            ["instance"] = instanceFqdn,
            ["alert"] = new JsonObject
            {
                ["id"] = alert.AlertId,
                ["title"] = alert.Title,
                ["detail"] = alert.Detail,
                ["severity"] = alert.Severity.ToString().ToLowerInvariant(),
                ["state"] = alert.ResolvedAt is null ? "open" : "resolved",
                ["openedAt"] = Utc(alert.OpenedAt),
                ["resolvedAt"] = alert.ResolvedAt is { } resolvedAt ? Utc(resolvedAt) : null,
                ["resolvedReason"] = alert.ResolvedReason,
                ["url"] = alert.EndpointUrl,
                ["endpoint"] = new JsonObject { ["id"] = alert.EndpointId, ["hostname"] = alert.Hostname },
                ["site"] = new JsonObject { ["id"] = alert.SiteId, ["name"] = alert.SiteName },
                ["client"] = new JsonObject { ["id"] = alert.ClientId, ["code"] = alert.ClientCode, ["name"] = alert.ClientName }
            }
        })
    };

    /// <summary>Event name of an instance health notification (0.6.0) in webhook payloads and outbox categories.</summary>
    public static string InstanceHealthEventName(NotificationEvent notificationEvent) => notificationEvent switch
    {
        NotificationEvent.Escalated => "instance_health.escalated",
        NotificationEvent.Resolved => "instance_health.resolved",
        _ => "instance_health.opened"
    };

    /// <summary>A problem of the VPS or the instance (0.6.0). No client, site or endpoint: it concerns the instance itself.</summary>
    public static string InstanceHealth(WebhookFormat format, Guid deliveryId, string instanceFqdn, NotificationEvent notificationEvent, Guid issueId,
        string component, AlertSeverity severity, string title, string detail, DateTime openedAt, DateTime? resolvedAt, string healthUrl, DateTime now)
    {
        var headline = notificationEvent switch
        {
            NotificationEvent.Escalated => $"Now {severity.ToString().ToLowerInvariant()}: {title}",
            NotificationEvent.Resolved => $"Resolved: {title}",
            _ => title
        };
        var facts = new List<(string Name, string Value)> { ("Instance", instanceFqdn), ("Component", component) };
        var text = notificationEvent == NotificationEvent.Resolved ? string.Empty : Trim(detail);
        return format switch
        {
            WebhookFormat.Slack => Slack(headline, facts, text, healthUrl, "Open instance health"),
            WebhookFormat.Teams => Teams(headline, facts, text, healthUrl, "Open instance health",
                notificationEvent == NotificationEvent.Resolved ? "Good" : severity == AlertSeverity.Critical ? "Attention" : "Warning"),
            _ => Serialize(new JsonObject
            {
                ["id"] = deliveryId,
                ["type"] = InstanceHealthEventName(notificationEvent),
                ["version"] = 1,
                ["createdAt"] = Utc(now),
                ["instance"] = instanceFqdn,
                ["issue"] = new JsonObject
                {
                    ["id"] = issueId,
                    ["component"] = component,
                    ["title"] = title,
                    ["detail"] = detail,
                    ["severity"] = severity.ToString().ToLowerInvariant(),
                    ["state"] = resolvedAt is null ? "open" : "resolved",
                    ["openedAt"] = Utc(openedAt),
                    ["resolvedAt"] = resolvedAt is { } at ? Utc(at) : null,
                    ["url"] = healthUrl
                }
            })
        };
    }

    /// <summary>Event name of endpoints that wait for approval (0.9.0) in webhook payloads and outbox categories.</summary>
    public const string PendingApprovalsEventName = "endpoint.pending_approval";

    /// <summary>
    /// Endpoints that enrolled with a deployment token and wait for approval (0.9.0). Slack and Teams get the list as text; the generic
    /// format gets every listed endpoint with its id, at most <see cref="PendingApprovalNotice.MaxListed"/>.
    /// </summary>
    public static string PendingApprovals(WebhookFormat format, Guid deliveryId, string instanceFqdn, PendingApprovalNotice notice, string approvalsUrl,
        DateTime now)
    {
        var listed = notice.Endpoints.Take(PendingApprovalNotice.MaxListed).ToList();
        var lines = listed.Select(e =>
            $"{Name(e.Hostname)} · [{e.ClientCode}] {Name(e.ClientName)} · {Name(e.SiteName)}").ToList();
        var text = MessageLines.Join(lines, notice.Endpoints.Count, "\n", rest => $"And {rest} more. The approvals page lists them all.");
        var facts = new List<(string Name, string Value)> { ("Instance", instanceFqdn) };
        return format switch
        {
            WebhookFormat.Slack => Slack(notice.Headline, facts, text, approvalsUrl, "Open approvals"),
            WebhookFormat.Teams => Teams(notice.Headline, facts, text, approvalsUrl, "Open approvals", "Warning"),
            _ => Serialize(new JsonObject
            {
                ["id"] = deliveryId,
                ["type"] = PendingApprovalsEventName,
                ["version"] = 1,
                ["createdAt"] = Utc(now),
                ["instance"] = instanceFqdn,
                ["url"] = approvalsUrl,
                ["count"] = notice.Endpoints.Count,
                ["endpoints"] = new JsonArray(listed.Select(e => (JsonNode)new JsonObject
                {
                    ["id"] = e.EndpointId,
                    ["hostname"] = e.Hostname,
                    ["clientCode"] = e.ClientCode,
                    ["clientName"] = e.ClientName,
                    ["site"] = e.SiteName,
                    ["enrolledAt"] = Utc(e.EnrolledAt)
                }).ToArray())
            })
        };
    }

    /// <summary>Event name of an end-of-life report (0.8.0) in webhook payloads and outbox categories.</summary>
    public const string EndOfLifeReportEventName = "end_of_life.report";

    /// <summary>
    /// The end-of-life report of a scheduled run (0.8.0). Slack and Teams get the counts per client; the generic format gets every
    /// listed endpoint, at most <see cref="EndOfLifeNotice.MaxEndpoints"/>.
    /// </summary>
    public static string EndOfLifeReport(WebhookFormat format, Guid deliveryId, Guid reportId, string instanceFqdn, EndOfLifeNotice notice, string reportUrl,
        DateTime now)
    {
        var headline = $"End-of-life report: {notice.Headline}";
        var facts = new List<(string Name, string Value)> { ("Instance", instanceFqdn), ("Day", notice.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) };
        var summary = string.Join("\n", notice.Clients.Select(c =>
            $"[{c.ClientCode}] {c.ClientName}: {c.EndOfLife} at end of life, {c.EndingSoon} ending soon, {c.Extended} on a paid extension, {c.NotRecognised} not recognised"));
        switch (format)
        {
            case WebhookFormat.Slack:
                return Slack(headline, facts, Trim(summary), reportUrl, "Open the report");
            case WebhookFormat.Teams:
                return Teams(headline, facts, Trim(summary), reportUrl, "Open the report",
                    notice.EndOfLife > 0 ? "Attention" : notice.EndingSoon > 0 ? "Warning" : "Good");
        }

        var listed = 0;
        var clients = new JsonArray();
        foreach (var client in notice.Clients)
        {
            var endpoints = new JsonArray();
            foreach (var endpoint in client.Endpoints)
            {
                if (listed++ >= EndOfLifeNotice.MaxEndpoints)
                {
                    break;
                }

                endpoints.Add(new JsonObject
                {
                    ["hostname"] = endpoint.Hostname,
                    ["os"] = endpoint.OsName,
                    ["status"] = JsonNamingPolicy.SnakeCaseLower.ConvertName(endpoint.Status.ToString()),
                    ["endOfLife"] = endpoint.EndOfLifeOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                });
            }

            clients.Add(new JsonObject
            {
                ["code"] = client.ClientCode,
                ["name"] = client.ClientName,
                ["endOfLife"] = client.EndOfLife,
                ["endingSoon"] = client.EndingSoon,
                ["extended"] = client.Extended,
                ["notRecognised"] = client.NotRecognised,
                ["endpoints"] = endpoints
            });
        }

        return Serialize(new JsonObject
        {
            ["id"] = deliveryId,
            ["type"] = EndOfLifeReportEventName,
            ["version"] = 1,
            ["createdAt"] = Utc(now),
            ["instance"] = instanceFqdn,
            ["report"] = new JsonObject
            {
                ["id"] = reportId,
                ["day"] = notice.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["periodMonths"] = notice.PeriodMonths,
                ["url"] = reportUrl,
                ["clients"] = clients
            }
        });
    }

    /// <summary>Event name of a security incident (0.7.0) in webhook payloads and outbox categories.</summary>
    public static string SecurityIncidentEventName(NotificationEvent notificationEvent) => notificationEvent switch
    {
        NotificationEvent.Escalated => "security_incident.escalated",
        NotificationEvent.Resolved => "security_incident.resolved",
        _ => "security_incident.opened"
    };

    /// <summary>A security incident (0.7.0). No client, site or endpoint: it concerns the instance itself.</summary>
    public static string SecurityIncident(WebhookFormat format, Guid deliveryId, string instanceFqdn, NotificationEvent notificationEvent,
        Guid incidentId, string kind, AlertSeverity severity, string title, string detail, string? network, DateTime openedAt,
        DateTime? resolvedAt, string securityUrl, DateTime now)
    {
        var headline = notificationEvent switch
        {
            NotificationEvent.Escalated => $"Now {severity.ToString().ToLowerInvariant()}: {title}",
            NotificationEvent.Resolved => $"Resolved: {title}",
            _ => title
        };
        var facts = new List<(string Name, string Value)> { ("Instance", instanceFqdn), ("Security", kind) };
        if (network is not null)
        {
            facts.Add(("Address", network));
        }

        var text = notificationEvent == NotificationEvent.Resolved ? string.Empty : Trim(detail);
        return format switch
        {
            WebhookFormat.Slack => Slack(headline, facts, text, securityUrl, "Open security"),
            WebhookFormat.Teams => Teams(headline, facts, text, securityUrl, "Open security",
                notificationEvent == NotificationEvent.Resolved ? "Good" : severity == AlertSeverity.Critical ? "Attention" : "Warning"),
            _ => Serialize(new JsonObject
            {
                ["id"] = deliveryId,
                ["type"] = SecurityIncidentEventName(notificationEvent),
                ["version"] = 1,
                ["createdAt"] = Utc(now),
                ["instance"] = instanceFqdn,
                ["incident"] = new JsonObject
                {
                    ["id"] = incidentId,
                    ["kind"] = kind,
                    ["title"] = title,
                    ["detail"] = detail,
                    ["network"] = network,
                    ["severity"] = severity.ToString().ToLowerInvariant(),
                    ["state"] = resolvedAt is null ? "open" : "resolved",
                    ["openedAt"] = Utc(openedAt),
                    ["resolvedAt"] = resolvedAt is { } at ? Utc(at) : null,
                    ["url"] = securityUrl
                }
            })
        };
    }

    public static string Test(WebhookFormat format, Guid deliveryId, string instanceFqdn, string channelsUrl, DateTime now)
    {
        const string headline = "Test message from Fleeto";
        var text = $"Webhook delivery from {instanceFqdn} works with the current settings.";
        return format switch
        {
            WebhookFormat.Slack => Slack(headline, [], text, channelsUrl, "Open notification channels"),
            WebhookFormat.Teams => Teams(headline, [], text, channelsUrl, "Open notification channels", "Accent"),
            _ => Serialize(new JsonObject
            {
                ["id"] = deliveryId,
                ["type"] = "test",
                ["version"] = 1,
                ["createdAt"] = Utc(now),
                ["instance"] = instanceFqdn,
                ["message"] = text
            })
        };
    }

    /// <summary>At most this many alerts are listed in a Slack or Teams digest; the rest is counted.</summary>
    public const int DigestMaxLines = 30;

    /// <summary>
    /// Alert notifications combined during a flood (0.6.0), for Slack and Teams only: a generic webhook always gets every
    /// notification on its own. Severest first and spread over the endpoints, one line per alert with client, site and endpoint; what does not
    /// fit is counted.
    /// </summary>
    public static string Digest(WebhookFormat format, IReadOnlyList<DigestLine> lines, string alertsUrl, int? total = null)
    {
        var count = total ?? lines.Count;
        var selection = new DigestSelection(DigestMaxLines);
        foreach (var line in lines)
        {
            selection.Add(line);
        }

        var shown = selection.Lines();
        var items = shown.Select(l => $"{DigestState(l)} · [{l.ClientCode}] {Name(l.SiteName)} · {Name(l.Hostname)}: {l.Headline}").ToList();
        string Text(string separator) => MessageLines.Join(items, count, separator, rest => $"And {rest} more. The alerts page lists them all.");

        var headline = $"{count} alert notifications, combined because more arrived in a short time than Fleeto posts one by one";
        var critical = shown.Any(l => l.Event is not (NotificationEvent.Resolved or NotificationEvent.Acknowledged) && l.Severity == AlertSeverity.Critical);
        return format switch
        {
            WebhookFormat.Slack => Slack(headline, [], Text("\n"), alertsUrl, "Open the alerts"),
            WebhookFormat.Teams => Teams(headline, [], Text("\n\n"), alertsUrl, "Open the alerts", critical ? "Attention" : "Warning"),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "A generic webhook gets every notification on its own.")
        };
    }

    private static string Name(string value) => MessageLines.OneLine(value, MessageLines.MaxName);

    private static string DigestState(DigestLine line) => line.Event switch
    {
        NotificationEvent.Resolved => "Resolved",
        NotificationEvent.Acknowledged => "Acknowledged",
        _ => line.Severity.ToString()
    };

    private static string AlertText(AlertNotification alert) => alert.Event switch
    {
        NotificationEvent.Resolved => Trim(alert.ResolvedReason ?? string.Empty),
        // The comment of an acknowledgement stays in Fleeto: who picked the alert up is what the chat needs.
        NotificationEvent.Acknowledged => string.Empty,
        _ => Trim(alert.Detail)
    };

    private static List<(string Text, string Url)> AlertLinks(AlertNotification alert)
    {
        var links = new List<(string, string)> { ("Open the endpoint", alert.EndpointUrl) };
        if (alert.AcknowledgeUrl is { } url && alert.Event is not (NotificationEvent.Resolved or NotificationEvent.Acknowledged))
        {
            links.Add(("Acknowledge", url));
        }

        return links;
    }

    private static List<(string Name, string Value)> Facts(AlertNotification alert)
    {
        var facts = new List<(string, string)>
        {
            ("Severity", alert.Severity.ToString()),
            ("Endpoint", alert.Hostname),
            ("Client", $"{alert.ClientName} ({alert.ClientCode})"),
            ("Site", alert.SiteName),
            ("Opened", Utc(alert.OpenedAt).Replace('T', ' ').TrimEnd('Z') + " UTC")
        };
        if (alert.Event == NotificationEvent.Acknowledged && alert.AcknowledgedAt is { } acknowledgedAt)
        {
            facts.Add(("Acknowledged", Utc(acknowledgedAt).Replace('T', ' ').TrimEnd('Z') + " UTC"));
        }

        if (alert.ResolvedAt is { } resolvedAt)
        {
            facts.Add(("Resolved", Utc(resolvedAt).Replace('T', ' ').TrimEnd('Z') + " UTC"));
        }

        return facts;
    }

    private static string Slack(string headline, List<(string Name, string Value)> facts, string text, string url, string linkText) =>
        Slack(headline, facts, text, [(linkText, url)]);

    private static string Slack(string headline, List<(string Name, string Value)> facts, string text, IReadOnlyList<(string Text, string Url)> links)
    {
        // One line each, whatever is in a name.
        headline = MessageLines.OneLine(headline);
        var lines = new StringBuilder($"*{SlackEscape(headline)}*");
        foreach (var (name, value) in facts)
        {
            lines.Append('\n').Append(name).Append(": ").Append(SlackEscape(MessageLines.OneLine(value)));
        }

        var blocks = new JsonArray
        {
            new JsonObject { ["type"] = "section", ["text"] = new JsonObject { ["type"] = "mrkdwn", ["text"] = lines.ToString() } }
        };
        if (!string.IsNullOrWhiteSpace(text))
        {
            blocks.Add(new JsonObject { ["type"] = "section", ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = text } });
        }

        blocks.Add(new JsonObject
        {
            ["type"] = "context",
            ["elements"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "mrkdwn",
                    ["text"] = string.Join("  ·  ", links.Select(l => $"<{SlackEscape(l.Url)}|{SlackEscape(l.Text)}>"))
                }
            }
        });
        // The top-level text is what a notification of Slack shows, and Slack reads mentions and links in it as in a block.
        return Serialize(new JsonObject { ["text"] = SlackEscape(headline), ["blocks"] = blocks });
    }

    private static string Teams(string headline, List<(string Name, string Value)> facts, string text, string url, string linkText, string color) =>
        Teams(headline, facts, text, [(linkText, url)], color);

    private static string Teams(string headline, List<(string Name, string Value)> facts, string text, IReadOnlyList<(string Text, string Url)> links,
        string color)
    {
        var body = new JsonArray
        {
            new JsonObject { ["type"] = "TextBlock", ["text"] = TeamsText(MessageLines.OneLine(headline)), ["weight"] = "Bolder", ["size"] = "Medium", ["wrap"] = true, ["color"] = color }
        };
        if (facts.Count > 0)
        {
            var factArray = new JsonArray();
            foreach (var (name, value) in facts)
            {
                factArray.Add(new JsonObject { ["title"] = TeamsText(name), ["value"] = TeamsText(MessageLines.OneLine(value)) });
            }

            body.Add(new JsonObject { ["type"] = "FactSet", ["facts"] = factArray });
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            body.Add(new JsonObject { ["type"] = "TextBlock", ["text"] = TeamsText(text), ["wrap"] = true });
        }

        var card = new JsonObject
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["body"] = body,
            ["actions"] = new JsonArray(links.Select(l => (JsonNode)new JsonObject { ["type"] = "Action.OpenUrl", ["title"] = l.Text, ["url"] = l.Url }).ToArray())
        };
        return Serialize(new JsonObject
        {
            ["type"] = "message",
            ["attachments"] = new JsonArray
            {
                new JsonObject { ["contentType"] = "application/vnd.microsoft.card.adaptive", ["contentUrl"] = null, ["content"] = card }
            }
        });
    }

    /// <summary>
    /// A card shows Markdown, and names and titles come from endpoints: a space keeps [text](address) and [text]: address from becoming a link
    /// that hides where it goes. A backslash is not taken as an escape by every part of a card.
    /// </summary>
    private static string TeamsText(string value) => value.Replace("](", "] (").Replace("]:", "] :");

    private static string SlackEscape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string Trim(string value) => value.Length <= MaxDetailLength ? value : SafeText.Cut(value, MaxDetailLength) + "…";

    private static string Utc(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Serialize(JsonObject value) => value.ToJsonString();
}
