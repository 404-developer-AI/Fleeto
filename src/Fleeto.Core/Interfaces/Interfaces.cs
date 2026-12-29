using Fleeto.Core.Entities;

namespace Fleeto.Core.Interfaces;

/// <summary>
/// The clients, sites and endpoints the current caller may see. Every client-owned query is filtered on it by the
/// DbContext. System context (background services, the signer) sees every client.
/// <para>
/// From 0.6.0 a user sees what the groups it is a member of give it, which can be part of a client: some of its sites, or
/// some of its endpoints. A client is then <i>partial</i>: it is in <see cref="ClientIds"/> but not in
/// <see cref="FullClientIds"/>, and only the sites in <see cref="SiteIds"/> and the endpoints in <see cref="EndpointIds"/>
/// of it are visible. A scope that never sees part of a client (system, API keys) leaves the last three at their default.
/// </para>
/// </summary>
public interface IClientScope
{
    /// <summary>True for system context, admins and users that see every client without exception.</summary>
    bool AllClients { get; }

    /// <summary>Clients the caller sees, wholly or in part, when <see cref="AllClients"/> is false. Empty means nothing is visible.</summary>
    IReadOnlyCollection<Guid> ClientIds { get; }

    /// <summary>Clients the caller sees with every site and endpoint, the ones created later included.</summary>
    IReadOnlyCollection<Guid> FullClientIds => ClientIds;

    /// <summary>Sites of partial clients the caller sees with every endpoint, the ones enrolled later included.</summary>
    IReadOnlyCollection<Guid> FullSiteIds => [];

    /// <summary>Sites of partial clients the caller sees, wholly or in part (<see cref="FullSiteIds"/> included).</summary>
    IReadOnlyCollection<Guid> SiteIds => [];

    /// <summary>Endpoints of partial clients the caller sees, those of <see cref="FullSiteIds"/> included.</summary>
    IReadOnlyCollection<Guid> EndpointIds => [];

    /// <summary>A client created later is visible to the caller: it sees every client, or is in a group for all clients.</summary>
    bool IncludesNewClients => AllClients;
}

/// <summary>
/// Encrypts secrets at rest with envelope encryption: a data key per purpose, wrapped by the root key.
/// The associated data binds a ciphertext to where it is stored, so it cannot be moved to another row.
/// </summary>
public interface ISecretProtector
{
    string Protect(string purpose, string plaintext, string associatedData);
    string Unprotect(string purpose, string ciphertext, string associatedData);
    byte[] Protect(string purpose, ReadOnlySpan<byte> plaintext, string associatedData);
    byte[] Unprotect(string purpose, ReadOnlySpan<byte> ciphertext, string associatedData);
}

/// <summary>Cross-process notifications (PostgreSQL LISTEN/NOTIFY). Never the only copy of any data.</summary>
public interface INotificationBus
{
    /// <summary>Publishes a small payload (at most 8000 bytes) on a channel.</summary>
    Task PublishAsync(string channel, string payload, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes to a channel. The handler also receives an empty payload with
    /// <see cref="NotificationBusEvents.Resync"/> after a reconnect, so subscribers can catch up from the
    /// database for anything they may have missed.
    /// </summary>
    IDisposable Subscribe(string channel, Func<string, CancellationToken, Task> handler);
}

public static class NotificationBusEvents
{
    /// <summary>Payload delivered to every subscriber after the listener reconnects.</summary>
    public const string Resync = "__resync__";
}

/// <summary>Channel names. Payloads are ids or tiny JSON objects, never data that exists nowhere else.</summary>
public static class NotificationChannels
{
    /// <summary>Payload: SigningRequest id. Raised by a database trigger on insert.</summary>
    public const string SigningRequests = "fleeto_signing_requests";

    /// <summary>Payload: SigningRequest id. Raised by a database trigger when a request completes.</summary>
    public const string SigningResults = "fleeto_signing_results";

    /// <summary>Payload: endpoint id. New check results were stored for this endpoint.</summary>
    public const string CheckResults = "fleeto_check_results";

    /// <summary>Payload: endpoint id. Online state, inventory or tier changed.</summary>
    public const string EndpointStatus = "fleeto_endpoint_status";

