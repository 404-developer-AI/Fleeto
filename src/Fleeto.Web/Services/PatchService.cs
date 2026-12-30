using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Infrastructure.Settings;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>One update an endpoint is missing, as the patch management product reports it.</summary>
/// <param name="Version">The version the product would install.</param>
/// <param name="Cves">The CVEs it remediates, as one comma-separated text so the view keeps value equality (a chosen update
/// stays chosen after a refresh).</param>
/// <param name="Advisory">The advisory that covers it (0.9.0), empty when none is known.</param>
/// <param name="Origin">The archive or repository it comes from (0.9.0, Linux).</param>
/// <param name="Held">Held back by the administrator (0.9.0, Linux).</param>
/// <param name="Removal">The upgrade would remove this package (0.9.0, Linux).</param>
/// <param name="FirstSeenAt">When Fleeto first saw it missing (0.9.0).</param>
public sealed record MissingUpdateView(string Id, string Name, string Vendor, string Version, string KbNumber, PatchSeverity Severity,
    string InstalledVersion, DateOnly? ReleaseDate, string UpdateType, string ApprovalStatus, string Cves, string Advisory = "",
    string Origin = "", bool Held = false, bool Removal = false, DateTime? FirstSeenAt = null, long? SizeBytes = null, bool Downloaded = false,
    bool IsFeatureUpdate = false)
{
    public IReadOnlyList<string> CveList => Cves.Length == 0 ? [] : Cves.Split(", ");
}

/// <summary>
/// The rounds of the patch policy of engine Fleeto on one endpoint (0.9.0 step 4), for the Patches tab.
/// </summary>
/// <param name="NextRound">The next round in UTC, in the time zone of the endpoint for a policy in endpoint time; null while the policy is off.</param>
/// <param name="Zone">The time zone of the rounds: the IANA name, or "UTC".</param>
/// <param name="ZoneNote">Why the rounds run in UTC although the policy asks for endpoint time; null otherwise.</param>
/// <param name="RestartNote">Why a round does not restart this endpoint although the policy allows it (a Proxmox VE host); null otherwise.</param>
/// <param name="WindowsUpdateNote">Where automatic Windows Update stands for this policy; null when there is nothing to say.</param>
/// <param name="DistributionNote">Where unattended-upgrades or dnf-automatic stand for this policy; null when there is nothing to say.</param>
public sealed record PatchRoundView(string PolicyName, string Schedule, bool Enabled, DateTime? NextRound, string Zone, string? ZoneNote,
    Guid? LastDeploymentId, DateTime? LastRoundAt, PatchDeploymentTargetState? LastState, string? LastMessage, string? RestartNote,
    string? WindowsUpdateNote, string? DistributionNote, bool LastPartlyInstalled = false);

/// <summary>
/// The patch state of one endpoint (0.4.0).
/// </summary>
/// <param name="Managed">False for an agent-only endpoint: patch management is a managed feature.</param>
/// <param name="Configured">False while no patch management integration is set up for this client at all.</param>
/// <param name="State">Null when the product does not know this endpoint, even though the integration is configured.</param>
/// <param name="CanInstallAgent">
/// True when Fleeto can put the Action1 agent on this endpoint itself (0.4.0 step 3): a managed Windows endpoint the
/// product does not know yet, whose client has an installer link, and on which the Fleeto agent reports no Action1 agent.
/// </param>
/// <param name="AgentOnEndpoint">The id of the Action1 agent the Fleeto agent reports on the endpoint (0.6.0); empty when none.</param>
/// <param name="Schedule">When and how the endpoint's patch policy deploys updates on it (0.6.0); null without patch state.</param>
/// <param name="LastRequest">The newest sync or agent removal a technician asked for on this endpoint (0.6.0).</param>
/// <param name="AgentInstall">Where the Action1 agent stands as the workers last judged it (0.6.0); null before their first look.</param>
/// <param name="CanRemoveAgentByJob">
/// True when an Action1 agent runs on this managed Windows endpoint that Action1 does not report (0.6.0): Fleeto can only
/// remove it with a signed job, since Action1 cannot remove what it does not hold.
/// </param>
/// <param name="Engine">Who can patch this endpoint (0.9.0, <see cref="PatchEngineRules"/>); Action1 for every view before 0.9.0.</param>
/// <param name="ScanNote">For an endpoint whose engine is Fleeto: why it is not scanned yet (an older agent, Windows before step 2); null when it is.</param>
/// <param name="Scan">The newest "Scan now" of this endpoint, where its agent says the scans stand and how long the last one took (0.9.0).</param>
/// <param name="SupportNote">That the operating system gets no security updates any more, or not for long (0.9.0); null otherwise.</param>
/// <param name="FeatureUpdatePlans">Per feature update, by id: what the rounds of the patch policy do with it (0.9.0).</param>
/// <param name="FeatureUpdateNote">Why Fleeto never installs a new version of Windows on this endpoint (a server, 0.9.0); null when it can.</param>
/// <param name="Manager">The patch management of the instance (0.9.0): with Fleeto, an Action1 agent on the endpoint is only removed.</param>
public sealed record EndpointPatchView(bool Managed, bool Configured, EndpointPatchState? State, IReadOnlyList<MissingUpdateView> Missing,
    DateTime? DetailUpdatedAt, bool CanInstallAgent = false, string AgentOnEndpoint = "", PatchScheduleView? Schedule = null,
    PatchRequestView? LastRequest = null, bool CanRemoveAgentByJob = false, AgentInstallView? AgentInstall = null,
    PatchEngineResult? Engine = null, string? ScanNote = null, PatchScanView? Scan = null, string? PolicyNote = null,
    string? InstallNote = null, PatchRoundView? Rounds = null, PatchManager Manager = PatchManager.Action1,
    PatchRounds.RestartNotice? DeployRestart = null, string? SupportNote = null, string? FeatureUpdateNote = null,
    IReadOnlyDictionary<string, string>? FeatureUpdatePlans = null, string? NotCurrentReason = null)
{
    /// <summary>The missing updates without the feature updates, which are shown apart and never count as missing (0.9.0, PATCHING.md §18.4).</summary>
    public IReadOnlyList<MissingUpdateView> MissingUpdates => [.. Missing.Where(u => !u.IsFeatureUpdate)];

    public IReadOnlyList<MissingUpdateView> FeatureUpdates => [.. Missing.Where(u => u.IsFeatureUpdate)];

    /// <summary>True when the Fleeto agent patches this endpoint (0.9.0).</summary>
    public bool ByFleeto => Engine?.Engine == EndpointPatchEngine.Fleeto;
}

/// <summary>The scans of an endpoint Fleeto patches (0.9.0); the tab asks it again while time passes.</summary>
/// <param name="LastDuration">How long the last scan that read the updates took; null when there is none.</param>
public sealed record PatchScanView(PatchScanAsked? Asked, EndpointPatchScanStatus? Status, bool Online, TimeSpan? LastDuration)
{
    public PatchScanProgress Progress(DateTime now) => PatchScanProgress.For(Asked, Status, Online, now);
}

/// <summary>
/// The Action1 agent of an endpoint and its automatic installation (0.6.0).
/// </summary>
/// <param name="Automatic">True when the patch policy of the endpoint installs the agent by itself.</param>
/// <param name="ByFleeto">True when the newest installation was a job, started by Fleeto or by a technician.</param>
/// <param name="Failure">Cause and next step of the last failure, or why nothing can happen yet.</param>
public sealed record AgentInstallView(Action1AgentStatus Status, bool Automatic, bool ByFleeto, int Attempts, string? Failure,
    DateTime? NextAttemptAt, DateTime UpdatedAt);

/// <summary>
/// The patch policy of an endpoint as it plays out in the product (0.6.0): which policy, its schedule in words, and when the
/// product plans the next deployment on the endpoint.
/// </summary>
/// <param name="PolicyName">Null when no patch policy applies to the endpoint, so nothing is scheduled.</param>
/// <param name="NextRunAt">
/// When the product plans the next run; null when it named none. In the endpoint's own time when
/// <paramref name="EndpointLocalTime"/>, else UTC.
/// </param>
/// <param name="Problem">Why the next run is not known or will not happen, in the words of the UI; null when all is well.</param>
/// <param name="ProblemNeedsAction">True when the problem lasts until somebody acts; false while Fleeto or Action1 is still busy.</param>
/// <param name="WindowsUpdate">Where automatic Windows Update stands when the patch policy turns it off (0.7.0); null otherwise.</param>
/// <param name="FleetoPolicy">The policy is of engine Fleeto while Action1 still patches the endpoint, so it installs nothing here.</param>
public sealed record PatchScheduleView(Guid? PolicyId, string? PolicyName, string? Schedule, bool Enabled, bool AutoReboot, bool EndpointLocalTime,
    DateTime? NextRunAt, string? Problem, bool ProblemNeedsAction = false, string? WindowsUpdate = null, bool FleetoPolicy = false);

/// <summary>A sync or agent removal a technician asked for (0.6.0), with what the workers made of it.</summary>
/// <param name="Failure">Cause and next step when it failed; null when it succeeded or still waits.</param>
public sealed record PatchRequestView(Guid Id, PatchRequestKind Kind, string RequestedByName, DateTime RequestedAt, DateTime? CompletedAt, string? Failure)
{
    public bool IsPending => CompletedAt is null;
}

