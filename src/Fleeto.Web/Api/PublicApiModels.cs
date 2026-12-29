using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Fleeto.Web.Api;

// The response contract of the public API (/api/v1), documented in MD-Files/API.md. These types are separate from the entities and the
// UI records on purpose: a rename inside Fleeto must never change a field name or value that integrations depend on. Field names are
// camelCase (the ASP.NET Core web defaults, as in the webhook payload); values of enumerations are snake_case strings.

[JsonConverter(typeof(JsonStringEnumConverter<ApiEndpointClass>))]
public enum ApiEndpointClass
{
    [JsonStringEnumMemberName("workstation")] Workstation,
    [JsonStringEnumMemberName("server")] Server
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiEndpointTier>))]
public enum ApiEndpointTier
{
    [JsonStringEnumMemberName("agent_only")] AgentOnly,
    [JsonStringEnumMemberName("managed")] Managed
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiEndpointSource>))]
public enum ApiEndpointSource
{
    [JsonStringEnumMemberName("agent")] Agent,
    [JsonStringEnumMemberName("integration")] Integration
}

/// <summary>Whether an endpoint has a graphical desktop that remote control can show (0.6.0).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiDesktop>))]
public enum ApiDesktop
{
    [JsonStringEnumMemberName("graphical")] Graphical,
    [JsonStringEnumMemberName("none")] None
}

/// <summary>The palette color of a tag on a client (0.6.0).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiTagColor>))]
public enum ApiTagColor
{
    [JsonStringEnumMemberName("red")] Red,
    [JsonStringEnumMemberName("orange")] Orange,
    [JsonStringEnumMemberName("amber")] Amber,
    [JsonStringEnumMemberName("lime")] Lime,
    [JsonStringEnumMemberName("green")] Green,
    [JsonStringEnumMemberName("teal")] Teal,
    [JsonStringEnumMemberName("cyan")] Cyan,
    [JsonStringEnumMemberName("blue")] Blue,
    [JsonStringEnumMemberName("pink")] Pink,
    [JsonStringEnumMemberName("brown")] Brown,
    [JsonStringEnumMemberName("gray")] Gray
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiMaintenanceSource>))]
public enum ApiMaintenanceSource
{
    [JsonStringEnumMemberName("endpoint")] Endpoint,
    [JsonStringEnumMemberName("site")] Site,
    [JsonStringEnumMemberName("client")] Client,
    [JsonStringEnumMemberName("policy_window")] PolicyWindow
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiAlertKind>))]
public enum ApiAlertKind
{
    [JsonStringEnumMemberName("check")] Check,
    [JsonStringEnumMemberName("offline")] Offline,
    [JsonStringEnumMemberName("duplicate_identity")] DuplicateIdentity,
    [JsonStringEnumMemberName("agent_stopped")] AgentStopped,
    [JsonStringEnumMemberName("watchdog_stopped")] WatchdogStopped,
    [JsonStringEnumMemberName("patch_state")] PatchState,
    [JsonStringEnumMemberName("task")] Task
}

/// <summary>How severe the vendor of an update calls it (0.4.0).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiPatchSeverity>))]
public enum ApiPatchSeverity
{
    [JsonStringEnumMemberName("unspecified")] Unspecified,
    [JsonStringEnumMemberName("low")] Low,
    [JsonStringEnumMemberName("moderate")] Moderate,
    [JsonStringEnumMemberName("important")] Important,
    [JsonStringEnumMemberName("critical")] Critical
}

/// <summary>Whether patch management still patches the endpoint (0.4.0).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiPatchCoverage>))]
public enum ApiPatchCoverage
{
    [JsonStringEnumMemberName("active")] Active,
    [JsonStringEnumMemberName("inactive")] Inactive
}

/// <summary>Who reported a patch state or carried out a deployment (0.9.0): Action1, or the Fleeto agent.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiPatchEngine>))]
public enum ApiPatchEngine
{
    [JsonStringEnumMemberName("action1")] Action1,
    [JsonStringEnumMemberName("fleeto")] Fleeto
}

/// <summary>What a deployment installs (0.4.0).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiDeploymentScope>))]
public enum ApiDeploymentScope
{
    [JsonStringEnumMemberName("all_missing")] AllMissing,
    [JsonStringEnumMemberName("specified")] Specified,
    [JsonStringEnumMemberName("patch_policy")] PatchPolicy
}

/// <summary>Where a deployment stands (0.4.0).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiDeploymentState>))]
public enum ApiDeploymentState
{
    [JsonStringEnumMemberName("requested")] Requested,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("abandoned")] Abandoned
}