    /// <summary>Payload: endpoint id. A newer signed configuration is available.</summary>
    public const string EndpointConfig = "fleeto_endpoint_config";

    /// <summary>Payload: endpoint id. Certificates of this endpoint were revoked or the endpoint was deleted.</summary>
    public const string Revocations = "fleeto_revocations";

    /// <summary>Payload: alert id. An alert opened, changed or resolved.</summary>
    public const string Alerts = "fleeto_alerts";

    /// <summary>Payload: ConfigChangeEvent id. Raised by a database trigger on insert.</summary>
    public const string ConfigChanges = "fleeto_config_changes";

    /// <summary>Payload: EndpointEvent id. Raised by a database trigger on insert.</summary>
    public const string EndpointEvents = "fleeto_endpoint_events";

    /// <summary>Payload: OutboxEmail id. Raised by a database trigger on insert.</summary>
    public const string OutboxEmails = "fleeto_outbox_emails";

    /// <summary>Payload: endpoint id. A job of this endpoint was signed, cancelled or changed state (0.2.0).</summary>
    public const string Jobs = "fleeto_jobs";

    /// <summary>Payload: OutboxWebhook id. Raised by a database trigger on insert.</summary>
    public const string OutboxWebhooks = "fleeto_outbox_webhooks";

    /// <summary>
    /// Payload: CheckRunRequest id. Raised by a database trigger on insert (workers apply a reset) and when a reset was
    /// applied (the gateway delivers the request).
    /// </summary>
    public const string CheckRunRequests = "fleeto_check_run_requests";

    /// <summary>Payload: StorageScanRequest id. Raised by a database trigger on insert; the gateway delivers the request (0.6.0).</summary>
    public const string StorageScanRequests = "fleeto_storage_scan_requests";

    /// <summary>
    /// Payload: endpoint id. A user asked for a fresh inventory (Endpoints.InventoryRequestedAt); the gateway asks the live agent
    /// for it (0.6.0).
    /// </summary>
    public const string InventoryRequests = "fleeto_inventory_requests";

    /// <summary>Payload: empty. A setting that instance health reads changed (the backups, 0.6.0); the workers measure again.</summary>
    public const string InstanceHealth = "fleeto_instance_health";

    /// <summary>Payload: empty. The settings of the performance monitor changed (0.7.0); every component reads them again.</summary>
    public const string Performance = "fleeto_performance";

    /// <summary>Payload: PerfProbe id. An admin asked for an edge check or a benchmark (0.7.0 step 3); the workers run it.</summary>
    public const string PerformanceProbes = "fleeto_performance_probes";

    /// <summary>
    /// Payload: user id. What a user may reach changed (0.6.0): its groups, the rules of one of them, or its role. Web closes
    /// the open pages of that user; the gateway ends the remote session connections web marked as revoked.
    /// </summary>
    public const string UserAccess = "fleeto_user_access";

    /// <summary>
    /// Payload: RemoteSessionParticipant id. A user ended its own connection in Fleeto and web marked it as revoked (0.9.1); the gateway ends
    /// it. The rights of the user did not change, so no page reloads.
    /// </summary>
    public const string RemoteParticipantEnded = "fleeto_remote_participant_ended";

    /// <summary>Payload: endpoint id. The gateway stored a storage scan of the endpoint; the workers evaluate folder growth (0.6.0).</summary>
    public const string StorageScans = "fleeto_storage_scans";

    /// <summary>Payload: PatchScanRequest id. Raised by a database trigger on insert; the gateway delivers the request (0.9.0).</summary>
    public const string PatchScanRequests = "fleeto_patch_scan_requests";

    /// <summary>Payload: endpoint id. The gateway stored a patch scan of the endpoint; the workers turn it into patch state (0.9.0).</summary>
    public const string PatchScans = "fleeto_patch_scans";

    /// <summary>Payload: agent release version. A release was paused, resumed or released to all rings (0.2.1).</summary>
    public const string AgentReleases = "fleeto_agent_releases";

    /// <summary>
    /// Payload: endpoint id. A user rolled the current agent release out again to the endpoint (0.9.0); the gateway reads the retries and
    /// offers the release with the retry id.
    /// </summary>
    public const string AgentUpdateRetries = "fleeto_agent_update_retries";