/// <summary>Compliance of a set of endpoints: how many have patch state, and how many of those miss nothing.</summary>
/// <param name="Covered">Endpoints the product reports on.</param>
/// <param name="Compliant">Of those, the ones missing nothing.</param>
/// <param name="MissingCritical">Endpoints missing at least one update the vendor calls critical.</param>
/// <param name="NotPatched">Endpoints the product no longer patches (over the quota of the subscription).</param>
/// <param name="NotCurrent">
/// Endpoints whose state says nothing about now (<see cref="PatchStateRules"/>), the ones of <paramref name="NotPatched"/> left out: covered, never compliant.
/// </param>
public sealed record PatchCompliance(int Covered, int Compliant, int MissingCritical, int NotPatched, int NotCurrent = 0)
{
    public static readonly PatchCompliance None = new(0, 0, 0, 0);

    /// <summary>Percentage of covered endpoints that miss nothing, or null when nothing is covered.</summary>
    public int? Percentage => Covered == 0 ? null : (int)Math.Round(Compliant * 100d / Covered);
}

/// <summary>One endpoint of a deployment as the UI shows it.</summary>
/// <param name="PartlyInstalled">Failed, but some of its updates were installed (<see cref="PatchRules.IsPartlyInstalled"/>).</param>
public sealed record DeploymentTargetView(Guid EndpointId, string Hostname, PatchDeploymentTargetState State, string? Message, Guid? JobId = null,
    PatchTargetRestart? Restart = null, DateTime? RestartDueAt = null, int? RestartPostponeLeftMinutes = null, bool RestartPostponed = false,
    bool PartlyInstalled = false);

/// <summary>
/// One deployment with what the product reports per endpoint (0.4.0 step 3).
/// </summary>
/// <param name="UpdateNames">The updates it installs, empty when it installs every update the endpoints miss.</param>
public sealed record DeploymentView(Guid Id, Guid BatchId, Guid ClientId, PatchDeploymentScope Scope, bool AutoReboot,
    PatchDeploymentState State, string? StatusMessage, string RequestedByName, DateTime RequestedAt, DateTime? CompletedAt,
    IReadOnlyList<string> UpdateNames, IReadOnlyList<DeploymentTargetView> Targets, Guid? PatchPolicyId = null,
    PatchEngine Engine = PatchEngine.Action1, bool SecurityOnly = false, bool FeatureUpdate = false)
{
    public int Succeeded => Targets.Count(t => t.State == PatchDeploymentTargetState.Succeeded);
    public int Failed => Targets.Count(t => t.State == PatchDeploymentTargetState.Failed);
    public bool IsOpen => State is PatchDeploymentState.Requested or PatchDeploymentState.Running;

    /// <summary>A run of a patch policy on its schedule (0.6.0); <see cref="RequestedByName"/> is then the name of the policy.</summary>
    public bool IsScheduled => Scope == PatchDeploymentScope.PatchPolicy;
}

/// <summary>One line of the history the product keeps for one endpoint of a deployment (0.6.0), in its own words.</summary>
public sealed record DeploymentStepView(DateTime? Time, string Operation, string Status, string Details);

/// <summary>The history of one endpoint of a deployment, and when Fleeto last read it from the product.</summary>
/// <param name="ReadAt">Null while the history was not read since the state of the endpoint last changed.</param>
/// <param name="Engine">Who carried it out (0.9.0); for Fleeto the steps come from the installation job <paramref name="JobId"/>.</param>
public sealed record DeploymentHistoryView(Guid DeploymentId, Guid EndpointId, string Hostname, PatchDeploymentTargetState State,
    DateTime RequestedAt, DateTime? ReadAt, IReadOnlyList<DeploymentStepView> Steps, PatchEngine Engine = PatchEngine.Action1, Guid? JobId = null,
    PatchTargetRestart? Restart = null, string? Message = null, DateTime? RestartDueAt = null, int? RestartPostponeLeftMinutes = null,
    bool RestartPostponed = false, bool PartlyInstalled = false);

/// <param name="Deployments">One per client of the run, in the order the clients were named.</param>
/// <param name="Skipped">Endpoints nothing was started for, with the reason.</param>
public sealed record DeploymentStartResult(Guid BatchId, IReadOnlyList<DeploymentView> Deployments, IReadOnlyList<JobRunTarget> Skipped)
{
    public int Endpoints => Deployments.Sum(d => d.Targets.Count);
}

/// <summary>
/// What Fleeto shows about patch management, and what a technician starts there (0.4.0). Action1 does the patching; this
/// reads the state the workers stored and writes what was asked for, with the same client scope and tier rules as
/// everything else. Nothing here calls Action1: web has no outbound access at all, so a deployment travels to the workers
/// through the database and a notification.
/// </summary>
public sealed class PatchService
{
    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly LicenseService _licenses;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;

    public PatchService(IFleetoDbContextFactory dbFactory, LicenseService licenses, INotificationBus bus, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _licenses = licenses;
        _bus = bus;
        _time = time;
    }