/// <summary>What patch management reports for one endpoint of a deployment (0.4.0).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiDeploymentTargetState>))]
public enum ApiDeploymentTargetState
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("succeeded")] Succeeded,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("unknown")] Unknown
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiAlertSeverity>))]
public enum ApiAlertSeverity
{
    [JsonStringEnumMemberName("warning")] Warning,
    [JsonStringEnumMemberName("critical")] Critical
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiAlertState>))]
public enum ApiAlertState
{
    [JsonStringEnumMemberName("open")] Open,
    [JsonStringEnumMemberName("acknowledged")] Acknowledged,
    [JsonStringEnumMemberName("resolved")] Resolved
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiCheckStatus>))]
public enum ApiCheckStatus
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("warning")] Warning,
    [JsonStringEnumMemberName("critical")] Critical,
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("not_run_yet")] NotRunYet,
    [JsonStringEnumMemberName("rerun_requested")] RerunRequested,
    [JsonStringEnumMemberName("disabled")] Disabled
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiCheckSource>))]
public enum ApiCheckSource
{
    [JsonStringEnumMemberName("site_template")] SiteTemplate,
    [JsonStringEnumMemberName("endpoint_template")] EndpointTemplate,
    [JsonStringEnumMemberName("endpoint")] Endpoint,
    [JsonStringEnumMemberName("client_template")] ClientTemplate
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiJobState>))]
public enum ApiJobState
{
    [JsonStringEnumMemberName("pending_signature")] PendingSignature,
    [JsonStringEnumMemberName("queued")] Queued,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("succeeded")] Succeeded,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("expired")] Expired,
    [JsonStringEnumMemberName("refused")] Refused,
    [JsonStringEnumMemberName("lost")] Lost,
    [JsonStringEnumMemberName("cancelled")] Cancelled
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiJobResult>))]
public enum ApiJobResult
{
    [JsonStringEnumMemberName("exited")] Exited,
    [JsonStringEnumMemberName("timed_out")] TimedOut,
    [JsonStringEnumMemberName("refused")] Refused,
    [JsonStringEnumMemberName("failed_to_start")] FailedToStart,
    [JsonStringEnumMemberName("interrupted")] Interrupted
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiExitStatus>))]
public enum ApiExitStatus
{
    [JsonStringEnumMemberName("success")] Success,
    [JsonStringEnumMemberName("info")] Info,
    [JsonStringEnumMemberName("warning")] Warning,
    [JsonStringEnumMemberName("error")] Error
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiJobRunAs>))]
public enum ApiJobRunAs
{
    [JsonStringEnumMemberName("service")] Service,
    [JsonStringEnumMemberName("logged_on_user")] LoggedOnUser
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiJobOutputState>))]
public enum ApiJobOutputState
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("receiving")] Receiving,
    [JsonStringEnumMemberName("complete")] Complete,
    [JsonStringEnumMemberName("incomplete")] Incomplete
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiScriptLanguage>))]
public enum ApiScriptLanguage
{
    [JsonStringEnumMemberName("powershell")] PowerShell,
    [JsonStringEnumMemberName("batch")] Batch,
    [JsonStringEnumMemberName("sh")] Shell,
    [JsonStringEnumMemberName("bash")] Bash
}

/// <summary>One page of a list. Pass <see cref="NextCursor"/> as <c>cursor</c> to get the next page; null means this is the last page.</summary>
public sealed record ApiPage<T>(IReadOnlyList<T> Items, string? NextCursor);

[Description("A maintenance of a client or site that is active now.")]
public sealed record ApiMaintenance(DateTime StartedAt, DateTime? EndsAt, string? StartedBy, string? Reason);

[Description("The maintenance that applies to an endpoint now, and where it comes from.")]
public sealed record ApiEndpointMaintenance(ApiMaintenanceSource Source, DateTime StartedAt, DateTime? EndsAt, string? StartedBy, string? Reason,
    string? PolicyName);

[Description("A tag on a client, with its palette color.")]
public sealed record ApiTag(string Name, ApiTagColor Color);

public sealed record ApiClient(Guid Id, string Code, string Name, IReadOnlyList<ApiTag> Tags, int SiteCount, int EndpointCount, ApiMaintenance? Maintenance,
    DateTime CreatedAt, DateTime UpdatedAt);

