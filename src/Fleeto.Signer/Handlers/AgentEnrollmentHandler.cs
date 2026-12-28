using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Services;
using Fleeto.Protocol;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Signer.Keys;
using Fleeto.Signer.Processing;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Endpoint = Fleeto.Core.Entities.Endpoint;

namespace Fleeto.Signer.Handlers;

/// <summary>
/// Enrollment: checks the enrollment token and the CSR again (the gateway's pre-check is not trusted), creates the
/// endpoint as agent-only, issues its certificate and signs its first configuration, all in one transaction.
/// <para>
/// With an "enroll again" token (0.2.0, bound to an endpoint) no endpoint is created: the agent takes over the existing endpoint,
/// every earlier certificate of it is revoked (live sessions drop), its batch sequences are cleared because the new agent state
/// counts from 1, jobs that wait are cancelled, and tier, class, site, checks, alerts, notes and history stay as they are.
/// </para>
/// </summary>
public sealed class AgentEnrollmentHandler : ISigningRequestHandler
{
    public const string MalformedReason = "The enrollment request is malformed. Run the install command from the site page again.";
    public const string InvalidTokenReason =
        "The enrollment token is not valid. Copy the install command again from the site page, or create a new enrollment token.";
    public const string ExpiredTokenReason = "The enrollment token has expired. Create a new enrollment token for the site and run the new install command.";
    public const string RevokedTokenReason = "The enrollment token was revoked. Create a new enrollment token for the site and run the new install command.";
    public const string UsedUpTokenReason =
        "The enrollment token has already been used the maximum number of times. Create a new enrollment token for the site.";
    public const string InvalidCsrReason =
        "The certificate signing request is invalid: it must use an ECDSA P-256 key and be signed with that key. Reinstall the agent to generate a new key.";
    public const string MissingHostnameReason = "The enrollment request has no host name. Check the host name of the endpoint and run the install command again.";
    public const string MissingEndpointReason =
        "The endpoint this install command was created for no longer exists. Create a new enrollment token for the site.";
    public const string CancelledJobReason = "The agent was enrolled again before the job started.";

    public const string FirstFormatReason =
        "This enrollment token was made before an update of Fleeto and no longer enrolls an existing endpoint. Choose Enroll again on the endpoint and run the new install command.";
    public const string CreatorReason =
        "The user who created this install command may no longer add this endpoint. Ask somebody who may to choose Enroll again on the endpoint, and run the new install command.";
    public const string KnownKeyReason =
        "The key of this enrollment request already belongs to an endpoint. Run the install command again; the agent then makes a new key.";

    private readonly SignerKeyRing _keyRing;
    private readonly AgentConfigSigner _configSigner;
    private readonly ILogger<AgentEnrollmentHandler> _logger;

    public AgentEnrollmentHandler(SignerKeyRing keyRing, AgentConfigSigner configSigner, ILogger<AgentEnrollmentHandler> logger)
    {
        _keyRing = keyRing;
        _configSigner = configSigner;
        _logger = logger;
    }

    public SigningRequestKind Kind => SigningRequestKind.AgentEnrollment;

