using System.Security.Cryptography;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Protocol.Agent.V1;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using ProtoCheckType = Fleeto.Protocol.Agent.V1.CheckType;
using ProtoTier = Fleeto.Protocol.Agent.V1.Tier;

namespace Fleeto.Infrastructure.Services;

/// <summary>
/// Computes the configuration an endpoint should run, from the database only. Used by the signer, which signs
/// what it computed itself rather than anything another container proposes.
/// </summary>
public sealed class AgentConfigBuilder
{
    private readonly LicenseService _licenses;

    public AgentConfigBuilder(LicenseService licenses)
    {
        _licenses = licenses;
    }

    public sealed record Built(AgentConfig Config, string ContentHash, Endpoint Endpoint);

    /// <summary>
    /// Builds the configuration without version and issue time. Returns null when the endpoint does not exist.
    /// The content hash covers everything else, so an unchanged configuration is not re-issued.
    /// </summary>
    public async Task<Built?> BuildAsync(FleetoDbContext db, Guid endpointId, Guid instanceId, CancellationToken cancellationToken = default)
    {
        var endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == endpointId, cancellationToken);
        if (endpoint is null)
        {
            return null;
        }

        var licenseStatus = await _licenses.GetStatusAsync(db, cancellationToken);
        var effectiveTier = TierRules.EffectiveTier(endpoint.Tier, licenseStatus);

        var policy = await EffectivePolicies.LoadAsync(db, endpoint.Id, cancellationToken) ?? new Policy();

        var config = new AgentConfig
        {
            InstanceId = instanceId.ToString("D"),
            EndpointId = endpoint.Id.ToString("D"),
            Tier = effectiveTier == EndpointTier.Managed ? ProtoTier.Managed : ProtoTier.AgentOnly,
            HeartbeatIntervalSeconds = (uint)Math.Clamp(policy.HeartbeatIntervalSeconds, 10, 300),
            InventoryIntervalSeconds = (uint)Math.Clamp(policy.InventoryIntervalSeconds, 900, 7 * 86400)
        };

        if (effectiveTier == EndpointTier.Managed)
        {
            // Storage analysis (0.6.0) is for managed endpoints only; an agent-only configuration never asks for scans.
            config.StorageScanIntervalHours = StorageRules.IsValidScanInterval(policy.StorageScanIntervalHours)
                ? (uint)policy.StorageScanIntervalHours
                : StorageRules.DefaultScanIntervalHours;

            // Patch scans by the Fleeto agent (0.9.0): only where its engine is Fleeto, so an endpoint Action1 patches is never scanned
            // twice. Older agents ignore the field.
            var inventory = await db.InventorySnapshots.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(i => i.EndpointId == endpoint.Id, cancellationToken);
            var patchState = await db.EndpointPatchStates.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(s => s.EndpointId == endpoint.Id, cancellationToken);
            var engine = PatchEngineRules.EngineFor(endpoint, licenseStatus, inventory, patchState).Engine;
            config.PatchScanIntervalHours = PatchScanRules.IntervalHours(effectiveTier,
                PatchEngineRules.EngineFor(endpoint, licenseStatus, inventory, patchState), endpoint.OsPlatform);

            // Automatic Windows Update off (0.7.0): only where Action1 really patches the endpoint, or it would get no updates at all; for a
            // policy of engine Fleeto (0.9.0) where Fleeto patches it.
            var patchPolicy = await EffectivePolicies.LoadPatchPolicyAsync(db, endpoint.Id, cancellationToken);
            Action1AgentStatus? action1 = patchPolicy is { Enabled: true, TurnOffWindowsUpdate: true, Engine: PatchEngine.Action1 }
                ? await db.Action1AgentInstallStates.IgnoreQueryFilters().AsNoTracking()
                    .Where(a => a.EndpointId == endpoint.Id)
                    .Select(a => (Action1AgentStatus?)a.Status)
                    .FirstOrDefaultAsync(cancellationToken)
                : null;
            config.TurnOffWindowsUpdate = WindowsUpdateRules.Applies(effectiveTier, endpoint.OsPlatform, patchPolicy, action1, engine);

            // The switches of a patch policy of engine Fleeto (0.9.0 step 4), only where Fleeto patches the endpoint and the agent scans.
            var fleetoPolicy = config.PatchScanIntervalHours > 0 && patchPolicy is { Enabled: true, Engine: PatchEngine.Fleeto } ? patchPolicy : null;
            var windows = string.Equals(endpoint.OsPlatform, "windows", StringComparison.OrdinalIgnoreCase);
            config.MicrosoftUpdate = windows && fleetoPolicy is { MicrosoftUpdate: true };
            config.PatchIncludeDrivers = windows && fleetoPolicy is { IncludeDrivers: true };
            config.TurnOffDistributionUpdates = !windows && fleetoPolicy is { TurnOffDistributionUpdates: true };

            var checks = await EffectiveCheckResolver.LoadAsync(db, endpoint, includeDisabledOnEndpoint: false, cancellationToken);
            var scriptBytes = 0L;
            // A check Fleeto evaluates itself (the missing updates of Action1) never reaches the agent.
            foreach (var check in checks.Where(c => CheckCatalog.Get(c.Type).RunsOnAgent))
            {
                var spec = new CheckSpec
                {
                    Id = check.Id.ToString("D"),
                    Type = ToProto(check.Type),
                    IntervalSeconds = (uint)Math.Clamp(check.IntervalSeconds, CheckParameters.MinimumIntervalSeconds, CheckParameters.MaximumIntervalSeconds)
                };
                var parameters = CheckParameters.Parse(check.Definition.ParametersJson);
                foreach (var (key, value) in parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    spec.Parameters[key] = value;
                }

                // The process list of a CPU or memory usage check starts at its lowest effective threshold; only the server sets it.
                spec.Parameters.Remove(ProcessListRules.Parameter);
                if (ProcessListRules.Applies(check.Type) && ProcessListRules.ListAt(check.WarningThreshold, check.CriticalThreshold) is { } listAt)
                {
                    spec.Parameters[ProcessListRules.Parameter] = ProcessListRules.FormatParameter(listAt);
                }

                if (check.Type == Core.Entities.CheckType.Script)
                {
                    spec.IntervalSeconds = Math.Max(spec.IntervalSeconds, (uint)ScriptRules.MinCheckIntervalSeconds);
                    parameters.TryGetValue(CheckCatalog.ScriptParameter, out var scriptId);
                    var resolved = await ScriptCheckResolver.ResolveAsync(db, scriptId, endpoint.ClientId, endpoint.OsPlatform,
                        policy.ScriptApprovalRequired, cancellationToken);
                    var reason = resolved.UnavailableReason;
                    if (resolved.Version is { } version && reason is null)
                    {
                        var size = System.Text.Encoding.UTF8.GetByteCount(version.Body);
                        if (scriptBytes + size > ScriptRules.MaxCheckScriptBytesPerConfig)
                        {
                            reason = ScriptCheckResolver.TooLargeReason;
                        }
                        else
                        {
                            scriptBytes += size;
                            spec.Parameters["timeout_seconds"] = Math.Min(Math.Min(version.TimeoutSeconds, ScriptRules.MaxCheckTimeoutSeconds),
                                (int)Math.Min(spec.IntervalSeconds, int.MaxValue)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            spec.Script = new ScriptJob
                            {
                                Language = ToProto(resolved.Script!.Language),
                                Name = resolved.Script.Name,
                                Version = (uint)version.Number,
                                Body = version.Body,
                                Sha256 = version.Sha256
                            };
                        }
                    }

                    if (reason is not null)
                    {
                        spec.Parameters["unavailable"] = reason;
                    }
                }

                config.Checks.Add(spec);
            }

            Fit(config);
        }

        return new Built(config, ContentHash(config), endpoint);
    }