public sealed record ApiSite(Guid Id, Guid ClientId, string Name, string? Description, int EndpointCount, ApiMaintenance? Maintenance, DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record ApiOperatingSystem(string Platform, string Name, string Version);

public sealed record ApiEndpoint(
    Guid Id,
    Guid ClientId,
    Guid SiteId,
    string Hostname,
    ApiEndpointClass Class,
    ApiEndpointClass DetectedClass,
    bool ClassOverridden,
    ApiEndpointTier Tier,
    ApiEndpointTier EffectiveTier,
    ApiEndpointSource Source,
    bool Online,
    DateTime? LastSeenAt,
    ApiOperatingSystem Os,
    string Architecture,
    string AgentVersion,
    DateTime EnrolledAt,
    string? PublicIpAddress,
    DateTime? PublicIpSeenAt,
    int OpenAlertCount,
    int HeldAlertCount,
    ApiEndpointMaintenance? Maintenance,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? Description);

public sealed record ApiCpu(string Model, int Cores, int LogicalProcessors);

public sealed record ApiDisk(string Mount, string Filesystem, long TotalBytes, long FreeBytes);

public sealed record ApiNetworkInterface(string Name, string MacAddress, IReadOnlyList<string> IpAddresses);

public sealed record ApiSoftware(string Name, string Version, string Publisher, string InstallDate);

public sealed record ApiService(string Name, string DisplayName, string StartType, string State);

/// <summary>One update an endpoint is missing, as patch management reports it (0.4.0; installed version, release date, type,
/// approval and CVEs 0.6.0).</summary>
public sealed record ApiMissingUpdate(string Id, string Name, string Vendor, string Version, string InstalledVersion, DateOnly? ReleaseDate,
    string KbNumber, string UpdateType, string ApprovalStatus, ApiPatchSeverity Severity, IReadOnlyList<string> Cves, string Advisory,
    string Origin, bool Held, bool Removal, DateTime? FirstSeenAt, long? SizeBytes, bool Downloaded, bool IsFeatureUpdate);

/// <summary>The patch state of one endpoint (0.4.0), as patch management last reported it; whether it is current after 0.9.1.</summary>
public sealed record ApiPatchState(Guid EndpointId, ApiPatchCoverage Coverage, bool Compliant, int MissingCritical, int MissingOther,
    bool RebootRequired, DateTime? ProductLastSeenAt, string ProductAgentVersion, DateTime UpdatedAt, DateTime? DetailUpdatedAt,
    IReadOnlyList<ApiMissingUpdate> Missing, ApiPatchEngine Engine, string? ScanTool, string? ScanProblem, string? ScanSource,
    string? ScanSourceServer, bool Current, string? NotCurrentReason);

/// <summary>What one endpoint of a deployment did, as patch management reports it (0.4.0).</summary>
public sealed record ApiDeploymentTarget(Guid EndpointId, string Hostname, ApiDeploymentTargetState State, string? Message, Guid? JobId,
    ApiTargetRestart? Restart);

/// <summary>What became of the restart of an endpoint of a deployment by Fleeto (0.9.0).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiTargetRestart>))]
public enum ApiTargetRestart
{
    [JsonStringEnumMemberName("not_required")] NotRequired,
    [JsonStringEnumMemberName("required")] Required,
    [JsonStringEnumMemberName("restarted")] Restarted,

    /// <summary>The user at the endpoint postponed the restart (0.9.0, PATCHING.md section 17); the installation waits for it.</summary>
    [JsonStringEnumMemberName("postponed")] Postponed
}

/// <summary>
/// One deployment of updates started from Fleeto (0.4.0), or a scheduled run of a patch policy (0.6.0). It covers one
/// client, so a run over several clients appears as one deployment per client with the same <c>batchId</c>.
/// </summary>
/// <param name="PatchPolicyId">The patch policy whose schedule ran it, for scope <c>patch_policy</c> (0.6.0); null otherwise.</param>
public sealed record ApiDeployment(Guid Id, Guid BatchId, Guid ClientId, ApiDeploymentScope Scope, bool AutoReboot,
    ApiDeploymentState State, string? StatusMessage, string RequestedByName, DateTime RequestedAt, DateTime? CompletedAt,
    IReadOnlyList<string> Updates, IReadOnlyList<ApiDeploymentTarget> Targets, Guid? PatchPolicyId, ApiPatchEngine Engine, bool SecurityOnly);

public sealed record ApiInventory(Guid EndpointId, DateTime ReceivedAt, string Manufacturer, string Model, string SerialNumber, ApiCpu Cpu,
    long MemoryTotalBytes, DateTime? BootTime, string Domain, string LoggedOnUser, IReadOnlyList<ApiDisk> Disks,
    IReadOnlyList<ApiNetworkInterface> NetworkInterfaces, IReadOnlyList<ApiSoftware> Software, IReadOnlyList<ApiService> Services,
    string Action1AgentId, ApiDesktop? Desktop);

public sealed record ApiCheck(
    Guid CheckId,
    string Name,
    string Type,
    string Target,
    ApiCheckStatus Status,
    double? Value,
    string Detail,
    string Error,
    DateTime? LastResultAt,
    int IntervalSeconds,
    ApiCheckSource Source,
    string? MonitoringTemplateName,
    bool Adjusted,
    Guid? OpenAlertId,
    IReadOnlyDictionary<string, string> Parameters);

public sealed record ApiEndpointChecks(Guid EndpointId, bool ConfigurationPending, IReadOnlyList<ApiCheck> Items);

public sealed record ApiAlert(
    Guid Id,
    Guid ClientId,
    Guid EndpointId,
    ApiAlertKind Kind,
    Guid? CheckId,
    string Target,
    ApiAlertSeverity Severity,
    ApiAlertState State,
    bool OnHold,
    DateTime? HeldUntil,
    string Title,
    string Detail,
    DateTime OpenedAt,
    DateTime UpdatedAt,
    DateTime? AcknowledgedAt,
    DateTime? ResolvedAt,
    string? ResolvedReason);

public sealed record ApiJobScript(Guid? Id, Guid? VersionId, string Name, int VersionNumber, ApiScriptLanguage Language, string Sha256);

public sealed record ApiJobOutputSummary(ApiJobOutputState State, bool Truncated, long Bytes);

public sealed record ApiJob(
    Guid Id,
    Guid BatchId,
    Guid ClientId,
    Guid EndpointId,
    string Type,
    ApiJobScript Script,
    ApiJobRunAs RunAs,
    string? RunAsAccount,
    string? RunAsChosenAccount,
    ApiJobState State,
    ApiJobResult? Result,
    int? ExitCode,
    ApiExitStatus? ExitStatus,
    string? Problem,
    string InitiatedBy,
    DateTime CreatedAt,
    DateTime ValidUntil,
    DateTime? DeliveredAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    ApiJobOutputSummary Output);

public sealed record ApiJobOutput(Guid JobId, ApiJobOutputState State, string Stdout, long StdoutBytes, string Stderr, long StderrBytes, bool Shortened,
    bool Truncated);

public sealed record ApiNote(Guid Id, Guid EndpointId, string AuthorName, string Body, DateTime CreatedAt, DateTime? EditedAt);

// Task results (0.9.0): one item per endpoint per run of a task.

/// <summary>Why a run of a task started.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiTaskTrigger>))]
public enum ApiTaskTrigger
{
    [JsonStringEnumMemberName("schedule")] Schedule,
    [JsonStringEnumMemberName("check_alert")] CheckAlert,
    [JsonStringEnumMemberName("managed")] Managed,
    [JsonStringEnumMemberName("manual")] Manual
}

/// <summary>Where a run of a task stands on one endpoint, or how it ended there.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiTaskResultStatus>))]
public enum ApiTaskResultStatus
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("succeeded")] Succeeded,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
    [JsonStringEnumMemberName("skipped")] Skipped
}

[JsonConverter(typeof(JsonStringEnumConverter<ApiTaskStepKind>))]
public enum ApiTaskStepKind
{
    [JsonStringEnumMemberName("script")] Script,
    [JsonStringEnumMemberName("restart")] Restart
}

public sealed record ApiTaskStepResult(
    int Position,
    string Name,
    ApiTaskStepKind Kind,
    Guid JobId,
    ApiJobState State,
    ApiJobResult? Result,
    int? ExitCode,
    ApiExitStatus? ExitStatus,
    bool Passed,
    string? Problem,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    long OutputBytes,
    int Attempt,
    IReadOnlyList<Guid> EarlierJobIds);

public sealed record ApiTaskResult(
    Guid RunId,
    Guid TaskId,
    string TaskName,
    Guid ClientId,
    Guid SiteId,
    Guid EndpointId,
    string Hostname,
    ApiTaskTrigger Trigger,
    string InitiatedBy,
    string? CheckName,
    DateTime RunCreatedAt,
    DateTime DueAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    ApiTaskResultStatus Status,
    bool HasWarnings,
    string? Reason,
    bool Retrying,
    int StepCount,
    IReadOnlyList<ApiTaskStepResult> Steps);
