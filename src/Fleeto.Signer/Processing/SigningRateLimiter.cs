using Fleeto.Core.Entities;

namespace Fleeto.Signer.Processing;

/// <summary>
/// In-memory sliding one-minute rate limits per request kind. A last line of defence against a compromised or
/// misbehaving requester flooding the signer; per process, so two signers together allow twice the rate. Certificates for the agent and
/// watchdog of one endpoint also have a limit per endpoint and hour, so one endpoint never uses up what they all share.
/// </summary>
public sealed class SigningRateLimiter
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static readonly IReadOnlyDictionary<SigningRequestKind, int> DefaultLimits = new Dictionary<SigningRequestKind, int>
    {
        [SigningRequestKind.AgentEnrollment] = 600,
        [SigningRequestKind.AgentRenewal] = 600,
        [SigningRequestKind.AgentRecovery] = 600,
        [SigningRequestKind.WatchdogCertificate] = 600,
        [SigningRequestKind.Job] = 3000,
        // Every technician's connection to a remote session (0.3.0); a person opens a handful per minute at most.
        [SigningRequestKind.RemoteSessionToken] = 600,
        [SigningRequestKind.GatewayCertificate] = 10,
        // The uninstall command of every endpoint of a deleted client (0.6.0) comes at once; more waits for the next minute.
        [SigningRequestKind.AgentUninstall] = 3000,
        [SigningRequestKind.AgentConfig] = 20_000
    };

    /// <summary>Requests of one endpoint per kind and <see cref="EndpointWindow"/>. Above what the gateway lets through.</summary>
    public const int EndpointLimit = 20;

    public static readonly TimeSpan EndpointWindow = TimeSpan.FromHours(1);

    private const int PruneAbove = 10_000;

    private readonly IReadOnlyDictionary<SigningRequestKind, int> _limits;
    private readonly Dictionary<(SigningRequestKind Kind, Guid EndpointId), Queue<DateTime>> _perEndpoint = [];
    private DateTime _prunedAt = DateTime.MinValue;
    private readonly Dictionary<SigningRequestKind, Queue<DateTime>> _events = [];
    private readonly Lock _lock = new();

    public SigningRateLimiter()
        : this(DefaultLimits)
    {
    }

    public SigningRateLimiter(IReadOnlyDictionary<SigningRequestKind, int> limits)
    {
        _limits = limits;
    }

    /// <summary>
    /// Whether a moment no longer counts: it lies a window or more ago, or that far ahead because the clock was set back since. Without the
    /// second the limit would stay used up until the clock comes there again.
    /// </summary>
    private static bool IsOutside(DateTime at, TimeSpan window, DateTime now) => (now - at).Duration() >= window;

    /// <summary>Takes one slot for <paramref name="kind"/> when the last minute has room. Unknown kinds get no slots.</summary>
    public bool TryAcquire(SigningRequestKind kind, DateTime now)
    {
        if (!_limits.TryGetValue(kind, out var limit))
        {
            return false;
        }

        lock (_lock)
        {
            if (!_events.TryGetValue(kind, out var queue))
            {
                queue = new Queue<DateTime>();
                _events[kind] = queue;
            }

            while (queue.Count > 0 && IsOutside(queue.Peek(), Window, now))
            {
                queue.Dequeue();
            }

            if (queue.Count >= limit)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }

    /// <summary>Refusals written to the audit log per minute; the rest is counted in the next entry that is written.</summary>
    public const int AuditedRefusals = 300;

    private readonly Queue<DateTime> _refusals = [];
    private int _refusalsNotRecorded;

    /// <summary>True when a refusal gets its own audit entry, with the number of earlier ones that got none.</summary>
    public bool MayAuditRefusal(DateTime now, out int notRecorded)
    {
        lock (_lock)
        {
            while (_refusals.Count > 0 && IsOutside(_refusals.Peek(), Window, now))
            {
                _refusals.Dequeue();
            }

            notRecorded = _refusalsNotRecorded;
            if (_refusals.Count >= AuditedRefusals)
            {
                _refusalsNotRecorded++;
                return false;
            }

            _refusals.Enqueue(now);
            _refusalsNotRecorded = 0;
            return true;
        }
    }

    private static bool HasEndpointLimit(SigningRequestKind kind) => kind is SigningRequestKind.AgentRenewal or SigningRequestKind.WatchdogCertificate;

    /// <summary>False when the endpoint used its own share of this kind. Takes nothing.</summary>
    public bool HasRoomFor(SigningRequestKind kind, Guid? endpointId, DateTime now)
    {
        if (endpointId is not { } id || !HasEndpointLimit(kind))
        {
            return true;
        }

        lock (_lock)
        {
            if (!_perEndpoint.TryGetValue((kind, id), out var queue))
            {
                return true;
            }

            while (queue.Count > 0 && IsOutside(queue.Peek(), EndpointWindow, now))
            {
                queue.Dequeue();
            }

            return queue.Count < EndpointLimit;
        }
    }

    /// <summary>Counts a request that got a slot for its endpoint.</summary>
    public void Count(SigningRequestKind kind, Guid? endpointId, DateTime now)
    {
        if (endpointId is not { } id || !HasEndpointLimit(kind))
        {
            return;
        }

        lock (_lock)
        {
            if (_perEndpoint.Count > PruneAbove && IsOutside(_prunedAt, Window, now))
            {
                _prunedAt = now;
                foreach (var key in _perEndpoint.Where(e => e.Value.All(at => IsOutside(at, EndpointWindow, now))).Select(e => e.Key).ToList())
                {
                    _perEndpoint.Remove(key);
                }
            }

            if (!_perEndpoint.TryGetValue((kind, id), out var queue))
            {
                _perEndpoint[(kind, id)] = queue = new Queue<DateTime>();
            }

            queue.Enqueue(now);
        }
    }
}
