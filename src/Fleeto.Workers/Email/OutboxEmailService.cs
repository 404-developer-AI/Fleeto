using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Email;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Fleeto.Workers.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleeto.Workers.Email;

/// <summary>
/// Delivers the email outbox. Retries with backoff (1 min, 5 min, 15 min, 1 h, then every 6 h) and gives up after
/// <see cref="MaxAttempts"/> attempts, keeping the last error. After consecutive delivery failures a circuit breaker
/// pauses delivery, so a dead mail server is not hammered. Woken by <c>fleeto_outbox_emails</c>, polls every 30 seconds.
/// <para>
/// A pass claims its emails by moving their next attempt ten minutes ahead before sending, so a second workers process
/// or a crash mid-pass cannot send the same email twice within that window.
/// </para>
/// <para>
/// Each pass first combines alert emails during a flood (<see cref="NotificationBundler"/>, 0.6.0). When that fails, the
/// emails go out one by one: a digest is a courtesy, delivery is not.
/// </para>
/// </summary>
public sealed class OutboxEmailService : WorkerLoop
{
    public const int MaxAttempts = 10;
    private static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(10);

    /// <summary>Notifications of a refused digest that go out per minute.</summary>
    internal const int ReleasedPerMinute = 20;

    private static readonly TimeSpan NotConfiguredLogInterval = TimeSpan.FromHours(1);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly IEmailTransportFactory _transports;
    private readonly NotificationBundler _bundler;
    private readonly EmailOptions _options;
    private readonly CircuitBreaker _breaker;
    private DateTimeOffset _lastNotConfiguredLog = DateTimeOffset.MinValue;
    private IDisposable? _subscription;

    public OutboxEmailService(IFleetoDbContextFactory dbFactory, INotificationBus bus, IEmailTransportFactory transports,
        NotificationBundler bundler, IOptions<EmailOptions> options, WorkerHeartbeat heartbeat, TimeProvider time, ILogger<OutboxEmailService> logger)
        : base("outbox-email", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _transports = transports;
        _bundler = bundler;
        _options = options.Value;
        _breaker = new CircuitBreaker(_options.CircuitBreakerFailures, TimeSpan.FromMinutes(_options.CircuitBreakerPauseMinutes), time);
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);

    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(30);