    public async Task<SigningOutcome> HandleAsync(SigningContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var request = context.Request;
        var now = context.Now;

        if (request.Payload.Length is 0 or > ProtocolLimits.MaxEnrollRequestBytes)
        {
            return SigningOutcome.Refused(MalformedReason);
        }

        EnrollRequest enroll;
        try
        {
            enroll = EnrollRequest.Parser.ParseFrom(request.Payload);
        }
        catch (InvalidProtocolBufferException)
        {
            return SigningOutcome.Refused(MalformedReason);
        }

        // Token: shape, row (locked, so concurrent enrollments count uses correctly), proof that the agent holds it, client, usability.
        if (EnrollmentAttempt.Read(enroll) is not { } attempt)
        {
            return SigningOutcome.Refused(InvalidTokenReason);
        }

        if (attempt.CsrDer.Length is 0 or > InputText.MaxCsrBytes)
        {
            return SigningOutcome.Refused(MalformedReason);
        }

        var tokenId = attempt.TokenId;

        var tokens = await db.EnrollmentTokens.FromSql($"""
            SELECT * FROM "EnrollmentTokens" WHERE "Id" = {tokenId} FOR UPDATE
            """).IgnoreQueryFilters().ToListAsync(cancellationToken);
        var token = tokens.Count == 1 ? tokens[0] : null;

        // Checked even when the row is missing, so the response time does not depend on which check failed.
        var proven = attempt.Proves(token);
        if (token is null || !proven || request.ClientId != token.ClientId)
        {
            return SigningOutcome.Refused(InvalidTokenReason);
        }

        if (!token.IsUsable(now))
        {
            return SigningOutcome.Refused(token.RevokedAt is not null ? RevokedTokenReason
                : token.IsExpired(now) ? ExpiredTokenReason
                : UsedUpTokenReason);
        }

        // An existing endpoint is taken over only by a request the holder of the token signed: whoever reads a token of the first format on
        // the way could otherwise take the place of the endpoint.
        if (token.EndpointId is not null && !attempt.IsSigned)
        {
            return SigningOutcome.Refused(FirstFormatReason);
        }

        // CSR: proof of possession and P-256, checked before anything is written.
        var csrDer = attempt.CsrDer;
        string publicKeyFingerprint;
        try
        {
            publicKeyFingerprint = InternalCertificateAuthority.CsrPublicKeyFingerprint(csrDer);
        }
        catch (InvalidOperationException)
        {
            return SigningOutcome.Refused(InvalidCsrReason);
        }

        // The agent makes a new key for every enrollment, so a key that is known is a request sent a second time.
        // A deleted endpoint took its certificates along, so the keys that enrolled are remembered as long as the token exists.
        if (await db.AgentCertificates.IgnoreQueryFilters().AnyAsync(c => c.PublicKeyFingerprint == publicKeyFingerprint, cancellationToken) ||
            await db.EnrolledKeys.IgnoreQueryFilters().AnyAsync(k => k.KeyFingerprint == publicKeyFingerprint, cancellationToken))
        {
            return SigningOutcome.Refused(KnownKeyReason);
        }

        var hostname = InputText.Clean(attempt.Hostname, 255);
        if (hostname.Length == 0)
        {
            return SigningOutcome.Refused(MissingHostnameReason);
        }

        // Saved with the endpoint; a refusal after this rolls it back.
        db.EnrolledKeys.Add(new EnrolledKey { KeyFingerprint = publicKeyFingerprint, ClientId = token.ClientId, TokenId = token.Id, EnrolledAt = now });

        var os = attempt.Os;
        if (token.EndpointId is { } existingEndpointId)
        {
            return await EnrollAgainAsync(context, token, existingEndpointId, attempt, os, csrDer, hostname, cancellationToken);
        }

        // A deployment token (0.9.0): the endpoint waits for approval, and only so many may wait at once per token, so a leaked token
        // fills the list only that far. Counted under the token's row lock, so concurrent enrollments cannot pass the limit together.
        var pending = token.Kind == EnrollmentTokenKind.Deployment;
        if (pending)
        {
            var waiting = await db.Endpoints.IgnoreQueryFilters()
                .CountAsync(e => e.EnrolledWithTokenId == token.Id && e.ApprovalState == EndpointApprovalState.Pending, cancellationToken);
            if (waiting >= (token.MaxPending ?? EndpointApprovalRules.DefaultMaxPending))
            {
                _logger.LogWarning("Refused an enrollment with deployment token {TokenId}: {Waiting} endpoints already wait for approval",
                    token.Id, waiting);
                return SigningOutcome.Refused(EndpointApprovalRules.TooManyPendingReason);
            }
        }

        var endpoint = new Endpoint
        {
            Id = Guid.NewGuid(),
            ClientId = token.ClientId,
            SiteId = token.SiteId,
            Hostname = hostname,
            DetectedClass = os.IsServer ? EndpointClass.Server : EndpointClass.Workstation,
            Tier = EndpointTier.AgentOnly,
            Source = EndpointSource.Agent,
            OsPlatform = InputText.Clean(os.Platform, 20).ToLowerInvariant(),
            OsName = InputText.Clean(os.Name, 200),
            OsVersion = InputText.Clean(os.Version, 100),
            Architecture = InputText.Clean(os.Architecture, 20).ToLowerInvariant(),
            AgentVersion = InputText.Clean(attempt.AgentVersion, 50),
            ApprovalState = pending ? EndpointApprovalState.Pending : EndpointApprovalState.Approved,
            EnrolledWithTokenId = pending ? token.Id : null,
            EnrolledAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Endpoints.Add(endpoint);

        var certificate = _keyRing.IssueAgentCertificate(csrDer, endpoint.Id, now);
        db.AgentCertificates.Add(new AgentCertificate
        {
            Id = Guid.NewGuid(),
            ClientId = endpoint.ClientId,
            EndpointId = endpoint.Id,
            Fingerprint = certificate.Fingerprint,
            PublicKeyFingerprint = certificate.PublicKeyFingerprint,
            SerialNumber = certificate.SerialNumber,
            IssuedAt = now,
            ExpiresAt = certificate.NotAfter
        });

        token.UseCount++;

        var ipAddress = SigningRequestProcessor.IpAddressFrom(request.RequestedBy);
        // Never the token: only its id, which is not a credential.
        await SignerAudit.WriteAsync(db, new AuditRecord(pending ? AuditActions.EndpointEnrolledPendingApproval : AuditActions.EndpointEnrolled,
            "Endpoint", endpoint.Id.ToString(), endpoint.ClientId, AuditActorType.Agent, endpoint.Id.ToString(), hostname,
            new
            {
                Hostname = hostname,
                SiteId = endpoint.SiteId,
                TokenId = token.Id,
                TokenKind = token.Kind.ToString(),
                CertificateFingerprint = certificate.Fingerprint
            }, ipAddress), now, cancellationToken);
        await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.CertificateIssued, "Endpoint", endpoint.Id.ToString(),
            endpoint.ClientId, AuditActorType.Agent, endpoint.Id.ToString(), hostname,
            new
            {
                Hostname = hostname,
                SiteId = endpoint.SiteId,
                TokenId = token.Id,
                CertificateFingerprint = certificate.Fingerprint,
                certificate.SerialNumber,
                ExpiresAt = certificate.NotAfter
            }, ipAddress), now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);

