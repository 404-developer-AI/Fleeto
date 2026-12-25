using System.Net;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;

namespace Fleeto.Gateway.Tls;

/// <summary>
/// The security monitor on the agent port (0.7.0). <see cref="OnConnectionAsync"/> runs after the PROXY protocol header, so it
/// sees the agent's address, and before TLS: an address an admin blocked is dropped before the handshake, and a connection that
/// never completes its handshake counts as a signal (a port scanner, a client without a certificate of the instance). Kestrel
/// logs handshake failures only at debug level, so this is the only place they become visible.
/// <para>
/// Only a manual block drops the connection here. An address blocked by the security monitor or a blocklist (step 3) can be the shared
/// address of an office with managed endpoints behind it, so on the agent port it is refused only where no valid certificate
/// is involved: enrollment, recovery and the CA endpoint (<see cref="RefuseBlocked"/>). An endpoint with a valid certificate is
/// stronger evidence than an address on a list.
/// </para>
/// <para>
/// A connection without a client certificate is needed for enrollment, recovery and the CA only, and those are short. It shares the
/// path of the agents through the host proxy, so <see cref="OnSecuredAsync"/> limits how many there are and how long they last (0.9.1).
/// A certificate that is not on the allow list counts as none: recovery and the uninstall of a deleted endpoint are as short. The
/// connections of one endpoint with a valid certificate have a limit of their own, and end when that certificate is revoked.
/// </para>
/// </summary>
public sealed class AgentConnectionGuard
{
    private readonly IpBlockList _list;
    private readonly SecuritySignalRecorder _signals;
    private readonly ProxyProtocolMiddleware _proxy;
    private readonly GatewayOptions _options;
    private readonly CertificateAllowList _allowList;
    private readonly Dictionary<string, int> _withoutCertificate = new(StringComparer.Ordinal);
    private int _withoutCertificateTotal;
    private readonly Dictionary<Guid, List<EndpointConnection>> _perEndpoint = [];

    /// <summary>An open connection with a certificate of the allow list.</summary>
    private sealed class EndpointConnection(ConnectionContext connection, Guid endpointId, string fingerprint) : IDisposable
    {
        private readonly Lock _gate = new();
        private Timer? _end;
        private bool _disposed;

        public Guid EndpointId => endpointId;
        public string Fingerprint => fingerprint;

