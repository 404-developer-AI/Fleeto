using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Services;
using Fleeto.Signer.Keys;
using Fleeto.Signer.Processing;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using AgentConfig = Fleeto.Protocol.Agent.V1.AgentConfig;
using ProtoTier = Fleeto.Protocol.Agent.V1.Tier;

namespace Fleeto.Signer.Handlers;

public enum ConfigSignStatus
{
    /// <summary>The endpoint does not exist (deleted); nothing to sign.</summary>
    EndpointNotFound,
    /// <summary>The stored configuration already has this content; no new version.</summary>
    Unchanged,
    /// <summary>A new version was signed and stored.</summary>
    Issued,
    /// <summary>The computed configuration broke a tier rule; nothing was signed.</summary>
    TierViolation,
    /// <summary>The configuration is larger than the agent accepts, also without scripts; nothing was signed.</summary>
    TooLarge
}

public sealed record ConfigSignResult(ConfigSignStatus Status, long Version = 0);

/// <summary>
/// Computes, signs and stores an endpoint's agent configuration inside the caller's transaction. Shared by the
/// AgentConfig handler and enrollment (which issues version 1 in the same transaction as the endpoint).
/// </summary>
public sealed class AgentConfigSigner
{
    public const string TierViolationReason =
        "The computed configuration does not match the endpoint's tier, so it was not signed. See the signer log.";

    public const string TooLargeReason =
        "The checks of this endpoint together make a configuration larger than the agent accepts. Link fewer monitoring templates to it.";

    /// <summary>
    /// How far above the database the version an agent reports is followed: after a restore of the database an agent runs a newer
    /// configuration than the database knows. Bounded, so an agent cannot push the number to its end in one step.
    /// </summary>
    public const long MaxVersionLead = 1_000_000;

    private readonly AgentConfigBuilder _builder;
    private readonly SignerKeyRing _keyRing;
    private readonly ILogger<AgentConfigSigner> _logger;

    public AgentConfigSigner(AgentConfigBuilder builder, SignerKeyRing keyRing, ILogger<AgentConfigSigner> logger)
    {
        _builder = builder;
        _keyRing = keyRing;
        _logger = logger;
    }

    /// <param name="newVersion">Signs a new version also when the content did not change.</param>
    public async Task<ConfigSignResult> SignAsync(SigningContext context, Guid endpointId, CancellationToken cancellationToken, bool newVersion = false)
    {
        var db = context.Db;

        // Serializes config signing per endpoint across signer processes, so two requests cannot both compute the
        // same next version. NO KEY UPDATE does not block rows that merely reference the endpoint.
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Endpoints" WHERE "Id" = {endpointId} FOR NO KEY UPDATE""", cancellationToken);

        var built = await _builder.BuildAsync(db, endpointId, _keyRing.InstanceId, cancellationToken);
        if (built is null)
        {
            return new ConfigSignResult(ConfigSignStatus.EndpointNotFound);
        }

        var config = built.Config;

        // Tier enforcement layer 2 (the signer): whatever the builder computed, an agent-only configuration never
        // carries checks or turns Windows Update off, and an agent-only endpoint never gets a managed configuration.
        var violation = config.Tier switch
        {
            ProtoTier.Managed when built.Endpoint.Tier != EndpointTier.Managed => "managed configuration for an agent-only endpoint",
            ProtoTier.Managed when built.Endpoint.ApprovalState != EndpointApprovalState.Approved => "managed configuration for an endpoint that waits for approval",
            ProtoTier.Managed => null,
            ProtoTier.AgentOnly when config.Checks.Count > 0 => "agent-only configuration with checks",
            ProtoTier.AgentOnly when config.TurnOffWindowsUpdate => "agent-only configuration that turns Windows Update off",
            ProtoTier.AgentOnly => null,
            _ => "configuration without a tier"
        };
        if (violation is null && (config.EndpointId != endpointId.ToString("D") || config.InstanceId != _keyRing.InstanceId.ToString("D")))
        {
            violation = "configuration for another endpoint or instance";
        }

        if (violation is not null)
        {
            _logger.LogCritical("Refused to sign a {Violation} (endpoint {EndpointId}, stored tier {Tier}). This indicates a bug or tampering",
                violation, endpointId, built.Endpoint.Tier);
            return new ConfigSignResult(ConfigSignStatus.TierViolation);
        }

