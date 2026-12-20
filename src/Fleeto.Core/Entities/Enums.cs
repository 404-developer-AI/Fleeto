namespace Fleeto.Core.Entities;

/// <summary>Endpoint class, derived from the OS edition and overridable by a technician.</summary>
public enum EndpointClass
{
    Workstation,
    Server
}

/// <summary>License tier of an endpoint. See CLAUDE.md, Licensing.</summary>
public enum EndpointTier
{
    AgentOnly,
    Managed
}

/// <summary>
/// Whether a person approved an endpoint (0.9.0, deployment tokens). Every endpoint is approved except one enrolled with a deployment
/// token, which waits until a user with "Approve endpoints" approves it, or is rejected (deleted). Stored by name.
/// </summary>
public enum EndpointApprovalState
{
    Approved,
    Pending
}

/// <summary>
/// The kind of an enrollment token (0.9.0). Standard: limited in time and uses, the endpoint is approved at once. Deployment: for a
/// package that installs the agent by itself (Intune, Autopilot), with no limit on uses and by default no expiry, and every endpoint
/// that enrolls with it waits for approval. Stored by name.
/// </summary>
public enum EnrollmentTokenKind
{
    Standard,
    Deployment
}

/// <summary>Where an endpoint comes from: an enrolled agent or an integration (hypervisor inventory).</summary>
public enum EndpointSource
{
    Agent,
    Integration
}

/// <summary>
/// Check types. Stored by name, so members are only ever appended. What each type measures, its parameters and on which
/// platforms it runs is described once in <see cref="Domain.CheckCatalog"/>.
/// </summary>
public enum CheckType
{
    /// <summary>Average CPU usage in percent over the sample window.</summary>
    CpuUsage,
    /// <summary>Physical memory in use, in percent.</summary>
    MemoryUsage,
    /// <summary>Free disk space in percent, per drive or for every fixed drive.</summary>
    DiskFree,
    /// <summary>1 when the named service is running, 0 otherwise.</summary>
    ServiceRunning,
    /// <summary>Days since the last boot.</summary>
    Uptime,
    /// <summary>Average round-trip time of ICMP echo requests to a host in milliseconds; -1 when the host does not reply (0.2.0).</summary>
    Ping,
    /// <summary>Time to open a TCP connection in milliseconds; -1 when the port cannot be reached (0.2.0).</summary>
    TcpPort,
    /// <summary>Response time of an HTTP(S) URL in milliseconds, -1 when it fails; target "certificate": days until the TLS certificate expires (0.2.0).</summary>
    Http,
    /// <summary>Number of running processes with the name; 0 is a problem (0.2.0).</summary>
    ProcessRunning,
    /// <summary>1 when no restart is pending, 0 when the endpoint needs a restart (0.2.0).</summary>
    PendingReboot,
    /// <summary>A file or folder: exists (1/0), missing (1/0), size in MB, or hours since the last change (0.2.0).</summary>
    File,
    /// <summary>Days until a local certificate expires, one result per certificate (0.2.0).</summary>
    CertificateExpiry,
    /// <summary>Windows: number of matching events in an event log within a window (0.2.0).</summary>
    EventLog,
    /// <summary>Windows: 1 when antivirus or firewall protection is on, 0 otherwise (0.2.0).</summary>
    SecurityCenter,
    /// <summary>The exit code of a library script, read by the rules of the script (0.6.0); unlisted: 0 OK, 1 warning, any other code critical (0.2.0).</summary>
    Script,
    /// <summary>
    /// Days since the release of the oldest update the endpoint misses, as Action1 reports it; 0 when none counts (0.6.0).
    /// Evaluated by the workers from the patch state, never sent to the agent.
    /// </summary>
    MissingUpdates,
    /// <summary>
    /// GB the used space of a drive grew over a period, from the storage scans of the agent (0.6.0). Evaluated by the workers
    /// after every storage scan, never sent to the agent.
    /// </summary>
    FolderGrowth,
    /// <summary>
    /// Days since a scheduled deployment of the endpoint's patch policy last succeeded on it, or since the policy's automation
    /// first targeted it while none did (0.6.0). Evaluated by the workers from the deployments Action1 ran, never sent to the agent.
    /// </summary>
    ScheduledPatching,
    /// <summary>
    /// 1 when Action1 reports the endpoint, 0 when its agent is missing or an installation failed, with the reason (0.6.0).
    /// Evaluated by the workers with the automatic installation of the Action1 agent, never sent to the agent.
    /// </summary>
    Action1Agent,
    /// <summary>
    /// Linux: 0 healthy, 1 rebuilding, 2 degraded, per software RAID array (md) of /proc/mdstat (0.8.0); with * on Synology DSM not
    /// md0 and md1, which have a slot per bay.
    /// </summary>
    RaidState,
    /// <summary>
    /// Linux: 0 healthy, 1 warning (reallocated, pending or uncorrectable sectors, NVMe media errors), 2 failing, per disk from
    /// SMART read by smartctl (0.8.0). A disk in standby is not woken and keeps its last result.
    /// </summary>
    DiskHealth,
    /// <summary>Linux: the temperature of a disk in °C from SMART, per disk (0.8.0).</summary>
    DiskTemperature,
    /// <summary>
    /// Days until the version of the operating system no longer gets security updates, negative after it (0.9.0). Evaluated by the workers
    /// from the dates of the end-of-life report, never sent to the agent.
    /// </summary>
    EndOfLife,
    /// <summary>Hyper-V and Proxmox VE hosts: 0 running, 1 paused, 2 not running, for one virtual machine by name (0.9.0).</summary>
    VirtualMachine
}

