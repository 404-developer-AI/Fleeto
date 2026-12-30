using System.Text;
using Fleeto.Infrastructure.Hosting;

namespace Fleeto.Infrastructure.Data;

/// <summary>
/// Least-privilege grants per container role (CLAUDE.md, Least privilege). Applied by <c>fleeto-tool migrate</c>
/// after every migration run: all privileges are revoked, then exactly these are granted. A test fails when a
/// table exists without an entry here, so a new table always gets a deliberate decision.
/// <para>
/// Column lists restrict access to key material: only the signer can read encrypted private keys.
/// Foreign key cascades run with the privileges of the table owner, so roles do not need DELETE on child tables
/// to delete a parent.
/// </para>
/// </summary>
public static class DatabaseGrants
{
    private const string Read = "SELECT";
    private const string ReadWrite = "SELECT, INSERT, UPDATE, DELETE";

    private static readonly string[] PublicSigningKeyColumns = ["Id", "PublicKey", "CreatedAt", "RetiredAt"];
    private static readonly string[] PublicCaColumns = ["Id", "CertificateDer", "Fingerprint", "CreatedAt", "ExpiresAt", "RetiredAt"];

    /// <summary>Table name → role → privileges. A missing role means no access.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Tables =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            // Identity: web only; workers read admins for license emails.
            ["AspNetUsers"] = Grants(web: ReadWrite, workers: Read),
            ["AspNetRoles"] = Grants(web: ReadWrite, workers: Read),
            ["AspNetUserRoles"] = Grants(web: ReadWrite, workers: Read),
            ["AspNetUserClaims"] = Grants(web: ReadWrite),
            ["AspNetUserLogins"] = Grants(web: ReadWrite),
            ["AspNetUserTokens"] = Grants(web: ReadWrite),
            ["AspNetRoleClaims"] = Grants(web: ReadWrite),
            // Permissions of roles (0.6.0): the signer checks that the user behind a job, a remote session token or an uninstall
            // still holds the permission it needs.
            ["RolePermissions"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            // Groups of users (0.6.0): admins manage them in web; the signer reads them to check that the user behind a job or
            // a remote session token may still reach the endpoint, and the workers to check the same before they ask Action1 for what a
            // user started.
            ["UserGroups"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["UserGroupMembers"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["UserGroupRules"] = Grants(web: ReadWrite, signer: Read, workers: Read),

            ["Clients"] = Grants(web: ReadWrite, signer: Read, workers: Read),

            // Dashboards (0.8.0): designed and shown by web only. The workers count alerts per client and day for the charts.
            ["Dashboards"] = Grants(web: ReadWrite),
            ["DashboardRoles"] = Grants(web: ReadWrite),
            ["DashboardVersions"] = Grants(web: ReadWrite),
            ["DashboardDailyCounts"] = Grants(web: Read, workers: ReadWrite),
            // Column layouts of the endpoint list (0.8.0): web only.
            ["ColumnLayouts"] = Grants(web: ReadWrite),
            ["ColumnLayoutRoles"] = Grants(web: ReadWrite),
            // Tags on clients (0.6.0): only the UI and the public API read them.
            ["Tags"] = Grants(web: ReadWrite),
            ["ClientTags"] = Grants(web: ReadWrite),
            ["Sites"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            // The workers delete only endpoints that wait for approval, after 14 days (0.9.0); a trigger refuses any other deletion of theirs.
            ["Endpoints"] = Grants(web: ReadWrite, gateway: "SELECT, UPDATE", signer: "SELECT, INSERT, UPDATE", workers: "SELECT, UPDATE, DELETE"),
            // The signer revokes the earlier certificates of an endpoint that enrolls again (0.2.0).
            // Web only revokes, and a revocation is final (RoleWriteLimitSql, 0.9.1).
            ["AgentCertificates"] = Grants(web: """SELECT, UPDATE ("RevokedAt", "RevokedByUserId", "RevokedReason")""", gateway: Read, signer: "SELECT, INSERT, UPDATE", workers: "SELECT, DELETE"),
            ["EnrollmentTokens"] = Grants(web: ReadWrite, gateway: Read, signer: "SELECT, UPDATE", workers: "SELECT, DELETE"),
            // The signer reads the Action1 agent of the inventory for the patch engine of a configuration (0.9.0).
            ["InventorySnapshots"] = Grants(web: Read, gateway: "SELECT, INSERT, UPDATE", signer: Read, workers: Read),

            // The gateway reads the update ring of the policy (0.2.1).
            ["Policies"] = Grants(web: ReadWrite, gateway: Read, signer: Read, workers: Read),
            ["MonitoringTemplates"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["CheckDefinitions"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["SiteMonitoringTemplates"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["SitePolicies"] = Grants(web: ReadWrite, gateway: Read, signer: Read, workers: Read),
            // Policies and monitoring templates on client and endpoint level (0.6.0) are read wherever the site links are.
            ["ClientPolicies"] = Grants(web: ReadWrite, gateway: Read, signer: Read, workers: Read),
            ["EndpointPolicies"] = Grants(web: ReadWrite, gateway: Read, signer: Read, workers: Read),
            ["ClientMonitoringTemplates"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            // Patch policies (0.6.0): web links them, the workers turn them into automations in the patch management product.
            // The signer reads them to check that the patch policy of an endpoint still asks for an automatic installation of
            // the product's agent before it signs one.
            ["PatchPolicies"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["ClientPatchPolicies"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["SitePatchPolicies"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["EndpointPatchPolicies"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            // Maintenance window occurrences: written by web when a policy is saved and by the workers every hour.
            ["MaintenanceWindowOccurrences"] = Grants(web: ReadWrite, workers: ReadWrite),
            ["EndpointMonitoringTemplates"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["EndpointCheckOverrides"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["ClientTemplates"] = Grants(web: ReadWrite, workers: Read),
            ["ClientTemplateSites"] = Grants(web: ReadWrite, workers: Read),
            ["ClientTemplateSiteMonitoringTemplates"] = Grants(web: ReadWrite, workers: Read),
            ["ClientTemplateMonitoringTemplates"] = Grants(web: ReadWrite, workers: Read),

            // The workers write the results of the checks Fleeto evaluates itself (0.6.0: missing updates from Action1).
            ["CheckResults"] = Grants(web: Read, gateway: "INSERT", workers: ReadWrite),
            // The signer clears the batch sequences of an endpoint that enrolls again: the new agent state counts from 1 (0.2.0).
            ["IngestBatches"] = Grants(gateway: "SELECT, INSERT", signer: "SELECT, DELETE", workers: "SELECT, DELETE"),
            ["CheckStates"] = Grants(web: Read, workers: ReadWrite),
            // Check history rollups: maintained by the workers with the evaluation, read by web.
            ["CheckResultsHourly"] = Grants(web: Read, workers: ReadWrite),
            ["CheckResultsDaily"] = Grants(web: Read, workers: ReadWrite),
            ["Alerts"] = Grants(web: "SELECT, UPDATE", workers: ReadWrite),
            // What users did with an alert and their comment (0.6.0): written by web, never changed; deleted with the alert.
            ["AlertActivities"] = Grants(web: "SELECT, INSERT"),
            // Periods of maintenance mode (0.6.0): written by the trigger on the maintenance columns, which runs as web (the only
            // one that changes them); the workers apply retention.
            ["MaintenanceRecords"] = Grants(web: "SELECT, INSERT, UPDATE", workers: "SELECT, DELETE"),
            ["EndpointEvents"] = Grants(web: Read, gateway: "INSERT", workers: "SELECT, UPDATE, DELETE"),
            // Web asks, the workers apply a reset, the gateway delivers and changes nothing else of a request.
            ["CheckRunRequests"] = Grants(web: "SELECT, INSERT", gateway: """SELECT, UPDATE ("DeliveredAt")""", workers: "SELECT, UPDATE, DELETE"),
            // Deleted with their endpoint through the foreign key cascade.
            ["Notes"] = Grants(web: ReadWrite),
            // Storage analysis (0.6.0): the gateway stores what the agent reports, web reads it, the workers evaluate folder growth
            // and apply retention. Web and the workers (for a Disk free check) ask for scans, the gateway delivers them.
            ["StorageScans"] = Grants(web: Read, gateway: "SELECT, INSERT", workers: "SELECT, DELETE"),
            ["StorageScanRequests"] = Grants(web: "SELECT, INSERT", gateway: "SELECT, UPDATE", workers: "SELECT, INSERT, DELETE"),
            // Patch scans (0.9.0): the gateway stores what the agent reported, the workers turn it into patch state and age it out.
            ["PatchScans"] = Grants(web: Read, gateway: "SELECT, INSERT", workers: "SELECT, UPDATE, DELETE"),
            ["PatchScanRequests"] = Grants(web: "SELECT, INSERT", gateway: "SELECT, UPDATE", workers: "SELECT, UPDATE, DELETE"),
            // Where the scans stand as the agent says: written by the gateway, shown by web, gone with the endpoint.
            ["PatchScanStatuses"] = Grants(web: Read, gateway: "SELECT, INSERT, UPDATE"),

            // Scripts and jobs (0.2.0): web writes, the signer decides and signs, the gateway delivers and stores output, the
            // workers expire and clean up. Who may request a job signature is also enforced by TR_SigningRequests_Origin.
            // From 0.6.0 the workers also write the job that installs the Action1 agent when a patch policy asks for it, and
            // TR_Jobs_Origin lets them write no other job.
            ["Scripts"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["ScriptVersions"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["Jobs"] = Grants(web: "SELECT, INSERT, UPDATE", gateway: "SELECT, UPDATE", signer: "SELECT, UPDATE", workers: "SELECT, INSERT, UPDATE, DELETE"),
            // A restart planned by a user (0.9.0): web plans and cancels, the workers start it at its time, the signer checks the user.
            // Who may change what is also enforced by TR_EndpointRestarts_Origin.
            ["EndpointRestarts"] = Grants(web: "SELECT, INSERT, UPDATE", signer: Read, workers: "SELECT, UPDATE, DELETE"),
            // Public status pages (0.9.0): web manages pages, components and texts and never deletes a page or component, whose history
            // stays; the workers measure, keep the history, open and close incidents and send the pages to the status host.
            ["StatusPages"] = Grants(web: "SELECT, INSERT, UPDATE", workers: Read),
            ["StatusComponents"] = Grants(web: "SELECT, INSERT, UPDATE", workers: Read),
            ["StatusComponentEndpoints"] = Grants(web: ReadWrite, workers: "SELECT, DELETE"),
            ["StatusTargets"] = Grants(web: ReadWrite, workers: Read),
            ["StatusTargetPeriods"] = Grants(web: Read, workers: ReadWrite),
            ["StatusPeriods"] = Grants(web: Read, workers: ReadWrite),
            ["StatusComponentDays"] = Grants(web: Read, workers: ReadWrite),
            ["StatusEvents"] = Grants(web: ReadWrite, workers: ReadWrite),
            ["StatusEventTexts"] = Grants(web: ReadWrite, workers: Read),
            // The private key is for the workers only; web holds the root key too, so it must not be able to read the encrypted one.
            ["StatusSigningKeys"] = Grants(workers: "SELECT, INSERT, UPDATE"),
            ["JobOutputChunks"] = Grants(web: Read, gateway: "SELECT, INSERT", workers: "SELECT, DELETE"),
            // Tasks (0.6.0): web writes them and their links; the workers only read them to start runs, and the signer reads them
            // again before it signs a job of a run Fleeto started. Runs are written by the workers, and by web for Run now.
            ["AutomationTasks"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["AutomationTaskSteps"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["ClientAutomationTasks"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["SiteAutomationTasks"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["EndpointAutomationTasks"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["MonitoringTemplateAutomationTasks"] = Grants(web: ReadWrite, signer: Read, workers: Read),
            ["AutomationTaskStates"] = Grants(web: Read, workers: ReadWrite),
            ["PatchRoundStates"] = Grants(web: Read, workers: ReadWrite),
            ["AutomationTaskRuns"] = Grants(web: "SELECT, INSERT", signer: Read, workers: ReadWrite),
            ["AutomationTaskRunTargets"] = Grants(web: "SELECT, INSERT", signer: Read, workers: ReadWrite),
            // A step run again by a user (0.9.0): web asks, the workers write the job and close it, the signer checks the user.
            ["AutomationTaskStepRetries"] = Grants(web: "SELECT, INSERT", signer: Read, workers: "SELECT, UPDATE"),

            // Remote sessions (0.3.0): web opens them, the signer signs each participant's token, the gateway pairs browser and endpoint
            // and records who joined and left, the workers end stale rows and apply retention. Actions are reported by the endpoint.
            ["RemoteSessions"] = Grants(web: "SELECT, INSERT", gateway: "SELECT, UPDATE", signer: Read, workers: "SELECT, UPDATE, DELETE"),
            ["RemoteSessionParticipants"] = Grants(web: "SELECT, INSERT, UPDATE", gateway: "SELECT, UPDATE", signer: "SELECT, UPDATE",
                workers: "SELECT, UPDATE, DELETE"),
            ["RemoteSessionActions"] = Grants(web: Read, gateway: "SELECT, INSERT", workers: "SELECT, DELETE"),
            // Signed-out sessions of web (0.9.1): only web knows and checks them, and removes those whose cookie has expired.
            ["EndedSignInSessions"] = Grants(web: "SELECT, INSERT, DELETE"),
            // Only web takes a claim of Fleeto Connect (0.8.0); the workers remove old ones.
            ["RemoteSessionClaims"] = Grants(web: "SELECT, INSERT, UPDATE", workers: "SELECT, DELETE"),

            // Who may request which kind is also enforced by trigger TR_SigningRequests_Origin (migration SigningRequestOrigin).
            // Web requests job signatures (0.2.0), the gateway certificates, the workers configurations.
            ["SigningRequests"] = Grants(web: "SELECT, INSERT", gateway: "SELECT, INSERT", signer: "SELECT, UPDATE", workers: "SELECT, INSERT, DELETE"),
            // What the signer signed (0.9.1): nobody else writes or deletes it, or a step or round could be signed twice.
            ["SignedTaskSteps"] = Grants(signer: "SELECT, INSERT, DELETE"),
            ["SignedPatchRounds"] = Grants(signer: "SELECT, INSERT, DELETE"),
            ["EnrolledKeys"] = Grants(signer: "SELECT, INSERT"),
            ["EndpointConfigs"] = Grants(web: Read, gateway: Read, signer: "SELECT, INSERT, UPDATE", workers: Read),
            ["ConfigChangeEvents"] = Grants(web: "SELECT, INSERT", workers: ReadWrite),

            ["InstanceSettings"] = Grants(web: Read, gateway: Read, signer: Read, workers: Read),
            ["Settings"] = Grants(web: ReadWrite, signer: Read, workers: "SELECT, INSERT, UPDATE"),
            ["DataKeys"] = Grants(web: Read, workers: Read),
            ["Licenses"] = Grants(web: "SELECT, INSERT, UPDATE", signer: Read, workers: Read),
            ["SetupTokens"] = Grants(web: "SELECT, UPDATE"),
            // Public API keys (0.2.1): created, revoked and checked by web only. Never deleted, so revoked keys stay traceable.
            ["ApiKeys"] = Grants(web: "SELECT, INSERT, UPDATE"),
            ["ApiKeyClients"] = Grants(web: "SELECT, INSERT"),
            // Agent releases (0.2.1): the gateway records the release it loads and marks it current; web pauses or releases it to all.
            ["AgentReleases"] = Grants(web: "SELECT, UPDATE", gateway: "SELECT, INSERT, UPDATE", workers: Read),
            // Service and update state of agent and watchdog as the endpoint reports it; written by the gateway only.
            ["EndpointComponentStates"] = Grants(web: Read, gateway: "SELECT, INSERT, UPDATE", workers: Read),
            // Rolling an agent release out again to an endpoint (0.9.0): web writes it, the gateway offers it, the workers remove old rows.
            ["AgentUpdateRetries"] = Grants(web: "SELECT, INSERT", gateway: Read, workers: "SELECT, DELETE"),
            ["AuditEntries"] = Grants(web: "SELECT, INSERT", gateway: "INSERT", signer: "INSERT", workers: "SELECT, INSERT"),
            ["NotificationChannels"] = Grants(web: ReadWrite, workers: Read),
            ["OutboxEmails"] = Grants(web: "SELECT, INSERT", workers: ReadWrite),
            ["NotificationChannelClients"] = Grants(web: ReadWrite, workers: Read),
            // Web queues test deliveries and reads the last delivery per channel; the workers deliver.
            ["OutboxWebhooks"] = Grants(web: "SELECT, INSERT", workers: ReadWrite),
            // Patch state (0.4.0): the workers read it from the patch management product, web and the public API show it.
            // The signer reads who reported the patch state for the patch engine of a configuration (0.9.0).
            ["EndpointPatchStates"] = Grants(web: Read, signer: Read, workers: ReadWrite),
            // The signer reads the missing updates, the deployment and its endpoint before it signs an installation job (0.9.0).
            ["EndpointMissingUpdates"] = Grants(web: Read, signer: Read, workers: ReadWrite),
            // Deployments (0.4.0 step 3): web writes what a technician asked for, the workers hand it to the product and
            // write back what it reports. Web never updates a deployment, so it cannot claim an outcome of its own.
            ["PatchDeployments"] = Grants(web: "SELECT, INSERT", signer: Read, workers: ReadWrite),
            ["PatchDeploymentUpdates"] = Grants(web: "SELECT, INSERT", signer: Read, workers: ReadWrite),
            ["PatchDeploymentTargets"] = Grants(web: "SELECT, INSERT", signer: Read, workers: ReadWrite),
            // The product's history per endpoint (0.6.0): only the workers write what the product said.
            ["PatchDeploymentSteps"] = Grants(web: Read, workers: ReadWrite),
            // Requests about the patch management of an endpoint (0.6.0): web asks, only the workers can reach the product.
            ["PatchRequests"] = Grants(web: "SELECT, INSERT", workers: ReadWrite),
            // The Action1 agent of an endpoint and its automatic installation (0.6.0): only the workers judge it. The signer
            // reads it to refuse an automatic installation on an endpoint whose agent was removed through Fleeto.
            ["Action1AgentInstallStates"] = Grants(web: Read, signer: Read, workers: ReadWrite),
            // Uninstalling the agent of a deleted endpoint (0.6.0): web writes it with the deletion and removes it when an admin stops
            // waiting, the signer signs the command, the gateway delivers it and records the answer, the workers remove expired rows.
            ["AgentUninstalls"] = Grants(web: "SELECT, INSERT, DELETE", gateway: "SELECT, UPDATE", signer: "SELECT, UPDATE", workers: "SELECT, DELETE"),
            // Sign-in with Entra ID (0.5.0): web writes the authorization code and reads the outcome, the workers exchange it
            // and write the claims back. Web may delete its own row as soon as the sign-in is done.
            ["SignInExchanges"] = Grants(web: "SELECT, INSERT, DELETE", workers: ReadWrite),
            // Questions to Microsoft from Settings (0.5.0): web asks and reads the answer, the workers answer. Web never
            // updates a row, so it cannot write an answer of its own.
            ["MicrosoftRequests"] = Grants(web: "SELECT, INSERT, DELETE", workers: ReadWrite),
            // Integrations (0.4.0): an admin configures them in web; the workers poll and write back the status of the last attempt.
            // They delete one only after an admin asked for its removal (TR_Integrations_Removal, 0.9.1), once its automations are gone.
            ["Integrations"] = Grants(web: ReadWrite, workers: "SELECT, UPDATE, DELETE"),
            // The workers keep the tenant name and the agent installer link of a mapping current (0.4.0); the signer reads
            // the link, because it composes the job that installs the product's agent and trusts no URL from web.
            // From 0.6.0 the workers also map the organization they created for a new client.
            ["IntegrationMappings"] = Grants(web: ReadWrite, signer: Read, workers: "SELECT, INSERT, UPDATE"),
            // Following clients and sites in the product (0.6.0): web records what has to happen in the same transaction as
            // the change in Fleeto, the workers make the calls. Web deletes an operation an admin dismisses; a site group is
            // removed by web only through the cascade of its site.
            ["IntegrationSiteGroups"] = Grants(web: Read, workers: ReadWrite),
            // An admin confirms a move between clients in web, which changes only that part of the operation.
            ["IntegrationOperations"] = Grants(
                web: """SELECT, INSERT, DELETE, UPDATE ("ConfirmedAt", "ConfirmedByUserId", "ConfirmedByName", "NextAttemptAt")""", workers: ReadWrite),
            // The automations of patch policies (0.6.0): only the workers write what they made in the product; web shows it.
            ["IntegrationAutomations"] = Grants(web: Read, workers: ReadWrite),
            ["BackupRuns"] = Grants(web: Read, workers: ReadWrite),
            ["InstanceHealthSamples"] = Grants(web: Read, workers: ReadWrite),
            ["InstanceHealthIssues"] = Grants(web: Read, workers: ReadWrite),
            // Web reads how far the performance rollup got (0.7.0), so a long period takes hours up to it and minutes after it.
            ["WorkerWatermarks"] = Grants(web: Read, workers: ReadWrite),
            // Online state and last seen (0.9.0): only the gateway writes its heartbeat; the workers watch it, web shows the last seen
            // of online endpoints from it. Only the workers record central outages; web reads them for instance health.
            ["GatewayHeartbeats"] = Grants(web: Read, gateway: "SELECT, INSERT, UPDATE", workers: Read),
            ["GatewayOutages"] = Grants(web: Read, workers: ReadWrite),

            // The performance monitor (0.7.0): every component writes its own minute rows (TR_PerfMinutes_Component and
            // TR_PerfRuntimeMinutes_Component refuse another component's), web reads them for the page, the workers roll them up
            // into hours, read the VPS and the database statistics, and apply retention. Everyone reads the settings; web
            // changes them.
            ["PerfMinutes"] = Grants(web: "SELECT, INSERT", gateway: "INSERT", signer: "INSERT", workers: "SELECT, INSERT, DELETE"),
            ["PerfRuntimeMinutes"] = Grants(web: "SELECT, INSERT", gateway: "INSERT", signer: "INSERT", workers: "SELECT, INSERT, DELETE"),
            ["PerfEvents"] = Grants(web: "SELECT, INSERT", gateway: "INSERT", signer: "INSERT", workers: "SELECT, INSERT, DELETE"),
            ["PerfHours"] = Grants(web: Read, workers: ReadWrite),
            ["PerfHostMinutes"] = Grants(web: Read, workers: "SELECT, INSERT, DELETE"),
            ["PerfStatementSnapshots"] = Grants(web: Read, workers: "SELECT, INSERT, DELETE"),
            ["PerfDatabaseSnapshots"] = Grants(web: Read, workers: "SELECT, INSERT, DELETE"),
            ["PerfTableSnapshots"] = Grants(web: Read, workers: "SELECT, INSERT, DELETE"),
            ["PerfMarkers"] = Grants(web: "SELECT, INSERT", workers: "SELECT, INSERT, DELETE"),
            // Statements measured in Diagnose (0.7.0 step 2): each component upserts its own (TR_PerfFingerprints_Component), web
            // reads them for the page and the export, the workers delete the ones no longer seen.
            ["PerfFingerprints"] = Grants(web: "SELECT, INSERT, UPDATE", gateway: "SELECT, INSERT, UPDATE", signer: "SELECT, INSERT, UPDATE",
                workers: "SELECT, INSERT, UPDATE, DELETE"),
            ["PerformanceSettings"] = Grants(web: "SELECT, INSERT, UPDATE", gateway: Read, signer: Read, workers: Read),
            // Edge checks and benchmarks (0.7.0 step 3): web writes the request of an admin, the workers run it, write the result
            // and delete old ones.
            ["PerfProbes"] = Grants(web: "SELECT, INSERT", workers: "SELECT, UPDATE, DELETE"),

            // The security monitor (0.7.0): web and the gateway write their own signals (TR_SecuritySignals_Component), the workers
            // read them and apply retention. Both read the blocked and allowed addresses; web writes what an admin adds or removes
            // (only manual blocks, TR_IpBlocks_Source), the workers the automatic blocks and their expiry. Web records the networks
            // users sign in from.
            ["SecuritySignals"] = Grants(web: "SELECT, INSERT", gateway: "INSERT", workers: "SELECT, DELETE"),
            ["IpBlocks"] = Grants(web: ReadWrite, gateway: Read, workers: ReadWrite),
            ["IpAllows"] = Grants(web: ReadWrite, gateway: Read, workers: Read),
            ["UserSignInNetworks"] = Grants(web: ReadWrite, workers: "SELECT, DELETE"),
            // Incidents (step 2): the workers open, update and resolve them; web acknowledges and resolves them by hand.
            ["SecurityIncidents"] = Grants(web: "SELECT, UPDATE", workers: ReadWrite),
            // Blocklists (step 3): an admin switches a list on or off and asks for a refresh in web; only the workers fetch them and
            // write their entries. Web and the gateway read the entries of the lists that are on.
            ["IpFeeds"] = Grants(web: "SELECT, UPDATE", gateway: Read, workers: ReadWrite),
            ["IpFeedEntries"] = Grants(web: Read, gateway: Read, workers: ReadWrite),
            // Security advisories (0.8.0): the workers fetch them; web shows them and records who handled one. Retention deletes
            // old advisories, which removes their handling by cascade.
            ["AdvisorySources"] = Grants(web: Read, workers: ReadWrite),
            ["Advisories"] = Grants(web: Read, workers: ReadWrite),
            ["AdvisoryHandlings"] = Grants(web: "SELECT, INSERT", workers: Read),
            // Vulnerabilities on Linux endpoints (0.8.0): the workers fetch the feeds and match; web shows the findings and the state
            // of the feeds, and asks for a refresh (RefreshRequestedAt, step 2), which a trigger turns into a notification for the
            // workers. The records themselves stay with the workers.
            ["VulnerabilityFeeds"] = Grants(web: "SELECT, UPDATE", workers: ReadWrite),
            ["VulnerabilityFeedRecords"] = Grants(workers: ReadWrite),
            ["VulnerabilityCves"] = Grants(workers: ReadWrite),
            ["EndpointVulnerabilities"] = Grants(web: Read, workers: ReadWrite),
            ["EndpointVulnerabilitySummaries"] = Grants(web: Read, workers: ReadWrite),
            // The counts per site and CVE the overview reads (step 2); the workers rebuild them after matching.
            ["VulnerabilityCveCounts"] = Grants(web: Read, workers: ReadWrite),
            // KEV and EPSS per CVE (step 3): the workers replace them from the feeds, web joins them to the findings it shows.
            ["VulnerabilityExploits"] = Grants(web: Read, workers: ReadWrite),
            // End of life (0.8.0, step 4): the workers fetch the dates and write the reports; web shows them and asks for a refresh,
            // which a trigger turns into a notification for the workers.
            // The signer reads the release date of a Windows version before it signs a feature update (PATCHING.md section 18.6).
            ["EndOfLifeReleases"] = Grants(web: Read, signer: Read, workers: ReadWrite),
            ["EndOfLifeSources"] = Grants(web: Read, workers: ReadWrite),
            ["EndOfLifeReports"] = Grants(web: Read, workers: ReadWrite),
            ["EndOfLifeReportCounts"] = Grants(web: Read, workers: ReadWrite),
            ["EndOfLifeReportRows"] = Grants(web: Read, workers: ReadWrite),
            ["EndOfLifeRefreshRequests"] = Grants(web: "SELECT, INSERT", workers: ReadWrite),

            // Key material: full access for the signer only; everyone else reads the public columns.
            ["InstanceSigningKeys"] = Grants(signer: "SELECT, INSERT, UPDATE"),
            ["CertificateAuthorities"] = Grants(signer: "SELECT, INSERT, UPDATE"),
        };

    /// <summary>Column-level SELECT grants on top of <see cref="Tables"/>.</summary>
    public static readonly IReadOnlyList<(string Table, string Role, string[] Columns)> ColumnGrants =
    [
        ("InstanceSigningKeys", DatabaseRoles.Web, PublicSigningKeyColumns),
        ("InstanceSigningKeys", DatabaseRoles.Gateway, PublicSigningKeyColumns),
        ("InstanceSigningKeys", DatabaseRoles.Workers, PublicSigningKeyColumns),
        ("StatusSigningKeys", DatabaseRoles.Web, PublicSigningKeyColumns),
        ("CertificateAuthorities", DatabaseRoles.Web, PublicCaColumns),
        ("CertificateAuthorities", DatabaseRoles.Gateway, PublicCaColumns),
        ("CertificateAuthorities", DatabaseRoles.Workers, PublicCaColumns),
        // Tasks (0.6.0): the signer checks that an alert of one of a task's checks opened on the endpoint at the moment its run names;
        // titles and details, which name hosts and paths, stay unreadable to it.
        ("Alerts", DatabaseRoles.Signer, ["Id", "EndpointId", "Kind", "CheckDefinitionId", "OpenedAt"]),
        // The networks users signed in from recently are never refused by a blocklist (0.9.0): the gateway reads them for its
        // relay port, never who signed in.
        ("UserSignInNetworks", DatabaseRoles.Gateway, ["Network", "LastSeen"]),
        // The gateway reads what the exit codes of a script mean when a job ends (0.6.0); never the script's name or body.
        ("Scripts", DatabaseRoles.Gateway, ["Id", "SuccessExitCodes", "InfoExitCodes", "WarningExitCodes", "ErrorExitCodes"]),
        // INSERT ... RETURNING "Id" (EF Core) needs SELECT on the returned column; the rest of the audit trail stays unreadable.
        ("AuditEntries", DatabaseRoles.Gateway, ["Id"]),
        ("AuditEntries", DatabaseRoles.Signer, ["Id"]),
        // The security monitor (0.7.0) checks how API keys are set up; never their hash.
        ("ApiKeys", DatabaseRoles.Workers, ["Id", "Name", "CreatedAt", "ExpiresAt", "LastUsedAt", "RevokedAt"]),
        // The signer checks that the initiator and the approver of a job still exist and hold the right role;
        // never password hashes, security stamps or two-factor secrets. Whether a user is linked to Entra ID (0.5.0) tells it
        // that the second factor comes from Microsoft.
        ("AspNetUsers", DatabaseRoles.Signer, ["Id", "TwoFactorEnabled", "EntraObjectId"]),
        ("AspNetUserRoles", DatabaseRoles.Signer, ["UserId", "RoleId"]),
        ("AspNetRoles", DatabaseRoles.Signer, ["Id", "NormalizedName"]),
    ];

    /// <summary>
    /// Functions an application role may call. Every one is created with EXECUTE revoked from PUBLIC, so only these roles can.
    /// The performance monitor (0.7.0 step 2): web runs ANALYZE on one table when an admin asks, and plans a stored statement. The
    /// workers analyze the vulnerability findings before they count them per site (0.8.0 step 2). Web moves an endpoint to another
    /// client (0.9.0, <see cref="EndpointMoveSql"/>). The workers drop whole days of check results, security signals and measurements (0.9.1).
    /// </summary>
    public static readonly IReadOnlyList<(string Function, string Role)> FunctionGrants =
    [
        ("fleeto_perf_analyze(text)", DatabaseRoles.Web),
        ("fleeto_perf_explain(text)", DatabaseRoles.Web),
        ("fleeto_perf_analyze(text)", DatabaseRoles.Workers),
        ("fleeto_drop_old_chunks(text, timestamptz)", DatabaseRoles.Workers),
        ("fleeto_move_endpoint(uuid, uuid, boolean, timestamptz)", DatabaseRoles.Web),
    ];

    /// <summary>SQL that resets and applies all grants. Idempotent; run as the migrator (table owner).</summary>
    public static string BuildSql()
    {
        var sql = new StringBuilder();
        foreach (var role in DatabaseRoles.Application)
        {
            sql.AppendLine($"GRANT USAGE ON SCHEMA public TO {role};");
            sql.AppendLine($"REVOKE ALL ON ALL TABLES IN SCHEMA public FROM {role};");
            sql.AppendLine($"REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM {role};");
        }

        foreach (var (table, grants) in Tables)
        {
            foreach (var (role, privileges) in grants)
            {
                sql.AppendLine($"GRANT {privileges} ON TABLE \"{table}\" TO {role};");
                if (privileges.Contains("INSERT", StringComparison.Ordinal))
                {
                    // Identity columns need their sequence.
                    sql.AppendLine($"""
                        DO $$ DECLARE s text; BEGIN
                          FOR s IN SELECT pg_get_serial_sequence('"{table}"', a.attname)
                                   FROM pg_attribute a WHERE a.attrelid = '"{table}"'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                          LOOP IF s IS NOT NULL THEN EXECUTE format('GRANT USAGE, SELECT ON SEQUENCE %s TO {role}', s); END IF; END LOOP;
                        END $$;
                        """);
                }
            }
        }

        foreach (var (table, role, columns) in ColumnGrants)
        {
            sql.AppendLine($"GRANT SELECT ({string.Join(", ", columns.Select(c => $"\"{c}\""))}) ON TABLE \"{table}\" TO {role};");
        }

        foreach (var (function, role) in FunctionGrants)
        {
            // A new function is executable by PUBLIC until it is revoked; every update makes sure of it again.
            sql.AppendLine($"REVOKE ALL ON FUNCTION {function} FROM PUBLIC;");
            sql.AppendLine($"GRANT EXECUTE ON FUNCTION {function} TO {role};");
        }

        // The workers stage the vulnerability feed imports in temporary tables (0.8.0). The role script revokes everything on the
        // database from PUBLIC, TEMPORARY included, and only runs on a fresh database, so both are applied here on every update: a
        // database made by hand for a restore starts with the rights PostgreSQL gives PUBLIC (0.9.1).
        // current_database() so the restore database of install.sh gets it too. The other roles keep CONNECT only.
        sql.AppendLine("DO $$ BEGIN EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', current_database()); END $$;");
        foreach (var role in DatabaseRoles.Application)
        {
            sql.AppendLine($"DO $$ BEGIN EXECUTE format('GRANT CONNECT ON DATABASE %I TO {role}', current_database()); END $$;");
        }

        // Granted by the role script and install.sh; missing on a database made by hand, and the role may not exist in development.
        sql.AppendLine($"""
            DO $$ BEGIN
              IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{DatabaseRoles.Backup}') THEN
                EXECUTE format('GRANT CONNECT ON DATABASE %I TO {DatabaseRoles.Backup}', current_database());
              END IF;
            END $$;
            """);

        // A temporary table or type comes before one of the schema, and a type even before the built-in ones, in every lookup, so every
        // trigger names the order itself (0.9.1). Applied here, because replacing a function in a later migration drops the setting.
        sql.AppendLine("""
            DO $$ DECLARE f regprocedure; BEGIN
              FOR f IN SELECT p.oid::regprocedure FROM pg_proc p
                       WHERE p.pronamespace = 'public'::regnamespace AND p.proname LIKE 'fleeto\_%' AND p.prorettype = 'trigger'::regtype
                         AND p.proconfig IS NULL
              LOOP EXECUTE format('ALTER FUNCTION %s SET search_path = pg_catalog, public, pg_temp', f); END LOOP;
            END $$;
            """);
        sql.AppendLine($"""
            DO $$ BEGIN EXECUTE format('GRANT TEMPORARY ON DATABASE %I TO {DatabaseRoles.Workers}', current_database()); END $$;
            """);

        // The backup role (member of pg_read_all_data) is granted by a superuser in install.sh and setup-dev.ps1;
        // the migrator is not allowed to grant predefined roles.
        return sql.ToString();
    }

    private static IReadOnlyDictionary<string, string> Grants(string? web = null, string? gateway = null, string? signer = null, string? workers = null)
    {
        var grants = new Dictionary<string, string>();
        if (web is not null) grants[DatabaseRoles.Web] = web;
        if (gateway is not null) grants[DatabaseRoles.Gateway] = gateway;
        if (signer is not null) grants[DatabaseRoles.Signer] = signer;
        if (workers is not null) grants[DatabaseRoles.Workers] = workers;
        return grants;
    }
}
