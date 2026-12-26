using System.Buffers;
using System.Globalization;
using System.Threading.RateLimiting;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Gateway.Diagnostics;
using Fleeto.Gateway.Http;
using Fleeto.Gateway.Signing;
using Fleeto.Gateway.Tls;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol;
using Fleeto.Protocol.Agent.V1;
using Google.Protobuf;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Fleeto.Gateway.Enrollment;

/// <summary>
/// <c>POST /v1/enroll</c> (ARCHITECTURE.md §4, Enrollment): pre-checks the token, hands the request to fleeto-signer
/// and returns its EnrollResponse. The TLS connection is authenticated by the gateway certificate the agent validated
/// against the pinned CA fingerprint, so the response needs no signature of its own.
/// </summary>
public sealed class EnrollmentHandler : IDisposable
{
    public const string RateLimitPolicy = "enrollment";

    internal const string TokenRefusedDetail = "The enrollment token is not valid or has expired. Create a new token for the site.";

    private readonly EnrollmentTokenValidator _tokens;
    private readonly SigningRequestClient _signing;
    private readonly CertificateAllowList _allowList;
    private readonly GatewayMetrics _metrics;
    private readonly ILogger<EnrollmentHandler> _logger;
    private readonly PartitionedRateLimiter<Guid> _perToken;