    /// <summary>
    /// Payload: the integration type. An admin asked for a connection test, or changed the credentials (0.4.0). Only the
    /// workers can reach an external product, so they do the call and write the result back.
    /// </summary>
    public const string Integrations = "fleeto_integrations";

    /// <summary>
    /// Payload: PatchDeployment id. A technician started a deployment, or the workers changed one (0.4.0 step 3). Web
    /// writes the request and follows the row; only the workers can reach the patch management product.
    /// </summary>
    public const string PatchDeployments = "fleeto_patch_deployments";

    /// <summary>
    /// Payload: PatchRequest id. Raised by a database trigger on insert, when a technician asks to read an endpoint from
    /// the patch management product again or to remove its agent (0.6.0), and by the workers when they finished it.
    /// </summary>
    public const string PatchRequests = "fleeto_patch_requests";

    /// <summary>
    /// Payload: SignInExchange id. Somebody is signing in with Microsoft Entra ID (0.5.0) and web wrote the authorization
    /// code; the workers exchange it, because only they can reach Microsoft. Raised again when the outcome is written, so
    /// the sign-in does not wait for its next poll.
    /// </summary>
    public const string SignIns = "fleeto_sign_ins";

    /// <summary>
    /// Payload: MicrosoftRequest id. An admin tested an app registration or searched the users of the tenant (0.5.0); only
    /// the workers can reach Microsoft, so they answer and web reads the answer from the row.
    /// </summary>
    public const string MicrosoftRequests = "fleeto_microsoft_requests";

    /// <summary>
    /// Payload: AutomationTask id. A user changed a task or started it by hand, or the workers started a run of it (0.6.0); the
    /// workers look at its schedule again and the task page reloads its runs.
    /// </summary>
    public const string Tasks = "fleeto_tasks";

    /// <summary>
    /// Payload: empty. A blocked or allowed address was added, changed or removed (0.7.0, security monitor). Raised by a database
    /// trigger, so no writer can forget it; web and the gateway load the list again.
    /// </summary>
    public const string IpBlocks = "fleeto_ip_blocks";

    /// <summary>Payload: the key of a blocklist. An admin asked for a refresh (0.7.0); raised by a database trigger, the workers fetch it.</summary>
    public const string IpFeeds = "fleeto_ip_feeds";

    /// <summary>
    /// Payload: the key of a vulnerability feed. An admin asked for a refresh (0.8.0); raised by a database trigger, the workers fetch
    /// it.
    /// </summary>
    public const string VulnerabilityFeeds = "fleeto_vulnerability_feeds";

    /// <summary>Payload: the id of an end-of-life refresh request (0.8.0); raised by a database trigger, the workers run the report.</summary>
    public const string EndOfLife = "fleeto_end_of_life";
}

/// <summary>Writes audit entries. The table is append-only; there is no update or delete.</summary>
public interface IAuditLog
{
    Task WriteAsync(AuditRecord record, CancellationToken cancellationToken = default);
}

/// <summary>One audit record. <paramref name="Details"/> is serialized to JSON; never put secrets in it.</summary>
public sealed record AuditRecord(
    string Action,
    string TargetType,
    string TargetId,
    Guid? ClientId,
    AuditActorType ActorType,
    string ActorId,
    string ActorName,
    object? Details = null,
    string? IpAddress = null);

/// <summary>Well-known audit action names.</summary>
public static class AuditActions
{
    public const string LoginSucceeded = "user.login";
    public const string LoginFailed = "user.login_failed";

    /// <summary>A failed sign-in locked the account (0.7.0): written once, for the attempt that locked it.</summary>
    public const string LockedOut = "user.locked_out";
    public const string Logout = "user.logout";
    public const string TwoFactorEnabled = "user.2fa_enabled";
    public const string TwoFactorReset = "user.2fa_reset";

