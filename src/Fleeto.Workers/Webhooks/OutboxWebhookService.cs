using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Notifications;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Common;
using Fleeto.Infrastructure.Email;
using Fleeto.Workers.Email;
using Fleeto.Workers.Hosting;
using Fleeto.Workers.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleeto.Workers.Webhooks;

/// <summary>
/// Delivers the webhook outbox with the same retry schedule as email (<see cref="OutboxEmailService.RetryDelay"/>) and gives
/// up after <see cref="MaxAttempts"/> attempts, keeping the last error. Every channel has its own circuit breaker, so one
/// receiver that is down does not hold up the others. Deliveries claimed by a pass move their next attempt ten minutes
/// ahead first, so a second workers process or a crash mid-pass cannot post the same delivery twice within that window;
/// receivers still get the same delivery id on every attempt and can drop duplicates.
/// <para>
/// A delivery whose channel was disabled or turned into an email channel before it went out is given up, not sent.
/// Woken by <c>fleeto_outbox_webhooks</c>, polls every 30 seconds.
/// </para>
/// <para>
/// Each pass first combines the alert notifications of Slack and Teams channels during a flood
/// (<see cref="NotificationBundler"/>, 0.6.0); generic webhooks are never combined. When combining fails, the notifications
/// go out one by one.
/// </para>
/// </summary>
public sealed class OutboxWebhookService : WorkerLoop
{
    public const int MaxAttempts = WebhookTargets.MaxDeliveryAttempts;
    /// <summary>Channels delivered to at the same time; within a channel deliveries go one by one.</summary>
    internal const int MaxChannelsAtOnce = 8;

    private static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(10);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly IWebhookSender _sender;
    private readonly NotificationBundler _bundler;
    private readonly ISecretProtector _protector;
    private readonly WebhookOptions _options;
    private readonly Dictionary<Guid, CircuitBreaker> _breakers = [];
    private IDisposable? _subscription;

    public OutboxWebhookService(IFleetoDbContextFactory dbFactory, INotificationBus bus, IWebhookSender sender, NotificationBundler bundler,
        ISecretProtector protector, IOptions<WebhookOptions> options, WorkerHeartbeat heartbeat, TimeProvider time, ILogger<OutboxWebhookService> logger)
        : base("outbox-webhook", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _sender = sender;
        _bundler = bundler;
        _protector = protector;
        _options = options.Value;
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);

    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(30);

