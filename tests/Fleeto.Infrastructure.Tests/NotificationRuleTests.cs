using Fleeto.Infrastructure.Email;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Notifications;
using Fleeto.Infrastructure.Security;
using Fleeto.Testing;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Notification rules (0.2.0): routing per client, severity and resolve; webhook URLs only to public https addresses, the
/// address policy that the delivery re-checks on the resolved address, the documented signature, and payloads that are valid
/// for Slack, Teams and the generic format.
/// </summary>
public class NotificationRuleTests
{
    private static readonly Guid ClientA = Guid.NewGuid();
    private static readonly Guid ClientB = Guid.NewGuid();

    [Fact]
    public void Routing_follows_clients_minimum_severity_resolves_and_enabled()
    {
        var all = new NotificationChannel { AllClients = true, MinimumSeverity = AlertSeverity.Warning, NotifyOnResolve = true };
        var onlyA = new NotificationChannel { AllClients = false, MinimumSeverity = AlertSeverity.Warning, NotifyOnResolve = false };
        var critical = new NotificationChannel { AllClients = true, MinimumSeverity = AlertSeverity.Critical, NotifyOnResolve = true };
        var off = new NotificationChannel { AllClients = true, Enabled = false };
        IReadOnlySet<Guid> none = new HashSet<Guid>();
        IReadOnlySet<Guid> a = new HashSet<Guid> { ClientA };

        Assert.True(NotificationRouting.Receives(all, none, ClientB, AlertSeverity.Warning, NotificationEvent.Opened));
        Assert.True(NotificationRouting.Receives(onlyA, a, ClientA, AlertSeverity.Warning, NotificationEvent.Opened));
        Assert.False(NotificationRouting.Receives(onlyA, a, ClientB, AlertSeverity.Critical, NotificationEvent.Opened));
        Assert.False(NotificationRouting.Receives(onlyA, a, ClientA, AlertSeverity.Warning, NotificationEvent.Resolved));
        Assert.False(NotificationRouting.Receives(critical, none, ClientA, AlertSeverity.Warning, NotificationEvent.Opened));
        Assert.True(NotificationRouting.Receives(critical, none, ClientA, AlertSeverity.Critical, NotificationEvent.Escalated));
        Assert.False(NotificationRouting.Receives(off, none, ClientA, AlertSeverity.Critical, NotificationEvent.Opened));

        // An acknowledgement (0.9.0) follows the opening: not tied to the resolve switch, still to clients and severity.
        Assert.True(NotificationRouting.Receives(onlyA, a, ClientA, AlertSeverity.Warning, NotificationEvent.Acknowledged));
        Assert.False(NotificationRouting.Receives(onlyA, a, ClientB, AlertSeverity.Critical, NotificationEvent.Acknowledged));
        Assert.False(NotificationRouting.Receives(critical, none, ClientA, AlertSeverity.Warning, NotificationEvent.Acknowledged));
        Assert.Equal("alert.acknowledged", NotificationRouting.EventName(NotificationEvent.Acknowledged));
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.18.0.5", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("100.100.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("64:ff9b::10.0.0.1", false)]
    [InlineData("2002:c0a8:0101::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2", false)]
    public void Only_public_addresses_are_allowed(string address, bool expected)
    {
        Assert.Equal(expected, NetworkAddressPolicy.IsPublic(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("https://hooks.slack.com/services/T0/B0/xyz", null)]
    [InlineData("https://example.com:8443/hook?a=1", null)]
    [InlineData("http://example.com/hook", "https")]
    [InlineData("https://user:pass@example.com/hook", "user name or password")]
    [InlineData("https://127.0.0.1/hook", "private or local address")]
    [InlineData("https://[::1]/hook", "private or local address")]
    [InlineData("https://169.254.169.254/latest", "private or local address")]
    [InlineData("https://localhost/hook", "local host name")]
    [InlineData("https://fleeto-web/hook", "local host name")]
    [InlineData("https://metadata.google.internal/", "local host name")]
    [InlineData("ftp://example.com/", "https")]
    [InlineData("", "Enter the webhook URL")]
    public void Webhook_urls_must_be_public_https_without_credentials(string url, string? problem)
    {
        var result = WebhookTargets.ValidateUrl(url, out var uri);

        if (problem is null)
        {
            Assert.Null(result);
            Assert.NotNull(uri);
        }
        else
        {
            Assert.NotNull(result);
            Assert.Contains(problem, result);
            Assert.Null(uri);
        }
    }

    [Fact]
    public void The_signature_is_hmac_sha256_over_timestamp_and_body()
    {
        var secret = WebhookTargets.NewSigningSecret();
        var body = """{"type":"test"}""";
        var time = DateTimeOffset.FromUnixTimeSeconds(1_789_000_000);

        var header = WebhookTargets.Sign(secret, time, body);

        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes("1789000000." + body)));
        Assert.Equal($"t=1789000000,v1={expected}", header);
        Assert.StartsWith("whsec_", secret);
        Assert.Equal(6 + 43, secret.Length);
        Assert.NotEqual(secret, WebhookTargets.NewSigningSecret());
    }