    /// <summary>A code for a linked user to set up its first authenticator (after 0.9.1). The code itself is never in the entry.</summary>
    public const string AuthenticatorSetupCodeCreated = "user.2fa_setup_code_created";
    public const string UserCreated = "user.created";
    public const string UserUpdated = "user.updated";
    public const string UserDeleted = "user.deleted";
    public const string RolesChanged = "user.roles_changed";
    public const string PasswordChanged = "user.password_changed";
    public const string FirstAdminCreated = "instance.first_admin_created";

    /// <summary>Groups of users (0.6.0): created, changed (name, rules or members) and deleted.</summary>
    public const string UserGroupCreated = "user_group.created";
    public const string UserGroupUpdated = "user_group.updated";
    public const string UserGroupDeleted = "user_group.deleted";

    /// <summary>Roles (0.6.0): a custom role created, changed (name, description or permissions) and deleted.</summary>
    public const string RoleCreated = "role.created";
    public const string RoleUpdated = "role.updated";
    public const string RoleDeleted = "role.deleted";

    /// <summary>The key that signs the messages to the status host was created (0.9.0).</summary>
    public const string StatusKeyCreated = "status_key.created";
    public const string StatusKeyRenewalAsked = "status_key.renewal_asked";
    public const string StatusKeyRetired = "status_key.retired";

    // Public status pages (0.9.0). An address renewal never says the address: it is the only secret of the page of a client.
    public const string StatusPageCreated = "status_page.created";
    public const string StatusPageUpdated = "status_page.updated";
    public const string StatusPagePublished = "status_page.published";
    public const string StatusPageUnpublished = "status_page.unpublished";
    public const string StatusPageAddressRenewed = "status_page.address_renewed";
    public const string StatusPageDeleted = "status_page.deleted";
    public const string StatusComponentAdded = "status_component.added";
    public const string StatusComponentUpdated = "status_component.updated";
    public const string StatusComponentRemoved = "status_component.removed";
    public const string StatusPageLayoutChanged = "status_page.layout_changed";
    public const string StatusMaintenancePlanned = "status_maintenance.planned";
    public const string StatusMaintenanceChanged = "status_maintenance.changed";
    public const string StatusMaintenanceCancelled = "status_maintenance.cancelled";
    public const string StatusIncidentWritten = "status_incident.written";
    public const string StatusIncidentEnded = "status_incident.ended";
    public const string StatusTextAdded = "status_incident.text_added";
    public const string StatusIncidentCorrected = "status_incident.corrected";
    public const string StatusCorrectionUndone = "status_incident.correction_undone";
    public const string StatusHostChanged = "status_host.changed";
    public const string StatusLookChanged = "status_pages.look_changed";

    /// <summary>The groups of one user were set from Settings, Users (0.6.0).</summary>
    public const string UserGroupsChanged = "user.groups_changed";

    public const string ClientCreated = "client.created";
    public const string ClientUpdated = "client.updated";
    public const string ClientDeleted = "client.deleted";
    public const string ClientDetachedFromTemplate = "client.detached_from_template";
    public const string ClientFollowedTemplate = "client.followed_template";
    public const string ClientTagsChanged = "client.tags_changed";
    /// <summary>The policy, patch policy or monitoring templates of a client changed (0.6.0).</summary>
    public const string ClientLinksChanged = "client.links_changed";
    public const string TagUpdated = "tag.updated";
    public const string TagDeleted = "tag.deleted";

    /// <summary>
    /// Dashboards (0.8.0): created (also as a copy or an import), changed (name, description or roles), published, deleted, and the
    /// order of the dashboards. Never the text of a text tile.
    /// </summary>
    public const string DashboardCreated = "dashboard.created";
    public const string DashboardUpdated = "dashboard.updated";
    public const string DashboardPublished = "dashboard.published";
    public const string DashboardDeleted = "dashboard.deleted";
    public const string DashboardImported = "dashboard.imported";
    public const string DashboardOrderChanged = "dashboard.order_changed";

    /// <summary>Column layouts of the endpoint list (0.8.0): created, changed (name, description, columns or roles), deleted, and their order.</summary>
    public const string ColumnLayoutCreated = "column_layout.created";
    public const string ColumnLayoutUpdated = "column_layout.updated";
    public const string ColumnLayoutDeleted = "column_layout.deleted";
    public const string ColumnLayoutOrderChanged = "column_layout.order_changed";
    public const string SiteCreated = "site.created";
    public const string SiteUpdated = "site.updated";
    public const string SiteDeleted = "site.deleted";
    public const string SiteLinksChanged = "site.links_changed";