        var config = await _configSigner.SignAsync(context, endpoint.Id, cancellationToken);
        if (config.Status != ConfigSignStatus.Issued)
        {
            // A brand-new agent-only endpoint always gets version 1; anything else means something is badly wrong,
            // and the whole enrollment is rolled back rather than leaving an endpoint without a signed configuration.
            throw new InvalidOperationException($"The initial configuration for a new endpoint was not issued ({config.Status}).");
        }

        var response = new EnrollResponse
        {
            EndpointId = endpoint.Id.ToString("D"),
            InstanceId = _keyRing.InstanceId.ToString("D"),
            CertificateDer = ByteString.CopyFrom(certificate.CertificateDer),
            CaCertificateDer = ByteString.CopyFrom(_keyRing.CaCertificateDer),
            InstanceSigningPublicKey = ByteString.CopyFrom(_keyRing.SigningPublicKey),
            InstanceSigningKeyId = _keyRing.SigningKeyId,
            InstanceSigningKeyCaSignature = ByteString.CopyFrom(_keyRing.SignSigningKeyWithCa())
        };
        BindToEnrollment(response, endpoint.Id, now, config.Version);

        _logger.LogInformation("Enrolled endpoint {EndpointId} ({Hostname}) in site {SiteId} with token {TokenId}{Pending}",
            endpoint.Id, hostname, endpoint.SiteId, token.Id, pending ? "; it waits for approval" : string.Empty);

