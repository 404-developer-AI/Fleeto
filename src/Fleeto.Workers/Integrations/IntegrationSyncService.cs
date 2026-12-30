using Fleeto.Core.Domain;
using System.Text.Json;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Talks to the external products of the instance (0.4.0). Every call to Action1 is made here and nowhere else: only the
/// workers are on the egress network, web cannot reach the internet at all (see <c>deploy/compose/compose.yml</c>). Web
/// asks by setting <see cref="Integration.SyncRequestedAt"/> and notifying <c>fleeto_integrations</c>; this service runs
/// the call and writes the result and the tenants back, which web shows.
/// <para>
/// It also refreshes the tenants on its own every <see cref="RefreshInterval"/>, so the names an admin maps stay current
/// without anyone pressing a button. A product that keeps failing is left alone by the circuit breaker until its pause
/// has passed; a request an admin made is always attempted, so the button never silently does nothing.
/// </para>
/// </summary>
public sealed class IntegrationSyncService : WorkerLoop
{
    /// <summary>How often the tenants are read again without anybody asking.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(4);

    /// <summary>How often the link to the product's own agent installer is read again per tenant (0.4.0 step 3).</summary>
    public static readonly TimeSpan AgentInstallerInterval = TimeSpan.FromHours(24);

    /// <summary>
    /// How soon a tenant without a link is asked again (0.6.0): a role that gets <c>manage_endpoints</c> later, or an
    /// organization whose agent deployment is set up later, should not wait a day before its endpoints can get the agent.
    /// </summary>
    public static readonly TimeSpan MissingAgentInstallerInterval = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly Action1ClientFactory _clients;
    private readonly CircuitBreaker _breaker;
    private readonly ILogger<IntegrationSyncService> _logger;
    private IDisposable? _subscription;

    public IntegrationSyncService(IFleetoDbContextFactory dbFactory, INotificationBus bus, Action1ClientFactory clients,
        WorkerHeartbeat heartbeat, TimeProvider time, ILogger<IntegrationSyncService> logger)
        : base("integrations", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _clients = clients;
        _logger = logger;
        _breaker = new CircuitBreaker(failureThreshold: 3, pause: TimeSpan.FromMinutes(5), time);
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    /// <summary>The installer link of every new client is asked for within the budget of 20 requests a minute.</summary>
    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(30);

    protected override void OnStarting() =>
        _subscription = _bus.Subscribe(NotificationChannels.Integrations, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });

