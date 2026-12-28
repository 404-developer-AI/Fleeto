using Fleeto.Core.Domain;
using System.Net;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Core.Performance;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Performance;
using Fleeto.Signer.Keys;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Fleeto.Signer.Processing;

/// <summary>What happened to one claimed request.</summary>
public enum ProcessStatus
{
    /// <summary>Nothing to claim: no pending request, or another signer holds it.</summary>
    NothingClaimed,
    Completed,
    Refused,
    Failed,
    /// <summary>Over the rate limit; the request stays Pending for a later attempt.</summary>
    RateLimited
}

public sealed record ProcessResult(ProcessStatus Status, Guid? RequestId = null, SigningRequestKind? Kind = null);

public sealed record BatchResult(int Handled, int RateLimited);

/// <summary>
/// Claims pending signing requests and runs them through their handler, one transaction per request.
/// <para>
/// Claiming uses <c>FOR UPDATE SKIP LOCKED</c>, so several signer processes can run side by side and a request is
/// signed once. The row lock is held until the state change commits; the handler's writes and the state change
/// commit together, so a crash in between leaves the request Pending and nothing half-done.
/// </para>
/// </summary>
public sealed class SigningRequestProcessor
{
    public const int BatchSize = 20;

    /// <summary>Requesters give up after 30 seconds; anything this old has no one waiting for it.</summary>
    public static readonly TimeSpan MaxRequestAge = TimeSpan.FromMinutes(5);

    /// <summary>Rate-limited enrollments and renewals older than this are refused; the agent retries on its own.</summary>
    public static readonly TimeSpan RateLimitedRefusalAge = TimeSpan.FromSeconds(60);

    public const string ExpiredReason = "The request expired before it could be signed. Try again.";
    public const string FailedReason = "The signer could not process the request. See the signer log.";
    public const string TooManyRequestsReason = "Too many requests; the agent will retry.";
    public const string UnknownKindReason =
        "The signer does not handle this kind of request. Check that the gateway, workers and signer run the same version.";

    private const string HandlerSavepoint = "fleeto_signer_handler";
    private const string SignerActor = "fleeto-signer";

    private static readonly string[] KnownKinds = Enum.GetNames<SigningRequestKind>();
    private static readonly IReadOnlySet<SigningRequestKind> NoKinds = new HashSet<SigningRequestKind>();

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly SignerKeyRing _keyRing;
    private readonly IReadOnlyDictionary<SigningRequestKind, ISigningRequestHandler> _handlers;
    private readonly SigningRateLimiter _rateLimiter;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;
    private readonly ILogger<SigningRequestProcessor> _logger;

