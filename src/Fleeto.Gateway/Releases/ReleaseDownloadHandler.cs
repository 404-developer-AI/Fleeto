using System.Collections.Concurrent;
using Fleeto.Gateway.Http;
using Fleeto.Gateway.Tls;
using Microsoft.Extensions.Options;

namespace Fleeto.Gateway.Releases;

/// <summary>
/// <c>GET /v1/releases/{version}/{file}</c> (0.2.1): one agent binary of the current release for an agent or watchdog with a valid client
/// certificate. Only files named in the verified release manifest are served, at most <see cref="GatewayOptions.MaxConcurrentDownloads"/>
/// at a time and a few per endpoint per hour, so a release reaching thousands of endpoints at once cannot saturate the VPS link. One endpoint
/// has at most <see cref="GatewayOptions.MaxConcurrentDownloadsPerEndpoint"/> of those places, each for at most
/// <see cref="GatewayOptions.MaxDownloadMinutes"/>, so slow readers never keep the updates from the others. The endpoint verifies what it downloads against the signed manifest; this handler adds no trust.
/// </summary>
public sealed class ReleaseDownloadHandler
{
    public const int MaxDownloadsPerEndpointPerHour = 12;

    private readonly ReleaseCatalog _catalog;
    private readonly CertificateAllowList _allowList;
    private readonly TimeProvider _time;
    private readonly ILogger<ReleaseDownloadHandler> _logger;
    private readonly SemaphoreSlim _slots;
    private readonly int _maxRunningPerEndpoint;
    private readonly TimeSpan _maxDuration;
    private readonly ConcurrentDictionary<Guid, Downloads> _perEndpoint = new();

    private sealed class Downloads
    {
        /// <summary>When the downloads of the last hour started; one that got no place does not count.</summary>
        public List<DateTime> Started { get; } = [];
        public int Running { get; set; }
    }

    public ReleaseDownloadHandler(ReleaseCatalog catalog, CertificateAllowList allowList, TimeProvider time, IOptions<GatewayOptions> options,
        ILogger<ReleaseDownloadHandler> logger)
    {
        _catalog = catalog;
        _allowList = allowList;
        _time = time;
        _logger = logger;
        _slots = new SemaphoreSlim(Math.Max(1, options.Value.MaxConcurrentDownloads));
        _maxRunningPerEndpoint = Math.Max(1, options.Value.MaxConcurrentDownloadsPerEndpoint);
        _maxDuration = TimeSpan.FromMinutes(Math.Max(1, options.Value.MaxDownloadMinutes));
    }

    public async Task HandleAsync(HttpContext context, string version, string file)
    {
        var certificate = await context.Connection.GetClientCertificateAsync(context.RequestAborted);
        if (_allowList.Authorize(certificate, out var identity) != AllowListDecision.Accepted || identity is null)
        {
            await Problems.WriteAsync(context, StatusCodes.Status401Unauthorized, "Agent certificate not accepted",
                "Agent binaries are only available to enrolled agents with a valid certificate.");
            return;
        }

        var release = _catalog.Current;
        if (release is null || !string.Equals(release.Version, version, StringComparison.Ordinal) ||
            !release.Binaries.TryGetValue(file, out var binary))
        {
            await Problems.WriteAsync(context, StatusCodes.Status404NotFound, "Not part of the current release",
                "This file is not in the release this instance offers. The agent waits for the next update offer.");
            return;
        }

        var downloads = _perEndpoint.GetOrAdd(identity.EndpointId, _ => new Downloads());
        var started = _time.GetUtcNow().UtcDateTime;
        if (TryStart(downloads, started) is { } retryAfterSeconds)
        {
            context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await Problems.WriteAsync(context, StatusCodes.Status429TooManyRequests, "Too many downloads",
                "This endpoint is already downloading agent binaries, or did so too often in the last hour. It tries again later.");
            return;
        }

        var hasSlot = false;
        try
        {
            hasSlot = await _slots.WaitAsync(0, context.RequestAborted);
            if (!hasSlot)
            {
                context.Response.Headers.RetryAfter = "60";
                await Problems.WriteAsync(context, StatusCodes.Status503ServiceUnavailable, "Busy",
                    "Many endpoints are downloading an update right now. The agent tries again in a minute.");
                return;
            }

            await SendAsync(context, identity, release.Version, binary);
        }
        finally
        {
            if (hasSlot)
            {
                _slots.Release();
            }

            lock (downloads)
            {
                downloads.Running--;
                if (!hasSlot)
                {
                    downloads.Started.Remove(started);
                }
            }

            Prune();
        }
    }

    private async Task SendAsync(HttpContext context, AgentIdentity identity, string version, ReleaseBinary binary)
    {
        using var timeout = new CancellationTokenSource(_maxDuration, _time);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, timeout.Token);
        try
        {
            _logger.LogInformation("Endpoint {EndpointId} ({Role}) downloads {File} of release {Version}", identity.EndpointId, identity.Role,
                binary.Binary.File, version);
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = binary.Binary.Size;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.SendFileAsync(binary.Path, 0, binary.Binary.Size, ended.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            _logger.LogInformation("Endpoint {EndpointId}: download of {File} ended early", identity.EndpointId, binary.Binary.File);
        }

        if (timeout.IsCancellationRequested)
        {
            // The agent sees a broken connection, never a short file, and tries again later.
            _logger.LogWarning("Endpoint {EndpointId}: download of {File} ended after {Minutes} minutes", identity.EndpointId, binary.Binary.File,
                _maxDuration.TotalMinutes);
            context.Abort();
        }
    }

    /// <summary>Counts a download that starts now; the seconds to wait when the endpoint may not start one.</summary>
    private int? TryStart(Downloads downloads, DateTime now)
    {
        lock (downloads)
        {
            downloads.Started.RemoveAll(t => now - t > TimeSpan.FromHours(1));
            if (downloads.Started.Count >= MaxDownloadsPerEndpointPerHour)
            {
                return 3600;
            }

            if (downloads.Running >= _maxRunningPerEndpoint)
            {
                return 60;
            }

            downloads.Started.Add(now);
            downloads.Running++;
            return null;
        }
    }

    private void Prune()
    {
        if (_perEndpoint.Count <= 50_000)
        {
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var (id, downloads) in _perEndpoint)
        {
            lock (downloads)
            {
                if (downloads.Running == 0 && downloads.Started.TrueForAll(t => now - t > TimeSpan.FromHours(1)))
                {
                    _perEndpoint.TryRemove(id, out _);
                }
            }
        }
    }
}
