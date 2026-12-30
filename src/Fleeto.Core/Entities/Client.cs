namespace Fleeto.Core.Entities;

/// <summary>
/// A customer of the IT team using Fleeto. The tenant boundary inside an instance: every client-owned
/// table carries its own ClientId (ARCHITECTURE.md §2, Client scoping rule).
/// </summary>
public class Client
{
    public Guid Id { get; set; }

    /// <summary>Short, unique, uppercase code such as <c>ACME</c>.</summary>
    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>The client template this client follows, if any. Linked, not copied.</summary>
    public Guid? ClientTemplateId { get; set; }

    /// <summary>Maintenance mode: active while started and the end is unset or in the future (MaintenanceRules).</summary>
    public DateTime? MaintenanceStartedAt { get; set; }

    /// <summary>Null means until turned off.</summary>
    public DateTime? MaintenanceEndsAt { get; set; }

    public Guid? MaintenanceStartedByUserId { get; set; }
    public string? MaintenanceStartedByName { get; set; }
    public string? MaintenanceReason { get; set; }

    public Domain.MaintenancePeriod Maintenance =>
        new(MaintenanceStartedAt, MaintenanceEndsAt, MaintenanceStartedByName, MaintenanceReason);

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public ICollection<Site> Sites { get; set; } = new List<Site>();
    public ICollection<ClientPolicy> Policies { get; set; } = new List<ClientPolicy>();
    public ICollection<ClientPatchPolicy> PatchPolicies { get; set; } = new List<ClientPatchPolicy>();
    public ICollection<ClientMonitoringTemplate> MonitoringTemplates { get; set; } = new List<ClientMonitoringTemplate>();
}

/// <summary>A group of endpoints within a client; a policy, patch policy and monitoring templates can be linked to it.</summary>
public class Site
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>The client template site this site was created from; null for manual or detached sites.</summary>
    public Guid? ClientTemplateSiteId { get; set; }

    /// <summary>Maintenance mode: active while started and the end is unset or in the future (MaintenanceRules).</summary>
    public DateTime? MaintenanceStartedAt { get; set; }

    /// <summary>Null means until turned off.</summary>
    public DateTime? MaintenanceEndsAt { get; set; }

    public Guid? MaintenanceStartedByUserId { get; set; }
    public string? MaintenanceStartedByName { get; set; }
    public string? MaintenanceReason { get; set; }

    public Domain.MaintenancePeriod Maintenance =>
        new(MaintenanceStartedAt, MaintenanceEndsAt, MaintenanceStartedByName, MaintenanceReason);

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public Client? Client { get; set; }
    public ICollection<Endpoint> Endpoints { get; set; } = new List<Endpoint>();
    public ICollection<SiteMonitoringTemplate> MonitoringTemplates { get; set; } = new List<SiteMonitoringTemplate>();
    public ICollection<SitePolicy> Policies { get; set; } = new List<SitePolicy>();
    public ICollection<SitePatchPolicy> PatchPolicies { get; set; } = new List<SitePatchPolicy>();
}