    protected override void OnStarting() =>
        _subscription = _bus.Subscribe(NotificationChannels.OutboxWebhooks, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });

    protected override void OnStopping() => _subscription?.Dispose();

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken) =>
        (await DeliverPassAsync(cancellationToken)).More;

    private CircuitBreaker BreakerFor(Guid channelId)
    {
        if (!_breakers.TryGetValue(channelId, out var breaker))
        {
            breaker = new CircuitBreaker(_options.CircuitBreakerFailures, TimeSpan.FromMinutes(_options.CircuitBreakerPauseMinutes), Time);
            _breakers[channelId] = breaker;
        }

        return breaker;
    }

    /// <summary>Gives every channel with due deliveries one turn. Returns the number attempted.</summary>
    public async Task<int> DeliverPendingAsync(CancellationToken cancellationToken) => (await DeliverPassAsync(cancellationToken)).Attempted;

    private async Task<(int Attempted, bool More)> DeliverPassAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _bundler.BundleWebhooksAsync(MaxAttempts, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Combining chat notifications failed; they go out one by one");
        }

        var now = Time.GetUtcNow().UtcDateTime;
        var paused = _breakers.Where(b => b.Value.IsOpen).Select(b => b.Key).ToArray();
        List<Guid> due;
        await using (var db = _dbFactory.CreateSystem())
        {
            due = await db.OutboxWebhooks.AsNoTracking()
                .Where(w => w.SentAt == null && w.Attempts < MaxAttempts && w.NextAttemptAt <= now && !paused.Contains(w.NotificationChannelId))
                .GroupBy(w => w.NotificationChannelId)
                .OrderBy(g => g.Min(w => w.NextAttemptAt))
                .Select(g => g.Key)
                .ToListAsync(cancellationToken);
        }

        // Every channel gets its own turn: many deliveries of one channel, or a receiver that answers slowly, never hold up the others.
        var turns = due.Select(id => (Id: id, Breaker: BreakerFor(id))).ToList();
        var (attempted, more) = (0, 0);
        await Parallel.ForEachAsync(turns, new ParallelOptions { MaxDegreeOfParallelism = MaxChannelsAtOnce, CancellationToken = cancellationToken },
            async (turn, _) =>
            {
                var result = await DeliverChannelAsync(turn.Id, turn.Breaker, now, cancellationToken);
                Interlocked.Add(ref attempted, result.Attempted);
                if (result.More)
                {
                    Interlocked.Increment(ref more);
                }
            });
        return (attempted, more > 0);
    }

    /// <summary>
    /// The turn of one channel: its oldest due deliveries, one after the other, at most <see cref="WebhookOptions.BatchSize"/> and no new one
    /// after <see cref="WebhookOptions.ChannelTurnSeconds"/>. More is true when deliveries wait for its next turn.
    /// </summary>
    private async Task<(int Attempted, bool More)> DeliverChannelAsync(Guid channelId, CircuitBreaker breaker, DateTime now, CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(1, _options.BatchSize);
        await using var db = _dbFactory.CreateSystem();
        var dueIds = await db.OutboxWebhooks.AsNoTracking()
            .Where(w => w.NotificationChannelId == channelId && w.SentAt == null && w.Attempts < MaxAttempts && w.NextAttemptAt <= now)
            .OrderBy(w => w.NextAttemptAt).ThenBy(w => w.CreatedAt)
            .Select(w => w.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        // Truncated to PostgreSQL's microsecond precision so the equality below matches the stored value.
        var claimUntil = new DateTime((now + ClaimDuration).Ticks - (now + ClaimDuration).Ticks % 10, DateTimeKind.Utc);
        await db.OutboxWebhooks
            .Where(w => dueIds.Contains(w.Id) && w.SentAt == null && w.NextAttemptAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.NextAttemptAt, claimUntil), cancellationToken);
        var deliveries = await db.OutboxWebhooks.AsNoTracking()
            .Where(w => dueIds.Contains(w.Id) && w.SentAt == null && w.NextAttemptAt == claimUntil)
            .OrderBy(w => w.CreatedAt)
            .ToListAsync(cancellationToken);

        var channel = await db.NotificationChannels.AsNoTracking()
            .Where(c => c.Id == channelId)
            .Select(c => new { c.Id, c.Name, c.Enabled, c.Type, c.WebhookFormat, c.EncryptedWebhook })
            .SingleOrDefaultAsync(cancellationToken);
        WebhookTarget? target = null;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var attempted = 0;
        foreach (var delivery in deliveries)
        {
            if (attempted > 0 && elapsed.Elapsed >= TimeSpan.FromSeconds(_options.ChannelTurnSeconds))
            {
                // The turn is over: the rest is due again, with its own number of attempts.
                var left = deliveries.SkipWhile(d => d.Id != delivery.Id).Select(d => d.Id).ToList();
                await db.OutboxWebhooks.Where(w => left.Contains(w.Id) && w.SentAt == null && w.NextAttemptAt == claimUntil)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.NextAttemptAt, now), CancellationToken.None);
                return (attempted, true);
            }

            if (breaker.IsOpen)
            {
                // Release the claim so the delivery goes out as soon as the channel's pause ends.
                var resumeAt = (breaker.OpenUntil ?? Time.GetUtcNow()).UtcDateTime;
                await db.OutboxWebhooks.Where(w => w.Id == delivery.Id && w.SentAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.NextAttemptAt, resumeAt), CancellationToken.None);
                continue;
            }

            if (channel is not { Enabled: true } ||
                channel is not { Type: NotificationChannelType.Webhook, WebhookFormat: not null, EncryptedWebhook: not null })
            {
                await RecordFailureAsync(db, delivery, new WebhookDeliveryException("The channel was disabled or changed before delivery.", permanent: true),
                    null, CancellationToken.None);
                continue;
            }

            attempted++;
            try
            {
                if (target is null)
                {
                    try
                    {
                        target = WebhookTargets.Unprotect(_protector, channel.Id, channel.EncryptedWebhook);
                    }
                    catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException or System.Text.Json.JsonException)
                    {
                        throw new WebhookDeliveryException("The stored webhook URL could not be decrypted. Enter the URL again in Settings, Notification channels.",
                            permanent: true, ex);
                    }
                }

                var headers = new List<KeyValuePair<string, string>>
                {
                    new(WebhookTargets.EventHeader, delivery.Category),
                    new(WebhookTargets.DeliveryHeader, delivery.Id.ToString("D"))
                };
                if (channel.WebhookFormat == WebhookFormat.Generic && !string.IsNullOrEmpty(target.SigningSecret))
                {
                    headers.Add(new(WebhookTargets.SignatureHeader, WebhookTargets.Sign(target.SigningSecret, Time.GetUtcNow(), delivery.Payload)));
                }

                await _sender.SendAsync(new Uri(target.Url), delivery.Payload, headers, cancellationToken);
                breaker.RecordSuccess();
                var sentAt = Time.GetUtcNow().UtcDateTime;
                await db.OutboxWebhooks.Where(w => w.Id == delivery.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(w => w.SentAt, sentAt)
                        .SetProperty(w => w.Attempts, w => w.Attempts + 1)
                        .SetProperty(w => w.LastError, (string?)null), CancellationToken.None);
            }
            catch (WebhookDeliveryException ex)
            {
                await RecordFailureAsync(db, delivery, ex, breaker, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RecordFailureAsync(db, delivery, new WebhookDeliveryException("Posting the webhook failed: " + ex.Message, permanent: false, ex),
                    breaker, CancellationToken.None);
            }
        }

        return (attempted, !breaker.IsOpen && dueIds.Count >= batchSize);
    }

    private async Task RecordFailureAsync(FleetoDbContext db, OutboxWebhook delivery, WebhookDeliveryException failure, CircuitBreaker? breaker,
        CancellationToken cancellationToken)
    {
        var attempts = failure.IsPermanent ? MaxAttempts : delivery.Attempts + 1;
        var nextAttemptAt = Time.GetUtcNow().UtcDateTime + OutboxEmailService.RetryDelay(attempts);
        var error = OutboxEmails.Truncate(failure.Message, 1000);

        await db.OutboxWebhooks.Where(w => w.Id == delivery.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.Attempts, attempts)
                .SetProperty(w => w.NextAttemptAt, nextAttemptAt)
                .SetProperty(w => w.LastError, error), cancellationToken);

        if (!failure.IsPermanent && breaker is not null && breaker.RecordFailure())
        {
            Logger.LogWarning("Webhook delivery to channel {ChannelId} failed {Failures} times in a row; pausing the channel for {Minutes} minutes. Last error: {Error}",
                delivery.NotificationChannelId, _options.CircuitBreakerFailures, _options.CircuitBreakerPauseMinutes, error);
        }

        if (attempts >= MaxAttempts)
        {
            Logger.LogWarning("Gave up on webhook delivery {DeliveryId} after {Attempts} attempt(s): {Error}", delivery.Id, attempts, error);
        }
        else
        {
            Logger.LogInformation("Webhook delivery {DeliveryId} failed (attempt {Attempts}); next attempt at {NextAttemptAt:O}: {Error}",
                delivery.Id, attempts, nextAttemptAt, error);
        }
    }
}