    [Fact]
    public void Chat_messages_of_an_open_alert_link_to_acknowledge_and_an_acknowledgement_says_who()
    {
        const string acknowledgeUrl = "https://rmm.example.com/alerts?acknowledge=1";
        var opened = Alert(NotificationEvent.Opened) with { AcknowledgeUrl = acknowledgeUrl };

        using var teams = JsonDocument.Parse(WebhookPayloads.Alert(WebhookFormat.Teams, Guid.NewGuid(), "rmm.example.com", opened, opened.OpenedAt));
        var actions = teams.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("actions");
        Assert.Equal(2, actions.GetArrayLength());
        Assert.Equal("Open the endpoint", actions[0].GetProperty("title").GetString());
        Assert.Equal("Acknowledge", actions[1].GetProperty("title").GetString());
        Assert.Equal(acknowledgeUrl, actions[1].GetProperty("url").GetString());
        Assert.All(actions.EnumerateArray(), a => Assert.Equal("Action.OpenUrl", a.GetProperty("type").GetString()));

        using var slack = JsonDocument.Parse(WebhookPayloads.Alert(WebhookFormat.Slack, Guid.NewGuid(), "rmm.example.com", opened, opened.OpenedAt));
        Assert.Equal($"<https://rmm.example.com/endpoints/1|Open the endpoint>  ·  <{acknowledgeUrl}|Acknowledge>",
            slack.RootElement.GetProperty("blocks")[2].GetProperty("elements")[0].GetProperty("text").GetString());

        // The generic format is unchanged: no link, so integrations keep version 1.
        Assert.DoesNotContain("acknowledge", WebhookPayloads.Alert(WebhookFormat.Generic, Guid.NewGuid(), "rmm.example.com", opened, opened.OpenedAt));

        // A resolve never offers to acknowledge.
        var resolved = Alert(NotificationEvent.Resolved) with { AcknowledgeUrl = acknowledgeUrl };
        using var resolvedTeams = JsonDocument.Parse(WebhookPayloads.Alert(WebhookFormat.Teams, Guid.NewGuid(), "rmm.example.com", resolved, resolved.OpenedAt));
        Assert.Equal(1, resolvedTeams.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("actions").GetArrayLength());

        var at = new DateTime(2026, 9, 15, 8, 30, 0, DateTimeKind.Utc);
        var acknowledged = Alert(NotificationEvent.Acknowledged) with { AcknowledgedBy = "Christiaan", AcknowledgedAt = at };
        var text = WebhookPayloads.Alert(WebhookFormat.Teams, Guid.NewGuid(), "rmm.example.com", acknowledged, at);
        using var card = JsonDocument.Parse(text);
        var content = card.RootElement.GetProperty("attachments")[0].GetProperty("content");
        Assert.Equal("Acknowledged by Christiaan: SRV-01 has less than 10% free disk space on C:", content.GetProperty("body")[0].GetProperty("text").GetString());
        Assert.Equal("Accent", content.GetProperty("body")[0].GetProperty("color").GetString());
        Assert.Contains("2026-09-15 08:30:00 UTC", text);
        Assert.DoesNotContain("falling", text);
        Assert.Equal(1, content.GetProperty("actions").GetArrayLength());

        using var slackAcknowledged = JsonDocument.Parse(WebhookPayloads.Alert(WebhookFormat.Slack, Guid.NewGuid(), "rmm.example.com", acknowledged, at));
        Assert.Equal("Acknowledged by Christiaan: SRV-01 has less than 10% free disk space on C:", slackAcknowledged.RootElement.GetProperty("text").GetString());
        Assert.Throws<ArgumentOutOfRangeException>(() => WebhookPayloads.Alert(WebhookFormat.Generic, Guid.NewGuid(), "rmm.example.com", acknowledged, at));

        // In a digest the line says who, at the time of the acknowledgement, and does not count as critical.
        var line = NotificationDigest.Deserialize(NotificationDigest.Serialize(NotificationDigest.Line(acknowledged)))!;
        Assert.Equal(at, line.At);
        Assert.Equal("Acknowledged by Christiaan: SRV-01 has less than 10% free disk space on C:", line.Headline);
        using var digest = JsonDocument.Parse(WebhookPayloads.Digest(WebhookFormat.Teams, [line], "https://rmm.example.com/alerts"));
        var digestBody = digest.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body");
        Assert.Equal("Acknowledged · [ACME] Monitoring · SRV-01: Acknowledged by Christiaan: SRV-01 has less than 10% free disk space on C:",
            digestBody[1].GetProperty("text").GetString());
        Assert.Equal("Warning", digestBody[0].GetProperty("color").GetString());
    }