    public const string EnrollmentTokenCreated = "enrollment_token.created";
    public const string EnrollmentTokenRevoked = "enrollment_token.revoked";
    public const string EndpointEnrolled = "endpoint.enrolled";
    /// <summary>Deployment tokens (0.9.0): an endpoint enrolled and waits for approval; a user approved it; a user or the workers rejected it.</summary>
    public const string EndpointEnrolledPendingApproval = "endpoint.enrolled_pending_approval";
    public const string EndpointApproved = "endpoint.approved";
    public const string EndpointRejected = "endpoint.rejected";
    public const string EndpointTierChanged = "endpoint.tier_changed";
    public const string EndpointClassChanged = "endpoint.class_changed";
    /// <summary>The description of an endpoint changed (0.8.0); the audit entry holds its length, never its text.</summary>
    public const string EndpointDescriptionChanged = "endpoint.description_changed";
    public const string EndpointMoved = "endpoint.moved";

    /// <summary>An endpoint moved to another client (0.9.0); one entry under each of the two clients.</summary>
    public const string EndpointMovedClient = "endpoint.moved_client";
    /// <summary>Restart later (0.9.0): a user planned or cancelled a restart, or the workers found that it did not happen.</summary>
    public const string EndpointRestartPlanned = "endpoint.restart_planned";
    public const string EndpointRestartCancelled = "endpoint.restart_cancelled";
    public const string EndpointRestartFailed = "endpoint.restart_failed";
    /// <summary>An endpoint sent more in a day than the gateway stores for one endpoint; the rest of that day is not stored.</summary>
    public const string EndpointStorageLimit = "endpoint.storage_limit";
    public const string EndpointDeleted = "endpoint.deleted";
    public const string EndpointChecksChanged = "endpoint.checks_changed";
    /// <summary>The policy or patch policy of one endpoint changed (0.6.0).</summary>
    public const string EndpointLinksChanged = "endpoint.links_changed";
    public const string CheckRunRequested = "check.run_requested";
    public const string CheckReset = "check.reset";
    /// <summary>A technician asked an endpoint to scan its storage now (0.6.0).</summary>
    public const string StorageScanRequested = "storage.scan_requested";
    /// <summary>A technician asked the Fleeto agent of an endpoint to scan for missing updates now (0.9.0).</summary>
    public const string PatchScanRequested = "patch_scan.requested";
    /// <summary>A user copied the storage summary of an endpoint as an image or downloaded its PDF report (0.7.0); never the paths.</summary>
    public const string StorageReportExported = "storage.report_exported";
    /// <summary>A user copied the process list of a CPU or memory usage result as an image (0.7.0); never the processes or users.</summary>
    public const string ProcessListExported = "check.process_list_exported";
    /// <summary>A user was shown the output of a run of a script check (0.9.0); never the output.</summary>
    public const string ScriptOutputViewed = "check.script_output_viewed";
    /// <summary>An admin copied or downloaded the instance health diagnostics (0.6.0).</summary>
    public const string InstanceDiagnosticsExported = "instance.diagnostics_exported";
    /// <summary>An admin changed the settings of the performance monitor (0.7.0); the entry holds the old and new values.</summary>
    public const string PerformanceSettingsChanged = "performance.settings_changed";
    /// <summary>An admin copied or downloaded the performance report (0.7.0).</summary>
    public const string PerformanceExported = "performance.exported";
    /// <summary>An admin started Diagnose of the performance monitor (0.7.0 step 2); the entry holds its end.</summary>
    public const string PerformanceDiagnoseStarted = "performance.diagnose_started";
    /// <summary>An admin stopped Diagnose before its end.</summary>
    public const string PerformanceDiagnoseStopped = "performance.diagnose_stopped";
    /// <summary>An admin put a marker on the timeline of the performance monitor; the entry holds its length, never its text.</summary>
    public const string PerformanceMarkerAdded = "performance.marker_added";
    /// <summary>An admin asked for the generic plan of a stored statement.</summary>
    public const string PerformancePlanned = "performance.planned";
    /// <summary>An admin ran ANALYZE on one table from the performance monitor.</summary>
    public const string PerformanceTableAnalyzed = "performance.table_analyzed";
    /// <summary>An admin asked for an edge check of the instance URL or a benchmark of the VPS (0.7.0 step 3).</summary>
    public const string PerformanceProbeRequested = "performance.probe_requested";
    public const string NoteCreated = "note.created";
    public const string NoteUpdated = "note.updated";
    public const string NoteDeleted = "note.deleted";
    public const string MaintenanceStarted = "maintenance.started";
    public const string MaintenanceChanged = "maintenance.changed";
    public const string MaintenanceEnded = "maintenance.ended";
    public const string MaintenanceExpired = "maintenance.expired";
    public const string CertificateIssued = "certificate.issued";
    public const string CertificateRenewed = "certificate.renewed";
    public const string CertificateRecovered = "certificate.recovered";
    public const string ScriptCreated = "script.created";
    public const string ScriptChanged = "script.changed";
    public const string ScriptVersionSaved = "script.version_saved";
    public const string ScriptVersionApproved = "script.version_approved";
    public const string ScriptDeleted = "script.deleted";
    public const string JobCreated = "job.created";
    /// <summary>One entry per run on more than one endpoint, next to the entry per job (0.2.1).</summary>
    public const string JobBatchStarted = "job.batch_started";
    public const string JobSigned = "job.signed";
    /// <summary>The scripts of the script checks in the configuration of an endpoint changed (0.9.1).</summary>
    public const string ConfigScriptsSigned = "agent_config.scripts_signed";
    public const string JobRefused = "job.refused";
    public const string JobCancelled = "job.cancelled";
    public const string EndpointEnrolledAgain = "endpoint.enrolled_again";
    public const string CertificateRevoked = "certificate.revoked";
    public const string ConfigSigned = "config.signed";
    public const string SigningKeyCreated = "signing_key.created";
    public const string CertificateAuthorityCreated = "certificate_authority.created";
    public const string SigningRefused = "signing.refused";