/// <summary>Which endpoint class a check definition applies to.</summary>
public enum CheckAppliesTo
{
    All,
    Workstation,
    Server
}

/// <summary>
/// Which operating system a check of a monitoring template runs on (0.6.0), on top of the platforms of its type
/// (<see cref="Domain.CheckCatalog.IsSupported(CheckType, string?)"/>): a service check for sshd only on Linux, for example.
/// </summary>
public enum CheckOperatingSystem
{
    All,
    Windows,
    Linux
}

/// <summary>Evaluated state of one check on one endpoint.</summary>
public enum CheckStatus
{
    Ok,
    Warning,
    Critical,
    /// <summary>The check could not run (error reported by the agent) or has no result yet.</summary>
    Unknown
}

public enum AlertSeverity
{
    Warning,
    Critical
}

public enum AlertState
{
    Open,
    Acknowledged,
    Resolved
}

/// <summary>How the agent read a volume for a storage scan (0.6.0). Stored by name.</summary>
public enum StorageScanMethod
{
    /// <summary>The NTFS master file table, read from the raw volume.</summary>
    Mft,
    /// <summary>A walk through the folders.</summary>
    Walk
}

/// <summary>Why a storage scan was requested (0.6.0). Stored by name.</summary>
public enum StorageScanReason
{
    /// <summary>A technician clicked "Scan now".</summary>
    Technician,
    /// <summary>A Disk free check of the endpoint turned warning or critical.</summary>
    DiskFree
}

/// <summary>How a check run request ended without being delivered to the agent.</summary>
public enum CheckRunRequestOutcome
{
    /// <summary>The agent did not connect before the request expired.</summary>
    Expired,
    /// <summary>The check no longer applies to the endpoint.</summary>
    NotApplicable,
    /// <summary>The endpoint is no longer managed.</summary>
    NotManaged
}

public enum AlertKind
{
    Check,
    Offline,
    DuplicateIdentity,
    /// <summary>The watchdog is online but the agent is not: its service is stopped, or it runs without connecting (0.2.1).</summary>
    AgentStopped,
    /// <summary>The agent is online but its watchdog is not (0.2.1).</summary>
    WatchdogStopped,
    /// <summary>
    /// The patch state of the endpoint cannot be trusted (0.4.0): the patch management product has not seen it for too
    /// long, or it no longer patches the endpoint at all.
    /// </summary>
    PatchState,

    /// <summary>A run of a task failed on the endpoint (0.6.0); the target is the task id. Resolved by its next successful run.</summary>
    Task
}

/// <summary>The Fleeto services on an endpoint (0.2.1). Also the role of an agent certificate. Stored by name.</summary>
public enum AgentComponent
{
    Agent,
    Watchdog
}

/// <summary>
/// When the endpoints of a site get a new agent release, counted from the moment the instance installed it (decided 2026-09-15). An
/// admin can pause a release or release it to every ring at once.
/// </summary>
public enum UpdateRing
{
    /// <summary>At once.</summary>
    Preview,
    /// <summary>7 days after the instance installed the release.</summary>
    Standard,
    /// <summary>14 days after the instance installed the release.</summary>
    Delayed
}

/// <summary>State of a Fleeto service on an endpoint, as reported by the other service (0.2.1).</summary>
public enum ComponentServiceState
{
    Unknown,
    Running,
    Stopped,
    Starting,
    Stopping,
    Disabled,
    NotInstalled
}

/// <summary>Progress of installing a component, as reported by the service that installs it (0.2.1).</summary>
public enum ComponentUpdateState
{
    Downloading,
    Installing,
    Installed,
    Failed,
    RolledBack
}

