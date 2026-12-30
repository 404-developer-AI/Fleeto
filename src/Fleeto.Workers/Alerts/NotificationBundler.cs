using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Email;
using Fleeto.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Alerts;

/// <summary>
/// Combines alert notifications during a flood (0.6.0; the rule is <see cref="NotificationDigest"/>). Runs at the start of every
/// pass of the email and webhook outbox, before anything is sent: per email address, and per Slack or Teams channel, it lets the
/// first notifications of a window through on their own, writes the rest into one digest in the same outbox, or postpones them
/// until the next digest may go out. A combined notification is marked with the digest it went into and counts as done; the
/// digest is delivered, retried and given up like any other row, so nothing is lost or sent twice.
/// </summary>
public sealed class NotificationBundler
{
    // One bundling pass at a time over every workers process, so two passes cannot both make a digest of the same rows.
    private const long BundleLockKey = 0x466C744469676573; // "FltDiges"

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<NotificationBundler> _logger;

    public NotificationBundler(IFleetoDbContextFactory dbFactory, TimeProvider time, ILogger<NotificationBundler> logger)
    {
        _dbFactory = dbFactory;
        _time = time;
        _logger = logger;
    }

    /// <summary>Bundles the waiting alert emails. Returns the number of digests written.</summary>
    public async Task<int> BundleEmailsAsync(int maxAttempts, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({BundleLockKey})", cancellationToken);

        // Counted and handled per address, however many wait: a flood to one address never holds up the notifications of the others.
        var due = db.OutboxEmails
            .Where(e => e.SentAt == null && e.DigestLine != null && e.BundledInto == null && e.Attempts < maxAttempts && e.NextAttemptAt <= now);
        var waiting = await due.GroupBy(e => e.ToAddress).Select(g => new { Address = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        if (waiting.Count == 0)
        {
            return 0;
        }

        var addresses = waiting.Select(w => w.Address).ToList();
        var windowStart = now - NotificationDigest.Window;
        // Bounded by CreatedAt so the (ToAddress, CreatedAt) index serves it; a notification sent in the window was created in the last day.
        var recent = await db.OutboxEmails.AsNoTracking()
            .Where(e => addresses.Contains(e.ToAddress) && e.CreatedAt >= now.AddDays(-1) && e.BundledInto == null &&
                        (e.DigestLine != null || e.Category == NotificationDigest.Category) &&
                        (e.SentAt >= windowStart || (e.Category == NotificationDigest.Category && e.CreatedAt >= windowStart)))
            .Select(e => new Recent(e.ToAddress, e.Category == NotificationDigest.Category, e.CreatedAt))
            .ToListAsync(cancellationToken);

        InstanceInfo? instance = null;
        var digests = 0;
        foreach (var group in waiting)
        {
            var sent = recent.Where(r => r.Target == group.Address).ToList();
            var decision = NotificationDigest.Decide(sent.Count, sent.Where(r => r.IsDigest).Select(r => (DateTime?)r.CreatedAt).Max(), group.Count, now);
            if (group.Count <= decision.Individually)
            {
                continue;
            }

            var ofAddress = due.Where(e => e.ToAddress == group.Address);
            var alone = await ofAddress.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).Take(decision.Individually).Select(e => e.Id).ToListAsync(cancellationToken);
            var rest = ofAddress.Where(e => !alone.Contains(e.Id));
            if (!decision.BundleNow)
            {
                var until = decision.PostponeUntil!.Value;
                await rest.ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, until), cancellationToken);
                continue;
            }

            // Marked first and read by that mark, so the digest holds exactly what it replaces.
            var digestId = Guid.NewGuid();
            var total = await rest.ExecuteUpdateAsync(s => s.SetProperty(e => e.BundledInto, digestId).SetProperty(e => e.SentAt, now), cancellationToken);
            var lines = await SelectAsync(db.OutboxEmails.AsNoTracking().Where(e => e.ToAddress == group.Address && e.BundledInto == digestId)
                .Select(e => e.DigestLine), EmailTemplates.DigestMaxLines, cancellationToken);
            instance ??= await InstanceQueries.GetInstanceAsync(db, cancellationToken);
            var digest = OutboxEmails.Create(group.Address, EmailTemplates.AlertDigest(instance.Fqdn, lines, instance.AlertsUrl, total),
                NotificationDigest.Category, now);
            digest.Id = digestId;
            db.OutboxEmails.Add(digest);
            await db.SaveChangesAsync(cancellationToken);
            digests++;
        }

        await transaction.CommitAsync(cancellationToken);
        if (digests > 0)
        {
            _logger.LogInformation("Combined waiting alert emails into {Digests} digest(s)", digests);
        }