    public const string PolicyCreated = "policy.created";
    public const string PolicyUpdated = "policy.updated";
    public const string PolicyDeleted = "policy.deleted";
    public const string PatchPolicyCreated = "patch_policy.created";
    public const string PatchPolicyUpdated = "patch_policy.updated";
    public const string PatchPolicyDeleted = "patch_policy.deleted";
    public const string MonitoringTemplateCreated = "monitoring_template.created";
    public const string MonitoringTemplateUpdated = "monitoring_template.updated";
    public const string MonitoringTemplateDeleted = "monitoring_template.deleted";
    public const string TaskCreated = "task.created";
    public const string TaskUpdated = "task.updated";
    public const string TaskDeleted = "task.deleted";
    public const string TaskRunStarted = "task.run_started";
    public const string TaskStepRetried = "task.step_retried";
    public const string ClientTemplateCreated = "client_template.created";
    public const string ClientTemplateUpdated = "client_template.updated";
    public const string ClientTemplateDeleted = "client_template.deleted";
    public const string ClientTemplateDefaultChanged = "client_template.default_changed";

    public const string AlertAcknowledged = "alert.acknowledged";
    public const string AlertResolvedManually = "alert.resolved_manually";
    public const string AlertHeld = "alert.held";
    public const string AlertHoldEnded = "alert.hold_ended";

    public const string AgentReleaseInstalled = "agent_release.installed";
    public const string AgentReleasePaused = "agent_release.paused";
    public const string AgentReleaseResumed = "agent_release.resumed";
    public const string AgentReleaseReleasedToAll = "agent_release.released_to_all";

    /// <summary>A user rolled the current agent release out again to an endpoint (0.9.0); one entry per endpoint, with the version.</summary>
    public const string AgentReleaseRetried = "agent_release.retried";

    public const string ApiKeyCreated = "api_key.created";
    public const string ApiKeyRevoked = "api_key.revoked";
    public const string ApiKeyAuthenticationFailed = "api_key.authentication_failed";