    /// <summary>
    /// The patch state of one endpoint. Null when the endpoint does not exist or is not visible to the caller. While the instance
    /// patches with Fleeto (0.9.0) the view never offers to install the Action1 agent.
    /// </summary>
    public async Task<EndpointPatchView?> GetAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.PatchesView);
        await using var db = _dbFactory.Create(caller.Scope);
        var view = await BuildAsync(db, endpointId, cancellationToken);
        if (view is { Managed: true })
        {
            view = view with { SupportNote = await SupportNoteAsync(db, endpointId, cancellationToken) };
        }

        return view is not null && await PatchManagers.GetAsync(db, cancellationToken) == PatchManager.Fleeto
            ? view with { CanInstallAgent = false, Manager = PatchManager.Fleeto }
            : view;
    }

    /// <summary>
    /// That the operating system of the endpoint no longer gets security updates, or will not within the period of the end-of-life report
    /// (0.9.0, <c>PATCHING.md</c> §18.2); null otherwise. Without those, "Up to date" says little.
    /// </summary>
    private async Task<string?> SupportNoteAsync(FleetoDbContext db, Guid endpointId, CancellationToken cancellationToken)
    {
        var endpoint = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpointId, cancellationToken);
        if (EndOfLife.ProductOf(endpoint.OsPlatform, endpoint.OsName) is not { } product)
        {
            return null;
        }

        var releases = product == EndOfLifeProduct.SynologyDsm
            ? EndOfLife.SynologyDsmReleases
            : [.. (await db.EndOfLifeReleases.AsNoTracking().Where(r => r.Product == product).ToListAsync(cancellationToken)).Select(r => r.ToRelease())];
        var packages = product == EndOfLifeProduct.Ubuntu
            ? await db.InventorySnapshots.AsNoTracking().Where(i => i.EndpointId == endpointId).Select(i => i.PackageInfoJson).FirstOrDefaultAsync(cancellationToken)
            : null;
        var period = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKeys.EndOfLifePeriodMonths).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
        return EndOfLife.DescribeSupport(
            EndOfLife.SupportOf(endpoint.OsPlatform, endpoint.OsName, endpoint.OsVersion, releases, endpoint.EndOfLifeExtensionRelease, EndOfLife.HasUbuntuPro(packages)),
            DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime), EndOfLife.PeriodMonths(period));
    }

    private async Task<EndpointPatchView?> BuildAsync(FleetoDbContext db, Guid endpointId, CancellationToken cancellationToken)
    {
        var endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == endpointId, cancellationToken);
        if (endpoint is null)
        {
            return null;
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        var managed = TierRules.EffectiveTier(endpoint.Tier, license) == EndpointTier.Managed;
        var configured = await db.IntegrationMappings.AsNoTracking().AnyAsync(m => m.ClientId == endpoint.ClientId, cancellationToken);
        if (!managed)
        {
            return new EndpointPatchView(managed, configured, null, [], null);
        }

        // Who patches this endpoint (0.9.0): the Fleeto agent shows what its scans found, without Action1 being set up at all.
        var inventory = await db.InventorySnapshots.AsNoTracking().SingleOrDefaultAsync(i => i.EndpointId == endpointId, cancellationToken);
        var current = await db.EndpointPatchStates.AsNoTracking().SingleOrDefaultAsync(p => p.EndpointId == endpointId, cancellationToken);
        var engine = PatchEngineRules.EngineFor(endpoint, license, inventory, current);
        if (engine.Engine == EndpointPatchEngine.Fleeto && PatchScanRules.PlatformScans(endpoint.OsPlatform))
        {
            return await FleetoViewAsync(db, endpoint, configured, engine, current, _time.GetUtcNow().UtcDateTime, cancellationToken);
        }

        if (engine.Engine == EndpointPatchEngine.None)
        {
            return new EndpointPatchView(true, configured, null, [], null, Engine: engine);
        }

        // The Action1 view: for an endpoint Action1 patches, and for a Windows endpoint without Action1 before Fleeto scans Windows.
        PatchEngineResult? action1View = engine.Engine == EndpointPatchEngine.Action1 ? engine : null;
        if (!configured)
        {
            return new EndpointPatchView(true, false, null, [], null, Engine: action1View);
        }

        var agentOnEndpoint = await db.InventorySnapshots.AsNoTracking()
            .Where(i => i.EndpointId == endpointId)
            .Select(i => i.Action1AgentId)
            .SingleOrDefaultAsync(cancellationToken) ?? string.Empty;
        var lastRequest = await db.PatchRequests.AsNoTracking()
            .Where(r => r.EndpointId == endpointId)
            .OrderByDescending(r => r.RequestedAt)
            .Select(r => new PatchRequestView(r.Id, r.Kind, r.RequestedByName, r.RequestedAt, r.CompletedAt, r.Failure))
            .FirstOrDefaultAsync(cancellationToken);
        var windows = ScriptLanguages.RunsOn(ScriptLanguage.PowerShell, endpoint.OsPlatform);
        var state = await db.EndpointPatchStates.AsNoTracking().SingleOrDefaultAsync(p => p.EndpointId == endpointId, cancellationToken);
        if (state is null)
        {
            // The product does not know this endpoint. When it is Windows without an Action1 agent and the client has an
            // installer link, Fleeto can put the product's agent there itself instead of leaving the technician to do it by
            // hand. When an agent does run there, Action1 holds it elsewhere or not at all, and only a job can remove it.
            var mapping = await db.IntegrationMappings.AsNoTracking().FirstOrDefaultAsync(m => m.ClientId == endpoint.ClientId, cancellationToken);
            return new EndpointPatchView(true, true, null, [], null,
                windows && agentOnEndpoint.Length == 0 && mapping is not null && Action1AgentInstall.IsConfirmed(mapping), agentOnEndpoint, null, lastRequest,
                windows && agentOnEndpoint.Length > 0, await AgentInstallAsync(db, endpointId, cancellationToken), action1View);
        }

        var rows = await db.EndpointMissingUpdates.AsNoTracking()
            .Where(u => u.EndpointId == endpointId)
            .ToListAsync(cancellationToken);
        // Sorted here, not in the database: the severity is stored by name, so the database would sort it alphabetically
        // and put "Low" above "Critical". One endpoint has tens of missing updates, not thousands.
        List<MissingUpdateView> missing = [.. rows
            .Select(u => new MissingUpdateView(u.ExternalUpdateId, u.Name, u.Vendor, u.Version, u.KbNumber, u.Severity,
                u.InstalledVersion, u.ReleaseDate, u.UpdateType, u.ApprovalStatus, string.Join(", ", u.Cves)))
            .OrderByDescending(u => u.Severity).ThenBy(u => u.Name, StringComparer.OrdinalIgnoreCase)];
        var detailAt = rows.Count == 0 ? (DateTime?)null : rows.Max(u => u.UpdatedAt);

        return new EndpointPatchView(true, true, state, missing, detailAt, false, agentOnEndpoint,
            await ScheduleAsync(db, endpointId, endpoint.ClientId, state, cancellationToken), lastRequest, false,
            await AgentInstallAsync(db, endpointId, cancellationToken), action1View,
            NotCurrentReason: PatchStateRules.NotCurrentReason(state, await Action1EnabledAsync(db, cancellationToken), _time.GetUtcNow().UtcDateTime));
    }

    /// <summary>
    /// The patch state of an endpoint the Fleeto agent patches (0.9.0): what its last scan found, the problem it met, and the newest
    /// "Scan now". The state is null before the first scan arrived. Rounds of a patch policy follow in a later step.
    /// </summary>
    private static async Task<EndpointPatchView> FleetoViewAsync(FleetoDbContext db, Core.Entities.Endpoint endpoint, bool configured, PatchEngineResult engine,
        EndpointPatchState? current, DateTime now, CancellationToken cancellationToken)
    {
        // A state that only waits for the first scan knows nothing, so it shows as no state.
        var state = current is { Engine: PatchEngine.Fleeto, WaitsForFirstScan: false } ? current : null;
        var rows = state is null
            ? []
            : await db.EndpointMissingUpdates.AsNoTracking().Where(u => u.EndpointId == endpoint.Id).ToListAsync(cancellationToken);
        List<MissingUpdateView> missing = [.. rows
            .Select(u => new MissingUpdateView(u.ExternalUpdateId, u.Name, u.Vendor, u.Version, u.KbNumber, u.Severity,
                u.InstalledVersion, u.ReleaseDate, u.UpdateType, u.ApprovalStatus, string.Join(", ", u.Cves), u.Advisory, u.Origin, u.Held,
                u.Removal, u.FirstSeenAt, u.SizeBytes, u.Downloaded, u.IsFeatureUpdate))
            .OrderBy(u => u.Removal)
            .ThenByDescending(u => u.Severity)
            .ThenByDescending(u => u.UpdateType == PatchScanRules.SecurityType)
            .ThenBy(u => u.Name, StringComparer.Ordinal)];
        var lastScanRequest = await db.PatchScanRequests.AsNoTracking()
            .Where(r => r.EndpointId == endpoint.Id)
            .OrderByDescending(r => r.RequestedAt)
            .Select(r => new PatchScanAsked(r.Id, r.RequestedAt, r.ExpiresAt, r.DeliveredAt, r.CompletedAt))
            .FirstOrDefaultAsync(cancellationToken);
        var scanStatus = await db.PatchScanStatuses.AsNoTracking().SingleOrDefaultAsync(s => s.EndpointId == endpoint.Id, cancellationToken);
        var lastDurationMs = await db.PatchScans.AsNoTracking()
            .Where(s => s.EndpointId == endpoint.Id && (s.Problem == null || s.UpdateCount > 0))
            .OrderByDescending(s => s.ReceivedAt)
            .Select(s => (int?)s.DurationMs)
            .FirstOrDefaultAsync(cancellationToken);
        // Windows: the client may still use Action1, which then patches the endpoint once its agent runs there (decided 2026-11-04).
        var windows = endpoint.OsPlatform == "windows";
        var mapping = windows && configured
            ? await db.IntegrationMappings.AsNoTracking().FirstOrDefaultAsync(m => m.ClientId == endpoint.ClientId, cancellationToken)
            : null;
        var policyId = await EffectivePolicies.Query(db).Where(p => p.EndpointId == endpoint.Id).Select(p => p.PatchPolicyId)
            .SingleOrDefaultAsync(cancellationToken);
        var policy = policyId is { } id ? await db.PatchPolicies.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, cancellationToken) : null;
        var policyNote = policy is { Engine: PatchEngine.Action1 }
            ? windows
                ? $"The patch policy {policy.Name} is for patching by Action1, which does not patch this endpoint yet: nothing is installed on a schedule. Install the Action1 agent, or link a patch policy for patching by Fleeto."
                : $"The patch policy {policy.Name} is for patching by Action1, which does not patch this endpoint: nothing is installed on a schedule."
            : null;
        // The newest Action1 sync or agent removal still matters on a client that uses Action1: it can match the endpoint.
        var lastRequest = configured
            ? await db.PatchRequests.AsNoTracking()
                .Where(r => r.EndpointId == endpoint.Id)
                .OrderByDescending(r => r.RequestedAt)
                .Select(r => new PatchRequestView(r.Id, r.Kind, r.RequestedByName, r.RequestedAt, r.CompletedAt, r.Failure))
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        return new EndpointPatchView(true, configured, state, missing, state?.ProductLastSeenAt, LastRequest: lastRequest,
            CanInstallAgent: windows && mapping is not null && Action1AgentInstall.IsConfirmed(mapping),
            AgentInstall: windows ? await AgentInstallAsync(db, endpoint.Id, cancellationToken) : null,
            Engine: engine, ScanNote: PatchScanRules.Problem(endpoint.OsPlatform, endpoint.AgentVersion), Scan: new PatchScanView(lastScanRequest, scanStatus, endpoint.IsOnline,
                lastDurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null),
            PolicyNote: policyNote, InstallNote: PatchRules.InstallProblem(endpoint.OsPlatform, endpoint.AgentVersion),
            Rounds: policy is { Engine: PatchEngine.Fleeto } ? await RoundsAsync(db, endpoint, policy, now, cancellationToken) : null,
            DeployRestart: PatchRounds.DeploymentNotice(policy, allowPostpone: true, endpoint.EffectiveClass, warnServerUsers: true),
            FeatureUpdateNote: PatchRules.FeatureUpdateProblem(endpoint.EffectiveClass, endpoint.OsName, 1, missing.Count(u => u.IsFeatureUpdate)),
            FeatureUpdatePlans: await FeatureUpdatePlansAsync(db, endpoint, policy, rows, now, cancellationToken),
            // Whether Action1 is switched on says nothing about an endpoint the Fleeto agent patches.
            NotCurrentReason: state is null ? null : PatchStateRules.NotCurrentReason(state, action1Enabled: true, now));
    }

    /// <summary>What the rounds do with each feature update of a workstation (0.9.0, <c>PATCHING.md</c> §18.6), as fleeto-signer judges it.</summary>
    private static async Task<IReadOnlyDictionary<string, string>> FeatureUpdatePlansAsync(FleetoDbContext db, Core.Entities.Endpoint endpoint,
        PatchPolicy? policy, IReadOnlyCollection<EndpointMissingUpdate> rows, DateTime now, CancellationToken cancellationToken)
    {
        var offered = rows.Where(u => u.IsFeatureUpdate).ToList();
        if (offered.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        var releases = await FeatureUpdateQueries.ReleaseDatesAsync(db, cancellationToken);
        var exhausted = (await FeatureUpdateQueries.ExhaustedAsync(db, [endpoint.Id], now, cancellationToken)).Count > 0;
        return offered.DistinctBy(u => u.ExternalUpdateId).ToDictionary(u => u.ExternalUpdateId, u =>
        {
            var verdict = FeatureUpdateRules.Judge(policy, endpoint.EffectiveClass, endpoint.OsPlatform, endpoint.OsName, u, releases, now);
            return verdict.Allowed && exhausted ? FeatureUpdateRules.AttemptsNote : verdict.Note;
        });
    }

    /// <summary>The rounds of a patch policy of engine Fleeto on one endpoint (0.9.0 step 4): the next one in the endpoint's time, the last one.</summary>
    private static async Task<PatchRoundView> RoundsAsync(FleetoDbContext db, Core.Entities.Endpoint endpoint, PatchPolicy policy, DateTime now,
        CancellationToken cancellationToken)
    {
        var inventory = await db.InventorySnapshots.AsNoTracking().Where(i => i.EndpointId == endpoint.Id)
            .Select(i => new { i.TimeZone, i.WindowsUpdate, i.DistributionUpdates })
            .FirstOrDefaultAsync(cancellationToken);
        var zone = PatchRounds.ZoneOf(policy, inventory?.TimeZone);
        var zoneNote = policy.EndpointLocalTime && PatchRounds.FindEndpointZone(inventory?.TimeZone) is null
            ? "The agent does not report a time zone Fleeto knows, so the rounds run in UTC on this endpoint."
            : null;
        var last = await (from t in db.PatchDeploymentTargets
                          join d in db.PatchDeployments on t.DeploymentId equals d.Id
                          where t.EndpointId == endpoint.Id && d.Engine == PatchEngine.Fleeto && d.RoundAt != null && !d.FeatureUpdate
                          orderby d.RoundAt descending
                          select new { d.Id, d.RoundAt, t.State, t.Message, TargetId = t.Id })
            .FirstOrDefaultAsync(cancellationToken);
        var lastPartly = last is not null && (await PartlyInstalledAsync(db, [(last.TargetId, PatchEngine.Fleeto, last.State)], cancellationToken))
            .Contains(last.TargetId);
        var restartNote = policy.AutoReboot && !PatchRounds.Restarts(policy, endpoint.OsPlatform, endpoint.OsName)
            ? "A round never restarts a Proxmox VE host, so a cluster keeps its quorum. Restart it yourself, or deploy by hand with the restart on."
            : null;
        var windows = endpoint.OsPlatform == "windows";
        return new PatchRoundView(policy.Name, PatchPolicyRules.DescribeSchedule(policy), policy.Enabled,
            policy.Enabled ? PatchRounds.Next(policy, zone, now) : null, zone == TimeZoneInfo.Utc ? "UTC" : zone.Id, zoneNote,
            last?.Id, last?.RoundAt, last?.State, last?.Message, restartNote,
            windows ? WindowsUpdateRules.DescribeByFleeto(policy is { Enabled: true, TurnOffWindowsUpdate: true }, inventory?.WindowsUpdate) : null,
            windows ? null : PatchRounds.DescribeDistributionUpdates(policy is { Enabled: true, TurnOffDistributionUpdates: true }, inventory?.DistributionUpdates),
            lastPartly);
    }

    /// <summary>
    /// Asks the Fleeto agent of the endpoint to scan for missing updates now (0.9.0). Users with Sync patches, managed endpoints whose
    /// engine is Fleeto with an agent that scans, once per <see cref="PatchScanRules.RequestGap"/> per endpoint; audited. Returns whether
    /// the endpoint is online right now: an offline endpoint gets the request when it connects within the next 15 minutes.
    /// </summary>
    public async Task<ServiceResult<bool>> RequestScanAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.PatchesSync))
        {
            return ServiceResult<bool>.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult<bool>.NotFound("endpoint");
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        if (TierRules.EffectiveTier(endpoint.Tier, license) != EndpointTier.Managed)
        {
            return ServiceResult<bool>.Fail("This endpoint is not managed. Switch it to managed to use patch management on it.");
        }

        var inventory = await db.InventorySnapshots.AsNoTracking().SingleOrDefaultAsync(i => i.EndpointId == endpointId, cancellationToken);
        var state = await db.EndpointPatchStates.AsNoTracking().SingleOrDefaultAsync(p => p.EndpointId == endpointId, cancellationToken);
        var engine = PatchEngineRules.EngineFor(endpoint, license, inventory, state);
        if (engine.Engine != EndpointPatchEngine.Fleeto)
        {
            return ServiceResult<bool>.Fail(engine.Engine == EndpointPatchEngine.Action1
                ? "Action1 patches this endpoint. Sync it with Action1 instead."
                : PatchEngineRules.Describe(engine.Reason) ?? "Fleeto does not patch this endpoint.");
        }

        if (PatchScanRules.Problem(endpoint.OsPlatform, endpoint.AgentVersion) is { } problem)
        {
            return ServiceResult<bool>.Fail(problem);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var gap = now - PatchScanRules.RequestGap;
        if (await db.PatchScanRequests.AnyAsync(r => r.EndpointId == endpointId && r.RequestedAt > gap, cancellationToken))
        {
            return ServiceResult<bool>.Fail("A scan of this endpoint was asked for less than 15 minutes ago. Try again after that.");
        }

        var request = new PatchScanRequest
        {
            Id = Guid.CreateVersion7(),
            ClientId = endpoint.ClientId,
            EndpointId = endpointId,
            RequestedByUserId = caller.UserId,
            RequestedByName = Cut(caller.Name, 200),
            RequestedAt = now,
            ExpiresAt = now + PatchScanRules.RequestLifetime
        };
        db.PatchScanRequests.Add(request);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.PatchScanRequested, "Endpoint", endpointId.ToString(), endpoint.ClientId,
            new { endpoint.Hostname, RequestId = request.Id }), now));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<bool>.Ok(endpoint.IsOnline);
    }

    /// <summary>Where the Action1 agent of the endpoint stands (0.6.0), with whether its patch policy installs it by itself.</summary>
    private static async Task<AgentInstallView?> AgentInstallAsync(FleetoDbContext db, Guid endpointId, CancellationToken cancellationToken)
    {
        var row = await db.Action1AgentInstallStates.AsNoTracking().SingleOrDefaultAsync(a => a.EndpointId == endpointId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var policyId = await EffectivePolicies.Query(db).Where(p => p.EndpointId == endpointId).Select(p => p.PatchPolicyId)
            .SingleOrDefaultAsync(cancellationToken);
        var automatic = policyId is { } id && await db.PatchPolicies.AsNoTracking().AnyAsync(p => p.Id == id && p.AutoInstallAgent, cancellationToken);
        return new AgentInstallView(row.Status, automatic, row.JobId is not null, row.Attempts, row.Failure, row.NextAttemptAt, row.UpdatedAt);
    }

    /// <summary>
    /// The patch policy that applies to the endpoint and what the product made of it (0.6.0): its automation, whether the
    /// endpoint is among its targets, and the next run the product planned.
    /// </summary>
    private static async Task<PatchScheduleView> ScheduleAsync(FleetoDbContext db, Guid endpointId, Guid clientId, EndpointPatchState state,
        CancellationToken cancellationToken)
    {
        var policyId = await EffectivePolicies.Query(db).Where(p => p.EndpointId == endpointId).Select(p => p.PatchPolicyId)
            .SingleOrDefaultAsync(cancellationToken);
        var policy = policyId is { } id ? await db.PatchPolicies.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, cancellationToken) : null;
        var windowsUpdateState = await db.InventorySnapshots.AsNoTracking().Where(i => i.EndpointId == endpointId).Select(i => i.WindowsUpdate)
            .SingleOrDefaultAsync(cancellationToken);
        var windowsUpdate = WindowsUpdateRules.Describe(policy is { Enabled: true, TurnOffWindowsUpdate: true }, windowsUpdateState);
        if (policy is { Engine: PatchEngine.Fleeto })
        {
            // A Fleeto policy on an endpoint Action1 patches installs nothing (decided 2026-11-04): never two engines on one endpoint.
            // Its switch for Windows Update applies only once Fleeto patches the endpoint (WindowsUpdateRules.Applies), so the
            // Action1 wording of Describe would point the user at Action1 instead of at removing its agent.
            return new PatchScheduleView(policy.Id, policy.Name, PatchPolicyRules.DescribeSchedule(policy), policy.Enabled, policy.AutoReboot,
                policy.EndpointLocalTime, null,
                "Patched by Action1; this patch policy is for patching by Fleeto, so it installs nothing here. Remove the Action1 agent to let Fleeto patch this endpoint, or link a patch policy for Action1.",
                true, WindowsUpdateRules.DescribeWaitingForFleeto(policy is { Enabled: true, TurnOffWindowsUpdate: true }, windowsUpdateState),
                FleetoPolicy: true);
        }

        if (policy is null)
        {
            return new PatchScheduleView(null, null, null, false, false, false, null,
                "No patch policy applies to this endpoint, so Action1 deploys nothing on a schedule. Link one to the client, site or endpoint.", true,
                windowsUpdate);
        }

        var automation = await db.IntegrationAutomations.AsNoTracking()
            .SingleOrDefaultAsync(a => a.ClientId == clientId && a.PatchPolicyId == policy.Id, cancellationToken);
        var integration = await db.Integrations.AsNoTracking().Where(i => i.Type == IntegrationType.Action1)
            .Select(i => new { i.Enabled, Removing = i.RemovalRequestedAt != null }).SingleOrDefaultAsync(cancellationToken);
        // Action1 runs what it holds, whatever Fleeto says: a patch policy is off or changed only once Action1 has it (0.9.1).
        var held = automation?.ExternalAutomationId is not null;
        var behind = held && automation!.SyncedAt < policy.UpdatedAt;
        var stopped = integration is { Enabled: false } && held;
        var needsAction = !policy.Enabled || automation?.LastError is not null || stopped;
        var problem = stopped
            ? integration!.Removing
                ? "The Action1 integration is being removed. Action1 goes on with the last schedule until Fleeto has deleted the automation."
                : "The Action1 integration is switched off. Action1 goes on with the last schedule it got, and changes of the patch policy do not reach it. " +
                  "Switch the integration on in Settings, Integrations, or delete the automation in the Action1 console."
            : !policy.Enabled
                ? !held || !behind && automation!.LastError is null
                    ? "The patch policy is switched off, so Action1 does not run it."
                    : automation!.LastError is { } refused
                        ? $"The patch policy is switched off, but the change has not reached Action1, which goes on with the last schedule: {refused}"
                        : "The patch policy is switched off, and Fleeto is telling Action1. Until then Action1 goes on with the last schedule."
            : automation?.LastError is { } error
                ? $"Action1 does not have this patch policy as it is now: {error}"
                : behind
                    ? "Fleeto is writing the change of this patch policy to Action1. Until then Action1 goes on with the last schedule."
                : automation?.ExternalAutomationId is null
                    ? "Fleeto is writing the automation of this patch policy to Action1. This takes a few minutes."
                    : state.AutomationId != automation.Id
                        ? "Fleeto is adding this endpoint to the automation of this patch policy in Action1. This takes a few minutes."
                        : automation.NextRunAt is null
                            ? "Action1 has not planned the next deployment yet."
                            : null;
        return new PatchScheduleView(policy.Id, policy.Name, PatchPolicyRules.DescribeSchedule(policy), policy.Enabled, policy.AutoReboot,
            policy.EndpointLocalTime, problem is null ? automation!.NextRunAt : null, problem, needsAction, windowsUpdate);
    }

    /// <summary>
    /// Asks the workers to read this endpoint from the product now (0.6.0): its patch state, missing updates, the next run
    /// of its patch policy and a scheduled deployment that just ran. One request per endpoint a minute; a request that
    /// still waits is answered by itself.
    /// </summary>
    public async Task<ServiceResult> RequestSyncAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.PatchesSync))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.AsNoTracking().Where(e => e.Id == endpointId)
            .Select(e => new { e.Id, e.ClientId, e.Tier })
            .SingleOrDefaultAsync(cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult.NotFound("endpoint");
        }

        if (TierRules.EffectiveTier(endpoint.Tier, await _licenses.GetStatusAsync(db, cancellationToken)) != EndpointTier.Managed)
        {
            return ServiceResult.Fail("This endpoint is not managed. Switch it to managed to use patch management on it.");
        }

        if (!await db.IntegrationMappings.AsNoTracking().AnyAsync(m => m.ClientId == endpoint.ClientId, cancellationToken))
        {
            return ServiceResult.Fail("No Action1 organization is mapped to this client. Map one in Settings, Integrations.");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var last = await db.PatchRequests.AsNoTracking()
            .Where(r => r.EndpointId == endpointId && r.Kind == PatchRequestKind.Sync)
            .OrderByDescending(r => r.RequestedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (last is { CompletedAt: null })
        {
            return ServiceResult.Ok();
        }

        var userId = caller.UserId;
        if (await db.PatchRequests.IgnoreQueryFilters().AsNoTracking()
                .CountAsync(r => r.Kind == PatchRequestKind.Sync && r.CompletedAt == null && r.RequestedByUserId == userId, cancellationToken) >= MaxOpenSyncsPerUser)
        {
            return ServiceResult.Fail($"You already asked {MaxOpenSyncsPerUser} endpoints to sync and Action1 has not answered yet. Wait until they are done, then try again.");
        }

        if (last is not null && now - last.RequestedAt < SyncInterval)
        {
            return ServiceResult.Fail("This endpoint was synced less than a minute ago. Wait a moment and try again.");
        }

        db.PatchRequests.Add(new PatchRequest
        {
            Id = Guid.NewGuid(),
            ClientId = endpoint.ClientId,
            EndpointId = endpoint.Id,
            Kind = PatchRequestKind.Sync,
            RequestedByUserId = caller.UserId,
            RequestedByName = Cut(caller.Name, 200),
            RequestedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Removes the Action1 agent from this endpoint (0.6.0). When Action1 reports the endpoint, the workers remove it from
    /// its organization, which makes Action1 uninstall the agent and drop it from its console; the value is true. When an
    /// agent runs that Action1 does not report, only a signed job can remove it, composed by fleeto-signer; the value is
    /// false.
    /// </summary>
    public async Task<ServiceResult<bool>> RemoveAgentAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.Action1AgentRemove))
        {
            return ServiceResult<bool>.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.AsNoTracking().Where(e => e.Id == endpointId)
            .Select(e => new { e.Id, e.ClientId, e.Hostname, e.Tier, e.OsPlatform })
            .SingleOrDefaultAsync(cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult<bool>.NotFound("endpoint");
        }

        if (TierRules.EffectiveTier(endpoint.Tier, await _licenses.GetStatusAsync(db, cancellationToken)) != EndpointTier.Managed)
        {
            return ServiceResult<bool>.Fail("This endpoint is not managed. Switch it to managed to remove the Action1 agent from it.");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var state = await db.EndpointPatchStates.AsNoTracking().SingleOrDefaultAsync(s => s.EndpointId == endpointId, cancellationToken);
        if (state is { ExternalEndpointId.Length: > 0, ExternalTenantId.Length: > 0 })
        {
            if (await db.PatchRequests.AsNoTracking().AnyAsync(
                    r => r.EndpointId == endpointId && r.Kind == PatchRequestKind.RemoveAgent && r.CompletedAt == null, cancellationToken))
            {
                return ServiceResult<bool>.Fail("The removal of the Action1 agent is already on its way. Its outcome appears on this tab.");
            }

            var request = new PatchRequest
            {
                Id = Guid.NewGuid(),
                ClientId = endpoint.ClientId,
                EndpointId = endpoint.Id,
                Kind = PatchRequestKind.RemoveAgent,
                ExternalTenantId = state.ExternalTenantId,
                ExternalEndpointId = state.ExternalEndpointId,
                RequestedByUserId = caller.UserId,
                RequestedByName = Cut(caller.Name, 200),
                RequestedAt = now
            };
            db.PatchRequests.Add(request);
            db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.PatchAgentRemovalRequested, "Endpoint", endpoint.Id.ToString(),
                endpoint.ClientId, new { endpoint.Hostname, Through = "Action1" }), now));
            await db.SaveChangesAsync(cancellationToken);
            return ServiceResult<bool>.Ok(true);
        }

        var agentOnEndpoint = await db.InventorySnapshots.AsNoTracking()
            .Where(i => i.EndpointId == endpointId)
            .Select(i => i.Action1AgentId)
            .SingleOrDefaultAsync(cancellationToken);
        if (string.IsNullOrEmpty(agentOnEndpoint))
        {
            return ServiceResult<bool>.Fail("Neither Action1 nor the Fleeto agent reports an Action1 agent on this endpoint, so there is nothing to remove.");
        }

        if (!ScriptLanguages.RunsOn(ScriptLanguage.PowerShell, endpoint.OsPlatform))
        {
            return ServiceResult<bool>.Fail("Fleeto removes the Action1 agent from Windows endpoints only. Remove it on a Linux endpoint from the Action1 console.");
        }

        if (await db.Jobs.AsNoTracking().AnyAsync(j => j.EndpointId == endpointId && j.Type == JobType.Action1AgentRemoval &&
                (j.State == JobState.PendingSignature || j.State == JobState.Queued || j.State == JobState.Running), cancellationToken))
        {
            return ServiceResult<bool>.Fail("A removal of the Action1 agent is already on its way to this endpoint. Its result is on the Jobs tab.");
        }

        AddComposedJob(db, caller, endpoint.Id, endpoint.ClientId, endpoint.Hostname, JobType.Action1AgentRemoval, Action1AgentRemoval.JobName,
            Action1AgentRemoval.Body(), Action1AgentRemoval.TimeoutSeconds, Action1AgentRemoval.MaxOutputBytes, now);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.PatchAgentRemovalRequested, "Endpoint", endpoint.Id.ToString(),
            endpoint.ClientId, new { endpoint.Hostname, Through = "Job" }), now));
        await db.SaveChangesAsync(cancellationToken);
        await _bus.PublishAsync(NotificationChannels.Jobs, endpoint.Id.ToString(), cancellationToken);
        return ServiceResult<bool>.Ok(false);
    }

    /// <summary>One request to sync an endpoint a minute (0.6.0): each costs a handful of calls against the budget of the instance.</summary>
    public static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(1);

    /// <summary>Endpoints one user has syncing at a time: every sync takes calls from the budget all clients share.</summary>
    public const int MaxOpenSyncsPerUser = 5;

    /// <summary>
    /// Deployments through Action1 that users started and that still run on one endpoint. Following each takes a call a minute from the
    /// budget all clients share.
    /// </summary>
    public const int MaxOpenDeploymentsPerEndpoint = 5;

    /// <summary>
    /// Compliance over the endpoints the caller may see, optionally of one client or one site. Counts rows of patch state,
    /// so an endpoint without it (no Action1 agent, or not managed) is not counted as compliant.
    /// </summary>
    public async Task<PatchCompliance> GetComplianceAsync(Caller caller, Guid? clientId = null, Guid? siteId = null,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ClientsView);
        await using var db = _dbFactory.Create(caller.Scope);
        // Both engines count (0.9.0); a Fleeto patch state whose scans never read the updates is not counted, so it never looks compliant.
        var states = db.EndpointPatchStates.AsNoTracking().Where(p => p.Engine == PatchEngine.Action1 || p.ProductLastSeenAt != null);
        if (clientId is { } client)
        {
            states = states.Where(p => p.ClientId == client);
        }

        if (siteId is { } site)
        {
            states = states.Where(p => db.Endpoints.Any(e => e.Id == p.EndpointId && e.SiteId == site));
        }

        // A state that is not current proves nothing, so it never counts as compliant (after 0.9.1).
        var action1Enabled = await Action1EnabledAsync(db, cancellationToken);
        var current = states.Where(PatchStateRules.Current(action1Enabled, _time.GetUtcNow().UtcDateTime));
        var counts = await states
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Covered = g.Count(),
                MissingCritical = g.Count(p => p.MissingCritical > 0),
                NotPatched = g.Count(p => p.Coverage == PatchCoverage.Inactive)
            })
            .FirstOrDefaultAsync(cancellationToken);
        var now = await current
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Compliant = g.Count(p => p.MissingCritical == 0 && p.MissingOther == 0) })
            .FirstOrDefaultAsync(cancellationToken);

        return counts is null
            ? PatchCompliance.None
            : new PatchCompliance(counts.Covered, now?.Compliant ?? 0, counts.MissingCritical, counts.NotPatched,
                Math.Max(0, counts.Covered - counts.NotPatched - (now?.Count ?? 0)));
    }

    /// <summary>True when the Action1 integration exists and is switched on: only then does a state of Action1 say something about now.</summary>
    internal static Task<bool> Action1EnabledAsync(FleetoDbContext db, CancellationToken cancellationToken) =>
        db.Integrations.AsNoTracking().AnyAsync(i => i.Type == IntegrationType.Action1 && i.Enabled, cancellationToken);

    /// <summary>
    /// Starts a deployment of updates on the given endpoints (0.4.0 step 3). With <paramref name="updateIds"/> only those
    /// updates go, which is allowed on one endpoint at a time because the technician picked them from its own list;
    /// without them every update the product reports as missing goes. The product runs a deployment per tenant, so a
    /// selection that spans clients becomes one deployment per client, sharing a batch id.
    /// <para>
    /// Nothing is sent from here: the rows are the request, and the workers make the call. An endpoint that cannot take
    /// part is skipped with the reason instead of quietly left out.
    /// </para>
    /// </summary>
    /// <param name="securityOnly">Engine Fleeto on Linux (0.9.0): only the updates the scan classified as security.</param>
    /// <param name="allowRestartPostpone">Engine Fleeto with the restart on (0.9.0 §17): the user may postpone the restart within the limit of
    /// the endpoint's patch policy.</param>
    /// <param name="warnServerUsers">Engine Fleeto with the restart on, its servers (0.9.0 §17.8): the signed-in users see the warning of
    /// Fleeto for the time of the endpoint's patch policy; off, a server restarts after the final minute alone.</param>
    public async Task<ServiceResult<DeploymentStartResult>> StartDeploymentAsync(Caller caller, IReadOnlyCollection<Guid> endpointIds,
        IReadOnlyCollection<string>? updateIds = null, bool autoReboot = false, CancellationToken cancellationToken = default,
        bool securityOnly = false, bool allowRestartPostpone = true, bool warnServerUsers = true)
    {
        if (!caller.Has(Permissions.PatchesDeploy))
        {
            return ServiceResult<DeploymentStartResult>.Forbidden();
        }

        var ids = endpointIds.Distinct().ToList();
        if (ids.Count == 0 || ids.Count > PatchRules.MaxEndpointsPerDeployment)
        {
            return ServiceResult<DeploymentStartResult>.Fail($"Choose between 1 and {PatchRules.MaxEndpointsPerDeployment} endpoints.");
        }

        var chosen = updateIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        if (chosen.Count > 0 && ids.Count != 1)
        {
            return ServiceResult<DeploymentStartResult>.Fail(
                "Updates can only be chosen for one endpoint. Deploy every missing update, or start the deployment from the endpoint itself.");
        }

        if (chosen.Count > PatchRules.MaxUpdatesPerDeployment)
        {
            return ServiceResult<DeploymentStartResult>.Fail(
                $"Choose at most {PatchRules.MaxUpdatesPerDeployment} updates, or deploy every missing update at once.");
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoints = await db.Endpoints.AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(cancellationToken);
        if (endpoints.Count == 0)
        {
            return ServiceResult<DeploymentStartResult>.NotFound("endpoint");
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        var clientIds = endpoints.Select(e => e.ClientId).Distinct().ToList();
        var tenants = await db.IntegrationMappings.AsNoTracking().Where(m => clientIds.Contains(m.ClientId))
            .ToDictionaryAsync(m => m.ClientId, m => m.ExternalTenantId, cancellationToken);
        var states = await db.EndpointPatchStates.AsNoTracking().Where(p => ids.Contains(p.EndpointId))
            .ToDictionaryAsync(p => p.EndpointId, cancellationToken);
        var inventories = await db.InventorySnapshots.AsNoTracking().Where(i => ids.Contains(i.EndpointId))
            .ToDictionaryAsync(i => i.EndpointId, cancellationToken);
        // Who patches each endpoint (0.9.0): one deployment of either engine per client, never both on one endpoint.
        var engines = endpoints.ToDictionary(e => e.Id,
            e => PatchEngineRules.EngineFor(e, license, inventories.GetValueOrDefault(e.Id), states.GetValueOrDefault(e.Id)));
        var installing = await db.Jobs.AsNoTracking()
            .Where(j => ids.Contains(j.EndpointId) && j.Type == JobType.PatchInstall &&
                        (j.State == JobState.PendingSignature || j.State == JobState.Queued || j.State == JobState.Running))
            .Select(j => j.EndpointId)
            .ToListAsync(cancellationToken);

        var openDeployments = await db.PatchDeploymentTargets.AsNoTracking()
            .Where(t => ids.Contains(t.EndpointId) &&
                        db.PatchDeployments.Any(d => d.Id == t.DeploymentId && d.Engine == PatchEngine.Action1 && d.Scope != PatchDeploymentScope.PatchPolicy &&
                                                     (d.State == PatchDeploymentState.Requested || d.State == PatchDeploymentState.Running)))
            .GroupBy(t => t.EndpointId)
            .Select(g => new { EndpointId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.EndpointId, g => g.Count, cancellationToken);

        var scope = chosen.Count > 0 ? PatchDeploymentScope.Specified : PatchDeploymentScope.AllMissing;
        var updates = new List<PatchDeploymentUpdate>();
        if (scope == PatchDeploymentScope.Specified)
        {
            var missing = await db.EndpointMissingUpdates.AsNoTracking()
                .Where(u => u.EndpointId == ids[0] && chosen.Contains(u.ExternalUpdateId))
                .ToListAsync(cancellationToken);
            if (missing.Count != chosen.Count)
            {
                return ServiceResult<DeploymentStartResult>.Fail(
                    "One of the chosen updates is no longer missing on this endpoint. Refresh the Patches tab and choose again.");
            }

            // Without a version Action1 cannot be told which package to install, and picking the newest one would install something
            // the technician did not choose. A Windows update by Fleeto is named by its id and has no version.
            if (engines.GetValueOrDefault(ids[0]).Engine != EndpointPatchEngine.Fleeto &&
                missing.FirstOrDefault(u => string.IsNullOrEmpty(u.Version)) is { } unversioned)
            {
                return ServiceResult<DeploymentStartResult>.Fail(
                    $"Action1 reports no version for {unversioned.Name}, so Fleeto cannot deploy that update by name. Deploy every missing update instead.");
            }

            if (engines.GetValueOrDefault(ids[0]).Engine == EndpointPatchEngine.Fleeto &&
                PatchRules.FeatureUpdateProblem(endpoints[0].EffectiveClass, endpoints[0].OsName, missing.Count, missing.Count(u => u.IsFeatureUpdate)) is
                    { } featureProblem)
            {
                return ServiceResult<DeploymentStartResult>.Fail(featureProblem);
            }

            updates = [.. missing.Select(u => new PatchDeploymentUpdate
            {
                ExternalUpdateId = u.ExternalUpdateId, Name = u.Name, Version = u.Version
            })];
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var action1Enabled = await Action1EnabledAsync(db, cancellationToken);
        var batchId = Guid.NewGuid();
        var skipped = new List<JobRunTarget>();
        var deployments = new List<PatchDeployment>();
        var fleetoJobs = new List<Job>();
        foreach (var group in endpoints.GroupBy(e => e.ClientId))
        {
            var targets = new List<PatchDeploymentTarget>();
            var fleetoTargets = new List<PatchDeploymentTarget>();
            foreach (var endpoint in group.OrderBy(e => e.Hostname, StringComparer.OrdinalIgnoreCase))
            {
                states.TryGetValue(endpoint.Id, out var state);
                if (engines[endpoint.Id].Engine == EndpointPatchEngine.Fleeto)
                {
                    var fleetoProblem = PatchRules.InstallProblem(endpoint.OsPlatform, endpoint.AgentVersion)
                                        ?? (installing.Contains(endpoint.Id)
                                            ? "An installation is already on its way to this endpoint. Its result is on the Jobs tab."
                                            : scope == PatchDeploymentScope.AllMissing && state is { Engine: PatchEngine.Fleeto } &&
                                              PatchStateRules.IsUpToDate(state, action1Enabled, now)
                                                ? "The last scan found no missing updates on this endpoint."
                                                : null);
                    if (fleetoProblem is not null)
                    {
                        skipped.Add(new JobRunTarget(endpoint.Id, endpoint.Hostname, fleetoProblem));
                        continue;
                    }

                    fleetoTargets.Add(new PatchDeploymentTarget
                    {
                        Id = Guid.NewGuid(),
                        ClientId = endpoint.ClientId,
                        EndpointId = endpoint.Id,
                        Hostname = endpoint.Hostname,
                        State = PatchDeploymentTargetState.Pending,
                        UpdatedAt = now
                    });
                    continue;
                }

                var problem = TierRules.EffectiveTier(endpoint.Tier, license) != EndpointTier.Managed
                    ? "Not managed. Switch it to managed to deploy updates."
                    : !tenants.ContainsKey(endpoint.ClientId)
                        ? "This client is not mapped to an Action1 organization. Map it in Settings, Integrations."
                    : state is null
                        ? "Action1 does not report this endpoint. Install the Action1 agent on it first."
                    : state.Coverage == PatchCoverage.Inactive
                        ? "Action1 does not patch this endpoint. Check the Action1 subscription: endpoints above the licensed number become inactive."
                    : scope == PatchDeploymentScope.AllMissing && PatchStateRules.IsUpToDate(state, action1Enabled, now)
                        ? "Action1 reports no missing updates for this endpoint."
                    : openDeployments.GetValueOrDefault(endpoint.Id) >= MaxOpenDeploymentsPerEndpoint
                        ? $"{MaxOpenDeploymentsPerEndpoint} deployments still run on this endpoint. Wait until one of them ended."
                        : null;
                if (problem is not null)
                {
                    skipped.Add(new JobRunTarget(endpoint.Id, endpoint.Hostname, problem));
                    continue;
                }

                targets.Add(new PatchDeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    ClientId = endpoint.ClientId,
                    EndpointId = endpoint.Id,
                    ExternalEndpointId = state!.ExternalEndpointId,
                    Hostname = endpoint.Hostname,
                    State = PatchDeploymentTargetState.Pending,
                    UpdatedAt = now
                });
            }

            if (fleetoTargets.Count > 0)
            {
                deployments.Add(AddFleetoDeployment(db, caller, group.Key, batchId, scope, autoReboot, securityOnly, allowRestartPostpone,
                    warnServerUsers, fleetoTargets, updates, fleetoJobs, now));
            }

            if (targets.Count == 0)
            {
                continue;
            }

            var deployment = new PatchDeployment
            {
                Id = Guid.NewGuid(),
                ClientId = group.Key,
                BatchId = batchId,
                ExternalTenantId = tenants[group.Key],
                Scope = scope,
                AutoReboot = autoReboot,
                State = PatchDeploymentState.Requested,
                RequestedByUserId = caller.UserId,
                RequestedByName = SafeText.Cut(caller.Name, 200),
                RequestedAt = now
            };
            deployment.Targets.AddRange(targets);
            foreach (var update in updates)
            {
                deployment.Updates.Add(new PatchDeploymentUpdate
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = deployment.Id,
                    ClientId = group.Key,
                    ExternalUpdateId = update.ExternalUpdateId,
                    Name = update.Name,
                    Version = update.Version
                });
            }

            deployments.Add(deployment);
            db.PatchDeployments.Add(deployment);
            db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.PatchDeploymentStarted, "PatchDeployment", deployment.Id.ToString(),
                group.Key, new
                {
                    BatchId = batchId,
                    Scope = scope.ToString(),
                    deployment.AutoReboot,
                    Endpoints = targets.Select(t => new { t.EndpointId, t.Hostname }),
                    Updates = deployment.Updates.Select(u => new { u.ExternalUpdateId, u.Name, u.Version })
                }), now));
        }

        foreach (var unknown in ids.Except(endpoints.Select(e => e.Id)))
        {
            skipped.Add(new JobRunTarget(unknown, "Unknown endpoint", "The endpoint no longer exists."));
        }

        if (deployments.Count == 0)
        {
            return ServiceResult<DeploymentStartResult>.Fail(skipped.Count == 1
                ? $"Nothing was deployed: {skipped[0].Problem}"
                : $"Nothing was deployed. None of the endpoints can take a deployment, for example {skipped[0].Hostname}: {skipped[0].Problem}");
        }

        // The installation jobs are bound to their deployment by a trigger that reads it, so the deployments are written first, in
        // the same transaction.
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            if (fleetoJobs.Count > 0 && await SigningBacklog.ProblemAsync(db, caller, fleetoJobs.Count, cancellationToken) is { } backlogProblem)
            {
                return ServiceResult<DeploymentStartResult>.Fail(backlogProblem);
            }

            await db.SaveChangesAsync(cancellationToken);
            if (fleetoJobs.Count > 0)
            {
                foreach (var job in fleetoJobs)
                {
                    db.Jobs.Add(job);
                    db.SigningRequests.Add(new SigningRequest
                    {
                        Id = Guid.NewGuid(),
                        ClientId = job.ClientId,
                        Kind = SigningRequestKind.Job,
                        SubjectId = job.Id,
                        Payload = [],
                        RequestedBy = "web:" + (caller.IpAddress ?? "unknown"),
                        CreatedAt = now
                    });
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        foreach (var deployment in deployments)
        {
            await _bus.PublishAsync(NotificationChannels.PatchDeployments, deployment.Id.ToString(), cancellationToken);
        }

        foreach (var endpointId in fleetoJobs.Select(j => j.EndpointId).Distinct())
        {
            await _bus.PublishAsync(NotificationChannels.Jobs, endpointId.ToString(), cancellationToken);
        }

        return ServiceResult<DeploymentStartResult>.Ok(new DeploymentStartResult(batchId, [.. deployments.Select(d => ToView(d, new HashSet<Guid>()))], skipped));
    }

    /// <summary>
    /// Adds a deployment by Fleeto (0.9.0 step 3) for the endpoints of one client: one installation job per endpoint, bound to its
    /// target, which fleeto-signer composes from the deployment. The jobs are returned in <paramref name="jobs"/>, to be written after
    /// the deployment. Audited as a deployment, never with a package list.
    /// </summary>
    private static PatchDeployment AddFleetoDeployment(FleetoDbContext db, Caller caller, Guid clientId, Guid batchId, PatchDeploymentScope scope,
        bool autoReboot, bool securityOnly, bool allowRestartPostpone, bool warnServerUsers, List<PatchDeploymentTarget> targets, List<PatchDeploymentUpdate> updates,
        List<Job> jobs, DateTime now)
    {
        var deployment = new PatchDeployment
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            BatchId = batchId,
            Engine = PatchEngine.Fleeto,
            Scope = scope,
            AutoReboot = autoReboot,
            SecurityOnly = securityOnly && scope == PatchDeploymentScope.AllMissing,
            State = PatchDeploymentState.Running,
            StartedAt = now,
            FollowUntil = now + PatchRules.InstallValidity + TimeSpan.FromSeconds(PatchRules.InstallTimeoutSeconds) + TimeSpan.FromHours(1) +
                          (autoReboot ? PatchRules.RestartWaitAllowance : TimeSpan.Zero),
            AllowRestartPostpone = allowRestartPostpone,
            WarnServerUsers = warnServerUsers,
            RequestedByUserId = caller.UserId,
            RequestedByName = Cut(caller.Name, 200),
            RequestedAt = now
        };
        foreach (var target in targets)
        {
            var job = new Job
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                EndpointId = target.EndpointId,
                BatchId = batchId,
                Type = JobType.PatchInstall,
                ScriptName = PatchRules.InstallJobName,
                TimeoutSeconds = PatchRules.InstallTimeoutSeconds,
                MaxOutputBytes = PatchRules.InstallMaxOutputBytes,
                RunAs = JobRunAs.Service,
                CreatedAt = now,
                ValidUntil = now + PatchRules.InstallValidity,
                InitiatedByUserId = caller.UserId,
                InitiatedByName = Cut(caller.Name, 200),
                PatchDeploymentId = deployment.Id,
                PatchDeploymentTargetId = target.Id
            };
            target.JobId = job.Id;
            deployment.Targets.Add(target);
            jobs.Add(job);
            db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.JobCreated, "Job", job.Id.ToString(), clientId, new
            {
                target.Hostname,
                target.EndpointId,
                Type = JobType.PatchInstall.ToString(),
                job.ScriptName,
                job.ValidUntil
            }), now));
        }

        foreach (var update in updates)
        {
            deployment.Updates.Add(new PatchDeploymentUpdate
            {
                Id = Guid.NewGuid(),
                DeploymentId = deployment.Id,
                ClientId = clientId,
                ExternalUpdateId = update.ExternalUpdateId,
                Name = update.Name,
                Version = update.Version
            });
        }

        db.PatchDeployments.Add(deployment);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.PatchDeploymentStarted, "PatchDeployment", deployment.Id.ToString(),
            clientId, new
            {
                BatchId = batchId,
                Engine = PatchEngine.Fleeto.ToString(),
                Scope = scope.ToString(),
                deployment.AutoReboot,
                deployment.AllowRestartPostpone,
                deployment.WarnServerUsers,
                deployment.SecurityOnly,
                Endpoints = targets.Select(t => new { t.EndpointId, t.Hostname }),
                Updates = updates.Count
            }), now));
        return deployment;
    }

    /// <summary>
    /// Starts the job that installs the Action1 agent on one Windows endpoint (0.4.0 step 3), so patch management can
    /// cover it at all. Web only names the endpoint: fleeto-signer composes and signs what runs, from the installer link
    /// of the client's organization.
    /// </summary>
    public async Task<ServiceResult> InstallAgentAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.Action1AgentInstall))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.AsNoTracking().Where(e => e.Id == endpointId)
            .Select(e => new { e.Id, e.ClientId, e.Hostname, e.Tier, e.OsPlatform })
            .SingleOrDefaultAsync(cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult.NotFound("endpoint");
        }

        if (await PatchManagers.GetAsync(db, cancellationToken) == PatchManager.Fleeto)
        {
            return ServiceResult.Fail(PatchManagement.InstallRefusal);
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        if (TierRules.EffectiveTier(endpoint.Tier, license) != EndpointTier.Managed)
        {
            return ServiceResult.Fail("This endpoint is not managed. Switch it to managed to install the Action1 agent on it.");
        }

        if (!ScriptLanguages.RunsOn(ScriptLanguage.PowerShell, endpoint.OsPlatform))
        {
            return ServiceResult.Fail("Fleeto installs the Action1 agent on Windows endpoints only. Install it on a Linux endpoint from the Action1 console.");
        }

        var mapping = await db.IntegrationMappings.AsNoTracking().FirstOrDefaultAsync(m => m.ClientId == endpoint.ClientId, cancellationToken);
        var installerUrl = mapping?.AgentInstallerUrl;
        if (mapping is null || !Action1AgentInstall.IsValidInstallerUrl(installerUrl))
        {
            return ServiceResult.Fail(
                "There is no Action1 agent installer link for this client. Fleeto reads it from Action1 every hour; the credentials in Settings, Integrations need the permission manage_endpoints.");
        }

        if (!Action1AgentInstall.IsConfirmed(mapping))
        {
            return ServiceResult.Fail(Action1AgentInstall.NotConfirmedReason);
        }

        var reported = await db.InventorySnapshots.AsNoTracking()
            .Where(i => i.EndpointId == endpointId)
            .Select(i => i.Action1AgentId)
            .SingleOrDefaultAsync(cancellationToken);
        if (!string.IsNullOrEmpty(reported))
        {
            return ServiceResult.Fail(
                "The Fleeto agent reports that an Action1 agent is already installed on this endpoint. Sync the patch state, or remove that agent first.");
        }

        var open = await db.Jobs.AsNoTracking().AnyAsync(j => j.EndpointId == endpointId && j.Type == JobType.Action1Agent &&
            (j.State == JobState.PendingSignature || j.State == JobState.Queued || j.State == JobState.Running), cancellationToken);
        if (open)
        {
            return ServiceResult.Fail("An installation of the Action1 agent is already on its way to this endpoint. Its result is on the Jobs tab.");
        }

        // The body the link gives right now. The signer composes it again and refuses when the link has changed since, so
        // what runs is what the technician asked for and nothing else.
        AddComposedJob(db, caller, endpoint.Id, endpoint.ClientId, endpoint.Hostname, JobType.Action1Agent, Action1AgentInstall.JobName,
            Action1AgentInstall.Body(installerUrl!), Action1AgentInstall.TimeoutSeconds, Action1AgentInstall.MaxOutputBytes,
            _time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(cancellationToken);
        await _bus.PublishAsync(NotificationChannels.Jobs, endpoint.Id.ToString(), cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Writes a job whose body fleeto-signer composes itself (the Action1 agent install and removal), with its signing
    /// request and audit entry. Only the hash of the body is stored: the signer writes the body again and refuses a
    /// different one.
    /// </summary>
    internal static void AddComposedJob(FleetoDbContext db, Caller caller, Guid endpointId, Guid clientId, string hostname, JobType type, string name,
        string body, int timeoutSeconds, long maxOutputBytes, DateTime now)
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            EndpointId = endpointId,
            BatchId = Guid.NewGuid(),
            Type = type,
            ScriptName = name,
            Language = ScriptLanguage.PowerShell,
            ScriptSha256 = ScriptLanguages.Sha256(body),
            TimeoutSeconds = timeoutSeconds,
            MaxOutputBytes = maxOutputBytes,
            RunAs = JobRunAs.Service,
            CreatedAt = now,
            ValidUntil = now + ScriptRules.DefaultValidity,
            InitiatedByUserId = caller.UserId,
            InitiatedByName = Cut(caller.Name, 200)
        };
        db.Jobs.Add(job);
        db.SigningRequests.Add(new SigningRequest
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            Kind = SigningRequestKind.Job,
            SubjectId = job.Id,
            Payload = [],
            RequestedBy = "web:" + (caller.IpAddress ?? "unknown"),
            CreatedAt = now
        });
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.JobCreated, "Job", job.Id.ToString(), clientId, new
        {
            Hostname = hostname,
            EndpointId = endpointId,
            Type = type.ToString(),
            job.ScriptName,
            job.ValidUntil
        }), now));
    }

    /// <summary>The deployments that touched one endpoint, newest first. Only what the caller may see.</summary>
    public async Task<IReadOnlyList<DeploymentView>> ListDeploymentsAsync(Caller caller, Guid endpointId, int limit = 10,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.PatchesView);
        await using var db = _dbFactory.Create(caller.Scope);
        var deployments = await db.PatchDeployments.AsNoTracking()
            .Include(d => d.Targets)
            .Include(d => d.Updates)
            .Where(d => d.Targets.Any(t => t.EndpointId == endpointId))
            .OrderByDescending(d => d.RequestedAt)
            .Take(Math.Clamp(limit, 1, 50))
            .ToListAsync(cancellationToken);
        var partly = await PartlyInstalledAsync(db, deployments, cancellationToken);
        return [.. deployments.Select(d => ToView(d, partly))];
    }

    /// <summary>
    /// What the product logged for one endpoint of a deployment (0.6.0), newest first as Action1 shows its "Automation
    /// History". Read by the workers; null when the deployment or its endpoint is not in the caller's scope.
    /// </summary>
    public async Task<DeploymentHistoryView?> GetHistoryAsync(Caller caller, Guid deploymentId, Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.PatchesView);
        await using var db = _dbFactory.Create(caller.Scope);
        var target = await db.PatchDeploymentTargets.AsNoTracking()
            .Where(t => t.DeploymentId == deploymentId && t.EndpointId == endpointId)
            .Select(t => new
            {
                t.Id, t.Hostname, t.State, t.StepsReadAt, t.JobId, t.Restart, t.Message, t.RestartDueAt, t.RestartPostponeLeftMinutes, t.RestartPostponed,
                RequestedAt = db.PatchDeployments.Where(d => d.Id == t.DeploymentId).Select(d => d.RequestedAt).First(),
                Engine = db.PatchDeployments.Where(d => d.Id == t.DeploymentId).Select(d => d.Engine).First()
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return null;
        }

        var steps = await db.PatchDeploymentSteps.AsNoTracking()
            .Where(s => s.TargetId == target.Id)
            .OrderByDescending(s => s.Time).ThenByDescending(s => s.Position)
            .Select(s => new DeploymentStepView(s.Time, s.Operation, s.Status, s.Details))
            .ToListAsync(cancellationToken);
        return new DeploymentHistoryView(deploymentId, endpointId, target.Hostname, target.State, target.RequestedAt, target.StepsReadAt, steps,
            target.Engine, target.JobId, target.Restart, target.Message, target.RestartDueAt, target.RestartPostponeLeftMinutes, target.RestartPostponed,
            PatchRules.IsPartlyInstalled(target.Engine, target.State, steps.Select(s => s.Status)));
    }

    /// <summary>The deployments of one run, for the window that shows how it went.</summary>
    public async Task<IReadOnlyList<DeploymentView>> ListBatchAsync(Caller caller, Guid batchId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.PatchesView);
        await using var db = _dbFactory.Create(caller.Scope);
        var deployments = await db.PatchDeployments.AsNoTracking()
            .Include(d => d.Targets)
            .Include(d => d.Updates)
            .Where(d => d.BatchId == batchId)
            .OrderBy(d => d.RequestedAt)
            .ToListAsync(cancellationToken);
        var partly = await PartlyInstalledAsync(db, deployments, cancellationToken);
        return [.. deployments.Select(d => ToView(d, partly))];
    }

    /// <summary>The targets of these deployments that failed but installed some updates (<see cref="PatchRules.IsPartlyInstalled"/>).</summary>
    private static Task<HashSet<Guid>> PartlyInstalledAsync(FleetoDbContext db, IEnumerable<PatchDeployment> deployments,
        CancellationToken cancellationToken) =>
        PartlyInstalledAsync(db, [.. deployments.SelectMany(d => d.Targets.Select(t => (t.Id, d.Engine, t.State)))], cancellationToken);

    private static async Task<HashSet<Guid>> PartlyInstalledAsync(FleetoDbContext db,
        IReadOnlyCollection<(Guid TargetId, PatchEngine Engine, PatchDeploymentTargetState State)> targets, CancellationToken cancellationToken)
    {
        // Only a failed installation by Fleeto can be partly installed, so the history of every other target is never read.
        var failed = targets.Where(t => PatchRules.IsPartlyInstalled(t.Engine, t.State, [PatchRules.SucceededStep])).Select(t => t.TargetId).ToList();
        if (failed.Count == 0)
        {
            return [];
        }

        return [.. await db.PatchDeploymentSteps.AsNoTracking()
            .Where(s => failed.Contains(s.TargetId) && s.Status == PatchRules.SucceededStep)
            .Select(s => s.TargetId)
            .Distinct()
            .ToListAsync(cancellationToken)];
    }

    private static DeploymentView ToView(PatchDeployment deployment, IReadOnlySet<Guid> partly) => new(
        deployment.Id, deployment.BatchId, deployment.ClientId, deployment.Scope, deployment.AutoReboot, deployment.State,
        deployment.StatusMessage, deployment.RequestedByName, deployment.RequestedAt, deployment.CompletedAt,
        [.. deployment.Updates
            .Select(u => u.Version.Length == 0 ? u.Name : $"{u.Name} {u.Version}")
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)],
        [.. deployment.Targets
            .Select(t => new DeploymentTargetView(t.EndpointId, t.Hostname, t.State, t.Message, t.JobId, t.Restart, t.RestartDueAt,
                t.RestartPostponeLeftMinutes, t.RestartPostponed, partly.Contains(t.Id)))
            .OrderBy(t => t.Hostname, StringComparer.OrdinalIgnoreCase)],
        deployment.PatchPolicyId, deployment.Engine, deployment.SecurityOnly, deployment.FeatureUpdate);

    private static string Cut(string value, int max) => SafeText.Cut(value, max);
}