    protected override void OnStopping() => _subscription?.Dispose();

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await SyncAsync(cancellationToken);
        return false;
    }

    /// <summary>
    /// Runs the work of one pass: every integration that was asked for, or whose tenants are stale. Each result is stored right after its
    /// call and on its own (0.9.1), so an answer Fleeto cannot store never undoes what the others said, and is shown as a failure instead
    /// of being read again every minute.
    /// </summary>
    public async Task SyncAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var integrations = await db.Integrations.AsNoTracking().ToListAsync(cancellationToken);
        var now = Time.GetUtcNow().UtcDateTime;

        foreach (var integration in integrations)
        {
            var requested = integration.SyncRequestedAt is not null;
            var stale = integration.Enabled && StoredTimes.IsDue(integration.TenantsUpdatedAt, RefreshInterval, now);
            if (!integration.Enabled && !requested)
            {
                continue;
            }

            // A refresh nobody asked for waits while the breaker is open; a request from an admin is always attempted, so
            // the connection test in Settings answers even when the product has been failing.
            if (!requested && _breaker.IsOpen)
            {
                continue;
            }

            try
            {
                if (requested || stale)
                {
                    await SyncOneAsync(db, integration, now, cancellationToken);
                }
                else
                {
                    // Between two refreshes of the tenants, a link that is due is still read on its own: a tenant without one
                    // is asked every hour, not only with the tenants every four.
                    await ReadAgentInstallersAsync(db, integration, now, cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Reading {Type} failed", integration.Type);
                Failed(integration);
                await StoreFailureAsync(db, integration, "Fleeto could not read or store what the product answered. It tries again; the log of the workers says why.",
                    now, cancellationToken);
            }
        }
    }

    private async Task SyncOneAsync(FleetoDbContext db, Integration integration, DateTime now, CancellationToken cancellationToken)
    {
        using var client = _clients.TryCreate(integration);
        if (client is null)
        {
            await StoreFailureAsync(db, integration, "The stored credentials could not be read. Enter the client id and client secret again.", now, cancellationToken);
            return;
        }

        var result = await client.ListTenantsAsync(cancellationToken);
        if (!result.Ok)
        {
            Failed(integration);
            await StoreFailureAsync(db, integration, result.Message, now, cancellationToken);
            return;
        }

        var tenants = ExternalTenants.Clean(result.Value ?? []);
        var json = JsonSerializer.Serialize(tenants, Json);
        // The connection works, but the patch state of an organization may not: that failure stays in sight until the patch sync reads it again.
        var unread = await db.IntegrationMappings.AsNoTracking().Where(m => m.IntegrationId == integration.Id && m.PatchReadError != null)
            .OrderBy(m => m.PatchReadFailingSince).Select(m => new { m.ExternalTenantName, m.PatchReadError }).FirstOrDefaultAsync(cancellationToken);
        var status = unread is null ? IntegrationStatus.Ok : IntegrationStatus.Failing;
        var message = unread is null ? null : Trim($"The patch state of organization {unread.ExternalTenantName} could not be read: {unread.PatchReadError}");
        await db.Integrations.Where(i => i.Id == integration.Id).ExecuteUpdateAsync(u => u
            .SetProperty(i => i.SyncRequestedAt, i => i.SyncRequestedAt == integration.SyncRequestedAt ? null : i.SyncRequestedAt)
            .SetProperty(i => i.LastAttemptAt, now)
            .SetProperty(i => i.LastSuccessAt, now)
            .SetProperty(i => i.Status, status)
            .SetProperty(i => i.StatusMessage, message)
            .SetProperty(i => i.TenantsUpdatedAt, now)
            .SetProperty(i => i.TenantsJson, json), cancellationToken);
        _breaker.RecordSuccess();

        // Names change in the product; the mapping follows them so an admin sees what they picked.
        var byId = tenants.ToDictionary(t => t.Id, t => t.Name, StringComparer.Ordinal);
        var mappings = await db.IntegrationMappings.AsNoTracking().Where(m => m.IntegrationId == integration.Id).ToListAsync(cancellationToken);
        foreach (var mapping in mappings)
        {
            if (byId.TryGetValue(mapping.ExternalTenantId, out var name) && name != mapping.ExternalTenantName)
            {
                await db.IntegrationMappings.Where(m => m.Id == mapping.Id && m.ExternalTenantId == mapping.ExternalTenantId)
                    .ExecuteUpdateAsync(u => u.SetProperty(m => m.ExternalTenantName, name), cancellationToken);
            }
        }

        // A connection test an admin asked for also asks again for every link that is missing, so a role that just got
        // manage_endpoints shows at once.
        await ReadAgentInstallersAsync(db, client, mappings, now, force: integration.SyncRequestedAt is not null, cancellationToken);
        _logger.LogInformation("{Type}: {Count} tenants read", integration.Type, tenants.Count);
    }

    private void Failed(Integration integration)
    {
        if (_breaker.RecordFailure())
        {
            _logger.LogWarning("{Type} failed repeatedly; pausing until {OpenUntil}", integration.Type, _breaker.OpenUntil);
        }
    }

    /// <summary>
    /// Shows why the integration could not be read, and closes the request of the admin that was answered with it; one made since stays.
    /// </summary>
    private static Task StoreFailureAsync(FleetoDbContext db, Integration integration, string message, DateTime now, CancellationToken cancellationToken)
    {
        var shown = Trim(message);
        return db.Integrations.Where(i => i.Id == integration.Id).ExecuteUpdateAsync(u => u
            .SetProperty(i => i.SyncRequestedAt, i => i.SyncRequestedAt == integration.SyncRequestedAt ? null : i.SyncRequestedAt)
            .SetProperty(i => i.LastAttemptAt, now)
            .SetProperty(i => i.Status, IntegrationStatus.Failing)
            .SetProperty(i => i.StatusMessage, shown), cancellationToken);
    }

    /// <summary>Reads the agent installer links that are due, without reading the tenants again.</summary>
    private async Task ReadAgentInstallersAsync(FleetoDbContext db, Integration integration, DateTime now, CancellationToken cancellationToken)
    {
        var mappings = await db.IntegrationMappings.AsNoTracking().Where(m => m.IntegrationId == integration.Id).ToListAsync(cancellationToken);
        if (!mappings.Any(m => AgentInstallerDue(m, now)))
        {
            return;
        }

        using var client = _clients.TryCreate(integration);
        if (client is not null)
        {
            await ReadAgentInstallersAsync(db, client, mappings, now, force: false, cancellationToken);
        }
    }

    private async Task ReadAgentInstallersAsync(FleetoDbContext db, Action1Client client, IReadOnlyList<IntegrationMapping> mappings, DateTime now, bool force,
        CancellationToken cancellationToken)
    {
        var failures = new PassFailures();
        foreach (var mapping in mappings.Where(m => AgentInstallerDue(m, now) || (force && m.AgentInstallerUrl.Length == 0)))
        {
            var result = await ReadAgentInstallerAsync(db, client, mapping, now, cancellationToken);
            failures.Record(result.Ok, result.Permanent);
            if (failures.Stop)
            {
                return;
            }
        }
    }

    private static bool AgentInstallerDue(IntegrationMapping mapping, DateTime now) =>
        StoredTimes.IsDue(mapping.AgentInstallerReadAt, mapping.AgentInstallerUrl.Length == 0 ? MissingAgentInstallerInterval : AgentInstallerInterval, now);

    /// <summary>
    /// Keeps the link to the product's own agent installer current for one tenant (0.4.0 step 3), so an endpoint without that agent can be
    /// given one. It is read once a day at most, and once an hour while there is none (at once when an admin tests the connection): the link
    /// rarely changes and every call counts against the request budget of the whole instance. A link is replaced by a newer one, never
    /// cleared. The call can take minutes, so the answer is stored only while the client is still mapped to the organization it was asked
    /// for (0.9.1): a link of another organization would register the endpoints of the client there.
    /// </summary>
    private async Task<IntegrationResult> ReadAgentInstallerAsync(FleetoDbContext db, Action1Client client, IntegrationMapping mapping, DateTime now,
        CancellationToken cancellationToken)
    {
        var asked = mapping.ExternalTenantId;
        var result = await client.GetAgentInstallerUrlAsync(asked, cancellationToken);
        var still = db.IntegrationMappings.Where(m => m.Id == mapping.Id && m.ExternalTenantId == asked);
        if (result is { Ok: true, Value: { Length: > 0 } url } && url != mapping.AgentInstallerUrl)
        {
            var stored = url.Length <= 500 && SafeText.Cut(url, 500) == url ? url : string.Empty;
            var changed = await still.ExecuteUpdateAsync(u => u.SetProperty(m => m.AgentInstallerUrl, stored).SetProperty(m => m.AgentInstallerReadAt, now),
                cancellationToken);
            _logger.LogInformation(changed == 0
                ? "The client of tenant {Tenant} was mapped to another one while its agent installer link was read; the link is not used"
                : "The agent installer link of tenant {Tenant} was read from the product", asked);
            return result;
        }

        await still.ExecuteUpdateAsync(u => u.SetProperty(m => m.AgentInstallerReadAt, now), cancellationToken);
        if (!result.Ok)
        {
            _logger.LogWarning("Reading the agent installer link of tenant {Tenant} failed: {Message}", asked, result.Message);
        }

        return result;
    }

    private static string? Trim(string? value, int max = 1000) =>
        string.IsNullOrEmpty(value) ? null : SafeText.Cut(value, max);
}