    /// <summary>The security monitor (0.7.0): an address blocked or allowed by an admin, or a block or allow removed.</summary>
    public const string IpBlockCreated = "ip_block.created";
    public const string IpBlockRemoved = "ip_block.removed";
    public const string IpAllowCreated = "ip_allow.created";
    public const string IpAllowRemoved = "ip_allow.removed";

    /// <summary>A security incident acknowledged or resolved by an admin, with the length of the comment, never its text (0.7.0).</summary>
    public const string SecurityIncidentAcknowledged = "security_incident.acknowledged";
    public const string SecurityIncidentResolved = "security_incident.resolved";

    /// <summary>A security advisory marked as handled (0.8.0), with the length of the comment, never its text.</summary>
    public const string AdvisoryHandled = "advisory.handled";

    /// <summary>An admin asked for a refresh of the vulnerability feeds (0.8.0).</summary>
    public const string VulnerabilityFeedsRefreshRequested = "vulnerability_feeds.refresh_requested";

    /// <summary>The settings of vulnerability reporting changed (0.8.0): the retention of ended findings.</summary>
    public const string VulnerabilitySettingsChanged = "vulnerability.settings_changed";

    /// <summary>A user asked for a new end-of-life report (0.8.0).</summary>
    public const string EndOfLifeRefreshRequested = "end_of_life.refresh_requested";

    /// <summary>The schedule or the period of the end-of-life report changed (0.8.0).</summary>
    public const string EndOfLifeSettingsChanged = "end_of_life.settings_changed";

    /// <summary>A user marked that the client bought a paid extension for the release of an endpoint, or removed that mark (0.8.0).</summary>
    public const string EndOfLifeExtensionChanged = "end_of_life.extension_changed";

    /// <summary>The PDF of the end-of-life report of a client was downloaded (0.8.0), without its content.</summary>
    public const string EndOfLifeReportExported = "end_of_life.report_exported";

    /// <summary>The settings of the security monitor changed (0.7.0): automatic blocking on or off.</summary>
    public const string SecuritySettingsChanged = "security.settings_changed";

    /// <summary>A blocklist switched on or off, its CrowdSec integration set or removed (never the password), or a refresh asked for (0.7.0).</summary>
    public const string IpFeedChanged = "ip_feed.changed";
    public const string ApiRequest = "api.request";

    public const string LicenseLoaded = "license.loaded";
    public const string SettingsChanged = "settings.changed";
    public const string CredentialChanged = "settings.credential_changed";
    public const string NotificationChannelChanged = "notification_channel.changed";
    public const string BackupStarted = "backup.started";

    /// <summary>A technician asked for updates to be deployed (0.4.0 step 3); one entry per client of the run.</summary>
    public const string PatchDeploymentStarted = "patch_deployment.started";
    /// <summary>A deployment by Fleeto ended (0.9.0): every endpoint has an answer, or Fleeto stopped following it; with the counts.</summary>
    public const string PatchDeploymentCompleted = "patch_deployment.completed";
    /// <summary>The workers started a round of a patch policy of engine Fleeto (0.9.0 step 4): one entry per client and occurrence, with counts.</summary>
    public const string PatchRoundStarted = "patch_round.started";

    /// <summary>The patch management product accepted the deployment and named it.</summary>
    public const string PatchDeploymentAccepted = "patch_deployment.accepted";

    /// <summary>The deployment ended: completed, refused by the product, or no longer followed.</summary>
    public const string PatchDeploymentEnded = "patch_deployment.ended";

    /// <summary>A technician asked to remove the endpoint from the patch management product and uninstall its agent (0.6.0).</summary>
    public const string PatchAgentRemovalRequested = "patch_agent.removal_requested";

    /// <summary>The workers removed the endpoint from the product, or the product refused (0.6.0).</summary>
    public const string PatchAgentRemovalEnded = "patch_agent.removal_ended";

    /// <summary>An admin chose the patch management of the instance, Action1 or Fleeto (0.9.0), with what it changed.</summary>
    public const string PatchManagerChanged = "patch_manager.changed";

    /// <summary>An admin asked to remove the Action1 agents that remain while the instance patches with Fleeto (0.9.0), with the counts.</summary>
    public const string PatchAgentRemovalsRequested = "patch_agent.removals_requested";