/// <summary>A machine with a Fleeto agent (or, later, a hypervisor object from an integration).</summary>
public class Endpoint
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid SiteId { get; set; }

    public string Hostname { get; set; } = string.Empty;

    /// <summary>
    /// Free text a technician gives the endpoint (0.8.0), one line of at most 200 characters, shown in the endpoint list. Only users
    /// with "Edit endpoints" change it; the agent never does.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// The release of the operating system for which a user with "Edit endpoints" marked that the client bought a paid extension (Windows
    /// ESU, Extended LTS) (0.8.0, VULNERABILITIES.md §12); null when none. It counts only while the endpoint runs that release.
    /// </summary>
    public string? EndOfLifeExtensionRelease { get; set; }

    /// <summary>
    /// Class derived from the OS (server edition or not) when the agent enrolled the first time. Only fleeto-signer sets it: the class
    /// decides which policy applies, and with it the approval of scripts and the consent prompt.
    /// </summary>
    public EndpointClass DetectedClass { get; set; }

    /// <summary>
    /// The class the agent reports now, written by the gateway; null until it reported one. It changes nothing by itself: when it differs
    /// from <see cref="DetectedClass"/> Fleeto shows it, and a user sets the class by hand.
    /// </summary>
    public EndpointClass? ReportedClass { get; set; }

    /// <summary>Manual override by a technician; null means the detected class applies.</summary>
    public EndpointClass? ClassOverride { get; set; }

    public EndpointTier Tier { get; set; } = EndpointTier.AgentOnly;

    /// <summary>When the endpoint was last switched to managed (0.6.0), for the tasks that start then; null while agent-only.</summary>
    public DateTime? ManagedSince { get; set; }
    public EndpointSource Source { get; set; } = EndpointSource.Agent;

    public string OsPlatform { get; set; } = string.Empty;
    public string OsName { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public string Architecture { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;

    /// <summary>True while the agent has a live connection to the gateway.</summary>
    public bool IsOnline { get; set; }

    /// <summary>Server time of the last message from the agent (never agent time).</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>True while the watchdog has a live connection to the gateway (0.2.1). <see cref="IsOnline"/> stays the agent.</summary>
    public bool WatchdogOnline { get; set; }

    /// <summary>Version the watchdog reported when it last connected; empty until it ever connected.</summary>
    public string WatchdogVersion { get; set; } = string.Empty;

    /// <summary>Server time of the last message from the watchdog.</summary>
    public DateTime? WatchdogLastSeenAt { get; set; }

    public DateTime EnrolledAt { get; set; }

    /// <summary>
    /// Pending for an endpoint enrolled with a deployment token until a person approves it (0.9.0); approved for every other endpoint.
    /// A pending endpoint is always agent-only (check constraint), so it receives no job, policy, check or remote session.
    /// </summary>
    public EndpointApprovalState ApprovalState { get; set; } = EndpointApprovalState.Approved;

    /// <summary>The deployment token the endpoint enrolled with while pending, for its limit of waiting endpoints; no foreign key.</summary>
    public Guid? EnrolledWithTokenId { get; set; }

    public DateTime? ApprovedAt { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public string? ApprovedByName { get; set; }

    /// <summary>When the workers told the notification channels that the endpoint waits for approval; null until then.</summary>
    public DateTime? ApprovalNotifiedAt { get; set; }

    /// <summary>
    /// The client the endpoint was last moved from (0.9.0), or null. Written only by <c>fleeto_move_endpoint</c>; it tells the workers
    /// that a user moved the machine, so its Action1 agent may follow. No foreign key: the old client may be deleted.
    /// </summary>
    public Guid? MovedFromClientId { get; set; }

    /// <summary>Version of the latest signed configuration issued for this endpoint.</summary>
    public long ConfigVersion { get; set; }

    /// <summary>Configuration version the agent last confirmed as applied.</summary>
    public long AppliedConfigVersion { get; set; }

    /// <summary>
    /// Personal data (GDPR): the address the gateway saw for the latest agent connection (behind the host proxy taken from
    /// the PROXY protocol header). Only the latest value is kept.
    /// </summary>
    public string? PublicIpAddress { get; set; }

    public DateTime? PublicIpSeenAt { get; set; }

    /// <summary>The users signed in on the endpoint as the agent last reported them (0.2.2), JSON of SignedInUserInfo. Personal data.</summary>
    public string? SignedInUsersJson { get; set; }

    /// <summary>Server time the agent last reported the signed-in users.</summary>
    public DateTime? SignedInUsersAt { get; set; }

    /// <summary>
    /// When a user last asked for a fresh inventory with Refresh on the endpoint (0.6.0); the gateway asks the live agent for it.
    /// At most once per <see cref="Domain.InventoryRefreshRules.Interval"/>.
    /// </summary>
    public DateTime? InventoryRequestedAt { get; set; }

    /// <summary>Maintenance mode: active while started and the end is unset or in the future (MaintenanceRules).</summary>
    public DateTime? MaintenanceStartedAt { get; set; }

    /// <summary>Null means until turned off.</summary>
    public DateTime? MaintenanceEndsAt { get; set; }

    public Guid? MaintenanceStartedByUserId { get; set; }
    public string? MaintenanceStartedByName { get; set; }
    public string? MaintenanceReason { get; set; }

    public Domain.MaintenancePeriod Maintenance =>
        new(MaintenanceStartedAt, MaintenanceEndsAt, MaintenanceStartedByName, MaintenanceReason);

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public Site? Site { get; set; }
    public InventorySnapshot? Inventory { get; set; }

    /// <summary>The class that applies: the override when set, otherwise the detected class.</summary>
    public EndpointClass EffectiveClass => ClassOverride ?? DetectedClass;

    /// <summary>The class the agent reports when it differs from the class that applies and nobody chose one by hand; otherwise null.</summary>
    public EndpointClass? UnconfirmedClass => ClassOverride is null && ReportedClass is { } reported && reported != DetectedClass ? reported : null;
}

/// <summary>
/// One issued agent certificate (enrollment or renewal). The gateway accepts a client certificate only when
/// its fingerprint is present here, not revoked and not expired: an allow list, so a deleted endpoint
/// (whose rows cascade away) can never reconnect.
/// </summary>
public class AgentCertificate
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid EndpointId { get; set; }

    /// <summary>Lowercase hex SHA-256 of the certificate DER.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>Lowercase hex SHA-256 of the SubjectPublicKeyInfo DER; renewals must keep the same key.</summary>
    public string PublicKeyFingerprint { get; set; } = string.Empty;

    public string SerialNumber { get; set; } = string.Empty;

    /// <summary>Which service holds the key (0.2.1). One watchdog certificate is valid per endpoint at a time.</summary>
    public AgentComponent Role { get; set; } = AgentComponent.Agent;

    public DateTime IssuedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public Guid? RevokedByUserId { get; set; }
    public string? RevokedReason { get; set; }
}

/// <summary>Enrollment token for a site. Only the SHA-256 of the secret is stored.</summary>
public class EnrollmentToken
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid SiteId { get; set; }

    /// <summary>
    /// Set for an "enroll again" token (0.2.0): the agent that enrolls with it takes over this existing endpoint (its checks,
    /// alerts, notes and history) instead of creating a new one; the endpoint's earlier certificates are revoked.
    /// </summary>
    public Guid? EndpointId { get; set; }

    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// The ed25519 public key that belongs to the secret of the token. The agent signs its request with the private key and never sends the
    /// token. Null for a token of the first format, which the agent sends as it is; a deployment token without it stops
    /// <see cref="Domain.EndpointApprovalRules.FirstFormatLifetime"/> after the update.
    /// </summary>
    public byte[]? PublicKey { get; set; }

    /// <summary>Standard or deployment (0.9.0); every endpoint from a deployment token waits for approval.</summary>
    public EnrollmentTokenKind Kind { get; set; } = EnrollmentTokenKind.Standard;

    /// <summary>When the token stops working. Null only for a deployment token without expiry (check constraint).</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>Maximum number of enrollments; null means unlimited until expiry. Default 1 (single use). Always null for a deployment token.</summary>
    public int? MaxUses { get; set; } = 1;

    /// <summary>
    /// Deployment tokens only (0.9.0): how many endpoints from this token may wait for approval at the same time, so a leaked token
    /// can add only a bounded number of entries to the list. Null for a standard token.
    /// </summary>
    public int? MaxPending { get; set; }

    public int UseCount { get; set; }
    public DateTime? RevokedAt { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }

    public bool IsExpired(DateTime now) => ExpiresAt is { } expiresAt && expiresAt <= now;

    public bool IsUsable(DateTime now) =>
        RevokedAt is null && !IsExpired(now) && (MaxUses is null || UseCount < MaxUses);
}

