using System.Security.Cryptography.X509Certificates;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Fleeto.Gateway.Tls;

public enum AllowListDecision
{
    Accepted,
    /// <summary>The list has never been loaded: every agent connection is refused until it is.</summary>
    NotLoaded,
    Refused
}

/// <summary>The identity of an accepted agent or watchdog certificate. The role comes from the database, never from the certificate.</summary>
public sealed record AgentIdentity(Guid EndpointId, string Fingerprint, string PublicKeyFingerprint, DateTime ExpiresAt,
    AgentComponent Role = AgentComponent.Agent);

/// <summary>
/// A deleted endpoint whose agent or watchdog may connect once more to receive its uninstall command (0.6.0). The command is null
/// while fleeto-signer has not signed it yet.
/// </summary>
public sealed record PendingUninstall(Guid Id, Guid EndpointId, byte[]? Payload, byte[]? Signature, string? KeyId)
{
    public bool IsSigned => Payload is not null && Signature is not null && KeyId is not null;
}

/// <summary>An expired, never revoked agent certificate that may renew itself through recovery (0.2.0).</summary>
public sealed record ExpiredAgentIdentity(Guid EndpointId, Guid ClientId, string Fingerprint, string PublicKeyFingerprint, DateTime ExpiredAt);

/// <summary>
/// The set of agent certificates the gateway accepts: issued, not revoked, not expired, endpoint not deleted
/// (certificates cascade away with their endpoint). An allow list rather than a deny list, so a certificate the
/// signer never recorded can never connect (ARCHITECTURE.md §4, Endpoint removal and agent revocation).
/// <para>
/// Loaded at start, reloaded every minute, and at once on <see cref="NotificationChannels.Revocations"/> and after a
/// listener reconnect. Also holds the non-retired instance CA certificates used for chain validation.
/// </para>
/// <para>
/// Separately it holds the certificates that expired within <see cref="ProtocolLimits.RecoveryGrace"/> and were never revoked
/// (0.2.0). Those never open a session; they are accepted only by <see cref="AuthorizeRecovery"/> for the recovery request.
/// </para>
/// <para>
/// And it holds the certificates of deleted endpoints that wait for their uninstall command (0.6.0, <see cref="AgentUninstall"/>).
/// Those open only the session that delivers it, through <see cref="AuthorizeUninstall"/>.
/// </para>
/// </summary>
public sealed class CertificateAllowList : BackgroundService
{
    private static readonly TimeSpan ReloadInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    private readonly NpgsqlDataSource _dataSource;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;
    private readonly ILogger<CertificateAllowList> _logger;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);

    // Certificates issued through this gateway since the last reload (enrollment, renewal), so an agent can connect
    // right after receiving its certificate instead of waiting up to a minute for the next reload.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Entry Entry, long AddedAt)> _recent = new(StringComparer.Ordinal);
    private volatile Snapshot? _snapshot;

    // Uninstalls accepted since the last reload: the other service of the endpoint must not get the command a second time.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _uninstallsAccepted = new();

    public CertificateAllowList(NpgsqlDataSource dataSource, INotificationBus bus, TimeProvider time, ILogger<CertificateAllowList> logger)
    {
        _dataSource = dataSource;
        _bus = bus;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Raised after every successful reload. The argument is the endpoint named by a revocation, or null for a
    /// periodic or resync reload (every live session must be re-checked).
    /// </summary>
    public event Action<Guid?>? Reloaded;

    public bool IsLoaded => _snapshot is not null;

    public DateTime? LoadedAt => _snapshot?.LoadedAt;

    public int Count => _snapshot?.Entries.Count ?? 0;

    /// <summary>Non-retired CA certificates; empty until loaded. Replaced, never mutated, on reload.</summary>
    public X509Certificate2Collection CaCertificates => _snapshot?.CaCertificates ?? [];

    /// <summary>Changes whenever the CA set changes, so TLS options can be rebuilt.</summary>
    public string CaSetKey => _snapshot?.CaSetKey ?? string.Empty;

    /// <summary>
    /// Decides whether a client certificate may open a session: SHA-256 fingerprint on the list, not expired, chains to
    /// an instance CA, and the endpoint id in its SAN equals the endpoint the certificate was issued to.
    /// </summary>
    public AllowListDecision Authorize(X509Certificate2? certificate, out AgentIdentity? identity)
    {
        identity = null;
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            return AllowListDecision.NotLoaded;
        }

        if (certificate is null)
        {
            return AllowListDecision.Refused;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var fingerprint = KeyIds.Sha256Hex(certificate.RawDataMemory.Span);
        if (!TryGetEntry(snapshot, fingerprint, out var entry) || entry.ExpiresAt <= now ||
            certificate.NotAfter.ToUniversalTime() <= now)
        {
            return AllowListDecision.Refused;
        }

        if (InternalCertificateAuthority.EndpointIdFromCertificate(certificate) != entry.EndpointId)
        {
            return AllowListDecision.Refused;
        }

        var issuers = CertificateChains.Build(certificate, snapshot.CaCertificates, CertificateChains.ClientAuthOid, now);
        if (issuers is null)
        {
            return AllowListDecision.Refused;
        }

        foreach (var issuer in issuers)
        {
            issuer.Dispose();
        }

        identity = new AgentIdentity(entry.EndpointId, fingerprint, InternalCertificateAuthority.PublicKeyFingerprint(certificate),
            entry.ExpiresAt < certificate.NotAfter.ToUniversalTime() ? entry.ExpiresAt : certificate.NotAfter.ToUniversalTime(), entry.Role);
        return AllowListDecision.Accepted;
    }

    /// <summary>
    /// Decides whether a client certificate may request recovery: expired (by the list and by the certificate itself), within
    /// the grace period, never revoked, SAN endpoint id equal to the recorded endpoint, and chaining to an instance CA at a moment
    /// the certificate was valid. The TLS handshake has already proven possession of its key.
    /// </summary>
    public AllowListDecision AuthorizeRecovery(X509Certificate2? certificate, out ExpiredAgentIdentity? identity)
    {
        identity = null;
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            return AllowListDecision.NotLoaded;
        }

        if (certificate is null)
        {
            return AllowListDecision.Refused;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var notAfter = certificate.NotAfter.ToUniversalTime();
        var fingerprint = KeyIds.Sha256Hex(certificate.RawDataMemory.Span);
        // A certificate that was still valid at the last reload and expired since is found among the valid entries.
        // Agent certificates only: a watchdog never recovers; the agent gives it a new certificate (0.2.1).
        if (!(snapshot.Expired.TryGetValue(fingerprint, out var entry) || snapshot.Entries.TryGetValue(fingerprint, out entry)) || entry.Role != AgentComponent.Agent ||
            entry.ExpiresAt > now || now - entry.ExpiresAt > ProtocolLimits.RecoveryGrace ||
            notAfter > now || InternalCertificateAuthority.EndpointIdFromCertificate(certificate) != entry.EndpointId)
        {
            return AllowListDecision.Refused;
        }

        var issuers = CertificateChains.Build(certificate, snapshot.CaCertificates, CertificateChains.ClientAuthOid, notAfter.AddMinutes(-1));
        if (issuers is null)
        {
            return AllowListDecision.Refused;
        }

        foreach (var issuer in issuers)
        {
            issuer.Dispose();
        }

        identity = new ExpiredAgentIdentity(entry.EndpointId, entry.ClientId, fingerprint, InternalCertificateAuthority.PublicKeyFingerprint(certificate),
            entry.ExpiresAt);
        return AllowListDecision.Accepted;
    }

    /// <summary>
    /// Decides whether a client certificate belongs to a deleted endpoint that waits for its uninstall command (0.6.0): its fingerprint
    /// is one the endpoint had, the endpoint id in its SAN is that endpoint's, and it chains to an instance CA at a moment it was valid.
    /// The TLS handshake has already proven possession of its key. Such a session receives the command and nothing else.
    /// </summary>
    public AllowListDecision AuthorizeUninstall(X509Certificate2? certificate, out PendingUninstall? pending)
    {
        pending = null;
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            return AllowListDecision.NotLoaded;
        }

        if (certificate is null)
        {
            return AllowListDecision.Refused;
        }

        var fingerprint = KeyIds.Sha256Hex(certificate.RawDataMemory.Span);
        if (!snapshot.Uninstalls.TryGetValue(fingerprint, out var found) || _uninstallsAccepted.ContainsKey(found.Id) ||
            InternalCertificateAuthority.EndpointIdFromCertificate(certificate) != found.EndpointId)
        {
            return AllowListDecision.Refused;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var notAfter = certificate.NotAfter.ToUniversalTime();
        var issuers = CertificateChains.Build(certificate, snapshot.CaCertificates, CertificateChains.ClientAuthOid,
            notAfter <= now ? notAfter.AddMinutes(-1) : now);
        if (issuers is null)
        {
            return AllowListDecision.Refused;
        }

        foreach (var issuer in issuers)
        {
            issuer.Dispose();
        }

        pending = found;
        return AllowListDecision.Accepted;
    }

    /// <summary>Whether a refused certificate is one the instance issued and revoked (0.7.0, a signal of the security monitor).</summary>
    public bool IsRevoked(X509Certificate2 certificate) =>
        _snapshot?.Revoked.Contains(KeyIds.Sha256Hex(certificate.RawDataMemory.Span)) == true;

    /// <summary>True when a deleted endpoint waits for its uninstall command (0.6.0): its live sessions reconnect to receive it.</summary>
    public bool HasPendingUninstall(Guid endpointId) => _snapshot?.UninstallEndpoints.Contains(endpointId) == true;

    /// <summary>Stops offering an uninstall command that was accepted, until the next reload no longer lists it.</summary>
    public void MarkUninstallAccepted(Guid uninstallId) => _uninstallsAccepted[uninstallId] = 0;

    /// <summary>
    /// Re-check for a live session. Returns true while the list has not been loaded, so a database outage never drops
    /// sessions that were valid when they connected.
    /// </summary>
    public bool IsStillAllowed(string fingerprint, Guid endpointId)
    {
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            return true;
        }

        return TryGetEntry(snapshot, fingerprint, out var entry) && entry.EndpointId == endpointId &&
               entry.ExpiresAt > _time.GetUtcNow().UtcDateTime;
    }

    /// <summary>
    /// The endpoint of a certificate on the list, for limits on a connection whose TLS handshake proved the key. It checks no chain:
    /// what the connection may do is decided by <see cref="Authorize"/>.
    /// </summary>
    public AllowListDecision Identify(X509Certificate2 certificate, out Guid endpointId, out string fingerprint)
    {
        endpointId = Guid.Empty;
        fingerprint = KeyIds.Sha256Hex(certificate.RawDataMemory.Span);
        if (_snapshot is not { } snapshot)
        {
            return AllowListDecision.NotLoaded;
        }

        if (!TryGetEntry(snapshot, fingerprint, out var entry) || entry.ExpiresAt <= _time.GetUtcNow().UtcDateTime)
        {
            return AllowListDecision.Refused;
        }

        endpointId = entry.EndpointId;
        return AllowListDecision.Accepted;
    }

    /// <summary>The client of the endpoint of an allowed certificate (0.9.0), or null when this list does not know it (yet).</summary>
    public Guid? ClientOf(string fingerprint) =>
        _snapshot is { } snapshot && snapshot.Entries.TryGetValue(fingerprint, out var entry) && entry.ClientId != Guid.Empty ? entry.ClientId : null;

    /// <summary>
    /// Adds a certificate fleeto-signer just issued and returned through this gateway (read from the signing request
    /// row, never from the agent). The next reload replaces it with the database state, so a revocation still wins.
    /// </summary>
    public void AddIssued(byte[] certificateDer, Guid endpointId, AgentComponent role = AgentComponent.Agent)
    {
        using var certificate = X509CertificateLoader.LoadCertificate(certificateDer);
        if (InternalCertificateAuthority.EndpointIdFromCertificate(certificate) != endpointId)
        {
            return;
        }

        var fingerprint = KeyIds.Sha256Hex(certificateDer);
        _recent[fingerprint] = (new Entry(endpointId, certificate.NotAfter.ToUniversalTime(), Guid.Empty, role), System.Diagnostics.Stopwatch.GetTimestamp());
    }

    private bool TryGetEntry(Snapshot snapshot, string fingerprint, out Entry entry)
    {
        if (snapshot.Entries.TryGetValue(fingerprint, out entry))
        {
            return true;
        }

        if (_recent.TryGetValue(fingerprint, out var recent))
        {
            entry = recent.Entry;
            return true;
        }

        return false;
    }

    /// <summary>Loads the list from the database. Returns false (and keeps the previous list) on failure.</summary>
    public async Task<bool> ReloadAsync(CancellationToken cancellationToken, Guid? endpointHint = null)
    {
        await _reloadLock.WaitAsync(cancellationToken);
        try
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var batch = new NpgsqlBatch(connection)
            {
                BatchCommands =
                {
                    new NpgsqlBatchCommand("""
                        SELECT "Fingerprint", "EndpointId", "ExpiresAt", "ClientId", "Role" FROM "AgentCertificates"
                        WHERE "RevokedAt" IS NULL AND "ExpiresAt" > $1
                        """)
                    {
                        Parameters = { new NpgsqlParameter<DateTime> { TypedValue = now - ProtocolLimits.RecoveryGrace } }
                    },
                    new NpgsqlBatchCommand("""
                        SELECT "Fingerprint", "CertificateDer" FROM "CertificateAuthorities"
                        WHERE "RetiredAt" IS NULL ORDER BY "CreatedAt"
                        """),
                    new NpgsqlBatchCommand("""
                        SELECT "Id", "EndpointId", "Fingerprints", "Payload", "Signature", "SigningKeyId" FROM "AgentUninstalls"
                        WHERE "AcceptedAt" IS NULL AND "RefusalReason" IS NULL AND "ExpiresAt" > $1
                        """)
                    {
                        Parameters = { new NpgsqlParameter<DateTime> { TypedValue = now } }
                    },
                    // Revoked certificates that have not expired yet, so a refusal can tell a revoked certificate from an unknown one
                    // for the security monitor (0.7.0). An expired one is refused for its expiry anyway.
                    new NpgsqlBatchCommand("""
                        SELECT "Fingerprint" FROM "AgentCertificates" WHERE "RevokedAt" IS NOT NULL AND "ExpiresAt" > $1
                        """)
                    {
                        Parameters = { new NpgsqlParameter<DateTime> { TypedValue = now } }
                    }
                }
            };

            var previous = _snapshot;
            var entries = new Dictionary<string, Entry>(Math.Max(16, previous?.Entries.Count ?? 0), StringComparer.Ordinal);
            var expired = new Dictionary<string, Entry>(StringComparer.Ordinal);
            var cas = new List<(string Fingerprint, byte[] Der)>();
            var uninstalls = new Dictionary<string, PendingUninstall>(StringComparer.Ordinal);
            var revoked = new HashSet<string>(StringComparer.Ordinal);
            await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var entry = new Entry(reader.GetGuid(1), DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc), reader.GetGuid(3),
                        Enum.TryParse<AgentComponent>(reader.GetString(4), out var role) ? role : AgentComponent.Agent);
                    (entry.ExpiresAt > now ? entries : expired)[reader.GetString(0)] = entry;
                }

                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    cas.Add((reader.GetString(0), reader.GetFieldValue<byte[]>(1)));
                }

                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var pending = new PendingUninstall(reader.GetGuid(0), reader.GetGuid(1),
                        reader.IsDBNull(3) ? null : reader.GetFieldValue<byte[]>(3), reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5));
                    foreach (var fingerprint in reader.GetFieldValue<string[]>(2))
                    {
                        uninstalls[fingerprint] = pending;
                    }
                }

                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    revoked.Add(reader.GetString(0));
                }
            }

            var caSetKey = string.Join(",", cas.Select(c => c.Fingerprint));
            var caCertificates = previous is not null && previous.CaSetKey == caSetKey
                ? previous.CaCertificates
                : LoadCas(cas);

            _snapshot = new Snapshot(entries, expired, caCertificates, caSetKey, now, uninstalls,
                [.. uninstalls.Values.Select(u => u.EndpointId)], revoked);
            _uninstallsAccepted.Clear();

            // Additions made before this reload read the database are now covered (or revoked) by the snapshot.
            foreach (var (fingerprint, recent) in _recent)
            {
                if (recent.AddedAt < startedAt)
                {
                    _recent.TryRemove(KeyValuePair.Create(fingerprint, recent));
                }
            }

            if (previous is null)
            {
                _logger.LogInformation("Agent certificate allow list loaded: {Count} certificates, {CaCount} CA certificates",
                    entries.Count, caCertificates.Count);
            }

            RaiseReloaded(endpointHint);
            return true;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not reload the agent certificate allow list; keeping the previous list");
            return false;
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var subscription = _bus.Subscribe(NotificationChannels.Revocations, async (payload, token) =>
        {
            Guid? hint = Guid.TryParse(payload, out var endpointId) ? endpointId : null;
            _logger.LogInformation(hint is null
                ? "Reloading the allow list after a notification listener reconnect"
                : "Reloading the allow list after a revocation for endpoint {EndpointId}", hint);
            await ReloadAsync(token, hint);
        });

        while (!stoppingToken.IsCancellationRequested)
        {
            var loaded = await ReloadAsync(stoppingToken);
            try
            {
                await Task.Delay(loaded || IsLoaded ? ReloadInterval : RetryInterval, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void RaiseReloaded(Guid? endpointHint)
    {
        try
        {
            Reloaded?.Invoke(endpointHint);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Allow list reload handler failed");
        }
    }

    private static X509Certificate2Collection LoadCas(List<(string Fingerprint, byte[] Der)> cas)
    {
        var collection = new X509Certificate2Collection();
        foreach (var (_, der) in cas)
        {
            collection.Add(X509CertificateLoader.LoadCertificate(der));
        }

        return collection;
    }

    private readonly record struct Entry(Guid EndpointId, DateTime ExpiresAt, Guid ClientId, AgentComponent Role);

    private sealed record Snapshot(Dictionary<string, Entry> Entries, Dictionary<string, Entry> Expired, X509Certificate2Collection CaCertificates,
        string CaSetKey, DateTime LoadedAt, Dictionary<string, PendingUninstall> Uninstalls, HashSet<Guid> UninstallEndpoints,
        HashSet<string> Revoked);
}