        if (config.CalculateSize() > ScriptRules.MaxConfigBytes)
        {
            _logger.LogError("The configuration of endpoint {EndpointId} is {Size} bytes, more than an agent accepts; it was not signed", endpointId,
                config.CalculateSize());
            return new ConfigSignResult(ConfigSignStatus.TooLarge);
        }

        var existing = await db.EndpointConfigs.IgnoreQueryFilters().SingleOrDefaultAsync(c => c.EndpointId == endpointId, cancellationToken);
        var known = Math.Max(existing?.Version ?? 0, built.Endpoint.ConfigVersion);
        var ahead = built.Endpoint.AppliedConfigVersion > known && built.Endpoint.AppliedConfigVersion - known <= MaxVersionLead;
        if (!newVersion && !ahead && existing is not null && existing.ContentHash == built.ContentHash && existing.KeyId == _keyRing.SigningKeyId)
        {
            return new ConfigSignResult(ConfigSignStatus.Unchanged, existing.Version);
        }

        var version = (ahead ? built.Endpoint.AppliedConfigVersion : known) + 1;
        config.Version = (ulong)version;
        config.IssuedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(context.Now, DateTimeKind.Utc));

        var payload = SerializeDeterministic(config);
        var signature = _keyRing.Sign(SignatureContexts.AgentConfig, payload);

        await AuditScriptsAsync(context, built.Endpoint, existing, config, version, cancellationToken);
        if (existing is null)
        {
            db.EndpointConfigs.Add(new EndpointConfig
            {
                EndpointId = endpointId,
                ClientId = built.Endpoint.ClientId,
                Version = version,
                Payload = payload,
                Signature = signature,
                KeyId = _keyRing.SigningKeyId,
                ContentHash = built.ContentHash,
                CreatedAt = context.Now
            });
        }
        else
        {
            existing.Version = version;
            existing.Payload = payload;
            existing.Signature = signature;
            existing.KeyId = _keyRing.SigningKeyId;
            existing.ContentHash = built.ContentHash;
            existing.CreatedAt = context.Now;
        }

        await db.SaveChangesAsync(cancellationToken);
        await db.Endpoints.IgnoreQueryFilters()
            .Where(e => e.Id == endpointId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.ConfigVersion, version), cancellationToken);

        _logger.LogInformation("Signed configuration version {Version} for endpoint {EndpointId} ({Tier}, {Checks} checks)",
            version, endpointId, config.Tier, config.Checks.Count);
        return new ConfigSignResult(ConfigSignStatus.Issued, version);
    }

    /// <summary>
    /// Script checks run on the endpoint like a job does, so a configuration whose scripts differ from the one before it gets an audit entry
    /// with each script, its version and its hash. An unchanged set gets none.
    /// </summary>
    private static async Task AuditScriptsAsync(SigningContext context, Endpoint endpoint, EndpointConfig? existing, AgentConfig config, long version,
        CancellationToken cancellationToken)
    {
        const int listed = 100;
        var before = ScriptsOf(existing is null ? null : AgentConfig.Parser.ParseFrom(existing.Payload));
        var after = ScriptsOf(config);
        if (before.SetEquals(after))
        {
            return;
        }

        await SignerAudit.WriteAsync(context.Db, new AuditRecord(AuditActions.ConfigScriptsSigned, "Endpoint", endpoint.Id.ToString(), endpoint.ClientId,
            AuditActorType.System, SignerAudit.ActorName, SignerAudit.ActorName,
            new
            {
                endpoint.Hostname,
                ConfigVersion = version,
                Scripts = after.Count,
                Added = after.Except(before).OrderBy(s => s.Name, StringComparer.Ordinal).Take(listed),
                Removed = before.Except(after).OrderBy(s => s.Name, StringComparer.Ordinal).Take(listed)
            }), context.Now, cancellationToken);
    }

    private sealed record CheckScript(string ScriptId, string Name, uint Version, string Sha256);

    private static HashSet<CheckScript> ScriptsOf(AgentConfig? config) => config is null ? [] :
        [.. config.Checks.Where(c => c.Script is not null).Select(c => new CheckScript(
            c.Parameters.TryGetValue(CheckCatalog.ScriptParameter, out var id) ? id : string.Empty, c.Script.Name, c.Script.Version, c.Script.Sha256))];

    /// <summary>Deterministic protobuf serialization: the bytes that are signed and that the agent verifies as-is.</summary>
    public static byte[] SerializeDeterministic(IMessage message)
    {
        using var stream = new MemoryStream();
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            output.Deterministic = true;
            message.WriteTo(output);
        }

        return stream.ToArray();
    }
}