/// <summary>Latest inventory reported by the agent. One row per endpoint.</summary>
public class InventorySnapshot
{
    public Guid EndpointId { get; set; }
    public Guid ClientId { get; set; }

    /// <summary>Server time the inventory was received.</summary>
    public DateTime ReceivedAt { get; set; }

    /// <summary>Hash reported by the agent; unchanged inventory is not resent.</summary>
    public string Hash { get; set; } = string.Empty;

    public string Manufacturer { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string SerialNumber { get; set; } = string.Empty;
    public string CpuModel { get; set; } = string.Empty;
    public int CpuCores { get; set; }
    public int CpuLogicalProcessors { get; set; }
    public long MemoryTotalBytes { get; set; }
    public DateTime? BootTime { get; set; }
    public string Domain { get; set; } = string.Empty;

    /// <summary>Personal data (GDPR): the user name of the interactive session, if any.</summary>
    public string LoggedOnUser { get; set; } = string.Empty;

    /// <summary>JSON array of disks: mount, filesystem, totalBytes, freeBytes.</summary>
    public string DisksJson { get; set; } = "[]";

    /// <summary>JSON array of network interfaces: name, macAddress, ipAddresses.</summary>
    public string NetworkInterfacesJson { get; set; } = "[]";

    /// <summary>JSON array of installed software: name, version, publisher, installDate.</summary>
    public string SoftwareJson { get; set; } = "[]";

    /// <summary>JSON array of services: name, displayName, startType, state. For picking a service in a check (0.2.0).</summary>
    public string ServicesJson { get; set; } = "[]";

    /// <summary>
    /// The id of the Action1 agent installed next to the Fleeto agent (0.4.0), read on the endpoint itself. Empty when
    /// Action1 is not installed there. Patch state is matched on it, never on the host name.
    /// </summary>
    public string Action1AgentId { get; set; } = string.Empty;

    /// <summary>
    /// Whether the endpoint has a graphical desktop (0.6.0), as the agent reports it: <c>graphical</c>, <c>none</c>, or empty when
    /// an older agent does not report it. See <see cref="Domain.RemoteSessionRules.SupportsRemoteControl"/>.
    /// </summary>
    public string Desktop { get; set; } = string.Empty;

    /// <summary>
    /// Where automatic Windows Update stands (0.7.0), as the agent reports it: a state of <see cref="Domain.WindowsUpdateRules"/>,
    /// or empty when an older agent or a platform other than Windows does not report it.
    /// </summary>
    public string WindowsUpdate { get; set; } = string.Empty;

    /// <summary>
    /// The distribution and the state of its package manager (0.8.0), a <see cref="Domain.PackageState"/> as JSON, or null when an
    /// older agent or a platform other than Linux did not report it.
    /// </summary>
    public string? PackageInfoJson { get; set; }

    /// <summary>
    /// The time zone of the endpoint (0.9.0) as the agent reports it: an IANA name on Linux, a Windows name on Windows; empty when an older
    /// agent does not report it. Rounds of a patch policy in the endpoint's own time use it (<see cref="Domain.PatchRounds.ZoneOf"/>).
    /// </summary>
    public string TimeZone { get; set; } = string.Empty;

    /// <summary>
    /// Where the distribution's own automatic updates stand (0.9.0), Linux only: a state of <see cref="Domain.PatchRounds"/>
    /// (<c>turned_off</c>, <c>kept</c>, <c>none</c>, <c>untouched</c>), or empty.
    /// </summary>
    public string DistributionUpdates { get; set; } = string.Empty;
}