        return digests;
    }

    /// <summary>Bundles the waiting alert notifications of Slack and Teams channels. Returns the number of digests written.</summary>
    public async Task<int> BundleWebhooksAsync(int maxAttempts, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({BundleLockKey})", cancellationToken);

        var due = db.OutboxWebhooks
            .Where(w => w.SentAt == null && w.DigestLine != null && w.BundledInto == null && w.Attempts < maxAttempts && w.NextAttemptAt <= now);
        var waiting = await due.GroupBy(w => w.NotificationChannelId).Select(g => new { ChannelId = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        if (waiting.Count == 0)
        {
            return 0;
        }

        var channelIds = waiting.Select(w => w.ChannelId).ToList();
        var formats = await db.NotificationChannels.AsNoTracking()
            .Where(c => channelIds.Contains(c.Id) && c.WebhookFormat != null)
            .ToDictionaryAsync(c => c.Id, c => c.WebhookFormat!.Value, cancellationToken);
        var windowStart = now - NotificationDigest.Window;
        var recent = await db.OutboxWebhooks.AsNoTracking()
            .Where(w => channelIds.Contains(w.NotificationChannelId) && w.CreatedAt >= now.AddDays(-1) && w.BundledInto == null &&
                        (w.DigestLine != null || w.Category == NotificationDigest.Category) &&
                        (w.SentAt >= windowStart || (w.Category == NotificationDigest.Category && w.CreatedAt >= windowStart)))
            .Select(w => new { w.NotificationChannelId, IsDigest = w.Category == NotificationDigest.Category, w.CreatedAt })
            .ToListAsync(cancellationToken);

        InstanceInfo? instance = null;
        var digests = 0;
        foreach (var group in waiting)
        {
            // A generic channel never gets a digest; a channel that changed format since is left to the outbox, which gives it up.
            if (!formats.TryGetValue(group.ChannelId, out var format) || format == WebhookFormat.Generic)
            {
                continue;
            }

            var sent = recent.Where(r => r.NotificationChannelId == group.ChannelId).ToList();
            var decision = NotificationDigest.Decide(sent.Count, sent.Where(r => r.IsDigest).Select(r => (DateTime?)r.CreatedAt).Max(), group.Count, now);
            if (group.Count <= decision.Individually)
            {
                continue;
            }

            var ofChannel = due.Where(w => w.NotificationChannelId == group.ChannelId);
            var alone = await ofChannel.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Take(decision.Individually).Select(w => w.Id).ToListAsync(cancellationToken);
            var rest = ofChannel.Where(w => !alone.Contains(w.Id));
            if (!decision.BundleNow)
            {
                var until = decision.PostponeUntil!.Value;
                await rest.ExecuteUpdateAsync(s => s.SetProperty(w => w.NextAttemptAt, until), cancellationToken);
                continue;
            }

            var digestId = Guid.NewGuid();
            var total = await rest.ExecuteUpdateAsync(s => s.SetProperty(w => w.BundledInto, digestId).SetProperty(w => w.SentAt, now), cancellationToken);
            var lines = await SelectAsync(db.OutboxWebhooks.AsNoTracking().Where(w => w.NotificationChannelId == group.ChannelId && w.BundledInto == digestId)
                .Select(w => w.DigestLine), WebhookPayloads.DigestMaxLines, cancellationToken);
            instance ??= await InstanceQueries.GetInstanceAsync(db, cancellationToken);
            db.OutboxWebhooks.Add(new OutboxWebhook
            {
                Id = digestId,
                NotificationChannelId = group.ChannelId,
                Category = NotificationDigest.Category,
                Payload = WebhookPayloads.Digest(format, lines, instance.AlertsUrl, total),
                NextAttemptAt = now,
                CreatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
            digests++;
        }

        await transaction.CommitAsync(cancellationToken);
        if (digests > 0)
        {
            _logger.LogInformation("Combined waiting chat notifications into {Digests} digest(s)", digests);
        }

        return digests;
    }

    /// <summary>The lines a digest shows, read one by one so a flood never fills the memory of the workers.</summary>
    private static async Task<IReadOnlyList<DigestLine>> SelectAsync(IQueryable<string?> stored, int max, CancellationToken cancellationToken)
    {
        var selection = new DigestSelection(max);
        await foreach (var json in stored.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (NotificationDigest.Deserialize(json) is { } line)
            {
                selection.Add(line);
            }
        }

        return selection.Lines();
    }

    private sealed record Recent(string Target, bool IsDigest, DateTime CreatedAt);
}