    protected override void OnStarting() =>
        _subscription = _bus.Subscribe(NotificationChannels.OutboxEmails, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });

    protected override void OnStopping() => _subscription?.Dispose();

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken) =>
        await DeliverPendingAsync(cancellationToken) >= Math.Max(1, _options.BatchSize) && !_breaker.IsOpen;

    /// <summary>
    /// The due time from which on an email or webhook with the most attempts was given up at <paramref name="time"/> or later: giving up
    /// sets the next attempt as any failure does, so that time tells when it happened.
    /// </summary>
    public static DateTime GivenUpSince(DateTime time) => time + RetryDelay(MaxAttempts);

    /// <summary>Delay before the next attempt after <paramref name="attempts"/> failed attempts.</summary>
    public static TimeSpan RetryDelay(int attempts) => attempts switch
    {
        <= 1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(5),
        3 => TimeSpan.FromMinutes(15),
        4 => TimeSpan.FromHours(1),
        _ => TimeSpan.FromHours(6)
    };

    /// <summary>When the mail server last took a message; null after a start.</summary>
    private DateTime? _lastAcceptedAt;

    /// <summary>When the messages were refused that the server gave no clear reason for; a start forgets them, which only costs an attempt.</summary>
    private readonly Dictionary<Guid, DateTime> _suspected = [];

    /// <summary>Attempts one batch of due emails. Returns the number attempted.</summary>
    public async Task<int> DeliverPendingAsync(CancellationToken cancellationToken)
    {
        if (_breaker.IsOpen)
        {
            return 0;
        }

        try
        {
            await _bundler.BundleEmailsAsync(MaxAttempts, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Combining alert emails failed; they go out one by one");
        }

        var batchSize = Math.Max(1, _options.BatchSize);
        var now = Time.GetUtcNow().UtcDateTime;

        await using var db = _dbFactory.CreateSystem();
        var dueIds = await db.OutboxEmails.AsNoTracking()
            .Where(e => e.SentAt == null && e.Attempts < MaxAttempts && e.NextAttemptAt <= now)
            .OrderBy(e => e.NextAttemptAt)
            .Select(e => e.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        if (dueIds.Count == 0)
        {
            return 0;
        }

        await using var session = await _transports.CreateSessionAsync(cancellationToken);
        if (session is null)
        {
            if (Time.GetUtcNow() - _lastNotConfiguredLog >= NotConfiguredLogInterval)
            {
                Logger.LogWarning("Email is not configured: {Count} or more email(s) are waiting. Configure SMTP in Settings, Email", dueIds.Count);
                _lastNotConfiguredLog = Time.GetUtcNow();
            }

            return 0;
        }

        // Truncated to PostgreSQL's microsecond precision so the equality below matches the stored value.
        var claimUntil = TruncateToMicroseconds(now + ClaimDuration);
        await db.OutboxEmails
            .Where(e => dueIds.Contains(e.Id) && e.SentAt == null && e.NextAttemptAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, claimUntil), cancellationToken);
        var emails = await db.OutboxEmails.AsNoTracking()
            .Where(e => dueIds.Contains(e.Id) && e.SentAt == null && e.NextAttemptAt == claimUntil)
            .OrderBy(e => e.CreatedAt)
            .ToListAsync(cancellationToken);

        var attempted = 0;
        foreach (var email in emails)
        {
            if (_breaker.IsOpen)
            {
                // Release the rest of the claim so these emails go out as soon as the pause ends.
                var remaining = emails.Skip(attempted).Select(e => e.Id).ToList();
                var resumeAt = (_breaker.OpenUntil ?? Time.GetUtcNow()).UtcDateTime;
                await db.OutboxEmails.Where(e => remaining.Contains(e.Id) && e.SentAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, resumeAt), CancellationToken.None);
                break;
            }

            attempted++;
            try
            {
                await session.SendAsync(email, cancellationToken);
                _breaker.RecordSuccess();
                var sentAt = Time.GetUtcNow().UtcDateTime;
                _lastAcceptedAt = sentAt;
                _suspected.Remove(email.Id);
                await db.OutboxEmails.Where(e => e.Id == email.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(e => e.SentAt, sentAt)
                        .SetProperty(e => e.Attempts, e => e.Attempts + 1)
                        .SetProperty(e => e.LastError, (string?)null), CancellationToken.None);
            }
            catch (EmailDeliveryException ex)
            {
                await RecordFailureAsync(db, email.Id, email.Attempts, ex, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RecordFailureAsync(db, email.Id, email.Attempts,
                    new EmailDeliveryException("Sending failed: " + ex.Message, permanent: false, ex), CancellationToken.None);
            }
        }

        return attempted;
    }

    /// <summary>
    /// The mail server refused what a digest says: the notifications it replaced, of other clients too, go out by themselves after all, so
    /// only the one with the refused text is lost. Spread over time, so they never crowd out other email.
    /// </summary>
    private async Task ReleaseDigestAsync(FleetoDbContext db, Guid digestId, CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        // Without a digest line they are not combined again.
        var released = await db.Database.ExecuteSqlAsync($"""
            UPDATE "OutboxEmails" e
            SET "SentAt" = NULL, "BundledInto" = NULL, "DigestLine" = NULL, "NextAttemptAt" = {now} + ((r.n - 1) / {ReleasedPerMinute}) * interval '1 minute'
            FROM (SELECT "Id", row_number() OVER (ORDER BY "CreatedAt", "Id") AS n FROM "OutboxEmails" WHERE "BundledInto" = {digestId}) r
            WHERE e."Id" = r."Id"
            """, cancellationToken);
        if (released > 0)
        {
            Logger.LogWarning("The mail server refused digest {EmailId}; the {Count} notifications it replaced are sent one by one", digestId, released);
        }
    }

    private static DateTime TruncateToMicroseconds(DateTime value) =>
        new(value.Ticks - value.Ticks % 10, DateTimeKind.Utc);

    private async Task RecordFailureAsync(FleetoDbContext db, Guid emailId, int previousAttempts, EmailDeliveryException failure,
        CancellationToken cancellationToken)
    {
        // The server took another message after it refused this one: the sender and the account are fine, so it is about this message.
        var refusedContent = failure.ContentRefused ||
                             (failure.ContentSuspected && _suspected.TryGetValue(emailId, out var refusedAt) && _lastAcceptedAt > refusedAt);
        var attempts = failure.IsPermanent || refusedContent ? MaxAttempts : previousAttempts + 1;
        var nextAttemptAt = Time.GetUtcNow().UtcDateTime + RetryDelay(attempts);
        var error = OutboxEmails.Truncate(failure.Message, 1000);

        await db.OutboxEmails.Where(e => e.Id == emailId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Attempts, attempts)
                .SetProperty(e => e.NextAttemptAt, nextAttemptAt)
                .SetProperty(e => e.LastError, error), cancellationToken);

        if (failure.ContentSuspected && attempts < MaxAttempts)
        {
            _suspected.TryAdd(emailId, Time.GetUtcNow().UtcDateTime);
        }
        else
        {
            _suspected.Remove(emailId);
        }

        if (refusedContent || (failure.ContentSuspected && attempts >= MaxAttempts))
        {
            await ReleaseDigestAsync(db, emailId, cancellationToken);
        }

        if (failure is { IsPermanent: false, RecipientOnly: false, ContentSuspected: false } && _breaker.RecordFailure())
        {
            Logger.LogWarning("Email delivery failed {Failures} times in a row; pausing delivery for {Minutes} minutes. Last error: {Error}",
                _options.CircuitBreakerFailures, _options.CircuitBreakerPauseMinutes, error);
        }

        if (attempts >= MaxAttempts)
        {
            Logger.LogWarning("Gave up on email {EmailId} after {Attempts} attempt(s): {Error}", emailId, attempts, error);
        }
        else
        {
            Logger.LogInformation("Email {EmailId} failed (attempt {Attempts}); next attempt at {NextAttemptAt:O}: {Error}",
                emailId, attempts, nextAttemptAt, error);
        }
    }
}