        return SigningOutcome.Completed(response.ToByteArray(),
            new PendingNotification(NotificationChannels.EndpointStatus, endpoint.Id.ToString()),
            new PendingNotification(NotificationChannels.EndpointConfig, endpoint.Id.ToString()));
    }

    /// <summary>From when signed work counts for this enrollment, vouched for by the instance CA.</summary>
    private void BindToEnrollment(EnrollResponse response, Guid endpointId, DateTime now, long configVersion)
    {
        response.EnrolledAt = Timestamp.FromDateTime(DateTime.SpecifyKind(now, DateTimeKind.Utc));
        response.MinimumConfigVersion = (ulong)configVersion;
        response.EnrollmentCaSignature = ByteString.CopyFrom(_keyRing.SignEnrollmentWithCa(endpointId, response.CertificateDer.ToByteArray(),
            response.EnrolledAt, response.MinimumConfigVersion));
    }

    private async Task<SigningOutcome> EnrollAgainAsync(SigningContext context, EnrollmentToken token, Guid endpointId, EnrollmentAttempt attempt, OsInfo os,
        byte[] csrDer, string hostname, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = context.Now;

        // Locked: a concurrent revocation, deletion or second enrollment of the same endpoint waits for this transaction.
        var endpoints = await db.Endpoints.FromSql($"""
            SELECT * FROM "Endpoints" WHERE "Id" = {endpointId} FOR UPDATE
            """).IgnoreQueryFilters().ToListAsync(cancellationToken);
        var endpoint = endpoints.Count == 1 ? endpoints[0] : null;
        if (endpoint is null || endpoint.ClientId != token.ClientId || endpoint.Source != EndpointSource.Agent)
        {
            return SigningOutcome.Refused(MissingEndpointReason);
        }

        // The token takes the place of the endpoint in the name of the user who made it, so that user must still be allowed to (0.9.1), as
        // the initiator of a job must.
        if (token.CreatedByUserId is not { } creator ||
            !await ScriptCheckResolver.UserHasPermissionAsync(db, creator, Permissions.EndpointsEnroll, cancellationToken) ||
            !await UserAccessResolver.MayReachAsync(db, creator, endpoint.ClientId, endpoint.SiteId, endpoint.Id, cancellationToken))
        {
            return SigningOutcome.Refused(CreatorReason);
        }

        var revoked = await db.AgentCertificates.IgnoreQueryFilters()
            .Where(c => c.EndpointId == endpointId && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.RevokedAt, now)
                .SetProperty(c => c.RevokedByUserId, token.CreatedByUserId)
                .SetProperty(c => c.RevokedReason, "The agent was enrolled again."), cancellationToken);
        // Jobs that were signed for the earlier enrollment; the agent refuses them, because they were issued before this one.
        var cancelledJobs = await db.Jobs.IgnoreQueryFilters().Where(j => j.EndpointId == endpointId && j.State == JobState.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Cancelled)
                .SetProperty(j => j.CompletedAt, now)
                .SetProperty(j => j.Error, CancelledJobReason), cancellationToken);
        await db.IngestBatches.IgnoreQueryFilters().Where(b => b.EndpointId == endpointId).ExecuteDeleteAsync(cancellationToken);

        var previousHostname = endpoint.Hostname;
        endpoint.Hostname = hostname;
        // The class stays: it decides which policy applies, and changing it needs more than adding endpoints (ScriptApprovalGuard in web).
        endpoint.ReportedClass = os.IsServer ? EndpointClass.Server : EndpointClass.Workstation;
        endpoint.OsPlatform = InputText.Clean(os.Platform, 20).ToLowerInvariant();
        endpoint.OsName = InputText.Clean(os.Name, 200);
        endpoint.OsVersion = InputText.Clean(os.Version, 100);
        endpoint.Architecture = InputText.Clean(os.Architecture, 20).ToLowerInvariant();
        endpoint.AgentVersion = InputText.Clean(attempt.AgentVersion, 50);
        endpoint.AppliedConfigVersion = 0;
        endpoint.IsOnline = false;
        endpoint.EnrolledAt = now;
        endpoint.UpdatedAt = now;

        var certificate = _keyRing.IssueAgentCertificate(csrDer, endpoint.Id, now);
        db.AgentCertificates.Add(new AgentCertificate
        {
            Id = Guid.NewGuid(),
            ClientId = endpoint.ClientId,
            EndpointId = endpoint.Id,
            Fingerprint = certificate.Fingerprint,
            PublicKeyFingerprint = certificate.PublicKeyFingerprint,
            SerialNumber = certificate.SerialNumber,
            IssuedAt = now,
            ExpiresAt = certificate.NotAfter
        });
        token.UseCount++;

        var ipAddress = SigningRequestProcessor.IpAddressFrom(context.Request.RequestedBy);
        await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.EndpointEnrolledAgain, "Endpoint", endpoint.Id.ToString(),
            endpoint.ClientId, AuditActorType.Agent, endpoint.Id.ToString(), hostname,
            new
            {
                Hostname = hostname,
                PreviousHostname = previousHostname,
                TokenId = token.Id,
                RevokedCertificates = revoked,
                CancelledJobs = cancelledJobs,
                CertificateFingerprint = certificate.Fingerprint
            }, ipAddress), now, cancellationToken);
        await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.CertificateIssued, "Endpoint", endpoint.Id.ToString(),
            endpoint.ClientId, AuditActorType.Agent, endpoint.Id.ToString(), hostname,
            new
            {
                Hostname = hostname,
                endpoint.SiteId,
                TokenId = token.Id,
                CertificateFingerprint = certificate.Fingerprint,
                certificate.SerialNumber,
                ExpiresAt = certificate.NotAfter
            }, ipAddress), now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);

        // Always a new version, also with the same content: the agent accepts no version below it, so no configuration of an earlier
        // enrollment can come back.
        var config = await _configSigner.SignAsync(context, endpoint.Id, cancellationToken, newVersion: true);
        if (config.Status != ConfigSignStatus.Issued)
        {
            throw new InvalidOperationException($"The configuration of the endpoint that enrolled again was not signed ({config.Status}).");
        }

        var response = new EnrollResponse
        {
            EndpointId = endpoint.Id.ToString("D"),
            InstanceId = _keyRing.InstanceId.ToString("D"),
            CertificateDer = ByteString.CopyFrom(certificate.CertificateDer),
            CaCertificateDer = ByteString.CopyFrom(_keyRing.CaCertificateDer),
            InstanceSigningPublicKey = ByteString.CopyFrom(_keyRing.SigningPublicKey),
            InstanceSigningKeyId = _keyRing.SigningKeyId,
            InstanceSigningKeyCaSignature = ByteString.CopyFrom(_keyRing.SignSigningKeyWithCa())
        };
        BindToEnrollment(response, endpoint.Id, now, config.Version);

        _logger.LogInformation("Endpoint {EndpointId} ({Hostname}) enrolled again with token {TokenId}; {Revoked} earlier certificate(s) revoked",
            endpoint.Id, hostname, token.Id, revoked);

        return SigningOutcome.Completed(response.ToByteArray(),
            new PendingNotification(NotificationChannels.Revocations, endpoint.Id.ToString()),
            new PendingNotification(NotificationChannels.EndpointStatus, endpoint.Id.ToString()),
            new PendingNotification(NotificationChannels.EndpointConfig, endpoint.Id.ToString()));
    }
}