        /// <summary>No new requests from now on, so a session still gets the reason; whatever is left ends after the grace.</summary>
        public void End(TimeSpan grace)
        {
            lock (_gate)
            {
                if (_disposed || _end is not null)
                {
                    return;
                }

                _end = new Timer(_ => connection.Abort(new ConnectionAbortedException("The certificate is no longer accepted.")), null, grace,
                    Timeout.InfiniteTimeSpan);
            }

            connection.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _end?.Dispose();
            }
        }
    }

    public AgentConnectionGuard(IpBlockList list, SecuritySignalRecorder signals, ProxyProtocolMiddleware proxy,
        Microsoft.Extensions.Options.IOptions<GatewayOptions> options, CertificateAllowList allowList)
    {
        _allowList = allowList;
        _list = list;
        _signals = signals;
        _proxy = proxy;
        _options = options.Value;
        _allowList.Reloaded += OnAllowListReloaded;
    }

    /// <summary>
    /// The caller's address: on the agent port the one of the PROXY protocol header; on the relay port, behind the host proxy, the
    /// last X-Forwarded-For entry, but only when the connection comes from the trusted proxy.
    /// </summary>
    public IPAddress? ClientAddress(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && context.Connection.LocalPort == _options.RelayPort &&
            _proxy.IsTrusted(new IPEndPoint(remote, context.Connection.RemotePort)) &&
            context.Request.Headers["X-Forwarded-For"].ToString() is { Length: > 0 } forwarded)
        {
            var last = forwarded.Split(',').Select(s => s.Trim()).LastOrDefault(s => s.Length > 0);
            if (IPAddress.TryParse(last, out var parsed))
            {
                remote = parsed;
            }
        }

        return remote is null ? null : IpNetworks.Normalize(remote);
    }

    /// <summary>Before TLS: drops a manually blocked address, and counts a connection whose handshake never completes.</summary>
    public async Task OnConnectionAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        var address = (connection.RemoteEndPoint as IPEndPoint)?.Address;
        if (_list.Check(address) == IpVerdict.BlockedManual)
        {
            _signals.Record(SecuritySignalKind.Blocked, address);
            connection.Abort(new ConnectionAbortedException("The address is blocked."));
            return;
        }

        var handshake = new HandshakeFeature();
        connection.Features.Set(handshake);
        try
        {
            await next(connection);
        }
        finally
        {
            if (!handshake.Completed)
            {
                _signals.Record(SecuritySignalKind.TlsHandshakeFailed, address);
            }
        }
    }

    /// <summary>
    /// After TLS: the handshake completed. Without a valid client certificate the connection gets a place and an end, or is dropped; with
    /// one it gets a place of its endpoint.
    /// </summary>
    public async Task OnSecuredAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        if (connection.Features.Get<HandshakeFeature>() is { } handshake)
        {
            handshake.Completed = true;
        }

        if (connection.Features.Get<ITlsConnectionFeature>()?.ClientCertificate is { } certificate)
        {
            switch (_allowList.Identify(certificate, out var endpointId, out var fingerprint))
            {
                case AllowListDecision.Accepted:
                    await RunForEndpointAsync(connection, new EndpointConnection(connection, endpointId, fingerprint), next);
                    return;
                case AllowListDecision.NotLoaded:
                    // The gateway just started and refuses every request until it knows the certificates. An agent is not told apart yet, so
                    // it is not limited, but a connection nobody uses does not stay.
                    using (new Timer(_ => connection.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose(), null,
                               TimeSpan.FromSeconds(_options.SecondsWithoutCertificate), Timeout.InfiniteTimeSpan))
                    {
                        await next(connection);
                    }

                    return;
            }
        }

        var line = connection.RemoteEndPoint is IPEndPoint remote ? IpNetworks.Format(IpNetworks.LineNetwork(remote.Address)) : "unknown";
        if (!TryTakePlace(line))
        {
            connection.Abort(new ConnectionAbortedException("Too many connections without a certificate."));
            return;
        }

        try
        {
            // First no new requests, so an enrollment that is running still gets its answer; then the end, whatever is going on.
            var time = TimeSpan.FromSeconds(_options.SecondsWithoutCertificate);
            using var idle = new Timer(_ => connection.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose(), null,
                time, Timeout.InfiniteTimeSpan);
            using var end = new Timer(_ => connection.Abort(new ConnectionAbortedException("A connection without a certificate took too long.")), null,
                time + _options.SigningTimeout + TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
            await next(connection);
        }
        finally
        {
            ReleasePlace(line);
        }
    }

    private async Task RunForEndpointAsync(ConnectionContext connection, EndpointConnection place, ConnectionDelegate next)
    {
        using (place)
        {
            lock (_perEndpoint)
            {
                if (!_perEndpoint.TryGetValue(place.EndpointId, out var open))
                {
                    _perEndpoint[place.EndpointId] = open = [];
                }

                if (open.Count >= Math.Max(1, _options.MaxConnectionsPerEndpoint))
                {
                    connection.Abort(new ConnectionAbortedException("Too many connections of one endpoint."));
                    return;
                }

                open.Add(place);
            }

            try
            {
                // Revoked between the look-up and here: no reload tells this connection any more.
                EndIfNoLongerAllowed(place);
                await next(connection);
            }
            finally
            {
                lock (_perEndpoint)
                {
                    var open = _perEndpoint[place.EndpointId];
                    open.Remove(place);
                    if (open.Count == 0)
                    {
                        _perEndpoint.Remove(place.EndpointId);
                    }
                }
            }
        }
    }

    private void OnAllowListReloaded(Guid? endpointHint)
    {
        List<EndpointConnection> open;
        lock (_perEndpoint)
        {
            open = endpointHint is { } endpointId
                ? _perEndpoint.TryGetValue(endpointId, out var own) ? [.. own] : []
                : [.. _perEndpoint.Values.SelectMany(c => c)];
        }

        foreach (var place in open)
        {
            EndIfNoLongerAllowed(place);
        }
    }

    private void EndIfNoLongerAllowed(EndpointConnection place)
    {
        if (!_allowList.IsStillAllowed(place.Fingerprint, place.EndpointId))
        {
            place.End(TimeSpan.FromSeconds(_options.SecondsWithoutCertificate));
        }
    }

    private bool TryTakePlace(string line)
    {
        lock (_withoutCertificate)
        {
            var taken = _withoutCertificate.GetValueOrDefault(line);
            if (taken >= _options.MaxConnectionsWithoutCertificatePerLine || _withoutCertificateTotal >= _options.MaxConnectionsWithoutCertificate)
            {
                return false;
            }

            _withoutCertificate[line] = taken + 1;
            _withoutCertificateTotal++;
            return true;
        }
    }

    private void ReleasePlace(string line)
    {
        lock (_withoutCertificate)
        {
            if (_withoutCertificate[line] == 1)
            {
                _withoutCertificate.Remove(line);
            }
            else
            {
                _withoutCertificate[line]--;
            }

            _withoutCertificateTotal--;
        }
    }

    /// <summary>
    /// Endpoint filter for what the agent port serves without a valid certificate (enrollment, recovery, the CA): any block
    /// refuses it with 403. Never on the session of an agent with a valid certificate.
    /// </summary>
    public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> RefuseBlocked =>
        (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var guard = context.RequestServices.GetRequiredService<AgentConnectionGuard>();
            return guard.IsBlocked(guard.ClientAddress(context))
                ? ValueTask.FromResult<object?>(Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Address blocked",
                    detail: "Requests from this address are blocked. If that is a mistake, ask an administrator of the instance to allow the address in Settings, Security."))
                : next(invocation);
        };

    /// <summary>Whether any block applies to the address; counted as a signal when it does.</summary>
    public bool IsBlocked(IPAddress? address)
    {
        if (_list.Check(address) is not (IpVerdict.BlockedManual or IpVerdict.BlockedAutomatic or IpVerdict.BlockedFeed))
        {
            return false;
        }

        _signals.Record(SecuritySignalKind.Blocked, address);
        return true;
    }

    private sealed class HandshakeFeature
    {
        public bool Completed { get; set; }
    }
}