    public EnrollmentHandler(EnrollmentTokenValidator tokens, SigningRequestClient signing, CertificateAllowList allowList, GatewayMetrics metrics,
        IOptions<GatewayOptions> options, ILogger<EnrollmentHandler> logger)
    {
        _tokens = tokens;
        _signing = signing;
        _allowList = allowList;
        _metrics = metrics;
        _logger = logger;
        var perToken = options.Value.EnrollmentsPerMinutePerToken;
        _perToken = PartitionedRateLimiter.Create<Guid, Guid>(token => RateLimitPartition.GetFixedWindowLimiter(token,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perToken, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    }

    public void Dispose() => _perToken.Dispose();

    public async Task HandleAsync(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        var remoteAddress = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        if (!IsProtobuf(context.Request.ContentType))
        {
            await Problems.WriteAsync(context, StatusCodes.Status415UnsupportedMediaType, "Unsupported content type",
                $"Send the enrollment request as {ProtocolLimits.ProtobufContentType}.");
            return;
        }

        var body = await ReadBodyAsync(context, cancellationToken);
        if (body is null)
        {
            await Problems.WriteAsync(context, StatusCodes.Status413PayloadTooLarge, "Request too large",
                $"An enrollment request may be at most {ProtocolLimits.MaxEnrollRequestBytes / 1024} KiB.");
            return;
        }

        EnrollRequest request;
        try
        {
            request = EnrollRequest.Parser.ParseFrom(body);
        }
        catch (InvalidProtocolBufferException)
        {
            await Problems.WriteAsync(context, StatusCodes.Status400BadRequest, "Invalid enrollment request",
                "The enrollment request could not be read. Use a Fleeto agent of the same version as the server.");
            return;
        }

        var attempt = EnrollmentAttempt.Read(request);
        UsableEnrollmentToken? token;
        try
        {
            token = await _tokens.ValidateAsync(attempt, cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            _logger.LogWarning(ex, "Enrollment from {RemoteAddress}: database unavailable", remoteAddress);
            await ServiceUnavailableAsync(context, "The gateway cannot reach its database. Try again in a moment.");
            return;
        }

        if (token is null || attempt is null)
        {
            _metrics.EnrollmentRefused();
            _logger.LogInformation("Enrollment from {RemoteAddress} refused: token not usable", remoteAddress);
            await Problems.WriteAsync(context, StatusCodes.Status401Unauthorized, "Enrollment refused", TokenRefusedDetail);
            return;
        }

        // What follows needs a valid token, so the answers tell nothing to a caller without one. fleeto-signer checks all of it again;
        // refusing it here keeps a leaked token from filling the database, the audit log and the queue of the signer.
        using var share = _perToken.AttemptAcquire(token.Id);
        if (!share.IsAcquired)
        {
            _metrics.EnrollmentRefused();
            _logger.LogInformation("Enrollment from {RemoteAddress} refused: too many with enrollment token {TokenId}", remoteAddress, token.Id);
            context.Response.Headers.RetryAfter = "60";
            await Problems.WriteAsync(context, StatusCodes.Status429TooManyRequests, "Too many enrollment attempts",
                "Too many endpoints enroll with this token at the moment. Wait a minute and try again.");
            return;
        }

        if (InputText.Clean(attempt.Hostname, 255).Length == 0)
        {
            await Problems.WriteAsync(context, StatusCodes.Status400BadRequest, "Invalid enrollment request",
                "The enrollment request has no host name. Check the host name of the endpoint and run the install command again.");
            return;
        }

        try
        {
            if (attempt.CsrDer.Length > InputText.MaxCsrBytes)
            {
                throw new InvalidOperationException("The certificate signing request is too large.");
            }

            // Proof of possession and key type, before the signer spends work on it.
            InternalCertificateAuthority.CsrPublicKeyFingerprint(attempt.CsrDer);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            await Problems.WriteAsync(context, StatusCodes.Status400BadRequest, "Invalid certificate signing request",
                "The certificate signing request is invalid. It must be an ECDSA P-256 request signed with the agent key.");
            return;
        }

        SigningOutcome outcome;
        try
        {
            if (!await _tokens.HasRoomAsync(token, cancellationToken))
            {
                _metrics.EnrollmentRefused();
                _logger.LogWarning("Enrollment from {RemoteAddress} refused: {MaxPending} endpoints already wait for approval for deployment token {TokenId}",
                    remoteAddress, token.MaxPending, token.Id);
                await Problems.WriteAsync(context, StatusCodes.Status401Unauthorized, "Enrollment refused", EndpointApprovalRules.TooManyPendingReason);
                return;
            }

            outcome = await _signing.RequestAsync(SigningRequestKind.AgentEnrollment, token.ClientId, null, body, $"gateway:{remoteAddress}",
                cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            _metrics.EnrollmentFailed();
            _logger.LogWarning(ex, "Enrollment from {RemoteAddress}: could not write the signing request", remoteAddress);
            await ServiceUnavailableAsync(context, "The gateway cannot reach its database. Try again in a moment.");
            return;
        }

        switch (outcome.State)
        {
            case SigningOutcomeState.Completed when outcome.Result is not null:
                _metrics.EnrollmentCompleted();
                AllowNewCertificate(outcome.Result);
                _logger.LogInformation("Enrollment from {RemoteAddress} completed", remoteAddress);
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = ProtocolLimits.ProtobufContentType;
                context.Response.ContentLength = outcome.Result.Length;
                await context.Response.Body.WriteAsync(outcome.Result, cancellationToken);
                return;
            case SigningOutcomeState.Refused:
                _metrics.EnrollmentRefused();
                _logger.LogInformation("Enrollment from {RemoteAddress} refused by fleeto-signer", remoteAddress);
                await Problems.WriteAsync(context, StatusCodes.Status401Unauthorized, "Enrollment refused",
                    string.IsNullOrWhiteSpace(outcome.RefusalReason) ? TokenRefusedDetail : outcome.RefusalReason);
                return;
            case SigningOutcomeState.TimedOut:
                _metrics.EnrollmentFailed();
                _logger.LogWarning("Enrollment from {RemoteAddress}: fleeto-signer did not answer in time", remoteAddress);
                await ServiceUnavailableAsync(context, "Enrollment is taking longer than expected. Try again in a moment.");
                return;
            default:
                _metrics.EnrollmentFailed();
                _logger.LogWarning("Enrollment from {RemoteAddress}: fleeto-signer could not complete the request", remoteAddress);
                await ServiceUnavailableAsync(context, "Enrollment could not be completed. Try again in a moment.");
                return;
        }
    }

    /// <summary>Per remote address, an IPv6 address with its /64: at most N enrollment attempts per minute, answered with problem+json 429.</summary>
    public static void AddRateLimiting(IServiceCollection services, int permitsPerMinute)
    {
        services.AddRateLimiter(options =>
        {
            options.AddPolicy(RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress is { } address ? IpNetworks.Format(IpNetworks.AttackerNetwork(address)) : "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permitsPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));
            options.OnRejected = async (rejected, _) =>
            {
                // A signal for the security monitor (0.7.0).
                rejected.HttpContext.RequestServices.GetRequiredService<SecuritySignalRecorder>()
                    .Record(SecuritySignalKind.RateLimited, rejected.HttpContext.Connection.RemoteIpAddress,
                        GatewayScannerMiddleware.Subject(rejected.HttpContext.Request));
                var retryAfter = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var value) ? value : TimeSpan.FromMinutes(1);
                rejected.HttpContext.Response.Headers.RetryAfter =
                    ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                await Problems.WriteAsync(rejected.HttpContext, StatusCodes.Status429TooManyRequests, "Too many enrollment attempts",
                    "Too many enrollment attempts from this address. Wait a minute and try again.");
            };
        });
    }

    /// <summary>The agent connects right after enrolling; do not make it wait for the next allow list reload.</summary>
    private void AllowNewCertificate(byte[] enrollResponse)
    {
        try
        {
            var response = EnrollResponse.Parser.ParseFrom(enrollResponse);
            if (Guid.TryParse(response.EndpointId, out var endpointId))
            {
                _allowList.AddIssued(response.CertificateDer.ToByteArray(), endpointId);
            }
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or System.Security.Cryptography.CryptographicException)
        {
            _logger.LogWarning(ex, "The enrollment response from fleeto-signer could not be read; the certificate is allowed after the next reload");
        }
    }

    private static Task ServiceUnavailableAsync(HttpContext context, string detail)
    {
        context.Response.Headers.RetryAfter = "10";
        return Problems.WriteAsync(context, StatusCodes.Status503ServiceUnavailable, "Enrollment unavailable", detail);
    }

    private static bool IsProtobuf(string? contentType) =>
        contentType is not null &&
        contentType.Split(';', 2)[0].Trim().Equals(ProtocolLimits.ProtobufContentType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the body up to the limit. Returns null when it is larger.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var limit = ProtocolLimits.MaxEnrollRequestBytes;
        if (context.Request.ContentLength > limit)
        {
            return null;
        }

        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = limit;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(limit + 1);
        try
        {
            var total = 0;
            while (true)
            {
                int read;
                try
                {
                    read = await context.Request.Body.ReadAsync(buffer.AsMemory(total, limit + 1 - total), cancellationToken);
                }
                catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
                {
                    return null;
                }

                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > limit)
                {
                    return null;
                }
            }

            return buffer.AsSpan(0, total).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