    public SigningRequestProcessor(IFleetoDbContextFactory dbFactory, SignerKeyRing keyRing, IEnumerable<ISigningRequestHandler> handlers,
        SigningRateLimiter rateLimiter, INotificationBus bus, TimeProvider time, ILogger<SigningRequestProcessor> logger)
    {
        _dbFactory = dbFactory;
        _keyRing = keyRing;
        _handlers = handlers.ToDictionary(h => h.Kind);
        _rateLimiter = rateLimiter;
        _bus = bus;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Certificate requests an agent waits for: one that waited longer than <see cref="RateLimitedRefusalAge"/> for its rate limit is refused,
    /// because nobody waits for the answer any more. The claim query and the refusal read this one set: a kind in only one of them is
    /// claimed again and again and holds up every other kind.
    /// </summary>
    private static readonly IReadOnlySet<SigningRequestKind> RefusedWhenOldKinds = new HashSet<SigningRequestKind>
    {
        SigningRequestKind.AgentEnrollment, SigningRequestKind.AgentRenewal, SigningRequestKind.AgentRecovery, SigningRequestKind.WatchdogCertificate
    };

    /// <summary>
    /// Handles up to <see cref="BatchSize"/> pending requests, oldest first. A kind that hits its rate limit is left
    /// out for the rest of the batch (certificate requests older than a minute stay eligible, to be refused).
    /// </summary>
    public async Task<BatchResult> ProcessBatchAsync(CancellationToken cancellationToken = default)
    {
        var waitingKinds = new HashSet<SigningRequestKind>();
        var youngOnlyKinds = new HashSet<SigningRequestKind>();
        var handled = 0;
        var rateLimited = 0;

        // Bounded: every rate-limited result removes (part of) a kind from the query, so the extra attempts are few.
        for (var attempt = 0; handled < BatchSize && attempt < BatchSize * 2; attempt++)
        {
            var result = await ProcessNextAsync(null, waitingKinds, youngOnlyKinds, cancellationToken);
            if (result.Status == ProcessStatus.NothingClaimed)
            {
                break;
            }

            if (result.Status == ProcessStatus.RateLimited)
            {
                rateLimited++;
                if (result.Kind is { } refusable && RefusedWhenOldKinds.Contains(refusable))
                {
                    youngOnlyKinds.Add(refusable);
                }
                else if (result.Kind is { } kind)
                {
                    waitingKinds.Add(kind);
                }

                continue;
            }

            handled++;
        }

        return new BatchResult(handled, rateLimited);
    }

    /// <summary>Claims and handles one specific request, if it is still pending and not held by another signer.</summary>
    public Task<ProcessResult> ProcessRequestAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        ProcessNextAsync(requestId, NoKinds, NoKinds, cancellationToken);

    private async Task<ProcessResult> ProcessNextAsync(Guid? requestId, IReadOnlySet<SigningRequestKind> waitingKinds,
        IReadOnlySet<SigningRequestKind> youngOnlyKinds, CancellationToken cancellationToken)
    {
        if (!_keyRing.IsLoaded)
        {
            throw new InvalidOperationException("The signer keys are not loaded; requests cannot be processed.");
        }

        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var claimTime = _time.GetUtcNow().UtcDateTime;
        if (await ClaimAsync(db, requestId, waitingKinds, youngOnlyKinds, claimTime - RateLimitedRefusalAge, cancellationToken) is not { } claimed)
        {
            return new ProcessResult(ProcessStatus.NothingClaimed);
        }

        SigningRequest request;
        try
        {
            request = await db.SigningRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == claimed, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NpgsqlException { IsTransient: true })
        {
            // A row that cannot be read must not stay at the front of the queue: every other request waits behind it.
            _logger.LogError(ex, "Could not read signing request {RequestId}", claimed);
            await transaction.DisposeAsync();
            await MarkFailedAsync(claimed, cancellationToken);
            return new ProcessResult(ProcessStatus.Failed, claimed);
        }

        return await MeasureAsync(request.Kind, claimTime - request.CreatedAt,
            () => HandleClaimedAsync(db, transaction, request, cancellationToken));
    }

    /// <summary>
    /// The performance monitor (0.7.0, PERFORMANCE.md §4.7): per request kind the time it waited to be claimed, the time to decide
    /// and sign it, and its outcome. No payloads, no users, no endpoints.
    /// </summary>
    private static async Task<ProcessResult> MeasureAsync(SigningRequestKind kind, TimeSpan waited, Func<Task<ProcessResult>> handle)
    {
        var recorder = Perf.Recorder;
        var name = kind.ToString();
        recorder.Record(PerfCollector.Signer, PerfKind.Signing, name, "wait", Math.Max(0, waited.TotalMilliseconds));
        var scope = PerfContext.Begin(PerfKeys.SignerSource(name));
        var outcome = "failed";
        try
        {
            var result = await handle();
            outcome = result.Status switch
            {
                ProcessStatus.Completed => "completed",
                ProcessStatus.Refused => "refused",
                ProcessStatus.RateLimited => "rate-limited",
                _ => "failed"
            };
            return result;
        }
        finally
        {
            recorder.Complete(PerfCollector.Signer, PerfKind.Signing, name, outcome, scope, error: outcome == "failed");
        }
    }

    private async Task<ProcessResult> HandleClaimedAsync(FleetoDbContext db, IDbContextTransaction transaction, SigningRequest request,
        CancellationToken cancellationToken)
    {
        var id = request.Id;
        var kind = request.Kind;
        try
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var age = now - request.CreatedAt;
            SigningOutcome outcome;

            if (!_handlers.TryGetValue(kind, out ISigningRequestHandler? handler))
            {
                outcome = SigningOutcome.Refused(UnknownKindReason);
            }
            // Configs are computed from the database, not from the request, so an old config request is still correct
            // to serve; refusing it after an outage would leave endpoints on a stale configuration. The uninstall command of a
            // deleted endpoint (0.6.0) is the same: the endpoint is gone, and a refusal would leave its agent behind.
            else if (kind is not (SigningRequestKind.AgentConfig or SigningRequestKind.AgentUninstall) && age > MaxRequestAge)
            {
                outcome = SigningOutcome.Refused(ExpiredReason);
            }
            // Before the shared slot is taken, and never left waiting: one endpoint cannot hold up the certificates of the others.
            else if (!_rateLimiter.HasRoomFor(kind, request.SubjectId, now))
            {
                outcome = SigningOutcome.Refused(TooManyRequestsReason);
            }
            else if (!_rateLimiter.TryAcquire(kind, now))
            {
                if (RefusedWhenOldKinds.Contains(kind) && age > RateLimitedRefusalAge)
                {
                    outcome = SigningOutcome.Refused(TooManyRequestsReason);
                }
                else
                {
                    await transaction.RollbackAsync(cancellationToken);
                    _logger.LogDebug("Rate limit reached for {Kind}; request {RequestId} stays pending", kind, id);
                    return new ProcessResult(ProcessStatus.RateLimited, id, kind);
                }
            }
            else
            {
                _rateLimiter.Count(kind, request.SubjectId, now);
                (request, outcome) = await RunHandlerAsync(db, transaction, handler, request, now, cancellationToken);
            }

            request.State = outcome.State;
            request.Result = outcome.State == SigningRequestState.Completed ? outcome.Result : null;
            request.RefusalReason = outcome.RefusalReason is null ? null : Truncate(outcome.RefusalReason, 1000);
            request.CompletedAt = now;

            if (outcome.State == SigningRequestState.Refused && handler is not null)
            {
                var refusalNotifications = await handler.OnRefusedAsync(new SigningContext(db, request, now), outcome.RefusalReason ?? string.Empty,
                    cancellationToken);
                outcome = outcome with { Notifications = refusalNotifications };
            }

            if (outcome.State == SigningRequestState.Refused)
            {
                _logger.LogWarning("Refused {Kind} request {RequestId} from {RequestedBy}: {Reason}", kind, id, request.RequestedBy,
                    outcome.RefusalReason);
            }

            // Whoever can write requests can have them refused without end; the audit log keeps the first of a minute and counts the rest.
            if (outcome.State == SigningRequestState.Refused && _rateLimiter.MayAuditRefusal(now, out var notRecorded))
            {
                await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.SigningRefused, "SigningRequest", id.ToString(),
                    request.ClientId, AuditActorType.System, SignerActor, SignerActor,
                    new
                    {
                        Kind = kind.ToString(),
                        Reason = outcome.RefusalReason,
                        request.RequestedBy,
                        request.SubjectId,
                        EarlierRefusalsNotRecorded = notRecorded == 0 ? (int?)null : notRecorded
                    },
                    IpAddressFrom(request.RequestedBy)), now, cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            await PublishAsync(outcome.Notifications, cancellationToken);
            return new ProcessResult(outcome.State switch
            {
                SigningRequestState.Completed => ProcessStatus.Completed,
                SigningRequestState.Refused => ProcessStatus.Refused,
                _ => ProcessStatus.Failed
            }, id, kind);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The handler outcome could not be stored (e.g. a constraint violation at commit). Record the failure in a
            // fresh transaction so the requester gets an answer instead of a timeout.
            _logger.LogError(ex, "Could not complete {Kind} request {RequestId}", kind, id);
            await transaction.DisposeAsync();
            await MarkFailedAsync(id, cancellationToken);
            return new ProcessResult(ProcessStatus.Failed, id, kind);
        }
    }