/// <summary>Why the service that installs a component holds back an offered newer release (0.2.2).</summary>
public enum ComponentUpdateWait
{
    /// <summary>The update ring of the endpoint has not reached the release, or the release is paused.</summary>
    UpdateRing,
    /// <summary>The next attempt after a failed or postponed one.</summary>
    NextAttempt,
    /// <summary>The random delay that spreads downloads over endpoints.</summary>
    RandomDelay,
    /// <summary>The agent updates the watchdog only once it runs the release itself.</summary>
    InstallerUpdate,
    /// <summary>The version was rolled back on the endpoint before and is not tried again.</summary>
    RolledBack
}

/// <summary>How a link between a client or site and a policy, patch policy or monitoring template came to exist.</summary>
public enum LinkSource
{
    /// <summary>Linked by a technician on the client or site.</summary>
    Manual,
    /// <summary>Maintained by the client template the client follows.</summary>
    ClientTemplate
}

public enum SigningRequestKind
{
    /// <summary>Enrollment: certificate signing request plus enrollment token. Creates the endpoint.</summary>
    AgentEnrollment,
    /// <summary>Certificate renewal over an existing mTLS connection.</summary>
    AgentRenewal,
    /// <summary>Short-lived server certificate for the gateway.</summary>
    GatewayCertificate,
    /// <summary>Signed agent configuration (tier, policy, checks) for one endpoint.</summary>
    AgentConfig,
    /// <summary>Renewal of an expired, never revoked agent certificate within the recovery grace period (0.2.0).</summary>
    AgentRecovery,
    /// <summary>A job for one endpoint (0.2.0). SubjectId is the job id; only web may request it.</summary>
    Job,
    /// <summary>
    /// Certificate for the watchdog of an endpoint (0.2.1), requested by the gateway for a live agent session. SubjectId is the endpoint
    /// id, the payload the CSR of the watchdog key.
    /// </summary>
    WatchdogCertificate,
    /// <summary>
    /// A single-use token for one participant of a remote session (0.3.0). SubjectId is the participant id; only web may request it.
    /// </summary>
    RemoteSessionToken,
    /// <summary>
    /// The uninstall command of a deleted endpoint (0.6.0). SubjectId is the AgentUninstall id, the payload the endpoint id and the
    /// user who deleted it; only web may request it, in the transaction that deletes the endpoint.
    /// </summary>
    AgentUninstall
}

public enum SigningRequestState
{
    Pending,
    Completed,
    Refused,
    Failed
}

public enum EndpointEventKind
{
    Connected,
    Disconnected,
    DuplicateIdentity
}

public enum ConfigChangeScope
{
    /// <summary>Every endpoint of the instance.</summary>
    Instance,
    Client,
    Site,
    Endpoint,
    Policy,
    MonitoringTemplate,
    /// <summary>Every managed endpoint with a script check that uses the script (0.2.0).</summary>
    Script
}

public enum NotificationChannelType
{
    Email,
    /// <summary>An HTTPS POST per notification (0.2.0).</summary>
    Webhook
}

/// <summary>The body of a webhook request.</summary>
public enum WebhookFormat
{
    /// <summary>Fleeto's own JSON, signed with the channel's signing secret.</summary>
    Generic,
    /// <summary>A Slack incoming webhook message.</summary>
    Slack,
    /// <summary>An adaptive card for a Microsoft Teams workflow ("When a Teams webhook request is received").</summary>
    Teams
}

public enum BackupKind
{
    Nightly,
    Manual,
    PreUpdate
}

public enum BackupRunStatus
{
    Running,
    Succeeded,
    Failed
}

public enum AuditActorType
{
    User,
    ApiKey,
    System,
    Agent
}

/// <summary>The parts of the VPS and the instance that instance health watches (0.6.0). Stored by name.</summary>
public enum HealthComponent
{
    Disk,
    Memory,
    Cpu,
    Database,
    Workers,
    Backups,
    Notifications,

    /// <summary>A critical finding of the performance monitor (0.7.0 step 3).</summary>
    Performance,

    /// <summary>A source of security advisories that could not be fetched for 48 hours (0.8.0).</summary>
    Advisories,

    /// <summary>A vulnerability feed that could not be fetched for 48 hours (0.8.0).</summary>
    Vulnerabilities,

    /// <summary>The gateway stopped or restarted, or many endpoints disconnected at once (0.9.0, a central outage).</summary>
    Gateway,

    /// <summary>The status host of the public status pages cannot be reached, refuses the pages or needs an update (0.9.0).</summary>
    StatusHost
}

/// <summary>Why many endpoints lost their connection at once (0.9.0, ARCHITECTURE.md §4, Online state and last seen). Stored by name.</summary>
public enum GatewayOutageCause
{
    /// <summary>The gateway stopped reporting its heartbeat: crashed, hung or stopped.</summary>
    GatewayStopped,

    /// <summary>The gateway started again; its previous run ended at the start of the outage.</summary>
    GatewayRestarted,

    /// <summary>Many endpoints of several clients disconnected within a minute while the gateway kept running.</summary>
    MassDisconnect
}