/// <summary>
/// Recognises vulnerability scanners on the agent and relay ports (0.7.0, security monitor), as web does: a probe gets a bare 404
/// and counts as a signal, and so does any other 404 on a path without a route. The verdict is <see cref="ScannerPatterns"/>.
/// </summary>
public sealed class GatewayScannerMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SecuritySignalRecorder _signals;
    private readonly AgentConnectionGuard _guard;
    private readonly int _healthPort;

    public GatewayScannerMiddleware(RequestDelegate next, SecuritySignalRecorder signals, AgentConnectionGuard guard,
        Microsoft.Extensions.Options.IOptions<GatewayOptions> options)
    {
        _next = next;
        _signals = signals;
        _guard = guard;
        _healthPort = options.Value.HealthPort;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Connection.LocalPort == _healthPort)
        {
            await _next(context);
            return;
        }

        var routeExists = context.GetEndpoint() is not null;
        var raw = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget ?? context.Request.Path.Value ?? string.Empty;
        var question = raw.IndexOf('?');
        var match = ScannerPatterns.Classify(question < 0 ? raw : raw[..question], question < 0 ? string.Empty : raw[(question + 1)..],
            context.Request.Headers.UserAgent.ToString(), routeExists);
        if (match.Verdict != ScannerVerdict.None)
        {
            _signals.Record(match.Verdict switch
            {
                ScannerVerdict.ScannerAgent => SecuritySignalKind.ScannerAgent,
                ScannerVerdict.AttackPattern => SecuritySignalKind.AttackPattern,
                _ when match.HighConfidence => SecuritySignalKind.SensitivePath,
                _ => SecuritySignalKind.ScannerPath
            }, _guard.ClientAddress(context), Subject(context.Request));
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await _next(context);
        if (!routeExists && context.Response.StatusCode == StatusCodes.Status404NotFound)
        {
            _signals.Record(SecuritySignalKind.NotFound, _guard.ClientAddress(context), Subject(context.Request));
        }
    }

    /// <summary>
    /// <see cref="SecuritySignal.CrossSiteSubject"/> for a request a browser sent on behalf of another web site: the relay port is
    /// reachable on the address of the web UI, so a page elsewhere can make a visitor send it.
    /// </summary>
    internal static string? Subject(HttpRequest request) =>
        SecuritySignal.SubjectOf(request.Headers["Sec-Fetch-Site"].ToString(), request.Headers["Sec-Fetch-Mode"].ToString(),
            request.Headers.Origin.ToString(), request.Host.Host);
}