    /// <summary>
    /// Leaves scripts out, the largest first, until the agent accepts the size of the whole configuration: parameters and names count too.
    /// </summary>
    public static void Fit(AgentConfig config)
    {
        while (config.CalculateSize() > ScriptRules.MaxConfigBytes)
        {
            var largest = config.Checks.Where(c => c.Script is not null).MaxBy(c => c.Script.CalculateSize());
            if (largest is null)
            {
                return;
            }

            largest.Script = null;
            largest.Parameters.Remove("timeout_seconds");
            largest.Parameters["unavailable"] = ScriptCheckResolver.TooLargeReason;
        }
    }

    /// <summary>Hash of the configuration with version and issue time cleared. Deterministic protobuf serialization.</summary>
    public static string ContentHash(AgentConfig config)
    {
        var copy = config.Clone();
        copy.Version = 0;
        copy.IssuedAt = null;
        using var stream = new MemoryStream();
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            output.Deterministic = true;
            copy.WriteTo(output);
        }

        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    public static ProtoCheckType ToProto(Core.Entities.CheckType type) => type switch
    {
        Core.Entities.CheckType.CpuUsage => ProtoCheckType.CpuUsage,
        Core.Entities.CheckType.MemoryUsage => ProtoCheckType.MemoryUsage,
        Core.Entities.CheckType.DiskFree => ProtoCheckType.DiskFree,
        Core.Entities.CheckType.ServiceRunning => ProtoCheckType.ServiceRunning,
        Core.Entities.CheckType.Uptime => ProtoCheckType.Uptime,
        Core.Entities.CheckType.Ping => ProtoCheckType.Ping,
        Core.Entities.CheckType.TcpPort => ProtoCheckType.TcpPort,
        Core.Entities.CheckType.Http => ProtoCheckType.Http,
        Core.Entities.CheckType.ProcessRunning => ProtoCheckType.ProcessRunning,
        Core.Entities.CheckType.PendingReboot => ProtoCheckType.PendingReboot,
        Core.Entities.CheckType.File => ProtoCheckType.File,
        Core.Entities.CheckType.CertificateExpiry => ProtoCheckType.CertificateExpiry,
        Core.Entities.CheckType.EventLog => ProtoCheckType.EventLog,
        Core.Entities.CheckType.SecurityCenter => ProtoCheckType.SecurityCenter,
        Core.Entities.CheckType.Script => ProtoCheckType.Script,
        Core.Entities.CheckType.RaidState => ProtoCheckType.RaidState,
        Core.Entities.CheckType.DiskHealth => ProtoCheckType.DiskHealth,
        Core.Entities.CheckType.DiskTemperature => ProtoCheckType.DiskTemperature,
        Core.Entities.CheckType.VirtualMachine => ProtoCheckType.VirtualMachine,
        _ => ProtoCheckType.Unspecified
    };

    public static Protocol.Agent.V1.ScriptLanguage ToProto(Core.Entities.ScriptLanguage language) => language switch
    {
        Core.Entities.ScriptLanguage.PowerShell => Protocol.Agent.V1.ScriptLanguage.Powershell,
        Core.Entities.ScriptLanguage.Batch => Protocol.Agent.V1.ScriptLanguage.Batch,
        Core.Entities.ScriptLanguage.Shell => Protocol.Agent.V1.ScriptLanguage.Shell,
        _ => Protocol.Agent.V1.ScriptLanguage.Bash
    };
}