    private async Task<(SigningRequest Request, SigningOutcome Outcome)> RunHandlerAsync(FleetoDbContext db, IDbContextTransaction transaction,
        ISigningRequestHandler handler, SigningRequest request, DateTime now, CancellationToken cancellationToken)
    {
        var id = request.Id;
        await transaction.CreateSavepointAsync(HandlerSavepoint, cancellationToken);

        SigningOutcome outcome;
        try
        {
            outcome = await handler.HandleAsync(new SigningContext(db, request, now), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "The {Kind} handler failed for request {RequestId}", request.Kind, id);
            outcome = new SigningOutcome(SigningRequestState.Failed, null, FailedReason, []);
        }

        if (outcome.State == SigningRequestState.Completed)
        {
            return (request, outcome);
        }

        // A refusal or failure must leave no trace of whatever the handler wrote before it decided.
        await transaction.RollbackToSavepointAsync(HandlerSavepoint, cancellationToken);
        db.ChangeTracker.Clear();
        var reloaded = await db.SigningRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == id, cancellationToken);
        return (reloaded, outcome with { Result = null, Notifications = [] });
    }

    /// <summary>
    /// Locks the oldest request that may be handled and returns its id. Configurations come last (0.9.1): one change can ask for those of
    /// every endpoint, while somebody waits for a job, a session or a certificate.
    /// </summary>
    private static async Task<Guid?> ClaimAsync(FleetoDbContext db, Guid? requestId, IReadOnlySet<SigningRequestKind> waitingKinds,
        IReadOnlySet<SigningRequestKind> youngOnlyKinds, DateTime youngCutoff, CancellationToken cancellationToken)
    {
        if (requestId is { } id)
        {
            return await FirstAsync(db.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value" FROM "SigningRequests"
                WHERE "Id" = {id} AND "State" = 'Pending' AND "Kind" = ANY({KnownKinds})
                FOR UPDATE SKIP LOCKED
                """));
        }

        var waiting = waitingKinds.Select(k => k.ToString()).ToArray();
        var youngOnly = youngOnlyKinds.Select(k => k.ToString()).ToArray();
        // Rows of a rate-limited enrollment or renewal kind stay eligible only when old enough to be refused.
        return await FirstAsync(db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "SigningRequests"
            WHERE "State" = 'Pending' AND "Kind" <> 'AgentConfig'
              AND "Kind" = ANY({KnownKinds})
              AND NOT ("Kind" = ANY({waiting}))
              AND NOT ("Kind" = ANY({youngOnly}) AND "CreatedAt" > {youngCutoff})
            ORDER BY "CreatedAt"
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """)) ?? (waitingKinds.Contains(SigningRequestKind.AgentConfig) ? null : await FirstAsync(db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "SigningRequests"
            WHERE "State" = 'Pending' AND "Kind" = 'AgentConfig'
            ORDER BY "CreatedAt"
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """)));

        // Not composed further: EF Core sends this SQL as written, so the locking clause stays on the outer query.
        async Task<Guid?> FirstAsync(IQueryable<Guid> query)
        {
            var ids = await query.ToListAsync(cancellationToken);
            return ids.Count == 0 ? null : ids[0];
        }
    }

    private async Task MarkFailedAsync(Guid requestId, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = _dbFactory.CreateSystem();
            var now = _time.GetUtcNow().UtcDateTime;
            // Without reading the row: it may be one that cannot be read.
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "SigningRequests" SET "State" = 'Failed', "Result" = NULL, "RefusalReason" = {FailedReason}, "CompletedAt" = {now}
                WHERE "Id" = (SELECT "Id" FROM "SigningRequests" WHERE "Id" = {requestId} AND "State" = 'Pending' FOR UPDATE SKIP LOCKED)
                """, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Stays Pending; the next poll tries again.
            _logger.LogError(ex, "Could not mark request {RequestId} as failed", requestId);
        }
    }

    private async Task PublishAsync(IReadOnlyList<PendingNotification> notifications, CancellationToken cancellationToken)
    {
        foreach (var notification in notifications)
        {
            try
            {
                await _bus.PublishAsync(notification.Channel, notification.Payload, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A lost notification only delays work: subscribers also catch up from the database.
                _logger.LogWarning(ex, "Could not publish {Channel} for {Payload}", notification.Channel, notification.Payload);
            }
        }
    }

    /// <summary>The gateway records enrollments as <c>gateway:&lt;remote ip&gt;</c>; the address goes into the audit entry.</summary>
    internal static string? IpAddressFrom(string requestedBy)
    {
        const string prefix = "gateway:";
        if (!requestedBy.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        return IPAddress.TryParse(requestedBy[prefix.Length..], out var address) ? address.ToString() : null;
    }

    private static string Truncate(string value, int max) => SafeText.Cut(value, max);
}
