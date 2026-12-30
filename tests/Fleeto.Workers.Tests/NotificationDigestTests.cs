using Fleeto.Core.Domain;
using Fleeto.Workers.Email;
using MailKit.Net.Smtp;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Email;
using Fleeto.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Alert notifications during a flood (0.6.0): per email address and per Slack or Teams channel, the first five within ten
/// minutes go out on their own and the rest is combined into one digest per ten minutes; a generic webhook and every email
/// that is not an alert always go out on their own; a digest lists what it combines, encoded like every other email.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class NotificationDigestTests
{
    private readonly WorkersFixture _fixture;

    public NotificationDigestTests(WorkersFixture fixture)
    {
        _fixture = fixture;
    }

    private static string Line(int number, NotificationEvent kind = NotificationEvent.Opened, string hostname = "WS-01") =>
        NotificationDigest.Serialize(new DigestLine(kind, AlertSeverity.Critical, $"Disk C: is full ({number})", hostname, "ACME", "Acme Ltd",
            "Main office", DateTime.UtcNow, "https://rmm.test.example/endpoints/" + Guid.NewGuid()));

    private async Task<List<Guid>> QueueEmailsAsync(string address, int count, bool alerts = true)
    {
        var ids = new List<Guid>();
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        for (var i = 0; i < count; i++)
        {
            var email = OutboxEmails.Create(address, new EmailContent($"Alert {i}", "<p>x</p>", "x"), alerts ? "alert.opened" : OutboxEmails.CategoryBackup,
                _fixture.Now.AddSeconds(-count + i));
            email.DigestLine = alerts ? Line(i) : null;
            db.OutboxEmails.Add(email);
            ids.Add(email.Id);
        }

        await db.SaveChangesAsync();
        return ids;
    }

    private async Task<List<OutboxEmail>> EmailsToAsync(string address)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.OutboxEmails.AsNoTracking().Where(e => e.ToAddress == address).OrderBy(e => e.CreatedAt).ToListAsync();
    }

    [Fact]
    public void The_first_five_go_alone_the_rest_waits_for_one_digest_per_window()
    {
        var now = new DateTime(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DigestDecision(3, false, null), NotificationDigest.Decide(0, null, 3, now));
        Assert.Equal(new DigestDecision(5, true, null), NotificationDigest.Decide(0, null, 12, now));
        Assert.Equal(new DigestDecision(2, true, null), NotificationDigest.Decide(3, null, 4, now));
        // A digest went out four minutes ago: the rest waits until its window ends.
        Assert.Equal(new DigestDecision(0, false, now.AddMinutes(6)), NotificationDigest.Decide(6, now.AddMinutes(-4), 3, now));
        Assert.Equal(new DigestDecision(0, true, null), NotificationDigest.Decide(6, now.AddMinutes(-10), 3, now));
    }

    [Fact]
    public async Task The_notifications_of_a_digest_whose_text_the_mail_server_refuses_go_out_by_themselves()
    {
        await _fixture.ClearOutboxAsync();
        var address = $"refused-{Guid.NewGuid():N}@test.example";
        await QueueEmailsAsync(address, 12);
        await _fixture.Bundler().BundleEmailsAsync(10, CancellationToken.None);
        var digest = Assert.Single(await EmailsToAsync(address), e => e.Category == NotificationDigest.Category);
        var replaced = (await EmailsToAsync(address)).Where(e => e.BundledInto == digest.Id).Select(e => e.Id).ToList();
        Assert.True(replaced.Count > 5);

        var transport = new RefusingTransport(e => e.Id == digest.Id);
        var outbox = _fixture.Outbox(transport);
        for (var minute = 0; minute < 5; minute++)
        {
            while (await outbox.DeliverPendingAsync(CancellationToken.None) > 0)
            {
            }

            // They are spread over time, so they never crowd out other email.
            _fixture.Db.Time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.DoesNotContain(digest.Id, transport.Sent);
        Assert.Empty(replaced.Except(transport.Sent));
        Assert.All((await EmailsToAsync(address)).Where(e => replaced.Contains(e.Id)), e => Assert.NotNull(e.SentAt));
    }

    [Fact]
    public void Only_a_permanent_answer_to_the_message_itself_is_a_refusal_of_its_content()
    {
        static SmtpCommandException Answer(SmtpErrorCode code, SmtpStatusCode status, string text = "5.6.0 content rejected") => new(code, status, text);
        Assert.True(SmtpEmailSession.IsContentRefusal(Answer(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed)));
        Assert.False(SmtpEmailSession.IsContentRefusal(Answer(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed, "transaction failed")));
        Assert.False(SmtpEmailSession.IsContentRefusal(Answer(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.MailboxUnavailable, "5.7.1 quota exceeded")));
        Assert.False(SmtpEmailSession.IsContentRefusal(Answer(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.MailboxBusy)));
        Assert.False(SmtpEmailSession.IsContentRefusal(Answer(SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxUnavailable)));
    }

    private sealed class RefusingTransport(Func<OutboxEmail, bool> refuses) : IEmailTransportFactory, IEmailSession
    {
        public List<Guid> Sent { get; } = [];

        public Task<IEmailSession?> CreateSessionAsync(CancellationToken cancellationToken) => Task.FromResult<IEmailSession?>(this);

        public Task SendAsync(OutboxEmail email, CancellationToken cancellationToken)
        {
            if (refuses(email))
            {
                throw new EmailDeliveryException("The mail server refused the content of this message (554).", permanent: true, contentRefused: true);
            }

            Sent.Add(email.Id);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_refusal_without_a_clear_reason_costs_no_email_and_is_about_the_text_once_others_are_accepted()
    {
        await _fixture.ClearOutboxAsync();
        var address = $"quota-{Guid.NewGuid():N}@test.example";
        await QueueEmailsAsync(address, 3, alerts: false);
        var ids = (await EmailsToAsync(address)).Select(e => e.Id).ToList();
        HashSet<Guid> refused = [.. ids];
        var transport = new SuspectingTransport(e => refused.Contains(e.Id));
        var outbox = _fixture.Outbox(transport, new Fleeto.Workers.Options.EmailOptions { CircuitBreakerFailures = 1 });

        // An account over its quota refuses everything: nothing is given up and nothing pauses the others.
        await PassAsync();
        Assert.Empty(transport.Sent);
        Assert.All(await EmailsToAsync(address), e => Assert.True(e.SentAt is null && e.Attempts < OutboxEmailService.MaxAttempts));

        // The quota is back, only the text of one message is still refused.
        refused = [ids[0]];
        for (var i = 0; i < 4; i++)
        {
            _fixture.Db.Time.Advance(TimeSpan.FromMinutes(30));
            await PassAsync();
        }

        Assert.Equal(ids.Skip(1).Order(), transport.Sent.Where(ids.Contains).Order());
        Assert.Equal(OutboxEmailService.MaxAttempts, (await EmailsToAsync(address)).Single(e => e.Id == ids[0]).Attempts);

        async Task PassAsync()
        {
            while (await outbox.DeliverPendingAsync(CancellationToken.None) > 0)
            {
            }
        }
    }

    private sealed class SuspectingTransport(Func<OutboxEmail, bool> refuses) : IEmailTransportFactory, IEmailSession
    {
        public List<Guid> Sent { get; } = [];

        public Task<IEmailSession?> CreateSessionAsync(CancellationToken cancellationToken) => Task.FromResult<IEmailSession?>(this);

        public Task SendAsync(OutboxEmail email, CancellationToken cancellationToken)
        {
            if (refuses(email))
            {
                throw new EmailDeliveryException("The mail server refused this message (550).", permanent: false, contentSuspected: true);
            }

            Sent.Add(email.Id);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_flood_of_alert_emails_becomes_five_emails_and_one_digest_per_address()
    {
        var flooded = $"flood-{Guid.NewGuid():N}@test.example";
        var quiet = $"quiet-{Guid.NewGuid():N}@test.example";
        await QueueEmailsAsync(flooded, 12);
        await QueueEmailsAsync(flooded, 3, alerts: false);
        await QueueEmailsAsync(quiet, 2);

        await _fixture.Bundler().BundleEmailsAsync(10, CancellationToken.None);

        var emails = await EmailsToAsync(flooded);
        var digest = Assert.Single(emails, e => e.Category == NotificationDigest.Category);
        var bundled = emails.Where(e => e.BundledInto == digest.Id).ToList();
        Assert.Equal(7, bundled.Count);
        Assert.All(bundled, e => Assert.NotNull(e.SentAt));
        Assert.Equal(5, emails.Count(e => e.DigestLine != null && e.BundledInto == null && e.SentAt == null));
        Assert.Equal(3, emails.Count(e => e.Category == OutboxEmails.CategoryBackup && e.BundledInto == null));
        Assert.StartsWith("7 alert notifications from ", digest.Subject);
        Assert.Contains("Disk C: is full (11)", digest.TextBody);
        Assert.Contains("Acme Ltd (ACME) - Main office", digest.TextBody);

        Assert.All(await EmailsToAsync(quiet), e => Assert.Null(e.BundledInto));

        // More alerts during the same window wait for the next digest instead of going out one by one.
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.OutboxEmails.Where(e => e.ToAddress == flooded && e.SentAt == null).ExecuteUpdateAsync(s => s.SetProperty(e => e.SentAt, _fixture.Now));
        }

        var later = await QueueEmailsAsync(flooded, 2);
        await _fixture.Bundler().BundleEmailsAsync(10, CancellationToken.None);
        var waiting = (await EmailsToAsync(flooded)).Where(e => later.Contains(e.Id)).ToList();
        Assert.All(waiting, e =>
        {
            Assert.Null(e.SentAt);
            Assert.Null(e.BundledInto);
            Assert.Equal(digest.CreatedAt + NotificationDigest.Window, e.NextAttemptAt, TimeSpan.FromMilliseconds(1));
        });
    }

    [Fact]
    public async Task Chat_channels_get_a_digest_and_generic_webhooks_never_do()
    {
        var channels = new Dictionary<WebhookFormat, Guid>();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var format in new[] { WebhookFormat.Slack, WebhookFormat.Teams, WebhookFormat.Generic })
            {
                var id = Guid.NewGuid();
                channels[format] = id;
                // Disabled and routed to no client, so no other test's alert reaches it.
                db.NotificationChannels.Add(new NotificationChannel
                {
                    Id = id, Name = $"Digest {format} {id:N}", Type = NotificationChannelType.Webhook, WebhookFormat = format, Enabled = false,
                    EncryptedWebhook = WebhookTargets.Protect(_fixture.Db.SecretProtector, id, new WebhookTarget("https://hooks.test.example/x", null)),
                    AllClients = false, CreatedAt = _fixture.Now, UpdatedAt = _fixture.Now
                });
                for (var i = 0; i < 8; i++)
                {
                    db.OutboxWebhooks.Add(new OutboxWebhook
                    {
                        Id = Guid.NewGuid(), NotificationChannelId = id, Category = "alert.opened", Payload = "{}", NextAttemptAt = _fixture.Now,
                        CreatedAt = _fixture.Now.AddSeconds(-8 + i),
                        // As AlertNotificationService writes it: generic webhooks carry no digest line.
                        DigestLine = format == WebhookFormat.Generic ? null : Line(i, i % 2 == 0 ? NotificationEvent.Opened : NotificationEvent.Resolved)
                    });
                }
            }

            await db.SaveChangesAsync();
        }

        try
        {
            await _fixture.Bundler().BundleWebhooksAsync(10, CancellationToken.None);

            await using var check = _fixture.Db.DbFactory.CreateSystem();
            foreach (var (format, id) in channels)
            {
                var rows = await check.OutboxWebhooks.AsNoTracking().Where(w => w.NotificationChannelId == id).ToListAsync();
                if (format == WebhookFormat.Generic)
                {
                    Assert.Equal(8, rows.Count);
                    Assert.All(rows, w => Assert.Null(w.BundledInto));
                    continue;
                }

                var digest = Assert.Single(rows, w => w.Category == NotificationDigest.Category);
                Assert.Equal(3, rows.Count(w => w.BundledInto == digest.Id));
                Assert.Contains("3 alert notifications", digest.Payload);
                Assert.Contains("Resolved", digest.Payload);
            }
        }
        finally
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.NotificationChannels.Where(c => channels.Values.Contains(c.Id)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public void A_digest_email_encodes_what_agents_and_users_wrote()
    {
        var line = new DigestLine(NotificationEvent.Opened, AlertSeverity.Warning, "<b>CPU</b>", "<script>alert(1)</script>", "ACME", "Acme & Co",
            "Main", DateTime.UtcNow, "https://rmm.test.example/endpoints/1");

        var email = EmailTemplates.AlertDigest("rmm.test.example", [line], "https://rmm.test.example/alerts");

        Assert.DoesNotContain("<script>", email.HtmlBody);
        Assert.DoesNotContain("<b>CPU</b>", email.HtmlBody);
        Assert.Contains("&lt;script&gt;", email.HtmlBody);
        Assert.Contains("Acme &amp; Co", email.HtmlBody);
        Assert.Contains("https://rmm.test.example/alerts", email.HtmlBody);
    }

    [Fact]
    public async Task A_flood_to_one_address_never_holds_up_another_and_becomes_one_digest_with_the_severest_of_every_endpoint()
    {
        const int many = 6000;
        await _fixture.ClearOutboxAsync();
        var flooded = $"flood-{Guid.NewGuid():N}@test.example";
        var other = $"other-{Guid.NewGuid():N}@test.example";
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var noisy = NotificationDigest.Serialize(new DigestLine(NotificationEvent.Opened, AlertSeverity.Critical, "Noise", "WS-NOISY", "ACME", "Acme Ltd",
                "Main office", _fixture.Now, "https://rmm.test.example/endpoints/noisy"));
            // Older than the flood, so the newest alone would leave it out.
            var quiet = NotificationDigest.Serialize(new DigestLine(NotificationEvent.Opened, AlertSeverity.Critical, "Database is down", "SRV-QUIET", "ACME",
                "Acme Ltd", "Main office", _fixture.Now.AddMinutes(-9), "https://rmm.test.example/endpoints/quiet"));
            var template = OutboxEmails.Create(flooded, new EmailContent("Alert", "<p>x</p>", "x"), "alert.opened", _fixture.Now.AddMinutes(-9));
            template.DigestLine = noisy;
            db.OutboxEmails.Add(template);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TEMP TABLE copy AS SELECT o.* FROM "OutboxEmails" o, generate_series(1, {0}) WHERE o."Id" = {1};
                UPDATE copy SET "Id" = gen_random_uuid();
                INSERT INTO "OutboxEmails" SELECT * FROM copy;
                DROP TABLE copy;
                """, many - 1, template.Id);
            var late = OutboxEmails.Create(flooded, new EmailContent("Alert", "<p>x</p>", "x"), "alert.opened", _fixture.Now.AddMinutes(-8));
            late.DigestLine = quiet;
            db.OutboxEmails.Add(late);
            await db.SaveChangesAsync();
        }

        await QueueEmailsAsync(other, 12);

        await _fixture.Bundler().BundleEmailsAsync(10, CancellationToken.None);

        var emails = await EmailsToAsync(flooded);
        var digest = Assert.Single(emails, e => e.Category == NotificationDigest.Category);
        Assert.Equal(many + 1 - 5, emails.Count(e => e.BundledInto == digest.Id));
        Assert.StartsWith($"{many - 4} alert notifications from ", digest.Subject);
        Assert.Contains($"And {many - 4 - EmailTemplates.DigestMaxLines} more.", digest.TextBody);
        Assert.Contains("Database is down", digest.TextBody);
        Assert.Single(await EmailsToAsync(other), e => e.Category == NotificationDigest.Category);
        await _fixture.ClearOutboxAsync();
    }

    [Fact]
    public void A_digest_shows_the_severest_first_spread_over_the_endpoints_whatever_the_order()
    {
        var at = new DateTime(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc);
        DigestLine Of(string endpoint, AlertSeverity severity, int minute, NotificationEvent kind = NotificationEvent.Opened) =>
            new(kind, severity, $"{endpoint} {minute}", endpoint, "ACME", "Acme", "Main", at.AddMinutes(minute), "https://rmm.test.example/" + endpoint);
        var lines = Enumerable.Range(0, 400).Select(i => Of("noisy", AlertSeverity.Critical, i))
            .Append(Of("a", AlertSeverity.Critical, -50)).Append(Of("b", AlertSeverity.Critical, -60)).Append(Of("c", AlertSeverity.Warning, 500))
            .Append(Of("d", AlertSeverity.Critical, 501, NotificationEvent.Resolved)).ToList();
        for (var seed = 0; seed < 5; seed++)
        {
            var order = lines.ToArray();
            new Random(seed).Shuffle(order);
            var selection = new DigestSelection(5);
            foreach (var line in order)
            {
                selection.Add(line);
            }

            Assert.Equal(["a -50", "b -60", "noisy 397", "noisy 398", "noisy 399"], selection.Lines().Select(l => l.Title).Order(StringComparer.Ordinal));
        }
    }
}