    /// <summary>An endpoint was deleted with "Also uninstall the Fleeto agent" (0.6.0); the gateway waits for it to connect.</summary>
    public const string AgentUninstallRequested = "agent.uninstall_requested";

    /// <summary>fleeto-signer signed the uninstall command of a deleted endpoint (0.6.0).</summary>
    public const string AgentUninstallSigned = "agent.uninstall_signed";

    /// <summary>The agent or the watchdog of a deleted endpoint accepted its uninstall command (0.6.0).</summary>
    public const string AgentUninstallAccepted = "agent.uninstall_accepted";

    /// <summary>An admin stopped waiting for a deleted endpoint to uninstall (0.6.0).</summary>
    public const string AgentUninstallDismissed = "agent.uninstall_dismissed";

    public const string IntegrationChanged = "integration.changed";
    public const string IntegrationRemoved = "integration.removed";
    public const string IntegrationMappingChanged = "integration.mapping_changed";

    /// <summary>The workers created a tenant in the product for a new client and mapped it (0.6.0).</summary>
    public const string IntegrationTenantCreated = "integration.tenant_created";

    /// <summary>The workers removed the tenant of a deleted client from the product (0.6.0).</summary>
    public const string IntegrationTenantDeleted = "integration.tenant_deleted";

    /// <summary>The workers moved an endpoint to the tenant of the client it belongs to in Fleeto (0.6.0).</summary>
    public const string IntegrationEndpointMoved = "integration.endpoint_moved";

    /// <summary>An admin dismissed a change the product still had to make (0.6.0).</summary>
    public const string IntegrationOperationDismissed = "integration.operation_dismissed";
    public const string IntegrationMoveConfirmed = "integration.move_confirmed";

    /// <summary>An admin asked to remove an integration; the workers delete its automations in the product first (0.9.1).</summary>
    public const string IntegrationRemovalRequested = "integration.removal_requested";

    /// <summary>An admin confirmed the agent installer link of one client, which Fleeto installs from then on (0.9.1).</summary>
    public const string IntegrationInstallerConfirmed = "integration.installer_confirmed";

    /// <summary>An admin decided that a new client gets a tenant of its own although one with its name exists (0.9.1).</summary>
    public const string IntegrationNewTenantChosen = "integration.new_tenant_chosen";

    /// <summary>The Entra ID sign-in of the instance was configured, changed or turned off (0.5.0).</summary>
    public const string SignInConfigured = "sign_in.configured";

    /// <summary>A user was linked to an Entra ID account, or the link was removed (0.5.0).</summary>
    public const string UserLinked = "user.linked";
    public const string UserUnlinked = "user.unlinked";

    public const string RemoteSessionRequested = "remote_session.requested";
    public const string RemoteSessionSigned = "remote_session.signed";
    public const string RemoteSessionJoined = "remote_session.joined";
    public const string RemoteSessionLeft = "remote_session.left";
    public const string RemoteSessionRefused = "remote_session.refused";

    /// <summary>
    /// A remote session (remote control, remote background or a web interface) started: the first technician connected to the endpoint
    /// (0.8.0). The kind, the endpoint and the technician who started it.
    /// </summary>
    public const string RemoteSessionStarted = "remote_session.started";

    /// <summary>
    /// A remote session that had started ended (0.8.0): its kind, endpoint, reason and duration in seconds, by the technician who left last,
    /// or by the system when the gateway restarted or the workers ended a session left without technicians.
    /// </summary>
    public const string RemoteSessionEnded = "remote_session.ended";

    /// <summary>Fleeto Connect claimed a session of the Proxmox web interface (0.8.0) with its key, its version and the address it came from.</summary>
    public const string RemoteSessionClaimed = "remote_session.claimed";

    /// <summary>A library script was sent to run in a remote background terminal (0.6.0): the script, its version and hash, never its body.</summary>
    public const string RemoteSessionScript = "remote_session.script";

    /// <summary>The instance was restored from a backup and the work the backup still held was ended (0.9.1): how much of each kind.</summary>
    public const string InstanceRestored = "instance.restored";
}