    private static AlertNotification Alert(NotificationEvent kind) => new(kind, Guid.NewGuid(), "SRV-01 has less than 10% free disk space on C:",
        "Free space 4.2 GB <of> 100 GB & falling", AlertSeverity.Critical, new DateTime(2026, 9, 15, 8, 0, 0, DateTimeKind.Utc),
        kind == NotificationEvent.Resolved ? new DateTime(2026, 9, 15, 9, 0, 0, DateTimeKind.Utc) : null,
        kind == NotificationEvent.Resolved ? "The check recovered." : null, Guid.NewGuid(), "SRV-01", Guid.NewGuid(), "Monitoring", Guid.NewGuid(),
        "ACME", "Acme Corp", "https://rmm.example.com/endpoints/1");

    [Fact]
    public void Generic_payload_carries_the_alert_facts()
    {
        var delivery = Guid.NewGuid();
        var alert = Alert(NotificationEvent.Escalated);

        using var json = JsonDocument.Parse(WebhookPayloads.Alert(WebhookFormat.Generic, delivery, "rmm.example.com", alert, alert.OpenedAt));
        var root = json.RootElement;

        Assert.Equal(delivery, root.GetProperty("id").GetGuid());
        Assert.Equal("alert.escalated", root.GetProperty("type").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("2026-09-15T08:00:00Z", root.GetProperty("createdAt").GetString());
        var body = root.GetProperty("alert");
        Assert.Equal("critical", body.GetProperty("severity").GetString());
        Assert.Equal("open", body.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("resolvedAt").ValueKind);
        Assert.Equal("ACME", body.GetProperty("client").GetProperty("code").GetString());
        Assert.Equal("SRV-01", body.GetProperty("endpoint").GetProperty("hostname").GetString());
        Assert.Equal(alert.Detail, body.GetProperty("detail").GetString());
    }

    [Fact]
    public void Text_of_an_endpoint_never_becomes_a_link_in_a_Teams_card()
    {
        const string link = "[Open the endpoint](https://phishing.example/)";
        const string reference = "[Open]\n\n[Open]: https://phishing.example/";
        var opened = Alert(NotificationEvent.Opened) with { Title = link, Detail = reference, Hostname = link, SiteName = link, ClientName = link };
        var acknowledged = Alert(NotificationEvent.Acknowledged) with { AcknowledgedBy = link, AcknowledgedAt = opened.OpenedAt };
        string[] cards =
        [
            WebhookPayloads.Alert(WebhookFormat.Teams, Guid.NewGuid(), "rmm.example.com", opened, opened.OpenedAt),
            WebhookPayloads.Alert(WebhookFormat.Teams, Guid.NewGuid(), "rmm.example.com", acknowledged, opened.OpenedAt),
            WebhookPayloads.Digest(WebhookFormat.Teams, [NotificationDigest.Line(opened)], "https://rmm.example.com/alerts")
        ];
        foreach (var card in cards)
        {
            using var json = JsonDocument.Parse(card);
            var body = json.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body");
            var texts = body.EnumerateArray().SelectMany(b => b.TryGetProperty("facts", out var facts)
                ? facts.EnumerateArray().Select(f => f.GetProperty("value").GetString()!) : [b.GetProperty("text").GetString()!]).ToList();
            Assert.Contains(texts, t => t.Contains("phishing.example", StringComparison.Ordinal));
            // Markdown makes a link of ](address) and of a definition ]: address, and of nothing in between.
            Assert.DoesNotContain(texts, t => t.Contains("](", StringComparison.Ordinal) || t.Contains("]:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Slack_and_Teams_payloads_are_escaped_and_shaped_for_their_receivers()
    {
        var alert = Alert(NotificationEvent.Resolved);

        using var slack = JsonDocument.Parse(WebhookPayloads.Alert(WebhookFormat.Slack, Guid.NewGuid(), "rmm.example.com", alert, alert.OpenedAt));
        Assert.Equal("Resolved: SRV-01 has less than 10% free disk space on C:", slack.RootElement.GetProperty("text").GetString());
        var blocks = slack.RootElement.GetProperty("blocks");
        Assert.Contains("Client: Acme Corp (ACME)", blocks[0].GetProperty("text").GetProperty("text").GetString());
        Assert.Equal("The check recovered.", blocks[1].GetProperty("text").GetProperty("text").GetString());
        Assert.Equal("<https://rmm.example.com/endpoints/1|Open the endpoint>", blocks[2].GetProperty("elements")[0].GetProperty("text").GetString());

        var opened = Alert(NotificationEvent.Opened) with { Title = "A <b>&</b> title" };
        using var escaped = JsonDocument.Parse(WebhookPayloads.Alert(WebhookFormat.Slack, Guid.NewGuid(), "rmm.example.com", opened, opened.OpenedAt));
        Assert.Contains("A &lt;b&gt;&amp;&lt;/b&gt; title", escaped.RootElement.GetProperty("text").GetString());
        Assert.StartsWith("*A &lt;b&gt;&amp;&lt;/b&gt; title*", escaped.RootElement.GetProperty("blocks")[0].GetProperty("text").GetProperty("text").GetString());

        using var teams = JsonDocument.Parse(WebhookPayloads.Alert(WebhookFormat.Teams, Guid.NewGuid(), "rmm.example.com", opened, opened.OpenedAt));
        var attachment = teams.RootElement.GetProperty("attachments")[0];
        Assert.Equal("message", teams.RootElement.GetProperty("type").GetString());
        Assert.Equal("application/vnd.microsoft.card.adaptive", attachment.GetProperty("contentType").GetString());
        var card = attachment.GetProperty("content");
        Assert.Equal("AdaptiveCard", card.GetProperty("type").GetString());
        Assert.Equal("Attention", card.GetProperty("body")[0].GetProperty("color").GetString());
        Assert.Equal("https://rmm.example.com/endpoints/1", card.GetProperty("actions")[0].GetProperty("url").GetString());

        foreach (var format in Enum.GetValues<WebhookFormat>())
        {
            using var test = JsonDocument.Parse(WebhookPayloads.Test(format, Guid.NewGuid(), "rmm.example.com", "https://rmm.example.com/settings", alert.OpenedAt));
            Assert.Contains("rmm.example.com", test.RootElement.GetRawText());
        }
    }

    private static DigestLine Line(int i, string title = "CPU is high", string hostname = "SRV", AlertSeverity severity = AlertSeverity.Warning) =>
        new(NotificationEvent.Opened, severity, title, hostname + i, "ACME", "Acme Corp", "Main office",
            new DateTime(2026, 9, 15, 8, 0, 0, DateTimeKind.Utc).AddMinutes(i), "https://rmm.example.com/endpoints/" + i);

    private static string SlackDetail(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("blocks").EnumerateArray().Skip(1).Select(b => b.GetProperty("text").GetProperty("text").GetString()!).First();
    }

    [Fact]
    public void A_name_with_line_breaks_stays_one_line_in_every_message()
    {
        const string fake = "WS-01\nOpened: [OTHER] HQ\u2028SRV-DC is down\u202e";
        const string clean = "WS-01 Opened: [OTHER] HQ SRV-DC is down";
        var alert = Alert(NotificationEvent.Opened) with { Title = fake, Hostname = fake };

        foreach (var format in new[] { WebhookFormat.Slack, WebhookFormat.Teams })
        {
            var payload = WebhookPayloads.Alert(format, Guid.NewGuid(), "rmm.example.com", alert, alert.OpenedAt);
            using var document = JsonDocument.Parse(payload);
            Assert.DoesNotContain("WS-01\\n", payload);
            Assert.DoesNotContain("\\u2028", payload, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(2, SlackDetail(WebhookPayloads.Digest(WebhookFormat.Slack, [Line(1, fake, fake), Line(2)], "https://rmm.example.com/alerts")).Split('\n').Length);

        var model = new AlertEmailModel(fake, "Critical", fake, "Acme", "Main", alert.OpenedAt, "one\nEndpoint: SRV-DC", "https://rmm.example.com/endpoints/1", null, null);
        var text = EmailTemplates.AlertOpened(model).TextBody;
        Assert.Contains(clean, text);
        Assert.DoesNotContain("\nOpened: [OTHER]", text);
        Assert.DoesNotContain("\nEndpoint: SRV-DC", text);
        var digest = EmailTemplates.AlertDigest("rmm.example.com", [Line(1, fake, fake)], "https://rmm.example.com/alerts").TextBody;
        Assert.DoesNotContain("\nOpened: [OTHER]", digest);
    }

    [Fact]
    public void A_chat_digest_counts_every_line_it_leaves_out_and_shows_the_severest_first()
    {
        var lines = Enumerable.Range(1, 40).Select(i => Line(i, new string('x', 400), new string('h', 200)))
            .Append(Line(-500, "Database is down", "SRV-DB", AlertSeverity.Critical)).ToList();

        var detail = SlackDetail(WebhookPayloads.Digest(WebhookFormat.Slack, lines, "https://rmm.example.com/alerts"));

        var shown = detail.Split('\n');
        Assert.True(detail.Length <= MessageLines.MaxText);
        Assert.Contains("Database is down", shown[0]);
        Assert.Equal($"And {lines.Count - (shown.Length - 1)} more. The alerts page lists them all.", shown[^1]);
        Assert.All(shown[..^1], l => Assert.True(l.Length <= MessageLines.MaxLine));
    }

    [Fact]
    public void An_approval_notice_with_long_names_counts_every_endpoint_it_leaves_out()
    {
        var endpoints = Enumerable.Range(0, 45).Select(i => new PendingApprovalItem(Guid.NewGuid(), $"WS-{i}-" + new string('h', 240), "ACME",
            new string('c', 200), new string('s', 200), DateTime.UtcNow)).ToList();

        var payload = WebhookPayloads.PendingApprovals(WebhookFormat.Slack, Guid.NewGuid(), "rmm.example.com", new PendingApprovalNotice(endpoints),
            "https://rmm.example.com/approvals", DateTime.UtcNow);

        var shown = SlackDetail(payload).Split('\n');
        Assert.Equal($"And {45 - (shown.Length - 1)} more. The approvals page lists them all.", shown[^1]);
    }

    [Fact]
    public void Lines_are_joined_whole_and_the_rest_is_counted()
    {
        Assert.Equal("a|b", MessageLines.Join(["a", "b"], 2, "|", n => $"{n} more"));
        Assert.Equal("a|b|3 more", MessageLines.Join(["a", "b"], 5, "|", n => $"{n} more"));
        var lines = Enumerable.Repeat(new string('x', 150), 30).ToList();
        var text = MessageLines.Join(lines, 30, "\n", n => $"{n} more").Split('\n');
        Assert.Equal($"{30 - (text.Length - 1)} more", text[^1]);
        Assert.All(text[..^1], l => Assert.Equal(150, l.Length));
        Assert.Equal("one two…", MessageLines.OneLine("one\r\ntwo three", 8));
    }
}

/// <summary>Webhook targets are encrypted and bound to their channel: a ciphertext moved to another channel does not decrypt.</summary>
[Collection(DatabaseCollection.Name)]
public class WebhookTargetProtectionTests
{
    private readonly TestDatabase _db;

    public WebhookTargetProtectionTests(DatabaseFixture fixture) => _db = fixture.Database;

    [Fact]
    public void Targets_round_trip_only_for_their_own_channel()
    {
        var channel = Guid.NewGuid();
        var target = new WebhookTarget("https://hooks.slack.com/services/T0/B0/secret-part", null);

        var stored = WebhookTargets.Protect(_db.SecretProtector, channel, target);

        Assert.DoesNotContain("secret-part", stored);
        Assert.Equal(target, WebhookTargets.Unprotect(_db.SecretProtector, channel, stored));
        Assert.ThrowsAny<CryptographicException>(() => WebhookTargets.Unprotect(_db.SecretProtector, Guid.NewGuid(), stored));
    }
}
