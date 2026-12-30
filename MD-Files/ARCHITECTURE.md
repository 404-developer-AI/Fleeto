# Fleeto — Architecture

> Technical reference for Fleeto. Rules and priorities live in
> `CLAUDE.md` in the repository root; this file describes how the system is put together.
> Status: 0.0.x to 0.9.0 released (agent enrollment, gateway, signer, workers, web UI, licensing, backups, maintenance,
> the check catalog and history, notification routing, scripts and jobs, the read-only public API, agent updates, the
> watchdog, the Linux agent, remote sessions: the relay, end-to-end encryption, the full remote background — terminal,
> files, services, processes — and remote control on Windows (H.264 and tiles) and on Linux with X11, with the clipboard,
> several technicians, consent and banner; and patch management through Action1 on Windows: patch state, deployments and
> installing the Action1 agent; sign-in with Microsoft Entra ID with users from the owner's tenant; and in 0.6.0 policies on
> three levels, patch policies as Action1 automations, storage analysis, instance health, user groups, roles with permissions
> and tasks; and in 0.7.0 the performance monitor and the security monitor; and in 0.8.0 vulnerability reporting, the
> Proxmox and Synology web interfaces through Fleeto Connect and the dashboard designer; and in 0.9.0 patch
> management by the Fleeto agent itself, deployment tokens and public status pages). The other integrations (Sophos, Veeam, Proxmox, vCenter) are design.
> Sections marked *decision pending* point to the open decisions in `CLAUDE.md`.

## 1. Deployment topology

Every Fleeto **customer** (an IT team or MSP) gets its own **instance**: a separate Docker
Compose project with its own database, secrets, root key, licenses, users and FQDN. Several
instances can share one Ubuntu VPS. One host-level Caddy routes each FQDN to its instance.
Instances share nothing else: separate Docker networks, volumes and secret files.

```
                     ┌──────────────── VPS ─────────────────────────────────────────────────┐
                     │  caddy (host level, port 443)                                         │
                     │    HTTPS for rmm.<fqdn>: TLS terminated, routed by FQDN               │
                     │    agents.<fqdn>: TLS passthrough by SNI, never terminated            │
                     │     │ customer A                        │ customer B                  │
                     │     ▼                                   ▼                             │
[browser, API] ───►  │  ┌─ instance A ───────────────┐   ┌─ instance B ───────────────┐     │
                     │  │ fleeto-web               │   │ fleeto-web               │     │
[agents] ──mTLS──►   │  │ fleeto-gateway           │   │ fleeto-gateway           │     │
                     │  │ fleeto-signer            │   │ fleeto-signer            │     │
                     │  │ fleeto-workers           │   │ fleeto-workers           │     │
                     │  │ postgres + TimescaleDB     │   │ postgres + TimescaleDB     │     │
                     │  └────────────────────────────┘   └────────────────────────────┘     │
                     └──────────────────────────────────────────────────────────────────────┘
                                         │ encrypted backups (write-only)
                                         ▼
                              off-VPS object storage (EU)
```

Inside one instance:

```
[agents] --mTLS WebSocket (SNI passthrough)--> [fleeto-gateway] --batch write, then ack--> [postgres + TimescaleDB]
                                                  │        │                                        ^      ^   ^
                                                  │        └─ NOTIFY (postgres) ─> [fleeto-workers] ─┘       │   │
                                                  └── remote session relay (ciphertext only, 0.3.0)            │   │
[integrations: Action1, Sophos, Veeam, Proxmox, vCenter] --> [poller workers] ─────────────────────────────────┘   │
                                                                                                                   │
[browser, API clients] --HTTPS--> [caddy] --> [fleeto-web: Blazor Server UI + public REST API] <─────────────────┤
[browser] --wss://<fqdn>/relay/--> [caddy] --> [fleeto-gateway relay port] (remote sessions, end-to-end encrypted)  │
                                                     ^                                                             │
                                                     +-- LISTEN/NOTIFY (postgres) for live status                  │
                                                                                                                   │
                                              [fleeto-signer] ── LISTEN/NOTIFY, no listening port ───────────────┘
```

| Container | Scope | Role | Notes |
|---|---|---|---|
| **caddy** | VPS | Reverse proxy, automatic TLS | One per VPS, built with the layer4 module. Terminates TLS for the UI and API of every instance, so it holds the TLS private keys and ACME account for every FQDN on the VPS (see §5). Agent traffic to `agents.<fqdn>` is passed through by SNI to the instance gateway and never decrypted, so mTLS stays end to end between agent and gateway. In front of the passed-through connection Caddy sends a PROXY protocol v2 header with the agent's address (see §5, Other controls). From 0.3.0 it proxies `https://<fqdn>/relay/` to the gateway's relay port: the browser side of remote sessions, whose content is end-to-end encrypted. |
| **fleeto-web** | instance | Blazor Server UI and public REST API (.NET, MudBlazor) | Follows the Migrify project layout and conventions. Cannot sign anything an agent executes. |
| **fleeto-gateway** | instance | Agent connection endpoint and remote control relay | Persistent WebSocket over mTLS for online state, command push and check results. Checks certificate revocation on every connection. Acks agent data only after it is written to Postgres. Serves the agent and watchdog binaries of the current release for agent updates (0.2.1). Relays remote sessions between browser and endpoint without holding a session key (0.3.0, §4 Remote session). Target: 10,000 concurrent connections on modest hardware. Language: .NET (decided in 0.1.0). |
| **fleeto-signer** | instance | Signs everything that establishes trust with agents | Holds the instance signing key and the internal CA key, decrypted with its own signer key that no other container mounts. No listening port: it picks up signing requests from the database. Re-checks role, tier, script approval and validity window before signing. See §5. |
| **fleeto-workers** | instance | Background jobs | Check evaluation, alerting, integration pollers, Action1 patch orchestration, retention cleanup, backups, license checks. |
| **postgres** | instance | PostgreSQL 17 + TimescaleDB | The only durable store. Relational data plus hypertables for check results and metrics plus log storage with full-text search. One database role per container with only the grants that container needs. LISTEN/NOTIFY carries cross-container notifications (ids only); every subscriber also catches up from the tables, so a lost notification delays work and never loses it. No Valkey: the signer may only talk to the database, so database notifications are needed anyway. |

Rationale for one database engine: operational simplicity on a single VPS beats a
polyglot stack. TimescaleDB compression and continuous aggregates cover metrics;
PostgreSQL full-text search (tsvector, GIN) covers logs. If log search outgrows this, the
escape hatch is ClickHouse or Loki as a dedicated log store; the log repository sits
behind an interface so that swap stays cheap. One notification mechanism is simpler on a single VPS than
two; Valkey can return behind `INotificationBus` if scale demands it.

Rationale for one instance per customer: isolation by construction (no shared database to
filter), per-customer FQDN and TLS certificate, per-customer root key and backups, and a
customer can be moved to another VPS by copying one directory and one backup.

## 2. Domain model

```
Client 1──* Site 1──* Endpoint 1──* CheckResult (hypertable)
  │             │         │
  │             │         ├──* Job, Alert, Note, InventorySnapshot, RemoteSession, CheckState, CheckRunRequest
  │             │         ├──* AgentCertificate (role agent or watchdog), EndpointComponentState
  │             │         ├──* CheckDefinition (endpoint-only checks)
  │             │         ├──* EndpointCheckOverride ──> CheckDefinition (of a template)
  │             │         ├──* EndpointMonitoringTemplate ──> MonitoringTemplate
  │             │         ├──1 EndpointPolicy ──────────> Policy
  │             │         └──1 EndpointPatchPolicy ─────> PatchPolicy
  │             │
  │             ├──* SiteMonitoringTemplate ──> MonitoringTemplate 1──* CheckDefinition
  │             ├──1 SitePolicy ──────────────> Policy
  │             └──1 SitePatchPolicy ─────────> PatchPolicy
  │
  ├──* ClientMonitoringTemplate ──> MonitoringTemplate
  ├──1 ClientPolicy ──────────────> Policy
  └──1 ClientPatchPolicy ─────────> PatchPolicy

Client 1──* ClientTag ──> Tag (instance-wide name and color)

ClientTemplate ──* (MonitoringTemplate | Policy | PatchPolicy) links of the client itself
ClientTemplate 1──* ClientTemplateSite ──* (MonitoringTemplate | Policy | PatchPolicy) links

Job 1──* JobOutputChunk
Script 1──* ScriptVersion       SigningRequest (signer work queue)
License (one per instance)      ApiKey 1──* ApiKeyClient ──> Client
AgentRelease (current release offered to agents)
User *──* Role                  Integration 1──* IntegrationMapping ──> Client
User *──* UserGroup 1──* UserGroupRule ──> Client | Site | Endpoint
                                Integration 1──* IntegrationAutomation (per client and patch policy)
AuditEntry (append-only)
```

| Entity | Key fields | Notes |
|---|---|---|
| **Client** | `Id`, `Code` (unique, uppercase), `Name`, `CreatedAt`, `Maintenance` | Tenant boundary inside the instance. Every client-owned table carries its own `ClientId`, denormalized on purpose (see the rule below the table), and every query filters on it. |
| **Tag**, **ClientTag** | Tag: `Id`, `Name`, `NormalizedName` (unique), `Color` (`Red`, `Orange`, `Amber`, `Lime`, `Green`, `Teal`, `Cyan`, `Blue`, `Pink`, `Brown`, `Gray`), `CreatedAt`, `UpdatedAt`. ClientTag: `ClientId`, `TagId`, `CreatedAt` | Tags on clients (0.6.0), in the way of Proxmox. A tag is created the first time an admin or technician types it on a client, with the color its name points at (a stable hash over the palette without gray); a name is unique regardless of case, at most 32 characters of letters, digits and `-` `_` `.` `+`, and a client carries at most 10. The tag itself is instance-wide, so one name has one color on every client; **ClientTag** is client-owned and deleted with either side. Renaming, recoloring and deleting a tag is for admins who see every client (Settings, Tags), with colors from a fixed palette; a caller limited to clients only sees the tags of those clients. The clients panel shows the tags and filters on them (decided 2026-09-25). Web only (grants). |
| **Site** | `Id`, `ClientId`, `Name`, `Description`, `Maintenance` | A group of endpoints within a client (example names: "Monitoring", "Agent Only", "XDR Only" for endpoints that also run an XDR agent). A client has at least one site. Holds the link to at most one policy and one patch policy, and to any number of monitoring templates (see *Links on three levels* below the table). Enrollment tokens belong to a site. |
| **Endpoint** | `Id`, `ClientId`, `SiteId`, `Hostname`, `Description?`, `Class` (`workstation`/`server`), `ReportedClass?`, `ClassOverride`, `Tier` (`agent_only`/`managed`), `Os`, `AgentVersion`, `LastSeenAt`, `Source` (`agent`/`integration`), `Maintenance`, `PublicIpAddress?`, `PublicIpSeenAt?`, `WatchdogOnline`, `WatchdogVersion`, `WatchdogLastSeenAt?`, `SignedInUsersJson?`, `SignedInUsersAt?`, `InventoryRequestedAt?`, `ApprovalState` (`Approved`/`Pending`, 0.9.0), `EnrolledWithTokenId?`, `ApprovedAt?`, `ApprovedByUserId?`, `ApprovedByName?`, `ApprovalNotifiedAt?` | Endpoints without an agent exist only for hypervisor inventory (ESXi hosts and VMs from vCenter or Proxmox). `Tier` gates every feature server-side. `IsOnline` and the watchdog columns (0.2.1) are maintained separately for the agent and the watchdog session. `PublicIpAddress` is the address the gateway saw for the latest agent connection (personal data: only the latest value is kept, deleted with the endpoint). `SignedInUsersJson` (0.2.2) is the latest list of signed-in users the agent reported: per user the SID or uid, the account name and the sessions (personal data: only the latest list is kept, deleted with the endpoint). `InventoryRequestedAt` (0.6.0): the last Refresh that asked the agent for its inventory (§3, Refresh). `Description` (0.8.0): free text of at most 200 characters on one line, set in Edit by a user with `endpoints.edit` and never by the agent; shown in the endpoint list, searched by it and shown on the Summary tab; audited with its length only, never its text (decided 2026-11-04). `EndOfLifeExtensionRelease?` (0.8.0): the release for which a user with `endpoints.edit` marked that the client bought a paid extension (§5, End of life). |
| `Maintenance` (on Client, Site, Endpoint) | `MaintenanceStartedAt?`, `MaintenanceEndsAt?`, `MaintenanceStartedByUserId?`, `MaintenanceStartedByName?`, `MaintenanceReason?` | Maintenance mode (0.2.0), stored as nullable columns on each of the three tables; the history of its periods is `MaintenanceRecord` (0.6.0). Active while `MaintenanceStartedAt` is set and not in the future and `MaintenanceEndsAt` is null or in the future; ending by hand clears the columns, an end time that passes is left in place and every query compares with the current time. The reason is free text and personal data may appear in it: it is never copied into the audit log. See *Maintenance mode* in §4. |
| **AgentCertificate** | `Id`, `ClientId`, `EndpointId`, `Role` (`agent`/`watchdog`), `Fingerprint`, `IssuedAt`, `ExpiresAt`, `RevokedAt?`, `RevokedBy?`, `RevokedReason?` | One row per issued certificate, renewals included. The gateway refuses every certificate with `RevokedAt` set. `Role` (0.2.1) decides which session the certificate may open; a renewal keeps it. |
| **EndpointComponentState** | `EndpointId`, `Component` (`agent`/`watchdog`), `ClientId`, `InstalledVersion`, `ServiceState`, `ServiceDetail`, `ServiceStateAt?`, `UpdateVersion`, `UpdateState?`, `UpdateDetail`, `UpdateAt?`, `WaitVersion?`, `WaitReason?`, `WaitUntil?`, `WaitAt?` | Per endpoint and component (0.2.1): the service state its peer reports and the latest update report (`downloading`, `installing`, `installed`, `failed`, `rolled_back`). From 0.2.2 also the offered release the installer holds back and why (`UpdateRing`, `NextAttempt`, `RandomDelay`, `InstallerUpdate`, `RolledBack`), cleared by the next update report that is not a wait. Written by the gateway, deleted with the endpoint. |
| **AgentUpdateRetry** | `Id`, `ClientId`, `EndpointId`, `Version`, `RequestedByUserId`, `RequestedByName`, `RequestedAt`, `ValidUntil` | A user rolled the current agent release out again to an endpoint (0.9.0, §4 Roll an agent update out again). Written by web, read by the gateway, which sends `Id` with the offer of that release until `ValidUntil` (at most a day, check constraint). Deleted with the endpoint, and by the workers 30 days after it expired. |
| **Policy** | `Id`, `ClientId?`, `Name`, settings, `UpdateRing` (`preview`/`standard`/`delayed`, default `standard`), `MaxOutputBytes` (1-200 MiB, default 50 MiB, check constraint), `MaintenanceWindowsJson`, remote session settings (0.3.0): `RemoteConsentRequired` (default off), `RemoteConsentTimeoutSeconds` (10-300, default 30), `RemoteBannerVisible` (default on), `RemoteClipboardEnabled` (default on), `RemoteIdleTimeoutMinutes` (5-480, default 30), `RemoteMaxFileBytes` (1 MiB-10 GiB, default 10 GiB), `RemoteConsentTitle?`, `RemoteConsentMessage?`, `RemoteConsentAllowLabel?`, `RemoteConsentDenyLabel?` (0.8.0: the texts of the consent prompt, 60, 400 and 20 characters, null is the default), `StorageScanIntervalHours` (0.6.0: 0, 6, 12, 24, 72 or 168, default 24, check constraint) | Agent behaviour: intervals, patch behaviour, update ring (0.2.1, §4 Agent update), script permissions and **script approval required**, the job output cap (0.2.1, §4 Job), remote session rules (0.3.0; consent and banner apply to remote control on workstations only, the clipboard to remote control on every endpoint; the signer puts what applies into the session token), maintenance windows. `ClientId` null = global. |
| **ClientPolicy**, **SitePolicy**, **EndpointPolicy** | `ClientId` / `SiteId` (key with `AppliesTo`: `All`, `Server` or `Workstation`) / `EndpointId` (key), `ClientId`, `PolicyId`, `Source` (`Manual`/`ClientTemplate`, not on the endpoint), `CreatedAt` | The policy of a client, site or endpoint (client and endpoint level from 0.6.0). A client or site holds one for every endpoint (`All`) or one per class; an endpoint one. The most specific one that is for the endpoint's class applies, else the default policy. Global or same-client policies only (constraint triggers). |
| **PatchPolicy** | `Id`, `ClientId?`, `Name`, `Description?`, `Engine` (`Action1`, `Fleeto`; 0.9.0, default `Action1`), `AppliesTo` (`All`, `Server`, `Workstation`), `Enabled`, `ScheduleKind` (`Weekly`, `MonthlyDay`, `MonthlyWeekday`), `WeekDays`, `MonthDay` (1-31), `MonthWeek` (1-4), `MonthWeekday`, `StartMinute` (0-1439), `EndpointLocalTime`, `Scope` (`All`/`Filtered`), `UpdateSources[]`, `UpdateTypes[]`, `Severities[]`, `ExcludedNames[]`, `ExcludedVendors[]`, `RequireApproval`, `InstallDelayDays` (0-90), `AutoReboot`, `RebootMessage`, `RebootMessageText?`, `RebootTimeoutMinutes` (1-1440), `RetryHours` (1-168), `AutoInstallAgent`, `TurnOffWindowsUpdate` (0.7.0), `LinuxSecurityOnly`, `IncludeDrivers`, `MicrosoftUpdate` (default on), `TurnOffDistributionUpdates`, `InstallTimeoutMinutes` (30-1440, default 240), `RandomDelayMinutes` (0-720, default 30) (0.9.0, engine `Fleeto`), `RebootMaxPostponeMinutes` (0-1440, with `RebootTimeoutMinutes` at most 1440), `RebootTitle?` (60), `RebootPostponeLabel?`, `RebootNowLabel?` (20) (0.9.0, `PATCHING.md` §17, engine `Fleeto` only), `ServerWarningMinutes` (5-240, default 15: the warning of a server, 0.9.0, `PATCHING.md` §17.8), `FeatureUpdateMaxVersion?` (such as `26H2`, null = off), `FeatureUpdateDelayDays` (0-365, default 30) (0.9.0, `PATCHING.md` §18.6, engine `Fleeto` only), `CopiedFromId?` | When and how the patch management product installs updates (0.6.0), handed to Action1 as a scheduled automation per client (§4, Patch policies). Every option is one the Action1 API offers; the allowed filter values are Action1's own (`PatchPolicyRules`). The exception is `TurnOffWindowsUpdate`, which the Fleeto agent carries out itself (§4, Automatic Windows Update off). `Engine` (0.9.0, `PATCHING.md` §2) says who installs: only a policy of engine `Action1` becomes an automation; which engine an endpoint can have at all is `PatchEngineRules` (C#, SQL and EF Core, kept equal by a test), so one endpoint is never patched by both. A policy of engine `Fleeto` (0.9.0 step 4) runs in rounds the workers write (§4, Patching by Fleeto); it refuses the options only Action1 has (sources, vendors, approval, its agent, the update type Feature Updates) and has options of its own. `ClientId` null = global, immutable (trigger). Check constraints on every range. |
| **ClientPatchPolicy**, **SitePatchPolicy**, **EndpointPatchPolicy** | as the policy links, with `PatchPolicyId` and the class slot `AppliesTo` | The patch policy of a client, site or endpoint (0.6.0), per class like the policy; the most specific one for the endpoint's class applies, and without any Fleeto schedules nothing for the endpoint. |
| **ClientMonitoringTemplate** | `ClientId`, `MonitoringTemplateId`, `Source`, `CreatedAt` | A monitoring template for every endpoint of the client (0.6.0). Monitoring templates add up over the levels: those of the client, the site and the endpoint all apply. |
| **MaintenanceRecord** | `Id`, `ClientId`, `SiteId?`, `EndpointId?`, `StartedAt`, `EndsAt?`, `EndedAt?`, `StartedByName?`, `Reason?` | One period of maintenance mode on a client (no site or endpoint), a site or an endpoint (0.6.0), written only by the trigger `fleeto_maintenance_record` on the maintenance columns of the three tables, so every writer leaves one. `EndedAt` is set when the period was ended by hand or replaced; one that ran to its end time keeps it null and ended at `EndsAt`. Kept 13 months after it ended; deleted with its client, site or endpoint. The History tab of an endpoint shows its own, its site's and its client's. |
| **MaintenanceWindowOccurrence** | `PolicyId`, `WindowIndex`, `StartsAt`, `EndsAt`, `AppliesTo`, `Name?` | Occurrences of the policy's maintenance windows (0.2.0), stored 8 days ahead (§4, Maintenance windows). Deleted with the policy. |
| **MonitoringTemplate** | `Id`, `ClientId?`, `Name`, `AppliesTo` (0.6.0: `All`, `Server`, `Workstation`), `ForClients`, `ForSites`, `ForEndpoints` (0.6.0) | Named set of `CheckDefinition`s with thresholds and alert rules. `ClientId` null = global. A template for one class runs none of its checks on the other, on top of the class of each check. `For*` say where it can be linked (at least one, checked by a constraint); linking elsewhere is refused, also in a client template, and a level it is linked on cannot be switched off. |
| **CheckDefinition** | `Id`, `ClientId?`, `MonitoringTemplateId?`, `EndpointId?`, `Type`, `Interval`, `Thresholds`, `FailuresBeforeAlert`, `SuccessesBeforeResolve` (0.9.0), `AppliesToClass`, `OperatingSystem` (0.6.0: `All`, `Windows`, `Linux`), `Enabled` | Interval from seconds to monthly. Owned by exactly one of a monitoring template or one endpoint (check constraint). An endpoint-only check carries the endpoint's `ClientId` (composite foreign key) and runs whatever the endpoint class. A template check limited to an operating system skips endpoints of the other (and macOS); only a type that runs on both can be limited, and an endpoint whose platform is not known yet runs it. Same rule in C# and SQL (`CheckCatalog.MatchesOperatingSystem`, `OperatingSystemSql`). `SuccessesBeforeResolve` (1 to 100, asked 2026-12-16): OK results in a row before an open alert resolves, so a value around a threshold keeps one alert open instead of opening and resolving one (with a notification) again and again; 3 by default for CPU, memory and disk space, 1 for every other type so a daily script check does not wait days (`CheckCatalog.DefaultSuccessesBeforeResolve`). Set on the definition only, not adjusted per endpoint. |
| **EndpointMonitoringTemplate** | `EndpointId`, `ClientId`, `MonitoringTemplateId`, `CreatedAt`, `CreatedBy?` | An extra monitoring template for one endpoint, on top of those of its client and site. Global or same-client templates only (constraint trigger). |
| **EndpointCheckOverride** | `EndpointId`, `CheckDefinitionId`, `ClientId`, `Disabled`, `IntervalSeconds?`, `FailuresBeforeAlert?`, `OverrideThresholds`, `WarningThreshold?`, `CriticalThreshold?`, `Comment?`, `DisabledComment?` | Adjusts one template check for one endpoint. Unset values inherit the template, so the template stays linked. `OverrideThresholds` replaces both thresholds as a pair, so "no threshold" can be an override too. Template checks only (constraint trigger). `Comment` (0.9.0): the reason of the adjustment, a ticket number and an explanation of at most 500 characters; every save of the overrides needs one, a revert to the template included, and it goes into the audit entry with its text. It is shown on the Checks tab when the pointer rests on "adjusted for this endpoint", and is null when nothing is overridden. `DisabledComment?` (0.9.0): the reason `Disabled` was switched on, with the same rules, kept apart so neither reason replaces the other; shown on "Disabled on this endpoint", cleared when the check is enabled again, which needs no reason. |
| **CheckState** | `EndpointId`, `CheckDefinitionId`, `Target`, `ClientId`, `Status`, `Value?`, `ConsecutiveNonOk`, `ConsecutiveOk` (0.9.0), `LastResultAt`, `ResetAt?` | Current evaluated state per check and target, maintained by the workers. "Re-run requested" while `ResetAt` is later than `LastResultAt`. States of checks that no longer apply are removed on the hourly sweep. |
| **CheckRunRequest** | `Id`, `ClientId`, `EndpointId`, `CheckDefinitionId`, `Reset`, `RequestedBy`, `RequestedAt`, `ExpiresAt`, `ResetAppliedAt?`, `DeliveredAt?`, `Outcome?` (`expired`, `not_applicable`, `not_managed`) | A technician's "Run now" or "Reset and run" (§4). Kept 7 days. |
| **ClientTemplate** | `Id`, `Name`, `PolicyId?`, `ServerPolicyId?`, `WorkstationPolicyId?`, `PatchPolicyId?`, `ServerPatchPolicyId?`, `WorkstationPatchPolicyId?`, monitoring templates of the client (**ClientTemplateMonitoringTemplate**), sites (**ClientTemplateSite**) each with the same six and monitoring templates | Blueprint used at client creation. Linked, not copied: later changes apply to every client using it; a site in it has links of its own or follows the client; a technician can make an independent copy. Global policies, patch policies and monitoring templates only (constraint triggers). Its links on the client and its sites carry `Source = ClientTemplate`: a technician can replace them (the link becomes their own), not remove them, and detaching the client makes them all manual. |
| **Script**, **ScriptVersion** | `Id`, `ClientId?`, `Name`, `Description`, `Language` (`PowerShell`, `Batch`, `Shell`, `Bash`), `CurrentVersionId`, `SuccessExitCodes[]`, `InfoExitCodes[]`, `WarningExitCodes[]`, `ErrorExitCodes[]` (0.6.0: what its exit codes mean; a code in one list at most, at most 100 together, check constraint; not versioned or approved); version: `ClientId?`, `Number`, `Body`, `Sha256`, `TimeoutSeconds`, `AuthorUserId`, `ApprovedByUserId?`, `ApprovedAt?`, `ApprovedSha256?` | `ClientId` null = global, immutable (trigger); a version carries the client of its script (constraint trigger). To give a script to every client or another client, a user copies it (0.9.0, decided 2026-12-04, `ScriptService.CopyAsync`): a new script with the name, description, language, exit codes and current version of the original as its version 1, by that user and not approved; the original keeps its tasks and checks. Saving a changed body or timeout creates a new version; the language is fixed. A version is approved only when approver and author differ and `ApprovedSha256` equals `Sha256` (check constraint). |
| **AutomationTask** (0.6.0) | `Id`, `ClientId?`, `Name`, `Description?`, `ScriptId`, `RunAs`, `AppliesTo`, `Enabled`, `ScheduleKind` (`None`, `Once`, `Daily`, `Weekly`, `Monthly`), `TimeZone`, `StartDate`, `StartMinute`, `EndDate?`, `Every` (1-365), `WeekDays`, `MonthDay` (1-31), `RepeatMinutes?` (15-720), `TriggerCheckIds[]` (at most 20), `OnManaged`, `RandomDelayMinutes` (0-720), `CatchUp`, `Overlap` (`Skip`, `Wait`), `AlertOnFailure`, `AlertSeverity`, `UpdatedByName` | Library scripts that run by themselves as steps (§4, Tasks). `ClientId` null = global; a task of a client runs global scripts or ones of its client (constraint trigger) and is linked within its client. `ScriptId` and `RunAs` are kept equal to the first script step, so the build before steps still runs on the schema (expand; dropped in a later release). A script a task or a step runs cannot be deleted (foreign keys, checked at the end of the statement). Written by web only. |
| **AutomationTaskStep** (0.6.0, steps) | `Id`, `AutomationTaskId`, `ClientId?` (the task's, trigger), `Position` (1-20, unique per task), `Kind` (`Script`, `Restart`), `ScriptId?`, `RunAs`, `ContinueOnFailure`, `SuccessExitCodes[]` (alpha.23, no longer written: moved to the script by the migration `ScriptExitCodes` and read only for a job without an exit status; dropped later), `RestartWaitMinutes?` (5-240) | The steps of a task in order. A script step has a script and no wait; a restart step a wait and no script (check constraint). Written by web only; the ids stay when steps are reordered, so a run in progress follows them. |
| **ClientAutomationTask**, **SiteAutomationTask**, **EndpointAutomationTask** (0.6.0) | `ClientId` / `SiteId`, `ClientId` / `EndpointId`, `ClientId`, `AutomationTaskId` | Where a task runs; the links add up. Never a task of another client (constraint triggers). |
| **MonitoringTemplateAutomationTask** (0.6.0) | `MonitoringTemplateId`, `AutomationTaskId`, `ClientId?`, `CreatedAt` | A task that runs on every endpoint that gets the template. `ClientId` is the client of the template or the task (null when both are global); a template and a task of two clients are never linked (constraint trigger `TR_MonitoringTemplateAutomationTasks_Client`). |
| **AutomationTaskState** (0.6.0) | `AutomationTaskId`, `LastOccurrenceAt?`, `NextOccurrenceAt?`, `AlertsSeenUntil`, `ManagedSeenUntil`, `ScheduleHash` | The workers' position per task. Written by the workers only. |
| **AutomationTaskRun**, **AutomationTaskRunTarget** (0.6.0) | run: `Id`, `AutomationTaskId`, `ClientId`, `Trigger` (`Schedule`, `CheckAlert`, `Managed`, `Manual`), `OccurrenceAt`, `InitiatedByName`, `CheckName?`, `InitiatedByUserId?` (a run by hand, steps); target: `RunId`, `EndpointId`, `ClientId`, `DueAt`, `ValidUntil`, `State` (`Pending`, `Started`, `Skipped`), `JobId?` (the job of the current step), `Reason?`, `OutcomeHandledAt?`, `FinishedAt?`, `Outcome?` (`Succeeded`, `Failed`, `Cancelled`), `HasWarning` (0.6.0: a step ended with a warning exit code; a column of its own so the build before it still reads `Outcome`) | One run per client and start, one target per endpoint. A scheduled occurrence runs once per client (unique index). Only web writes a run by hand and only such a run names a user; what started a run never changes (trigger `TR_AutomationTaskRuns_Origin`). Deleted with the task, and after the job retention. |
| **AutomationTaskStepRetry** (0.9.0) | `Id`, `RunId`, `EndpointId`, `ClientId`, `AutomationTaskId`, `TaskStepId`, `RequestedByUserId`, `RequestedByName`, `RequestedAt`, `JobId?`, `HandledAt?`, `FinishedAt?`, `Reason?` | A user asked to run one step of a run again on one endpoint (§4, Tasks). Written by web only, for a user and a step of the task of the run; what was asked never changes, the workers only add the job once and close it, and a closed one stays closed (trigger `TR_AutomationTaskStepRetries_Origin`). One open per endpoint of a run (unique index). Deleted with its run target. |
| **EndpointRestart** (0.9.0) | `Id`, `EndpointId`, `ClientId`, `DueAt`, `RequestedByUserId`, `RequestedByName`, `RequestedAt`, `State` (`Planned`, `Started`, `Completed`, `Failed`, `Cancelled`), `JobId?`, `Reason?`, `ClosedAt?` | A restart a user planned (§4, Restart now and Restart later). At most one open per endpoint (unique index; a failed one stays open until it is dismissed). Only web plans one, for a user, and only cancels or dismisses; the workers only start it and record how it ended; what was planned never changes and a closed one stays closed (trigger `TR_EndpointRestarts_Origin`). Deleted when the endpoint moves to another client, and 90 days after it closed. |
| **Job** | `Id`, `ClientId`, `EndpointId`, `BatchId`, `Type` (`Script`, `Action1Agent`, `Action1AgentRemoval`, `Restart`, `PatchInstall` 0.9.0), snapshot of the script (`ScriptId?`, `ScriptVersionId?`, name, version number, `Language`, `ScriptSha256`, `TimeoutSeconds`, `MaxOutputBytes`), `RunAs` (`service`/`logged_on_user`, 0.2.1), `RunAsAccount?` (the user the agent reported, 0.2.1), `RunAsUserId?` and `RunAsChosenAccount?` (the user the technician chose, 0.2.2), `ValidUntil`, `InitiatedByUserId`, `State` (`pending_signature`, `queued`, `running`, `succeeded`, `failed`, `expired`, `refused`, `lost`, `cancelled`), `RefusalReason?`, `Payload`, `Signature`, `SigningKeyId`, `DeliveredAt?`, `StartedAt?`, `CompletedAt?`, `Result?` (`exited`, `timed_out`, `refused`, `failed_to_start`, `interrupted`), `ExitCode?`, `ExitStatus?` (0.6.0: `Success`, `Info`, `Warning`, `Error`, what the exit code meant by the script's lists when the job ended; set by the gateway once, with the result, and only for `exited`: check constraint and trigger), `OutputState` (`none`, `receiving`, `complete`, `incomplete`), `OutputTruncated`, per stream announced chunks, bytes and SHA-256 | One row per endpoint. Idempotent by `Id`. Never delivered or executed after `ValidUntil` (at most 7 days after creation, check constraint). `State` describes execution, `OutputState` describes the output; they move independently. The snapshot keeps the history readable after the script changes or is deleted. `TaskId?`, `TaskRunId?` and `TaskStepId?` (0.6.0) name the task, run and step of a job of a task; they only become empty when those are deleted (trigger), and a step runs at most once per run and endpoint (unique index; `TaskStepId` has no foreign key, so a deleted step stays named) except for a retry: `TaskRetryId?` (0.9.0) names the retry a user asked for, one job per retry (unique index), and never changes. `PatchDeploymentId?` and `PatchDeploymentTargetId?` (0.9.0) bind an installation job by Fleeto to the endpoint of its deployment: only that type carries them, web writes one only for a deployment of engine `Fleeto` the same user started (`TR_Jobs_PatchOrigin`), at most one per target and `PatchAttempt` (unique index; 2 only for a round that a restart of the endpoint interrupted, `TR_Jobs_PatchAttempt`, `PATCHING.md` §20), and the binding never changes (`TR_Jobs_PatchBinding`); `Interruption?` (`AgentStopped`, `EndpointRestarted`) says what interrupted it, written only by the gateway; fleeto-signer composes the body from the deployment. |
| **JobOutputChunk** | `ClientId`, `JobId`, `Stream` (`stdout`/`stderr`), `Sequence`, `Data`, `ReceivedAt` | Unique on `JobId`, `Stream`, `Sequence`. Protocol in §4, Job output. |
| **SigningRequest** | `Id`, `ClientId?`, `Kind` (`Job`, `RemoteSessionToken`, `AgentEnrollment`, `AgentRenewal`, `AgentRecovery`, `GatewayCertificate`, `AgentConfig`, `WatchdogCertificate`), `SubjectId`, `RequestedBy`, `State`, `RefusalReason?` | Written by web, gateway or workers (who may create which kind is a database trigger), processed by the signer. |
| **License** | `Id`, `CustomerName`, `Fqdn`, `ManagedEndpointCount`, `ExpiresAt`, `SignedDocument` (encrypted) | One per instance. Verified offline with the Steaan license public key baked into the build. Grace period of 14 days after `ExpiresAt`. |
| **AgentRelease** | `Version`, `ManifestSha256`, `InstalledAt`, `IsCurrent`, `PausedAt?`, `PausedByUserId?`, `PausedByName?`, `ReleasedToAllAt?`, `ReleasedToAllByUserId?`, `ReleasedToAllByName?` | One row per release the gateway loaded (0.2.1). `InstalledAt` starts the ring delays; at most one `IsCurrent` (unique filtered index). Paused and released to all by admins in Settings, Agent updates, each audited. |
| **ApiKey** | `Id`, `Name`, `SecretHash`, `AllClients`, `CreatedByUserId`, `CreatedByName`, `CreatedAt`, `ExpiresAt?`, `LastUsedAt?`, `RevokedAt?`, `RevokedByUserId?`, `RevokedByName?` | Public API key (0.2.1), read-only. The id is part of the token; only the SHA-256 of the secret is stored (check constraint: 64 hex characters) and the token is shown once. Limited to the clients in **ApiKeyClient** (`ApiKeyId`, `ClientId`, deleted with either side) when `AllClients` is false, so a key whose clients are all deleted sees nothing. Never deleted: revoked keys stay for the audit trail. Web only (grants). Format in §6. |
| **RemoteSession** | `Id`, `ClientId`, `EndpointId`, `Kind` (`RemoteControl`/`RemoteBackground`), `Component` (`agent`/`watchdog`, the serving service), `StartedByUserId`, `StartedByName`, `Reason?`, `CreatedAt`, `StartedAt?`, `EndedAt?`, `EndReason?` | Every session (0.3.0), whether it connected or not. Kept 13 months, then removed with its participants and actions; the audit log keeps its own entries. |
| **RemoteSessionParticipant** | `Id`, `SessionId`, `ClientId`, `EndpointId`, `UserId`, `UserName`, `Reason?`, `State` (`Requested`, `Signed`, `Connecting`, `Connected`, `Ended`, `Refused`, `Failed`), `BrowserPublicKey` (32 bytes, check constraint), `TokenPayload?`, `TokenSignature?`, `SigningKeyId?`, `SignedAt?`, `ValidUntil?`, `IpAddress?`, `CreatedAt`, `ConnectingAt?`, `ConnectedAt?`, `EndedAt?`, `EndReason?`, `RevokedAt?` | One technician's connection to a session, with its own single-use token (§4 Remote session). `ConnectingAt` needs a signature (check constraint). Web writes it, the signer signs it, the gateway claims, connects and ends it, the workers end what never connected. `RevokedAt` (0.6.0): web found that the user may no longer reach the endpoint (a group changed); the signer refuses it, the gateway no longer claims it and ends the connection. |
| **RemoteSessionClaim** | `Id`, `ClientId`, `EndpointId`, `UserId`, `UserName`, `Reason?`, `Kind` (`ProxmoxWeb`, `SynologyWeb`), `SecretHash` (32 bytes), `CreatedAt`, `ExpiresAt`, `ClaimedAt?`, `ClaimedFrom?`, `ClaimedBy?`, `Problem?` | The Proxmox web interface (0.8.0, `PROXMOX-WEB.md`): a session that waits for Fleeto Connect. The secret of the fleeto-connect: link, stored as its SHA-256, is claimed once within 50 seconds; only then are the `RemoteSession` (kind `ProxmoxWeb` or, for the Synology web interface, `SynologyWeb`) and the participant, with the id of the claim and the key of Fleeto Connect, written. Web writes it; the workers remove it after a day. |
| **EndedSignInSession** | `SessionId`, `UserId`, `EndedAt` | A browser session somebody signed out of (after 0.9.1, §5 Signing out). Kept two days, written by web alone; `RemoteSessionClaim` and `RemoteSessionParticipant` name the session they came from (`SignInSessionId?`), so they end with it. |
| **Dashboard** | `Id`, `Name` (unique), `Description?`, `Priority` (unique), `PublishedLayout?` (jsonb), `DraftLayout?` (jsonb), `PublishedVersion`, `PublishedAt?`, `PublishedBy?`, `CreatedAt`, `UpdatedAt`, `UpdatedBy?` | A dashboard of the instance (0.8.0, `DASHBOARDS.md`), designed in Settings. The layout holds tiles of the catalog and their settings, never data; tile scopes name clients, sites and tags by id. Only web reads and writes it. |
| **DashboardRole** | `DashboardId`, `RoleId` | A role whose users see the dashboard; the first published dashboard in priority order linked to one of a user's roles is the one it sees (`DashboardRules.Pick`). |
| **DashboardVersion** | `DashboardId`, `Version`, `Layout` (jsonb), `PublishedAt`, `PublishedBy` | A published layout; web keeps the last 20, so one can be made the draft again. |
| **ColumnLayout** | `Id`, `Name` (unique), `Description?`, `Priority` (unique), `Columns` (text[]), `CreatedAt`, `UpdatedAt`, `UpdatedBy?` | A column layout of the endpoint list (0.8.0): keys of the column catalog `EndpointColumns` in the order they show. Holds no data. Only web reads and writes it. |
| **EndOfLifeRelease** | `Product`, `Release`, `Label`, `EndOfLifeOn?`, `ExtensionUntil?`, `LatestBuild?`, `ReleasedOn?` (0.9.0), `FetchedAt` | End-of-life dates per release from endoflife.date (0.8.0), replaced per product by the workers. Synology DSM is in the code. Instance-wide, public data. |
| **EndOfLifeSource** | `Product`, `LastAttemptAt?`, `LastSuccessAt?`, `LastChangedAt?`, `FailingSince?`, `ReleaseCount`, `Problem?` | The fetch state per product (0.8.0). |
| **EndOfLifeReport** | `Id`, `CreatedAt`, `Scheduled`, `RequestedByUserId?`, `RequestedByName?`, `Day`, `PeriodMonths`, `DataAsOf?`, `Notified` | One run of the end-of-life report (0.8.0); kept 13 months. |
| **EndOfLifeReportCount** | `ReportId`, `ClientId`, `SiteId`, `Status`, `Endpoints` | Managed endpoints per site and status of a report, so supported endpoints need no row; visible only with the whole site. |
| **EndOfLifeReportRow** | `ReportId`, `ClientId`, `SiteId`, `EndpointId`, `Hostname`, `OsName`, `Product?`, `Release?`, `ReleaseLabel?`, `Status`, `EndOfLifeOn?`, `ExtensionUntil?`, `ExtensionCounted` | A managed endpoint of a report that is not supported for long any more, as it was that day; deleted with the endpoint. |
| **EndOfLifeRefreshRequest** | `Id`, `RequestedAt`, `UserId`, `UserName`, `HandledAt?`, `ReportId?`, `Problem?` | "Refresh now" and a changed extension mark; web inserts, a trigger notifies `fleeto_end_of_life`, the workers run the report. Kept 30 days. |
| **ColumnLayoutRole** | `LayoutId`, `RoleId` | A role whose users see the layout; the first layout in priority order linked to one of a user's roles applies (`ColumnLayoutRules.Pick`), otherwise `EndpointColumns.Default`. |
| **DashboardDailyCount** | `ClientId`, `Day` (UTC date), `Warning`, `Critical`, `CountedAt` | Alerts opened per client and day for the dashboard charts, counted by the workers every 10 minutes (`DashboardCountService`) and kept 400 days, also after the alerts are gone. Client-owned. |
| **RemoteSessionAction** | `Id`, `SessionId`, `ParticipantId?`, `ClientId`, `EndpointId`, `Time`, `Action`, `Target`, `Detail?` | An action inside a remote background session as the endpoint reports it (file, service or process action with its target; written from 0.3.0 step 2). Terminal content is never stored. |
| **CheckResult** | `Time` (ingest), `ClientId`, `EndpointId`, `CheckDefinitionId`, `Status`, `Value`, `Payload`, `ProcessesJson?` | TimescaleDB hypertable, compressed; the workers drop old days (§5, The clock of the VPS). Deduplicated per endpoint and agent batch sequence number. `ProcessesJson` (0.6.0): the process list of a CPU or memory usage result, null for every other result; a partial index covers the rows that have one. Holds user names (personal data), kept as long as the raw results. |
| **Alert** | `Id`, `ClientId`, `EndpointId`, `CheckDefinitionId`, `Severity`, `State`, `AcknowledgedBy`, `HeldUntil?`, `HeldAt?`, `HeldBy?`, timestamps | Deduplicated per endpoint and check. On hold while `HeldUntil` is in the future (§4, Alert hold). Resolved ones are kept 13 months, or what Settings, Notification channels says (`retention.resolved-alerts-months`, 1 to 60, 0.9.1), then deleted with their comments; one that is not resolved is never deleted. |
| **InventorySnapshot** | `EndpointId`, `ClientId`, `ReceivedAt`, `Hash`, hardware facts, `DisksJson`, `NetworkInterfacesJson`, `SoftwareJson`, `ServicesJson`, `Action1AgentId`, `Desktop`, `WindowsUpdate`, `PackageInfoJson`, `TimeZone`, `DistributionUpdates` (0.9.0) | Latest inventory, one row per endpoint. `Desktop` (0.6.0): `graphical`, `none` or empty (an agent older than 0.6.0), see *Remote control only where there is a desktop* in §4. `Action1AgentId` (0.4.0): the id of the Action1 agent installed next to the Fleeto agent, read on the endpoint itself and indexed, so patch state is matched on it instead of on the host name. `ServicesJson` (0.2.0): name, display name, start type and state per service (at most 2,000), used to pick the service of a service check; for a monitoring template the services of the most recent 1,000 inventories of its endpoints are offered. `TimeZone` (0.9.0): the IANA or Windows name the agent reports, for rounds in endpoint time; `DistributionUpdates` (0.9.0): where unattended-upgrades or dnf-automatic stand (`turned_off`, `kept`, `none`, `untouched`). |
| **CheckResultHourly**, **CheckResultDaily** | `EndpointId`, `CheckDefinitionId`, `Target`, `Bucket`, `ClientId`, `MinValue?`, `MaxValue?`, `SumValue`, `ValueCount`, `ErrorCount`, `NoResponseCount` | Check history rollups (0.2.0), maintained by the workers with the evaluation, kept 13 months. Deleted with their endpoint or check. |
| **AlertActivity** | `Id`, `ClientId`, `EndpointId`, `AlertId`, `Kind` (acknowledged, held, hold ended, resolved), `Comment`, `UserId?`, `UserName`, `Time`, `HeldUntil?` | What a user did with an alert and why (0.6.0): the comment is required for acknowledge, hold and resolve (at most 1,000 characters), optional for ending a hold. Never changed; deleted with the alert. The audit entry of the action holds the length of the comment, never its text. |
| **Note** | `Id`, `ClientId`, `EndpointId`, `AuthorId`, `AuthorName`, `Body` (markdown, at most 20,000 characters), `CreatedAt`, `UpdatedAt`, `EditedAt?` | Endpoints only (site notes were dropped). Managed endpoints only. The author edits, an admin deletes. Searchable once logs and search are built (ROADMAP, Not yet scheduled). A Servicedesk ticket reference is not yet scheduled (ROADMAP, Not yet scheduled). |
| **StorageScan** | `Id`, `ClientId`, `EndpointId`, `AgentScanId` (unique per endpoint), `Volume`, `Filesystem`, `TotalBytes`, `FreeBytes`, `ReceivedAt` (stamped by the gateway), `AgentStartedAt?`, `DurationMs`, `Method` (`Mft`, `Walk`), `Complete`, `Error?`, `FileCount`, `FolderCount`, `RequestId?`, `FoldersJson`, `FilesJson` | One storage scan of one drive (0.6.0, §4 *Storage analysis*): the 300 largest folders (path, size on disk, files and folders below it; root first) and the 50 largest files (path, size on disk, modified), never the whole tree. Paths are personal data. Kept daily for 30 days, then the first scan of each week per drive for 13 months. Managed endpoints only. |
| **StorageScanRequest** | `Id`, `ClientId`, `EndpointId`, `Reason` (`Technician`, `DiskFree`), `RequestedByUserId?`, `RequestedByName`, `RequestedAt`, `ExpiresAt`, `DeliveredAt?` | "Scan now" (1 hour to reach the agent) or a Disk free check in warning (12 hours). Kept 7 days. |
| **PatchScan** | `Id`, `ClientId`, `EndpointId`, `AgentScanId` (unique per endpoint), `ReceivedAt`, `AgentStartedAt?`, `DurationMs`, `Tool` (`apt`, `dnf`, `windows_update`), `Problem?`, `RestartRequired`, `UpdateCount` (at most 2,000), `Truncated`, `RequestId?`, `AgentVersion`, `Source`, `SourceServer` (Windows: `windows_update`, `microsoft_update` or `wsus` with its host and port), `UpdatesJson` (jsonb, `PatchScanUpdate`), `ProcessedAt?` | One patch scan of the Fleeto agent (0.9.0, `PATCHING.md`), stored by the gateway once per scan id before the ack, at most 200 per endpoint a day, and turned into patch state by `PatchScanWriter` in the workers (woken by `fleeto_patch_scans`, catching up every minute). The newest per endpoint is kept, older processed ones go after 7 days. |
| **PatchRoundState** | `PatchPolicyId` (key), `CheckedUntil`, `ScheduleHash`, `UpdatedAt` | How far the workers looked for rounds of a patch policy of engine Fleeto (0.9.0 step 4): occurrences after `CheckedUntil` are still to start; a new policy or schedule counts from then. Gone with its policy; written by the workers only. |
| **PatchScanRequest** | `Id`, `ClientId`, `EndpointId`, `RequestedByUserId`, `RequestedByName`, `RequestedAt`, `ExpiresAt`, `DeliveredAt?`, `CompletedAt?` | "Scan now" on the Patches tab (0.9.0): a trigger notifies `fleeto_patch_scan_requests`, the gateway delivers it once to a live managed agent within 15 minutes, and the workers complete it when a scan arrives after its delivery. Kept a day. |
| **EndpointPatchScanStatus** (`PatchScanStatuses`) | `EndpointId`, `ClientId`, `Phase` (Idle, Running, Refused, Interrupted), `Refusal?`, `RequestId?`, `StartedAt?`, `UpdatedAt` | Where the patch scans of an endpoint stand as its agent last said (0.9.0, `PATCHING.md` §19): one row per endpoint, written by the gateway only when it changes, for the Patches tab and nothing else. Goes along when the endpoint moves to another client. |
| **InstanceHealthSample** | `Id`, `Time`, `CpuPercent?`, `Load1?`, `Cores?`, `MemoryTotalBytes?`, `MemoryAvailableBytes?`, `SwapTotalBytes?`, `SwapFreeBytes?`, `DiskTotalBytes?`, `DiskFreeBytes?`, `DatabaseBytes`, `DatabaseConnections`, `DatabaseMaxConnections`, `DetailJson` | Instance health (0.6.0, §4): one measurement every 5 minutes, kept 30 days. Host values are of the whole VPS and null where the platform has no /proc. `DetailJson`: the 15 largest tables and the instance facts. No personal data. Workers write, web reads. |
| **InstanceHealthIssue** | `Id`, `Key`, `Component`, `Severity`, `Title`, `Detail`, `OpenedAt`, `UpdatedAt`, `ResolvedAt?` | A problem of the VPS or the instance (0.6.0, §4). At most one open per `Key` (unique partial index). Not an `Alert`: it has no client or endpoint. Resolved issues are kept 90 days. |
| **GatewayHeartbeat** | `Id` (1), `BootId`, `StartedAt`, `SweptAt`, `Agents`, `Watchdogs`, `PreviousBootId?`, `PreviousSweptAt?`, `PreviousAgents` | The heartbeat of the gateway (0.9.0, §4 Online state and last seen): one row, updated every 10 seconds by the running gateway with the time of its last sweep, taken over by a new run. Web and the workers read it to show last seen and to find a stopped gateway. |
| **GatewayOutage** | `Id`, `Cause` (`GatewayStopped`, `GatewayRestarted`, `MassDisconnect`), `StartedAt`, `EndedAt?`, `AlertsFrom?`, `ConnectedBefore`, `Endpoints`, `Clients`, `BootId?`, `EndedByBootId?` (unique) | A central outage (0.9.0, §4): written only by the workers; holds back the offline and service alerts of the endpoints it disconnected until `AlertsFrom`, and is one instance health problem. Kept 90 days after it ended. |
| **PerfMinute** | `Minute`, `Id`, `Component`, `Kind`, `Key`, `SubKey`, `Count`, `Errors`, `Sum`, `Min`, `Max`, `Histogram` (`integer[]`), `Bytes`, `DbCount`, `DbMs`, `ExternalMs` | The performance monitor (0.7.0, §4): one flow of one component in one minute, written by the component itself in one binary COPY per minute. A TimescaleDB hypertable (1-day chunks, dropped by the workers) where the extension is installed. `Kind`: Interaction, Http, Db, WorkerRun, External, AgentMessage, JobDispatch, Relay, Signing, Broadcast, Notification, Exception, Connection, Circuit, Batch, and in Diagnose Statement (key: fingerprint, sub key: source) and NPlusOne (key: source, sub key: fingerprint, value: repeats in one unit of work). `Key` is a route template, type name or fixed name, never a value; at most 300 keys per kind and minute per process, the rest under `__other__`. `Histogram`: counts per bucket of the fixed log-linear set in `PerfHistogram`, trailing zeros left out, so histograms add up. `TR_PerfMinutes_Component` lets each role write only rows of its own name. Kept 7 days (setting). |
| **PerfHour** | as **PerfMinute** with `Hour` and `PeakCount` | The minutes of a finished hour added up by the workers, rebuilt whole per hour (idempotent), watermark `perf-rollup`. Kept 90 days (setting). |
| **PerfRuntimeMinute** | `Id`, `Minute`, `Component`, `Version`, `Level`, `CpuPercent`, `CpuPercentMax`, `Cores`, `WorkingSetBytes`, `HeapBytes`, `GcPauseMs`, `AllocatedBytes`, `ThreadPoolThreads`, `ThreadPoolQueue`, `LockContentions`, `Exceptions`, `Connections`, `DbPoolBusy`, `DbPoolIdle`, `DbPoolMax`, `DbPoolTimeouts`, `OverheadMs` | The runtime of one component in one minute (0.7.0), from samples every 10 seconds. CPU is a share of the whole machine. `Connections`: open circuits (web) or connected agents and watchdogs (gateway). `OverheadMs`: what the monitor itself cost. Own rows only (trigger). |
| **PerfHostMinute** | `Minute`, `Cores?`, `CpuPercent?`, `StealPercent?`, `IowaitPercent?`, `Load1?`, memory and swap, `DiskLatencyMs?`, `DiskUtilizationPercent?`, disk total and free, `ThrottledPercent?` | The VPS in one minute (0.7.0), read by the workers from /proc and the cgroup. Shared by every instance on the VPS. |
| **PerfEvent** | `Id`, `Time`, `Component`, `Kind`, `Key`, `SubKey`, `DurationMs`, `DbCount`, `DbMs`, `ExternalMs`, `Failed`, `Statements?` | A slow interaction, request, worker run, agent message or signing request kept on its own (above the setting, 1 second), at most 200 a minute per process. `Statements` (Diagnose): its three heaviest statements as `fingerprint count ms`. Kept 14 days. |
| **PerfFingerprint** | `Component`, `Hash`, `Sql`, `Callers` (`text[]`), `FirstSeen`, `LastSeen` | A statement one component measured in Diagnose (0.7.0 step 2): its fingerprint, its normalized text (every literal a `?`) and up to five methods that sent it. Upserted once a minute by the component itself (`TR_PerfFingerprints_Component`). Kept as long as the hour rows. |
| **PerfStatementSnapshot**, **PerfDatabaseSnapshot**, **PerfTableSnapshot** | statements per query id; database counters and the sessions (active, idle, idle in a transaction, waiting for a lock, the longest of each, 0.7.0 step 2); per table size, scans, dead rows, last vacuum and analyze, hypertable chunks and policies | Cumulative counters as PostgreSQL reports them (0.7.0), every 15 minutes (statements, database) and hourly (tables), every 5 and 15 minutes in Diagnose; the page takes the difference between the snapshot before a period and the last in it, and says so when there is none before it. Kept 30 days. |
| **PerfMarker** | `Id`, `Time`, `Kind` (`Deploy`, `Manual`), `Label` | A moment on the timeline (0.7.0): a deploy marker when the workers start on a new version, or a manual one an admin added, its label stored through the redactor. |
| **PerformanceSettings** | `Id` (1), `Json`, `UpdatedAt`, `UpdatedBy?` | The settings of the monitor (0.7.0) as JSON (`PerformanceSettings` in Core): level, the end of Diagnose, its default and longest length and its snapshot intervals, collectors switched off, slow event threshold, snapshot intervals, retention, thresholds that differ from their default. Not secret, so not in the encrypted settings store; read by all four components. |
| **NotificationChannel** | `Id`, `Name`, `Type` (`Email`, `Webhook`), `Recipients`, `WebhookFormat?` (`Generic`, `Slack`, `Teams`), `WebhookHost?`, `EncryptedWebhook?`, `MinimumSeverity`, `NotifyOnResolve`, `Enabled`, `AllClients`, `InstanceHealth` (0.6.0), `PendingApprovals` (0.9.0) | Instance-wide, admins only. Routing (0.2.0): all clients or the clients in **NotificationChannelClient** (`NotificationChannelId`, `ClientId`, deleted with either side), plus minimum severity and resolves. `InstanceHealth`: the channel also receives instance health problems (§4). `EncryptedWebhook` holds URL and signing secret, bound to the channel id (§5). The type cannot change. |
| **OutboxEmail**, **OutboxWebhook** | `Id`, recipient or `NotificationChannelId`, `Category`, content or `Payload`, `Attempts`, `NextAttemptAt`, `SentAt?`, `LastError?` | Written in the transaction that changes the alert; delivered by the workers (§4, Alert notifications). Sent rows kept 30 days, given up rows 90 days. |
| **Integration** | `Id`, `Type`, `Enabled`, `Region?`, `EncryptedCredentials`, `CredentialName`, `Status`, `StatusMessage?`, `LastAttemptAt?`, `LastSuccessAt?` | One external product per instance (unique on `Type`, 0.4.0). Credentials are ciphertext bound to the row, see §5; `CredentialName` is the client id, for display. `Region` is the Action1 region, which decides the base URL. `FollowClients` and `FollowMessage?` (0.6.0): Action1 follows the clients and sites (§4, Following clients and sites) and why that last failed. `RemovalRequestedAt?` and `RemovalRequestedByName?` (0.9.1): somebody asked to remove it and the workers first delete its automations; only web writes them, and the workers may delete an integration only while they are set (`TR_Integrations_Removal`). |
| **IntegrationMapping** | `Id`, `IntegrationId`, `ClientId`, `ExternalTenantId`, `ExternalTenantName`, `SyncedName`, `PatchReadAt?`, `PatchReadError?`, `PatchReadFailingSince?` (after 0.9.1) | One external tenant (Action1 organization, Sophos tenant) maps to one client, and a client to one tenant: both unique per integration. Client-owned, so deleting the client removes it. `SyncedName` (0.6.0): the tenant name Fleeto last brought the tenant in step with; set to the tenant's own name when the mapping is made, so following clients renames every mapped tenant to `[CODE] Name` once and then again only when the client is renamed. `PatchRead*`: when the patch state of the organization was last read as a whole, why the last read failed and since when. `AgentInstallerConfirmedSha256?`, `AgentInstallerConfirmedAt?`, `AgentInstallerConfirmedByName?` (0.9.1): the client, tenant and installer link an admin confirmed, as a hash, written by web only (`TR_IntegrationMappings_InstallerConfirmation`; §9, Installing the Action1 agent). |
| **IntegrationAutomation** | `Id`, `IntegrationId`, `ClientId`, `ExternalTenantId`, `PatchPolicyId`, `ExternalAutomationId?`, `SyncedHash`, `NextRunAt?`, `ReadAt?` (0.6.0), `SyncedAt?`, `LastError?`, `CreateStartedAt?`, `RemovalFailedAt?` (0.9.1) | The Action1 automation of one patch policy for one client (0.6.0), unique per integration, client and patch policy. No foreign key to the client or the patch policy on purpose: the row is how the workers find the automation to remove after either is gone. Written by the workers only; web shows `LastError` on the patch policy. `IntegrationMapping.OtherAutomationsJson` and `OtherAutomationsReadAt` hold the automations of the organization Fleeto does not manage, for the warning on the client. |
| **IntegrationSiteGroup** | `Id`, `IntegrationId`, `ClientId`, `SiteId`, `ExternalTenantId`, `ExternalGroupId`, `SyncedName`, `MembersHash`, `MembersSyncedAt?` | The Action1 endpoint group of one site while the integration follows clients (0.6.0), unique per site. Deleted with its site (composite foreign key on `SiteId`, `ClientId`). Web reads, the workers write. |
| **AgentUninstall** | `Id`, `ClientId`, `ClientCode`, `EndpointId`, `Hostname`, `Fingerprints[]`, `RequestedByUserId`, `RequestedByName`, `RequestedAt`, `ExpiresAt`, `Payload?`, `Signature?`, `SigningKeyId?`, `SignedAt?`, `RefusalReason?`, `AcceptedAt?`, `AcceptedBy?` | The uninstall of a deleted endpoint's agent (0.6.0, §4). Written by web with the deletion, signed by the signer, answered through the gateway, removed by the workers after 30 days or a week after the answer. Not client-owned: it outlives its endpoint and client. `TR_AgentUninstalls_Binding` keeps what web wrote and the signer signed. |
| **IntegrationOperation** | `Id`, `IntegrationId`, `Kind` (`CreateTenant`, `DeleteTenant`, `DeleteGroup`, `MoveEndpoint`, `RemoveEndpoint`), `TargetClientId?`, `ExternalTenantId`, `ExternalGroupId`, `ExternalEndpointId`, `Name`, `Attempts`, `LastError?`, `NextAttemptAt`, `ClaimedByEndpointId?`, `ConfirmedAt?`, `ConfirmedByUserId?`, `ConfirmedByName?` | What the product still has to do for a client or site that was created or deleted (0.6.0). Written by web in the transaction of the change, done by the workers, dismissed by an admin. On `CreateTenant` `ExternalTenantId` is the tenant with only the client's name that an admin decides about, and `ConfirmedAt` the choice for a new one (0.9.1). Not client-owned: a deletion outlives its client; a tenant waiting to be created goes with its client (`TargetClientId`, cascade). `ClaimedByEndpointId` names the endpoint a move or, after 0.9.1, a removal is for. A `NextAttemptAt` in the year 9999 means that Fleeto decided not to carry it out (after 0.9.1). |
| **EndpointPatchState**, **EndpointMissingUpdate** | `EndpointId`, `ClientId`, `ExternalEndpointId`, `ExternalTenantId`, `Coverage`, `MissingCritical`, `MissingOther`, `RebootRequired`, `ProductLastSeenAt?`, `ProductAgentVersion`, `UpdatedAt`, `AutomationId?`, `ScheduledPolicyId?`, `ScheduledSince?` (0.6.0), `Engine` (`Action1`, `Fleeto`), `ScanTool`, `ScanProblem?`, `ScanFailingSince?`, `ScanSource`, `ScanSourceServer` (0.9.0), `DetailAttemptedAt?` (after 0.9.1); per update `ExternalUpdateId`, `Name`, `Vendor`, `Version`, `InstalledVersion`, `ReleaseDate?`, `KbNumber`, `UpdateType`, `ApprovalStatus`, `Severity`, `Cves` (0.6.0: the fields of `versions[0]` in Action1's answer), `RebootNeeded` (unused, kept for rollback), `FirstSeenAt?`, `Advisory`, `Origin`, `Held`, `Removal`, `SizeBytes?`, `Downloaded`, `IsDriver`, `IsFeatureUpdate` (0.9.0) | Patch state per endpoint as the product last reported it (0.4.0), replaced on every sync and never kept as history. Detail rows exist only for endpoints that miss something. From 0.9.0 also the state of a patch scan of the Fleeto agent (`Engine` `Fleeto`, external ids empty, `ProductLastSeenAt` the last scan that read the updates): a row the next scan still reports keeps its id and `FirstSeenAt`; a Linux update gets its severity, CVEs and advisory from the open vulnerability findings it fixes; a scan that read nothing keeps the rows and counts of the scan before it, and a state whose scans never read the updates is counted nowhere as compliant. The patch state alert opens when the last scan that read the updates (or, before any did, the first that failed) is older than 7 days while the endpoint is online, when scans keep failing for 2 days, and when the first scan did not arrive within 2 days: until it does, a state that only holds `ScanFailingSince` records since when Fleeto waits, shown and counted nowhere. For engine `Action1` `ScanProblem` and `ScanFailingSince` (after 0.9.1) say what Action1 left out and since when; whether a state says something about now is one rule (`PatchStateRules`, §9). |
| **PatchDeployment** | `Id`, `ClientId`, `BatchId`, `ExternalTenantId`, `ExternalDeploymentId`, `Scope` (`AllMissing`, `Specified`, `PatchPolicy`), `AutoReboot`, `State` (`Requested`, `Running`, `Completed`, `Failed`, `Abandoned`), `StatusMessage?`, `RequestedByUserId`, `RequestedByName`, `RequestedAt`, `StartedAt?`, `CompletedAt?`, `PolledAt?`, `StartAttemptedAt?` (0.9.1), `PatchPolicyId?`, `ExternalAutomationId`, `FollowUntil?` (0.6.0), `Engine` (`Action1`, `Fleeto`), `SecurityOnly`, `RoundAt?` (0.9.0), `AllowRestartPostpone` (0.9.0 §17, default on), `WarnServerUsers` (0.9.0 §17.8, default on), `FeatureUpdate` (0.9.0 §18.6) | One deployment of updates (0.4.0 step 3), always within one client, because the product runs it per tenant; scope `PatchPolicy` is a scheduled run of a patch policy, written by the workers (0.6.0). Web may only insert; the workers own every later change, so no state can be claimed that the product did not report. A deployment of engine `Fleeto` (0.9.0) is never handed to Action1: web writes it `Running` with an installation job per endpoint, and `FleetoDeploymentService` follows the jobs. A round of a patch policy of engine `Fleeto` (0.9.0 step 4) is scope `PatchPolicy` with `RoundAt`, the occurrence in UTC, unique per client and policy, and no user; where the policy allows a new version of Windows the same occurrence has a second one with `FeatureUpdate`, which waits for the first per endpoint; its targets have `DueAt` and get their jobs from the workers when their turn came. |
| **PatchDeploymentTarget**, **PatchDeploymentUpdate** | Target: `Id`, `DeploymentId`, `ClientId`, `EndpointId`, `ExternalEndpointId`, `Hostname`, `State` (`Pending`, `Running`, `Succeeded`, `Failed`, `Unknown`), `Message?`, `UpdatedAt`, `JobId?` and `Restart?` (`NotRequired`, `Required`, `Restarted`; 0.9.0, engine `Fleeto`), `RestartDueAt?`, `RestartPostponeLeftMinutes?` and `RestartPostponed` (0.9.0 §17: while the restart notice waits, read by the workers from the end of the running job's output; `Restart` stays `Restarted` meanwhile, so no enum value is added that the previous release could not read). Update: `Id`, `DeploymentId`, `ClientId`, `ExternalUpdateId`, `Name`, `Version` | One row per endpoint of a deployment (unique per deployment and endpoint, so a re-read updates it), and one per chosen package. The host name is a copy from the moment it started, so the history reads the same after a rename. `StepsReadAt?` (0.6.0): when the workers last read the endpoint's history from the product, cleared by every change of state. |
| **PatchDeploymentStep** | `Id`, `TargetId`, `ClientId`, `Position`, `Time?`, `Operation`, `Status`, `Details` | The history the product keeps for one endpoint of a deployment (0.6.0): Action1's "Automation History", such as "Deploy Update, Success, Installing 2026-09 .NET Framework Security Update (KB5126052)". Replaced as a whole on every read, deleted with its target (composite foreign key on `TargetId`, `ClientId`). Web reads, the workers write. |
| **PatchRequest** | `Id`, `ClientId`, `EndpointId`, `Kind` (`Sync`, `RemoveAgent`), `ExternalTenantId`, `ExternalEndpointId`, `RequestedByUserId`, `RequestedByName`, `RequestedAt`, `CompletedAt?`, `Failure?` | A sync or agent removal a technician asked for on one endpoint (0.6.0). Web inserts, the workers carry it out and write the outcome; kept 7 days, gone with its endpoint. |
| **User**, **Role** | `Id`, `Email`, `PasswordHash` (Argon2id), `TotpSecret` (encrypted), roles. Role (ASP.NET Core Identity `AspNetRoles`): `Id`, `Name`, `NormalizedName` (unique), `IsBuiltIn`, `Description?` (0.6.0) | The roles say what a user may do, together; what it may do it on comes from its groups (0.6.0). Admin, technician and read-only are built in; any other role is a custom role (see *Roles and permissions* below the table). |
| **RolePermission** | `RoleId`, `Permission` (key of the catalog, at most 100 characters; primary key on both, index on `Permission`) | One permission of a role (0.6.0), deleted with its role. For a custom role exactly what an admin gave it; for a built-in role written by every start from the code, so the signer reads every role the same way. Web writes, the signer and the workers read (grants). |
| **UserGroup**, **UserGroupMember**, **UserGroupRule** | UserGroup: `Id`, `Name`, `NormalizedName` (unique), `Description?`, `AllClients`, `IsDefault` (at most one, partial unique index), `CreatedAt`, `UpdatedAt`. Member: `GroupId`, `UserId`, `AddedAt`. Rule: `Id`, `GroupId`, `Kind` (`Include`/`Exclude`), `ClientId?`, `SiteId?`, `EndpointId?` (exactly one, check constraint; unique per group) | Groups of users (0.6.0, see *User groups and the scope* below the table). A group gives every client with exceptions (`AllClients`, exclude rules) or what its include rules name, minus its exclude rules. A rule is deleted with its target (cascade), a member with its user. `IsDefault` marks "All clients", which the update put every user that was not an admin in; a user added to another group leaves it. Admins are never members. Instance-wide data: web writes, the signer reads (grants). |
| **AuditEntry** | `Time`, `ClientId?`, `ActorId` (user or API key), `Action`, `TargetType`, `TargetId`, `Details` | Append-only; no update or delete path in code or DB grants. `ClientId` null for instance-wide actions. |

**Links on three levels (0.6.0, decided 2026-09-25).** A policy, a patch policy and monitoring templates can be linked to a client, a site and
one endpoint. For the policy and the patch policy the most specific link wins: the endpoint's over its site's, the site's
over its client's; without any link the default policy applies, and no patch policy at all. Each policy, patch policy and
monitoring template is for all endpoints, servers or workstations (`AppliesTo`, the class override counts), and a link only
counts for an endpoint of that class: one for servers never reaches a workstation, wherever it is linked. A client or site
holds one policy and one patch policy for every endpoint, or, with "Different for servers and workstations", one for servers
and one for workstations (the class slot of the link; decided 2026-09-26); an endpoint has one, for its own class. Within a level
the slot for the class wins. The default policy is for every endpoint (check constraint). Monitoring templates add up:
those of the client, the site and the endpoint all apply. The rule exists once in C# (`EffectivePolicyRules`), once as
SQL fragments for set-based statements in the gateway and the workers (`EffectivePolicyRules.PolicyIdSql`,
`PatchPolicyIdSql`) and once as an EF Core query (`EffectivePolicies.Query`), and a test proves the three agree; nothing
else composes it. Maintenance windows, the update ring, script approval, the job output cap, remote session rules,
heartbeat and offline alerts all follow the effective policy of the endpoint. Edited in one place per level: Edit client,
Edit site and Policies in the right-click menu of an endpoint, each showing what applies without a link of its own.

Templates are linked, not copied: a change to a monitoring template, policy or client template (adding or removing a check, for
example) applies immediately to every client, site and endpoint that uses it. A technician can make a copy of a template to give
one client its own variant; the copy is independent from then on.

**Client scoping rule.** Every table that holds client-owned data carries its own
`ClientId` column, even when the client could be derived through a parent (Endpoint through
Site, Job through Endpoint). This is deliberate defence in depth for an RMM: a query that
forgets a join still cannot leak across clients, and the global query filter works on every
table without joins. The redundant column cannot drift: it is part of a composite foreign
key to the parent (for example `Endpoint (SiteId, ClientId)` references
`Site (Id, ClientId)`, `Job (EndpointId, ClientId)` references `Endpoint (Id, ClientId)`),
so the database rejects a row whose `ClientId` differs from its parent's. `ClientId`
cannot change, with one exception:

**Moving an endpoint to another client** (0.9.0, decided 2026-12-12). A user with the permission Move endpoints to another client
(admins and technicians by default) and both clients as a whole moves an endpoint without enrolling it again. What the machine is and
measured goes along, with its license tier; what was done for the old client is deleted. The agent knows no client, only its endpoint id, its certificate and the instance
key, so a move touches nothing on the machine. It is one database function, `fleeto_move_endpoint` (`EndpointMoveSql`), in one
transaction, owned by the migrator and executable by web alone; the trigger on `Endpoints` refuses a new `ClientId` from anything else,
also from web itself. The function locks the endpoint, refuses while a job, deployment, task run or remote session is open or the
endpoint waits for approval, deletes what was done for the old client, and gives the rest the new `ClientId`:

| Goes along | Deleted |
|---|---|
| Certificates, configuration, component states, inventory, events, dedupe of batches | Jobs and their output, task runs and step retries, deployment targets |
| Own checks, check states, hourly and daily history | Alerts and their comments |
| Links and check adjustments of global policies, templates and tasks | Links, adjustments and history that belong to the old client alone; own checks that run a script of it |
| Patch state, missing updates, scans, vulnerabilities, end of life, storage scans | Remote sessions, waiting requests, enrollment tokens of the endpoint |
| A maintenance period that runs; notes when the user chooses it | Past maintenance periods, also one that ran to its planned end; notes otherwise; group rules that include the endpoint (an exclude stays) |

The composite foreign keys to `Endpoints` are `DEFERRABLE INITIALLY IMMEDIATE` for this and are checked before the function returns, so a
table it forgets makes the move fail instead of leaving a row behind; a test demands a decision for every new table. `CheckResults` has
no foreign key and is compressed: `EndpointMoveService` in the workers rewrites its rows a day at a time, newest first, for every
`endpoint-move:<id>` watermark the function writes. Until then nobody sees them. The gateway holds the client of a session in memory:
after the notification on `fleeto_revocations` (or the reload every minute) it closes a session whose certificate now belongs to another
client with `Reconnect`. What such a session still sends is refused by the foreign keys and not acknowledged, so the agent sends it
again. Web needs the permission `endpoints.moveclient` and the whole of both clients, applies the script approval guard, and audits
`endpoint.moved_client` under both clients. The audit log itself is not rewritten. **Accepted risk:** full control of web can move an
endpoint between clients, as it can already read and delete both. Tasks with the trigger "becomes managed" do not run because of a move.

**User groups and the scope** (0.6.0, decided 2026-10-14). An admin sees every client. Any other user sees what its groups give together, and
nothing without a group; the role still decides what it may do. A group gives every client, also the ones created later, except
the clients, sites and endpoints it excludes, or only what it includes (a client with all its sites and endpoints, a site with
all its endpoints, also the ones added later, or one endpoint), minus what it excludes. An exclude counts only inside its own
group, so the groups of a user add up. `UserAccessRules.Resolve` turns the groups into the `IClientScope` every query is
filtered on, when `CurrentUser` resolves the caller (cached for 5 seconds, like the roles): nothing is stored per user, so a new
client, site or endpoint, a move or a deletion is part of it at once and nothing has to be kept in step. The scope holds the
clients the user sees whole (`FullClientIds`), and for a client it sees part of the sites and endpoints of that part
(`SiteIds`, `FullSiteIds`, `EndpointIds`); only the clients that rules name below client level are expanded, so the arrays stay
small. The DbContext filters each table on its own level: a row of a client (its links, tags, mappings) is visible with any part
of the client, a row of a site with the whole client or the site, a row of an endpoint with the whole client or the endpoint; a
job output chunk follows its job, a deployment and its updates and steps the endpoints it targets, and an audit entry is visible
to a limited scope only for a whole client or one of its endpoints (never an instance-wide one). Writes follow the same levels
stricter: a row of an endpoint needs the endpoint, a row of a site the whole site, any other row of a client the whole client,
so part of a client never changes the client or a site as a whole (its name, links, tags, maintenance, a new site or enrollment
token). The audit entry, signing request and deployment an endpoint action writes need only the client. Instance-wide templates
(policy, patch policy, monitoring template) change only for a caller that sees all of everything they are linked to, checked by
`TemplateAccess` before it allows the write on that context; the default policy and scripts for every client only for a caller
that sees every client. A new client needs a group for every client (`IncludesNewClients`), which gives it whole from the moment
it exists. `GroupAccess.Reaches` answers the same question for one endpoint without the catalog; the signer asks it for the user
behind every job and remote session token, and a test keeps it equal to the scope. A change to a group or a role reloads the open
pages of its users (`fleeto_user_access`) and marks their remote session participants on endpoints they lost `RevokedAt`, which
the gateway ends at once and otherwise within a minute. So does moving an endpoint to another site, for the users of groups with a
rule on either site and the users connected to it (0.9.0). Deleting a user, resetting its two-factor authentication, setting its
password, unlinking it from Entra ID or linking it so that its password goes, and switching "Microsoft handles the second factor"
off (for every linked user) end every remote session connection of those users in the same transaction, whatever they still
reach (0.9.0, security review), and every link to a Proxmox or Synology web interface that Fleeto Connect did not finish opening (0.9.1):
the claim and its connection lock the same row, so none slips in between. API keys keep their own client restriction.
Every page resolves its caller again for each read and each change (`FleetoPageBase.CurrentCallerAsync`, at most 5 seconds old), so a page
that stays open never goes on with what the user had when it opened. The permissions of the administration of the instance count only with
every client, and a group for all clients gives that again once its last exclusion is gone; deleting that excluded client, site or endpoint
is refused when a member would get such a permission the caller does not hold (`GroupExcludeGuard`, after 0.9.1). A shared policy, patch policy,
monitoring template or task named by a client template counts as used at every client, because later clients get it (`TemplateAccess`).

**Roles and permissions** (0.6.0, decided 2026-10-14). What a user may do is a set of permissions: the union over its roles. The catalog is one
list in code (`Fleeto.Core.Domain.Permissions`): a stable key such as `remote.control` or `patches.deploy`, a group, a label,
a description and the permissions it needs (`checks.edit` needs `checks.view`), which the server checks when a role is saved.
The built-in roles are defined in code (`BuiltInRoles`): admin every permission, technician what admins and technicians could do
before 0.6.0, read-only every view outside Settings. They cannot be changed or deleted, only copied; `InstanceInitializer`
makes their `RolePermission` rows equal to the code on every start. A custom role holds exactly its stored rows, so a
permission a later release adds is off in it until an admin gives it; a key the code no longer knows is ignored. Web resolves
the permissions with the roles in `CurrentUser` (cached for 5 seconds) and from the database in the authorization handler of
the pages (`RequirePermission`), never from the cookie; every service method checks `Caller.Has` again. The permissions of
the group Administration are instance-wide: they count only for a caller whose scope is every client without exception, also
for an admin (a defence for a forged caller; a real admin always has that scope), so a user limited to clients cannot reach
further through a group, an API key or a user it creates. Nobody but an admin gives the admin role, changes an admin, or
creates, changes, gives or removes a role or a user with a permission it does not hold itself (`RoleAuthority`); the group editor
follows the same rule for every member it adds or removes, for every member when it changes the rules or All clients of a group,
and for every member of a group it deletes (0.9.0, security review). A change to a
role reloads the open pages of its users and revokes their remote session participants of a kind the role no longer allows,
as a change to a group does. fleeto-signer asks the database whether the user holds the permission of what it signs
(`ScriptCheckResolver.UserHasPermissionAsync`): `scripts.run`, `action1agent.install` or `action1agent.remove` for a job by
type, `remote.control` or `remote.background` for a session token, `endpoints.delete` or `clients.delete` for an uninstall,
and `scripts.approve` for the approver of a script version. Admin stays the one role outside groups; the break-glass rules of
0.5.0 still count admins.

Three kinds of tables:

- **Client-owned** (`ClientId` required): Site, Endpoint, AgentCertificate, Job,
  JobOutputChunk, Alert, Note, InventorySnapshot, RemoteSession, CheckResult, CheckState,
  CheckRunRequest, EndpointMonitoringTemplate, EndpointCheckOverride, CheckResultHourly, CheckResultDaily, StorageScan,
  StorageScanRequest,
  EndpointComponentState, IntegrationMapping, the policy, patch policy and monitoring template links of every level.
  Consistency by composite foreign key, as above. Two documented exceptions: CheckResult (the hypertable) has no
  foreign keys, for ingest speed and because compressed chunks and cascading deletes do not mix well; the gateway takes
  its ClientId from the endpoint row, and the workers purge results of deleted endpoints. IntegrationAutomation has no
  foreign key to its client, so the workers can still remove the automation in Action1 after the client is deleted.
- **Global or client-specific** (`ClientId` nullable, null = global): Policy, PatchPolicy,
  MonitoringTemplate, CheckDefinition, Script, ScriptVersion. A child always carries the
  same `ClientId` as its parent (a CheckDefinition that of its MonitoringTemplate, a
  ScriptVersion that of its Script), so a client-specific check or script is filtered like
  any other client data. PostgreSQL does not check a composite foreign key when one of its
  columns is null, so for these tables a constraint trigger enforces that child and parent
  `ClientId` are equal, null included. Tests cover both directions. An endpoint-only
  CheckDefinition has no template parent; its `ClientId` is required and kept equal to the
  endpoint's by a composite foreign key.
- **Instance-wide** (no `ClientId`): users, roles, API keys, client templates, license, agent releases,
  integrations, and SigningRequest and AuditEntry rows that concern no client (their
  `ClientId` is null).

## 3. Agents

- **One codebase, Go**: single static binary per platform, no runtime dependencies on the
  endpoint. Targets: Windows (service running as SYSTEM) and Linux (systemd unit running as root, 0.2.1), on amd64 and arm64. macOS is not
  supported for now and may come when there is demand (decided 2026-09-15); the code keeps building for it only so the
  platform abstraction stays honest.
  Proxmox hosts are Debian, so the Linux agent applies, plus optional Proxmox API
  integration for VM inventory.
- **VMware ESXi gets no agent**: monitored agentless through the vCenter/ESXi API from the
  workers, like every other integration.
- **Check catalog (0.2.0).** Every check type is described once in `CheckCatalog` (Core): label, platforms,
  parameters with their validation, how the value is judged (flag, higher or lower is worse, reachability)
  and its unit. Validation, evaluation, alert titles, the signed configuration and the check dialog all follow
  it. Types: CPU, memory, free disk space, service, uptime, ping, TCP port, HTTP(S) URL (with a second result
  for the certificate expiry), process, pending restart (Windows, Linux), file or folder (exists, missing,
  size, age), certificate expiry (Windows store or file), event log (Windows) and antivirus and firewall
  (Windows). Parameters end up in a signed configuration that runs as SYSTEM or root, so the server validates
  them strictly (no URL credentials, no option-like host names, no XPath or path tricks) and the agent checks
  them again. Network checks report -1 for no answer, which the server treats as critical; the agent never
  sends a status. Event log checks count events and never send messages (personal data). A check of a type
  an older agent does not know reports an error, shown as "could not run".
  A certificate check reads regular files only, never a named pipe or a device, for at most 30 seconds, and refuses a folder with more
  than 2,000 certificate files or more than 64 MB of them with an error: leaving some out in silence would hide an expired one.
- **Text in a result can come from a local user** (the name of a file, certificate or process). The agent makes it valid UTF-8 and cuts
  it above what the server keeps before the result is stored. A result that still cannot be sent is replaced by an error result of that
  check alone, so a check never keeps its last state in silence, and a stored batch that is too large for a message is dropped and logged.
- **Script check (0.2.0).** A check that runs a library script; the exit code is the value (judged by the workers by the exit
  codes of the script, 0.6.0: success and info OK, warning a warning, error critical; a code the script does not list: 0 OK,
  1 warning, any other code critical) and the first line of output, at most 200 characters, the
  detail. The check stores the script id and the script's language, copied when the check is saved (a
  script's language never changes), so the platform rule stays a rule on the check in C# and SQL. A global
  monitoring template only uses global scripts, a client's template or endpoint also scripts of that client,
  and a script that checks use cannot be deleted. The signer puts the script into the signed configuration
  (`CheckSpec.script`): the current version, or where the endpoint's policy requires approval the newest
  version approved by a current admin with two-factor authentication who did not write it, so a check keeps
  running the approved body while a change waits for approval. A script of another client, a deleted script,
  a policy without an approved version or more than 768 KiB of scripts in one configuration (0.9.1; 1 MiB before) sends the check
  without a script and with the reason, which the agent reports as "could not run". A new version, an
  approval, a rename or a change to an approver's roles or two-factor authentication is a configuration
  change with scope `Script`: every managed endpoint with a check using the script gets a new configuration.
  The agent verifies the body hash and language, runs at most two script checks at a time with a timeout of
  the version's timeout, at most 5 minutes and the interval (at least 60 seconds), in a protected directory it
  removes afterwards.
- Responsibilities: run local checks, stream results, execute signed jobs (scripts,
  installers such as the Action1 agent), send heartbeats, report inventory, self-update,
  serve remote control sessions (screen capture, input injection, clipboard sync).
- **A dead path is given up within 2 minutes** (0.9.0): the connections of the agent, the watchdog and the remote session relay
  to the gateway carry `TCP_USER_TIMEOUT` (Linux) or `TCP_MAXRT` (Windows) of 2 minutes (`gatewaynet`), the time the gateway
  waits for an agent with the default heartbeat before it drops the session. A live migration to a host behind another NAT, a
  new public address or a failover to another line leaves the connection open on the endpoint while nothing arrives and no
  reset comes back; the heartbeat keeps data in flight, so the connection ends within a heartbeat and 2 minutes and the agent
  connects again, instead of after the about 15 minutes Linux retransmits by itself.
- **A fatal error is kept** (0.9.0, after a crash on a server on 2026-12-17 whose cause was lost): the agent and the watchdog log to
  `logs/fleeto-agent-YYYYMMDD.log` and `logs/fleeto-watchdog-YYYYMMDD.log` in their state directories (7 days), and send a fatal
  error of the Go runtime (an unrecovered panic, a concurrent map write) with its stack trace to `fleeto-agent-crash.txt` or
  `fleeto-watchdog-crash.txt` next to them (`logging.CaptureCrashes`): a Windows service has no stderr, where Go writes it. The next
  start copies the report into the log (at most 32 KiB) and keeps it as `...-crash-previous.txt`. A stack trace holds function names
  and addresses, never payloads.
- **Trust anchors.** The agent trusts exactly three things, and nothing it receives over
  the network can add a fourth:
  - the **Steaan release public keys** (current and one standby), compiled into the binary:
    a self-update is installed only with a valid release signature;
  - the **instance CA certificate**, pinned at enrollment: the gateway must present a
    certificate from it;
  - the **instance signing public key**, pinned at enrollment: jobs, policies, check
    definitions and remote control session tokens are accepted only with a valid instance
    signature. There is no rotation of this key: an agent trusts another one only after it enrolled again
    (§5, After a leaked instance key).
- **Agent identity**: the private key is generated on the endpoint and never leaves it.
  Where a TPM is available the key is non-exportable in the TPM, which also stops a cloned
  VM image from carrying a working identity; elsewhere it is a file readable only by
  SYSTEM or root. Certificates live 90 days and renew automatically over the existing mTLS
  connection.
  - **Windows**: a CNG machine key (`Fleeto Agent Identity`), in the Microsoft Platform Crypto Provider when the
    endpoint has a TPM.
  - **Linux** (0.2.1): an ECDSA P-256 key created inside the TPM 2.0 (`/dev/tpmrm0`) under the owner storage key; what
    is stored is the key blob the TPM itself encrypted, which loads in no other TPM. Without a TPM the key is a PKCS#8
    file in the state directory, readable by root only.
- **Linux layout** (0.2.1): the binaries live in `/opt/fleeto-agent` (deliberately not under `/opt/fleeto`, which holds
  the instances of a Fleeto server), the state in `/var/lib/fleeto/agent` and `/var/lib/fleeto/watchdog`, root-only.
  Services are the systemd units `fleeto-agent.service` and `fleeto-watchdog.service`: `Restart=always`, started at
  boot, no sandbox (the agent runs checks, scripts and installers as root). They log to the journal and to their state
  directory. `fleeto-agent install` writes the units and enables them; `fleeto-agent uninstall` removes both, their keys
  and their directories. Service control, supervision and updates go through `systemctl`, so the agent needs no D-Bus
  library; a unit an administrator disabled or masked is reported and never started again by the other service.
- **Agent-only tier**: the agent still connects, heartbeats and reports inventory, but the
  gateway refuses to deliver jobs, policies, check definitions or remote control sessions to
  it. The agent itself also refuses them, so a bug on the server side cannot promote an
  endpoint by accident.
- **Scheduler lives in the agent** so checks run offline; results are queued on disk
  (bounded, oldest-first eviction) and flushed on reconnect. A batch is removed from disk
  only after the gateway acknowledges its sequence number. Every interval gets per-agent
  random jitter so 10,000 agents never fire in the same second.
- **Run now.** The server can ask the agent to run checks outside their schedule
  (`RunChecksNow`, §4). The message is not signed: it can only start checks of the applied,
  verified signed configuration and never add or change one, so a hostile gateway could at
  most cause extra runs. The agent bounds that: one manual run per check per 30 seconds, 20
  per minute in total, 100 ids per message; unknown ids and agent-only configurations start
  nothing. `InventoryRequest` follows the same reasoning.
- **Refresh (0.6.0).** The Refresh button of an endpoint reloads the page and, while the endpoint is online, sets
  `Endpoints.InventoryRequestedAt` (at most once a minute per endpoint, any user who can see it, also on an agent-only
  endpoint) and notifies `fleeto_inventory_requests`. The gateway sends `InventoryRequest` to the live agent when the
  stored request is under 5 minutes old and no inventory arrived after it, also after a resync of its notifications; the
  agent sends its inventory even when the hash did not change, and the page shows it when the gateway publishes the status.
- **Jobs (0.2.0).** Signed jobs are verified and run by `internal/jobs`. Each job has a directory
  in the protected state directory (`jobs/<id>`) holding the signed job, a started marker, the
  output chunks and the completion; files are removed as their acks arrive, the directory when the
  completion is acknowledged. Leftovers older than 7 days are removed, and at most 1,000 job
  directories exist, with a refusal text of at most 2,000 bytes, so a flood of refused jobs cannot fill the disk. The key id of a message
  is not signed, so a refusal repeats at most 128 characters of it, and the list of seen jobs takes at most 10,000 jobs without a valid
  signature. A message that is larger than the protocol allows is left out, so it never holds up what waits behind it. Scripts are written next to
  the job (PowerShell with a UTF-8 byte order mark, Batch as `.cmd`) and run with
  `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File`, `cmd.exe /d /s /c`,
  `/bin/sh` or `/bin/bash`. Enrolling again removes the jobs of the previous enrollment.
- **Watchdog service (0.2.1).** A second Windows service, `fleeto-watchdog`, a small separate binary
  (`cmd/fleeto-watchdog`) from the same Go codebase, running as SYSTEM with its own state directory. On Linux (0.2.1) it is
  the systemd unit `fleeto-watchdog.service`, running as root; everything below is the same on both platforms.
  - **Identity.** Its own key (platform key store `Fleeto Watchdog Identity`, TPM-backed where available) and its own
    90-day certificate for the same endpoint with the role *watchdog* (`AgentCertificate.Role`). The agent creates the key
    and sends the CSR over its own session (`WatchdogCertificateRequest`); the signer issues it only for an endpoint with a
    valid agent certificate, only for a key that differs from every agent key, at most 3 times a day, and revokes earlier
    watchdog certificates of the endpoint. The watchdog renews its certificate over its own session like the agent does;
    when it is missing or expires within 7 days, the agent requests a new one. Revoking or deleting the endpoint revokes both.
  - **Sessions.** The gateway keeps one agent session and one watchdog session per endpoint (the role comes from the
    allow list in the database, never from the agent), so both are connected without triggering the duplicate identity
    rule. A watchdog session only sends heartbeats, update reports and renewals, and from 0.3.0 receives remote background
    offers; it never receives configurations or requests, and no job but a recovery of the agent (0.9.0, §4 Recover agent), and a
    watchdog certificate cannot recover an expired certificate.
  - **Recover agent (0.9.0).** A user restarts either service from the right-click menu and the other one does it, also for a service
    that hangs while it still runs, which the supervision below leaves alone (§4 Recover agent).
  - **Supervision.** Every 30 seconds each service checks the other: a stopped service is started again with a backoff
    (30 seconds, doubling up to 10 minutes), a disabled service is left alone and reported, and supervision pauses while the
    binary is being replaced. The marker file `uninstalling` in the data directory stops both from restarting or installing
    each other during an uninstall. Each reports the other's service state in its heartbeat (`PeerStatus`).
  - **Health.** Each service writes `health.json` in its state directory (version, process id, connected, connected
    at). An installer uses it to decide whether a new version came up.
  - **Alerts.** "Agent service stopped" (`AgentStopped`) when the watchdog is online and the agent has not connected for
    the offline alert delay of the policy, with the severity of the offline alert; "Watchdog stopped" (`WatchdogStopped`,
    warning) when the agent is online and a watchdog that connected before has not. The offline alert means both are
    gone. All three are for managed endpoints only and respect maintenance.
  - **Updates.** The watchdog installs agent updates; the agent installs a missing watchdog and updates the watchdog once
    it runs the release itself. Both install a binary only when the release manifest that lists it carries a valid Steaan
    release signature (§4, Agent update).
- **Remote background (0.3.0).** Terminal, files, services and processes without touching the screen, served by the
  watchdog (`internal/remote`) so it also works when the agent is broken. The terminal runs as SYSTEM or root: PowerShell
  or cmd in a Windows pseudo console (ConPTY, Windows 10 1809 and Server 2019 or newer; Server 2016 gets the shell with
  redirected streams and line input, output converted from the console code page), the login shell (bash, else sh) in a
  pseudo terminal on Linux, each in a job object or its own session so closing it ends everything it started. At most 4
  terminals per session and 8 sessions per service. The watchdog has no configuration of its own: it serves a session only
  while the signed configuration the agent applied verifies against the pinned instance key and is managed. Same trust
  model as remote control (§4 Remote session); users with the permission remote background (admins and technicians by default), managed endpoints only, no policy switch. Every
  session and participant is recorded and audited (technician, endpoint, start, end, reason); terminal content never
  leaves the session. The file explorer works as SYSTEM or root in folders a local user may write, so it never follows a link
  a user planted (0.9.0, security review): copying, deleting, renaming, creating a folder and uploading open their folder one
  component at a time, each relative to the handle of the one before (`safeDir`: `NtCreateFile` with `FILE_OPEN_REPARSE_POINT`
  on Windows, `openat` with `O_NOFOLLOW` on Linux), refuse a junction, mount point or symbolic link on the way, and act
  relative to that handle; a link itself can be renamed or deleted, never what it points to. The listing marks links with
  their target, and the technician opens the target instead. Listing and downloading still follow links; they only read. "Copy output" (0.7.0) copies the whole terminal, the scrollback of 10,000 lines included, as plain text
  to the technician's clipboard: read from the buffer of xterm in the browser (`terminalLines`), lines xterm wrapped joined
  again, so nothing passes the server and nothing is audited, like text selected by hand. See §5 for the accepted risk towards
  script approval.
  - **Files** (0.3.0 step 2): browse the endpoint, download a file (streamed with flow control, at most the policy's file size
    cap, resumable from a byte offset after a reconnect; the endpoint starts sending when it answers, so the browser keeps frames
    of a transfer it does not know yet, and a download without acknowledgements for 2 minutes stops and closes the file), upload a file (written to a `.fleeto-part` file, then renamed), and
    create, rename, delete and copy within the endpoint. All over the same encrypted session; the watchdog acts as SYSTEM or
    root. A file is never stored on the server: the gateway only passes the ciphertext on.
  - **Library scripts in the terminal** (0.6.0): "Run script" in the session window picks a script of the library and the endpoint
    runs it in the terminal of the session, so its output shows as it comes and its prompts (Read-Host, `set /p`, `read`) can be
    answered; the open shell is closed first. Web offers only what a job may run there (managed, the platform, the client, and where
    the policy requires approval only an approved current version), only to the technician of a connected participant
    (`RemoteScriptService`), and writes `remote_session.script` with the script, version and hash. The browser sends the body over
    the encrypted session (`Open` with service `script`); the watchdog stages it like a job (`jobs.StageInteractive`: checked
    against its hash and language, in a protected directory for SYSTEM or root, in the job staging directory of the user
    otherwise), runs it without `-NonInteractive`, removes it when it ends and reports `terminal.script` (name, version, account,
    hash). As SYSTEM or root it gets a pseudo console or terminal like the shell; as the signed-in user it runs in that user's
    session, on Windows with redirected streams and line input (a pseudo console created by a service for a process in another
    session is not relied on), on Linux in a pseudo terminal handed to the user. Nothing is signed and nothing outlives the session:
    the script stops when the terminal closes. A watchdog before 0.6.0 does not announce `scripts` in its hello, and the window
    offers no Run script.
  - **Services** (0.3.0 step 2): list them and start, stop, restart or change the start type (the service control manager on
    Windows, systemctl on Linux). **Processes** (0.3.0 step 2): list them with a short CPU sample, memory and user, and end one.
  - Every file, service and process action is reported to the gateway over the watchdog's own control session
    (`RemoteSessionActionReport`), which writes a `RemoteSessionAction` (participant, action, target). The report comes from the
    endpoint, so the audit is authoritative, and it never carries a file's content. The relay carries the session ciphertext
    the gateway cannot read.
- **Remote control (0.3.0 step 3, Windows).** The screen, mouse and keyboard, served by the **agent** (not the watchdog), because
  it needs a process in the Windows session that the agent, as SYSTEM, can start. The agent runs `internal/screen`: a helper per
  session that captures the desktop (DXGI desktop duplication, GDI where that is not available), encodes it as H.264 or as changed
  tiles (step 5) and injects input, and the agent relays its frames over the same encrypted session as remote background. From step 4 the helper also shows the banner, several technicians share one
  session and helper, the agent service asks for consent and stages pasted files, and the clipboard of the session is served by a second
  process that runs as the user signed in on it (`fleeto-agent remote-clipboard`). Step 6 does the same on Linux with X11: the helper,
  the clipboard process and a consent process (`fleeto-agent remote-consent`) on the display of the console.
  Details in §4, Remote control.
- Reconnect with exponential backoff plus jitter.
- Wire format: protobuf over the WebSocket, one message per binary WebSocket frame (the frame is
  the length prefix), results batched. Never one HTTP request per check result. Contract:
  `src/Fleeto.Protocol/Protos/agent.proto`.
- Endpoint class detection: Windows Server / Linux without a desktop session (no display manager unit and no graphical
  default target) / ESXi guests flagged as servers → `server`; everything else → `workstation`. fleeto-signer fixes it when the agent
  enrolls (`DetectedClass`). What the agent reports later goes to `ReportedClass` and changes nothing: the endpoint shows that it differs, and
  the technician overrides the class by hand.

## 4. Key flows

**Enrollment.** Technician creates an enrollment token for a site (expiring, revocable,
optionally single-use, stored hashed). The UI produces a one-line install command per platform (Windows: PowerShell;
Linux: a POSIX shell command that runs through sudo where sudo exists and as it is in a root shell without it, such as
Proxmox VE (0.6.0; it refuses a user who is not root), which picks amd64 or arm64 from `uname -m` and runs the
installer from a directory under `/opt`, because `/tmp` is mounted without exec permission on hardened endpoints) that
embeds the instance FQDN, the token and the SHA-256 fingerprint of the instance CA
certificate. The command downloads the agent from the instance itself, `GET /agent/download/<platform>-<architecture>`
(`windows-amd64`, `windows-arm64`, `linux-amd64`, `linux-arm64`), which the web image carries and serves without
sign-in, rate limited, and checks it before it runs it (see The first program is checked). The agent installs and generates its key pair → fetches `GET /v1/ca` from
`agents.<fqdn>` without sending anything secret and keeps only the CA certificate whose SHA-256
equals the install fingerprint (TLS stacks leave a self-signed root out of the handshake, so the
CA cannot come from the chain) → opens a new connection verified normally against that CA as
the only root and for the agent host name, and refuses to continue otherwise
→ sends a certificate signing request, signed with the token (see The token is never sent) → gateway checks that signature and
writes a `SigningRequest` → signer checks it again, issues a 90-day certificate from
the internal CA and records an `AgentCertificate` → the gateway returns the certificate, the
instance CA certificate and the instance signing public key over the same TLS connection,
with a signature of the instance CA key over the instance id, the key id and the signing public key
(`fleeto-instance-signing-key-v1`, ECDSA P-256, made by the signer; 0.9.0) → the agent pins the
signing public key only when that signature verifies against the CA it pinned by fingerprint, then
pins both and uses mTLS from then on. The TLS connection alone is not enough for the signing key:
it proves that the gateway holds a certificate of the CA, not the CA key, so without the signature a
compromised gateway could hand new agents a signing key of its own. The token
is marked used; the endpoint appears in the site as **agent-only**. The only first-use
trust is the install command itself, which the technician copies from the web UI over
HTTPS; tokens expire and are single-use by default to limit a leaked command.

**The first program is checked.** An installed agent verifies every update itself (§5), but the first one is started by the install command,
as administrator or root. So the command, and `install.ps1` of an Intune package, carry the public **install key** (RSA 3072, §5) and
download two more files: `/agent/download/manifest.json`, the release manifest, and `/agent/download/manifest.json.installsig`, its
signature by that key (base64, PKCS#1 v1.5 with SHA-256). They start the downloaded agent only when that signature verifies, the manifest
is one of Fleeto (`formatVersion` 1, no other `product`) and it lists the SHA-256 of the file for this platform and the component `agent`.
Anything else ends with the cause and the next step, and nothing is started. `install.sh` places both files in the release folder of the
instance, which web mounts read-only (`Release:Directory`, `/app/release`).
- The files are in a new folder that only administrators can change (Windows: below Program Files, closed for everybody but SYSTEM and
  Administrators before anything is written; Linux: `mktemp` below `/opt` with umask 077), so nobody swaps the agent between the check and
  the start.
- Windows calculates the signature in whole numbers (`BigInteger`, compared with the complete padded hash), because PowerShell writes a
  script that names .NET cryptography to a log every user can read, and the command holds the token. Linux needs `openssl`; without it the
  command refuses and names the package.
- The key is compiled into web (`FleetoInstallPublicKey`, Docker build argument `FLEETO_INSTALL_PUBLIC_KEY`). A build **without** the key
  gives commands and packages without the check, and the dialog says so. A build **with** the key never falls back: without the two
  files on the server the command refuses, and a key that cannot be read gives no command at all.
- What it does not do: a command proves that the agent is of a release of Fleeto, not that it is the newest one. Whoever controls the web
  address can serve an older signed release; the installed agent then only updates to newer ones. And somebody who controls web when the
  command is created controls the command itself; the check protects saved commands and packages, and a changed download.

**The token is on no command line.** Every user of an endpoint can read the arguments of the programs on it, on Windows also afterwards in
the log of PowerShell. So the Windows command runs in the PowerShell window it is pasted into, the Linux command goes to `sh` through its
input (`printf` is part of the shell), and both write the token to a file in the closed folder for `--token-file`. It is still one paste, and
the command may stay in the history of the administrator who pasted it (PSReadLine, `.bash_history`): only that user and administrators can read
that. A group policy that logs every PowerShell script block or transcript records it as well, where every user may be able to read it: use a
single-use token there, which is worthless after the installation. `--token` keeps working for commands made before.

**The token is never sent.** A token of the second format, `fet2_<id>_<secret>`, is the seed of an ed25519 key (SHA-256 over the context
`fleeto-enrollment-key-v1`, a zero byte and the 32 random bytes of the secret). Fleeto stores the public key with the hash (`EnrollmentTokens.PublicKey`), and the agent sends the id with
a signature (`fleeto-enroll-request-v1`) over its whole request: the certificate signing request, host name, operating system and version
(`EnrollSignedRequest`). The gateway therefore never holds something that enrolls another machine, and fleeto-signer refuses a request
that changed on the way, one for a key that already has a certificate, and the first format for a token that has a public key. .NET
(`EnrollmentTokens`) and Go (`enroll/request.go`) are kept equal by the same test values on both sides.
Tokens of the first format, `fet_<id>_<secret>`, were stored as a hash only, so they are sent as they are, as before. They cannot be converted.
Standard ones end by themselves within 30 days; an Enroll again token of the first format is refused, because it takes over an existing endpoint;
deployment tokens end 30 days after the first start on the new version (`InstanceInitializer.LimitFirstFormatTokensAsync`, which never makes
an expiry later). Until then Instance health (`enrollment.tokens`) and the token list ask for a new token and a rebuilt package. During
those 30 days the gateway still sees the secret of a deployment token when a device enrolls with it, which can only add waiting endpoints.

**Signed work of an earlier enrollment.** The signer returns the moment of the enrollment and the lowest configuration version that counts,
signed by the instance CA together with the instance, endpoint and certificate (`fleeto-enrollment-v1`). An agent refuses to enroll without
it, stores both, hands them to the watchdog, and from then on refuses a job without an issue time or issued before that moment
(`JobPayload.issued_at`, set by the signer) and a configuration with a lower version. An agent that enrolled before this existed has no such
moment and works as before. After a rollback to a release that writes no issue time, agents that enrolled in between refuse jobs until the
update runs again; monitoring and configurations keep working.

**Limits on enrollment (0.9.1).** The gateway stores no signing request that fleeto-signer would refuse: after the token was verified it
refuses a request without a host name, one that is too large (20 KB, a certificate signing request 16 KB) and one with a deployment token that
has `MaxPending` endpoints waiting. One token enrolls at most 120 endpoints a minute (429 with `Retry-After`), a fifth of what the signer
handles for the instance, so a leaked token never keeps other sites from enrolling. The signer checks everything again, and requests that wait
for the limit of their kind no longer hold up those of other kinds.
Connections to the agent port without a client certificate (enrollment, recovery, the CA) are limited (0.9.1, `AgentConnectionGuard`): 50 at
the same time per IPv4 address or IPv6 /48 and 1,000 in total, and after 30 seconds one gets no new request, only the answer it waits for.
A certificate that is not on the allow list (revoked, expired, of a deleted endpoint) counts as none; recovery and an uninstall fit in that
time. An agent with a valid certificate never counts there: its endpoint has 100 connections of its own, and revoking the certificate ends
all of them at the latest after 30 seconds. An old certificate request that waited for its rate limit is refused after a minute, the same
for every kind (`RefusedWhenOldKinds`), and the gateway stores no signing request above 20 KB. Renewals and watchdog certificates also have a
limit per endpoint: the gateway passes on 10 an hour of each, and the signer handles 20 (`SigningRateLimiter`) and refuses more at once.

**Deployment tokens and approval (0.9.0, decided 2026-11-30, `fleeto-deployment-tokens.md`).** For a package that installs the
agent by itself, such as a Win32 app in Intune during Autopilot, a technician with "Add endpoints" and the whole site creates a
**deployment token** (`EnrollmentTokens.Kind = Deployment`): no limit on uses, no expiry by default or one year, and a limit of
endpoints that may wait at once (`MaxPending`, default 25, 1 to 500; check constraint `CK_EnrollmentTokens_Kind`, which also keeps
it from being bound to an endpoint). No fresh TOTP (decided by the developer). The dialog shows the token once with `install.ps1` and
the settings of the Win32 app; the script holds no token but runs `fleeto-agent install --token-file token.txt`, because Intune writes
the install command line to its log on the device, and picks the architecture of Windows itself (Intune runs 32-bit PowerShell). The
agent reads the file (UTF-8 or the UTF-16 of Windows PowerShell 5.1, at most 4 KB, validated like `--token`) and never changes or
removes it. Enrollment is the flow above, with three differences in fleeto-signer: under the row lock of the token it counts the
endpoints of that token that wait and refuses at `MaxPending`; it creates the endpoint with `ApprovalState = Pending` and
`EnrolledWithTokenId`; and it audits `endpoint.enrolled_pending_approval`. A waiting endpoint has a certificate, connects, reports
its inventory and takes agent updates, and is **agent-only**, which already refuses every job, policy, check and remote session at
web, signer, gateway and agent; the check constraint `CK_Endpoints_PendingAgentOnly` keeps it agent-only whatever writes the row,
`EndpointTierService` refuses the switch, and the job, remote session and configuration handlers of the signer refuse a waiting
endpoint once more. The trigger `TR_Endpoints_Approval` (`EndpointApprovalSql`) lets only fleeto-signer create a waiting endpoint,
only web approve one (never the other way) and the workers delete only waiting ones. A user with **Approve endpoints**
(`endpoints.approve`, admins and technicians by default) and the whole site approves on the page Waiting for approval
(`/clients/approvals`, also linked from the endpoint list, the Summary tab, the dashboard tile and the notifications), optionally
moving the endpoints to another site of their client (with Move endpoints) and switching them to managed (with Switch the license
tier and a free license) in the same step: `endpoint.approved`, all or none. Rejecting deletes the endpoint with its certificates
(the gateway drops the connection, the agent can never connect again; it stays installed on the device) and audits
`endpoint.rejected` with host name, serial number, model and public address. Revoking a deployment token rejects what waits from it
when the user may approve. The workers (`EndpointApprovalLoop`, every minute) reject an endpoint that waited 14 days, as the system,
and tell the notification channels that chose "endpoints that wait for approval" about the new ones, one message per channel and pass.
Automatic approval and a check against the Microsoft tenant of a client are out, now and later (decided 2026-11-30): Fleeto is not
connected to those tenants.

**An installer built once keeps working (decided 2026-11-30).** An Intune package (or any saved install command) holds no agent: it holds
the instance address, the token and the CA fingerprint, and downloads the agent from `/agent/download/<platform>-<architecture>` when it
runs, which serves the agent of the release the instance runs. A device enrolled a year after the package was built gets the current
agent, and enrolled endpoints keep updating through their update ring; the Intune detection rule (the agent executable exists) stays
true across agent updates, so Intune never installs again. This is a compatibility promise: every later release keeps
`fleeto-agent install` with `--server`, `--token`, `--token-file` and `--ca-fingerprint` and their meaning, the download path and its
platform names, the shape of `install.ps1` that older dialogs produced (32-bit PowerShell, `$PSScriptRoot\token.txt`, the exit code of
the agent), and the gateway's `/v1/ca` and `/v1/enroll`. Breaking one is a breaking change that needs a decision in `CLAUDE.md`. A
package has to be rebuilt only when its token is revoked or expires, the FQDN of the instance changes, or the instance CA is replaced
(`InternalCertificateAuthority.CaLifetime`, 10 years). A package that checks the first program also pins the install key, so replacing that
key means building those packages again; packages and commands from before the check keep working without it. One exception (decided 2026-12-26): packages with a deployment token of the first format
are rebuilt once, within 30 days after the update that brought the second (Enrollment, above).

**Certificate renewal.** When two thirds of its lifetime has passed, the agent sends a new
CSR over its existing mTLS connection → signer issues a new certificate only if the current
one is not revoked → the old one expires on its own.

**Certificate recovery (0.2.0).** An agent that was offline past its certificate's end date (a laptop
in a drawer) notices the expiry on its own clock, or gets a 401 with `Fleeto-Certificate: expired` from
`/v1/connect` → it posts a CSR for the same key to `POST /v1/recover` over mTLS with the expired
certificate → the TLS handshake accepts a client certificate whose only chain problem is the leaf's own
validity period (never another CA, never an expired CA); every path decides again afterwards: a session
still needs a valid certificate → the gateway accepts the request only for a certificate on the allow
list's expired set (never revoked, expired at most 365 days ago), chained to an instance CA at a moment it
was valid, with the CSR key equal to the key the handshake proved → the signer checks on its own that the
key belongs to the endpoint's most recently issued certificate, that it was never revoked, has expired and
not longer than 365 days ago, then issues a new 90-day certificate and writes `certificate.recovered` →
the agent stores it and connects. When that answer never arrived, the agent asks again with the old certificate: the signer delivers the same new
certificate once more and issues no other, as long as it is the newest of the endpoint, valid, not revoked, for the same key and never
used to connect. A refused recovery keeps the old certificate and retries hourly.
Revoking the agent still stops a lost or stolen device, and an older copy of the identity can never come
back once a newer certificate exists.

**Enrolling again (0.2.0).** For an agent beyond recovery (more than a year offline, revoked by
mistake, a reinstalled machine) a technician chooses Enroll again on the endpoint → web creates a
single-use enrollment token bound to that endpoint, valid one day, and shows the install command once →
the agent enrolls with it (in foreground mode an agent whose certificate expired or was revoked may enroll
again as it is; the installed service has to be uninstalled first, `fleeto-agent uninstall`, and installed with
the new command) → the signer takes over the existing endpoint instead of creating one: every earlier
certificate is revoked (live sessions drop), the batch sequences are cleared because the new agent state
counts from 1, host name and OS facts are refreshed, jobs that were signed but not started are cancelled, the configuration gets a new
version, and tier, site, class, checks, alerts, notes and history stay → `endpoint.enrolled_again` in the audit log. Decided while building: the technician chooses the
endpoint; matching an unknown agent to an endpoint by key or state was left out, because an explicit,
audited choice cannot attach a machine to the wrong endpoint.

**Endpoint removal and agent revocation.** Technician clicks Revoke agent (for a stolen laptop, a
suspected clone) → `RevokedAt` is set on all of its certificates; or deletes the endpoint (a
decommissioned machine) → the endpoint and its certificate rows are removed → either way an audit
entry is written, the change is published as a database notification and the gateway closes the live
connection at once → every new connection checks the allow list: a certificate is accepted only when
it was issued, is not revoked and has not expired, so a deleted endpoint can never reconnect. An agent
that receives the Revoked disconnect stops all work: no checks, jobs, scans or remote sessions. The message is not signed, so it never
ends an agent for good: the agent, and the watchdog likewise, asks the gateway again every hour (plus up to 10 minutes by chance)
with a session in which it follows nothing but the acceptance, a disconnect and a verified uninstall command. A revoked certificate gets
401 every time, which the security monitor shows as a revoked certificate that is still in use; one that is valid is accepted, and the
agent starts again. An agent that was offline when it was revoked only ever gets 401 and keeps
retrying with backoff (at most every 5 minutes). A certificate that expires during a session closes it with `DISCONNECT_CODE_RECONNECT`,
and the agent recovers the certificate when it connects again.

**Uninstalling the agent of a deleted endpoint (0.6.0, decided 2026-10-13).** Deleting an endpoint, or a client, offers "Also
uninstall the Fleeto agent", checked by default. In the transaction that deletes the endpoint, web writes
an `AgentUninstall` (the client code, host name, the SHA-256 fingerprints of every agent and watchdog
certificate that could still connect, who deleted it, and an expiry 30 days later) and a signing request of
kind `AgentUninstall` whose payload binds the endpoint id and the user (`AgentUninstallRules.Binding`); the
endpoint itself is gone from every list at once. fleeto-signer signs an `UninstallCommand` (context
`fleeto-uninstall-v1`, instance, endpoint, uninstall id, valid until the expiry) only when the row still names
that endpoint and user, the endpoint no longer exists, and the user may delete endpoints or clients (`endpoints.delete`, `clients.delete`)
(`AgentUninstallHandler`); it is not refused for age, because the endpoint is gone either way. The gateway
loads the waiting rows with the allow list: a live session of such an endpoint is closed with
`DISCONNECT_CODE_RECONNECT` instead of Revoked, and a connection with one of its certificates opens only the
uninstall session (`AuthorizeUninstall`, then `RunUninstallAsync`): Hello is answered with `SignedUninstall`,
`UninstallAccepted` is recorded on the row (`AcceptedAt`, `AcceptedBy`) with an audit entry, and the session
closes with Revoked; 503 with Retry-After while the command is not signed yet. The agent and the watchdog
verify the command against the pinned instance signing key and start `fleeto-agent uninstall` in a process of
their own (Windows: a detached process, which the service manager does not stop with the service; Linux: a
transient unit through `systemd-run`, because stopping a unit kills its control group), which removes both
services, keys and files. They send `UninstallAccepted` only once that process was started, and it waits 3 seconds before it stops a
service so the answer still leaves. An agent from before 0.6.0 ignores the command and is closed with Revoked as before.
Settings, Agent uninstalls lists the waiting and recently removed ones, a waiting one with its expiry and a removed one
with the day the workers take it off the list; "Stop waiting" deletes the row. The
workers remove a row after its expiry, or a week after it was accepted. The gateway keeps the allow list in memory, loaded from the database at start,
updated on notification and fully reloaded every minute; a gateway that has not loaded it
accepts no agent connections. A revoked agent cannot renew and has to enroll
again with a new token.

**Duplicate agent identity.** A second connection with a certificate that already has a
live connection is refused → the endpoint gets an alert "Duplicate agent identity" → the
technician revokes the certificate and enrolls the copies again, each with its own
identity. The alert resolves on its own once it has been open for 24 hours without a new
duplicate connection (0.6.0): a copy that still runs keeps reconnecting and keeps it open.

**Online state and last seen (0.9.0, decided 2026-12-04).** Found in the performance report of 0.9.0-alpha.16: the two last-seen updates
of the gateway (`LastSeenFlusher`, every 10 seconds for every endpoint that sent something) took a quarter of the database time of the
instance, some 670 row updates a second at 10,000 endpoints. The gateway still follows every heartbeat in memory, but writes the row of
an endpoint only when its state changes, and proves with one heartbeat of its own that the endpoints it left online are still connected.
At rest there is no write per endpoint at all.

- **The endpoint row is written on a change of state only** (`AgentSessionManager`).
  - On connect: `IsOnline` (or `WatchdogOnline`) and the time.
  - When a session ends, by a closed connection or by silence (`heartbeat × 3 + 30 s`): offline, with the exact time of its last message
    as `LastSeenAt` or `WatchdogLastSeenAt`. Shutting down writes the exact last message of every session in one statement.
  - A disconnect whose write fails (database unreachable, pool exhausted) stays queued in memory and `OnlineStateWriter` tries it again
    every 10 seconds, under the lock of the endpoint; a session of the same service that connected meanwhile wins and drops it.
  - On start (`GatewayStore.StartRunAsync`), in one transaction: the heartbeat row is taken over by the new run, and every endpoint the
    previous run left online goes offline with the last sweep of that run as last seen (never earlier than what was stored).
- **The gateway heartbeat** (`GatewayHeartbeatWriter`). Every 10 seconds the gateway updates its row in `GatewayHeartbeats` (boot id,
  started at, swept at, connected agents and watchdogs; the previous run's boot id, last sweep and agents).
  - `SweptAt` is the time of the last sweep that closed silent sessions, set only at the end of that sweep: a gateway whose sweep hangs
    stops vouching, however well its timer ticks.
  - It goes over a connection the writer keeps open, outside the pool, so a full pool never makes the workers believe the gateway is
    gone. A failed write closes that connection, opens a new one on the next tick and asks for a reconcile.
  - The update names its boot id: a second gateway that took the row over makes the first one stop vouching (it logs an error).
  - The promise it carries: every endpoint that is online in the database had a message within its silence limit at the time of the
    sweep; one that had not, the gateway has marked offline itself.
  - The gateway role may insert and update this row (`DatabaseGrants`); web and the workers read it.
- **The workers check the gateway, not every endpoint** (`EndpointHealthService.CheckGatewayAsync`, every 30 seconds). The per-endpoint
  stale check is gone.
  - Without a heartbeat row (no gateway of 0.9.0 ran yet) nothing is judged.
  - A heartbeat older than 45 seconds (`GatewayOutageRules.HeartbeatStaleAfter`: four missed writes plus slack): every agent and watchdog
    still online goes offline, its last seen the `SweptAt` of the last heartbeat. That is the latest moment anyone can know of, and at
    most one silence limit later than the true last message: the honest upper bound.
- **Reconciling** (`AgentSessionManager.ReconcileAsync`, every minute and after a failed heartbeat). Both ways, for agents and
  watchdogs: a connected session the database has offline is set online again (the workers marked it while only the heartbeat could
  not be written), and an endpoint the database has online without a connection is set offline (a disconnect whose write was lost).
  Each change is made under the lock of its endpoint after checking the connection again, and only for rows whose last seen precedes the
  start of the pass, so it never races a session that opens or ends. A disconnect still queued is left to its own exact write.
- **What UI and API show as last seen** (`GatewayOutageRules.LastSeen`, `GatewayLiveness`).
  - An offline endpoint: the stored `LastSeenAt`, exact.
  - An online endpoint: the `SweptAt` of the live gateway heartbeat, at most some 10 seconds old, which the promise above makes true;
    read from one row. Without a live heartbeat nobody vouches for the connection and the stored value is shown.
  - The public API field `lastSeenAt` keeps its meaning; its description in `API.md` states this rule.
  - Not built: a coarse per-endpoint checkpoint for when the exact last message of an online endpoint must be known later. It would cost
    about 11 updates a second at 10,000 endpoints and is not needed for correctness.

*Central outages: one problem, not thousands of alerts.* When the cause of the disconnection is central, Fleeto opens one problem and no
offline alert for each endpoint it took down. The state itself is never hidden: an endpoint without a connection is offline at once,
with its honest last seen. Only the opening of its alert waits.

- **What counts as central.** Each outage is a row in `GatewayOutages` (cause, started at, ended at, alerts from, connected before,
  endpoints and clients affected, the boot ids), written only by the workers:
  - *Gateway stopped*: the heartbeat went stale. One per boot id. It ends when a heartbeat is alive again: at the start of the new run
    when the boot id changed, otherwise at that moment.
  - *Gateway restarted*: a run started within the last day whose restart no outage recorded yet (the workers did not see the gap, or
    were down themselves), from the last sweep of the previous run to the start of this one. A unique index on the boot id that ended it
    records each restart once. An update by `install.sh` restarts the whole stack and is recorded this way, so there is no separate update
    marker.
  - *Mass disconnect*: at least 50 endpoints of at least 3 clients, and at least 30% of what was connected, lose their connection within
    one minute while the gateway lives and no other outage lasts. This covers the host Caddy (agent traffic passes through it), the
    network of the VPS provider and anything else between the agents and the gateway; one or two clients losing their line is their own
    problem. It ends when 70% of what was connected is back, or after 30 minutes. Found from the endpoint rows (`UpdatedAt` within the
    minute, `LastSeenAt` within 6 minutes before it). The thresholds are a first choice, to be confirmed with the load test.
- **Its alerts wait** (`GatewayOutageRules.HoldsAlertSql`, in the candidate queries of Offline, Agent service stopped and Watchdog
  stopped, with a C# twin a test keeps equal). An endpoint whose offline time falls inside an outage (from 6 minutes before its start, as
  the last message precedes the disconnection, to its end) gets none of these alerts while the outage lasts, however long that is.
  - Once it ended, its alerts wait 5 more minutes (`AlertMargin`, from when the workers saw the end) for the agents to connect again
    with their backoff and jitter. The load test confirms the margin.
  - After the margin the usual rule applies (`OfflineAlertAfterMinutes` since `LastSeenAt`, maintenance), and the alert keeps the real
    offline time. The endpoints left are the ones with a problem of their own. An endpoint that drops on its own outside an outage gets
    its alert as always.
- **The problem.** An outage of the last day is one instance health problem (`gateway.outage`, component Gateway) that states its cause,
  how many agents came back and when the held alerts open, for example "The gateway was unavailable from 2026-12-04 14:01 to 2026-12-04
  14:02 UTC. 9,812 of 10,000 agents are connected again." Critical while a stopped gateway or a mass disconnect lasts, a warning until
  its margin passed. The workers notify `fleeto_instance_health` at once, rather than waiting for the 5-minute measurement, and it goes to
  the notification channels an admin chose for instance health. It belongs to no client or endpoint, so it is not an alert. Outages are
  kept 90 days after they ended.

*Trust.* A compromised gateway could keep writing its heartbeat while endpoints are gone, or mark them offline. That is no new power: the
gateway already decides `IsOnline` (accepted, §5, What a compromised gateway cannot do). It still cannot change tier, client, site or
class, and it cannot write `GatewayOutages`.

*Tests.* `GatewayOutageRuleTests` (the rules), `GatewayOutageTests` (workers: a stopped gateway, a live one, held alerts and their
margin, a restart, a mass disconnect, the SQL and C# hold rule) and `OnlineStateTests` (gateway: taking the row over, no write per
heartbeat, the exact disconnect time, the heartbeat row and its owner, reconciling both ways, shutdown). Still to measure with
`Fleeto.LoadTest` on the VPS: 10,000 simulated agents, the gateway killed and the host proxy restarted, how fast every endpoint is
offline and back, and the writes at rest.

**Agent update (0.2.1).** `install.sh` places the release manifest it verified, with its signature, in the instance
directory; the gateway reads it read-only (`Gateway:ReleaseDirectory`), verifies the signature against the release keys it
was built with, checks every listed binary in its image (`Gateway:AgentBinariesDirectory`) against size and SHA-256, and
records the release as current (`AgentRelease`, audited as `agent_release.installed`) → every agent and watchdog session
gets an `UpdateOffer` with the manifest bytes, the signature, `paused` and `update_allowed`: whether the ring of the endpoint's
policy (§2, the most specific of endpoint, site and client, else the default policy) allows the release now. Preview installs at once, Standard 7 days and
Delayed 14 days after the release was installed on the instance; an admin can pause the release (nobody installs it,
installations already running finish) or release it to all rings at once (Settings, Agent updates). Offers are
re-evaluated when a release loads, when an admin changes a control (notification `fleeto_agent_releases`) and every
5 minutes, which also picks up a passed ring delay and a changed policy ring for live sessions.
→ the endpoint verifies the manifest against the release keys compiled into it and ignores the offer unless the version
is strictly newer than the installed one, allowed, not rolled back before on this endpoint and not waiting for a retry. It
waits a random 0 to 10 minutes per version, so a release does not reach every endpoint in the same second.
→ it downloads `GET /v1/releases/<version>/<file>` over mTLS (the gateway serves only files of the current manifest, at
most 20 downloads at a time, 2 of them for one endpoint and each at most 30 minutes, and 12 per endpoint per hour that got a place,
answering 503 or 429 with `Retry-After`), checks size and
SHA-256, and asks the staged binary for its version (`version --short`, at most 2 minutes since 0.9.0), which must equal the
manifest version; a binary that reports another version, or no valid version, is skipped for good. A probe that cannot run or ends
with an exit code (an antivirus holding the new file, a slow first start) says nothing about the release and is a transient
failure (0.9.0, found on a Windows 11 endpoint that stayed on 0.9.0-alpha.11: the probe ran past its 20 seconds of then, Go ended
it and reported "exit status 1", and the version was skipped for good); a timeout is named as one. The probe opens the staged file without following a link, checks size and SHA-256 again
through that handle and holds it, shared for reading only, while the binary runs, so the file that runs is the file that was
checked (0.9.0). The watchdog binary the agent installs is checked against the manifest again in the program folder before it
is put in place.
→ on Windows it checks that the installed file, the `.previous` next to it and the new copy can be replaced (a running program does not stand
in the way, a program that holds the file open does; it waits 3 seconds for a virus scanner). If not, the target keeps running and
the failure names the program with its process id and session; the installation is tried again after an hour. Fleeto never closes such a
program: end it or restart the endpoint. An installed file whose version cannot be read is reported the same way after two attempts.
→ it writes `update-journal.json`, stops the target service, keeps the previous binary, puts the new one in place (hash
checked again right before), starts the service and waits for `health.json` of the target to report the new version with a gateway
connection made after the start: 5 minutes, not counting time the installer itself has no connection, at most 30.
→ healthy: the journal is removed and `installed` is reported. Not healthy: the previous binary is restored and started,
`rolled_back` is reported and that version is never tried again on this endpoint (`update-state.json`). An installer that is
stopped while it waits (0.9.0-alpha.8) looks at `health.json` once more: connected means installed, otherwise the new version is
left running with the previous binary next to it and nothing is recorded against it, because undoing it while the installer shuts
down could leave neither version running and the stop says nothing about the new version. A new version that could not start is
always undone. Any other failure
leaves the old version running. A transient one (0.2.2: no connection or no answer from the gateway, a connection dropped during
the download, HTTP 500, 502 or 504, no answer to the watchdog certificate request, or a certificate error the gateway marks
`temporary` because the signer did not answer) is retried after 1 minute, doubling per further transient failure in a row up
to an hour, each wait between half and all of that so endpoints do not retry together. A refusal, a download that does not
match the manifest or a failing service change is retried after an hour. After a crash or power loss mid-replacement the service
restores the previous binary at its next start from the journal.
→ the watchdog installs the agent this way. The agent installs a missing watchdog from the offered release when the ring
allows it or the agent already runs that release (without the random delay: it is a repair), and updates the watchdog
only once it runs the release itself. A missing watchdog is never installed from a release older than the agent that installs it: there is no
installed version to compare with, and an older signed release can hold a flaw that was fixed since; the refusal is reported. A pause does
not stop the repair with the release the agent already runs. So a new watchdog never supervises an older agent it was not released with. Neither
replaces the other while the other's own replacement runs (0.9.0-alpha.8): an `update-journal.json` younger than an hour in the
state directory of the target postpones the installation by 30 seconds, checked before the download and again before the target
is stopped. Found on WS-FIL-00 with 0.9.0-alpha.7: the new agent stopped the watchdog to update it while the watchdog still waited
for that agent, the watchdog rolled the agent back halfway, and both services stayed stopped. Every
step is reported (`UpdateStatus`) and shown per component on the endpoint detail and, for failures, in Settings, Agent
updates. An offered newer release that is held back is logged once per release and reason by the installing service (0.2.2):
waiting for the update ring, for the next attempt after a failure (with its time), until the agent runs the release itself,
or a version that was rolled back before. The same moment it reports `UpdateStatus` with state `waiting`, the reason and the
seconds until the wait ends (also for the random delay); the gateway stamps the end on its own clock and stores the wait next
to the last result. The endpoint detail states the wait, for the ring with the ring of the site and the day it reaches the
current release (or that the release is paused), and hides it once the component runs that release.

**Roll an agent update out again (0.9.0, decided 2026-11-30).** A user with Agent updates (an administration permission) rolls the current release out
again to one endpoint or a selection, managed or agent-only: from "Roll out again" next to an update that failed or was rolled back
on the Summary tab, or from the right-click menu → web refuses a paused release, skips endpoints that run it, writes an
`AgentUpdateRetry` per endpoint (valid one day), audits `agent_release.retried` per endpoint and notifies
`fleeto_agent_update_retries` → the gateway keeps the valid retries of every endpoint in memory (read again on the notification and
every 5 minutes) and sends the offer of the release again with `retry_id` → each installer acts on a retry id once
(`update-state.json`): it forgets that this version was rolled back and the wait for its next attempt, and installs it without the
random delay and also when `update_allowed` is false, until it is installed or rolled back again. Everything else is unchanged: the
manifest is verified, the version must be newer than the installed one, and the probe and health checks run. Accepted: the offer is
not signed by the instance, so a compromised gateway could send a retry id; that already holds for `update_allowed`, and either way
only a binary of the Steaan-signed manifest installs. **A pause holds back a retry too**: the gateway leaves `retry_id` out while the release is
paused, and `paused` stops an installer that took the retry before the pause. The retry goes on when the release is resumed. An installer
from before `paused` existed that already took the retry does not know the pause and still installs.

**Recover agent (0.9.0).** A user with Recover agents restarts the agent or the watchdog of a managed endpoint from the right-click
menu → web offers a service only while the other service is online and runs 0.9.0-alpha.14 or newer, and writes a job of type
`RecoverAgent` or `RecoverWatchdog` (valid 10 minutes, at most 3 recoveries per endpoint a minute, one on its way per service) →
fleeto-signer checks the permission, the groups, the managed tier, the version of the service that runs it, the validity and the
rate again, and signs a payload with nothing but the type (`RecoverJob` is empty) → the gateway delivers `RecoverAgent` over the
watchdog session and every other job over the agent session, and stores the job messages of a watchdog only for `RecoverAgent` and
those of an agent only for the other types → the agent refuses `RecoverAgent`; the watchdog runs a spool of its own
(`jobs.Manager` with only that type) that verifies the job like the agent does (signature, instance, endpoint, validity, the managed
configuration the agent applied), runs a job id once and resends its messages until acknowledged → the service refuses while either
service replaces a binary or Fleeto is being uninstalled, and for a service an administrator disabled; otherwise it pauses its
supervision of the other service, stops it (30 seconds), ends its process when it does not stop (Windows: the process the service
manager names, only when its image is the binary of the service; Linux: `systemctl kill --signal=SIGKILL`), starts it and waits up
to 2 minutes until `health.json` reports a connection made after the start. Each step is a line of the job output; a failure ends
with exit code 1. A recovery never waits for a job slot.

**Restart now and Restart later (0.9.0, decided 2026-12-18).** A user with Restart endpoints restarts a managed endpoint from the
right-click menu. **Now**: after a confirmation web writes a job of type `Restart` (valid 10 minutes, only while the endpoint is online,
one on its way at a time) → fleeto-signer checks the permission, the groups, the tier, the agent and the validity and signs a `RestartJob`
with `immediate` → the agent does not let it wait for a job slot, reports the start, cancels a restart that was already planned in the
operating system and restarts at once (Windows `shutdown /r /f /t 0`, Linux `shutdown -r now`). An agent older than 0.9.0-alpha.28 ignores
`immediate` and gives its minute of notice. The job succeeds once the endpoint is back with a newer boot time, as for a restart step.
**Later**: web writes an `EndpointRestart` with its time (at most 90 days ahead) → the workers (`PlannedRestartService`, every 15 seconds)
write the job at that time, without a user, and point the plan at it; the database lets them do so only while a plan of that endpoint is due
→ fleeto-signer reads the plan that names the job and checks the user who planned it, as that user is then → the agent restarts after one
minute of notice. A plan waits while an installation of updates by Fleeto runs. It starts within 30 minutes after its time (the validity of
its job) or fails with the reason: offline, still installing, refused, or the workers were down. The mark behind the host name shows every
open plan; a failed one stays until a user dismisses it or plans another.

**Switching an endpoint to managed.** Technician switches the tier from the right-click menu of
the endpoint list, for one endpoint or in bulk → web checks the license pool (`ManagedEndpointCount` minus endpoints already managed)
→ refuses with a clear message when the pool is empty → otherwise sets `Tier = managed`,
requests signatures for the site policy and check definitions, pushes them to the agent,
writes an audit entry. License allocation is serialized: the pool check and the tier change
run in one transaction that first takes a transaction-scoped advisory lock
(`pg_advisory_xact_lock`), so two concurrent requests can never both take the last free license. A bulk
switch is all or nothing: when the pool is too small, nothing changes and the message says
how many licenses are missing. A concurrency test proves it. Switching back to agent-only removes policy and checks from the
agent, closes its open alerts as "endpoint no longer managed" and frees the license.

**Check result.** Agent runs a check on its schedule → batches results with a per-agent
sequence number → gateway validates the client certificate (revocation included) and stamps
ingest time → writes the batch to the hypertable in one transaction, deduplicated on
endpoint and sequence number → acknowledges the sequence number → agent removes the batch
from disk → gateway raises a database notification with the endpoint id → worker evaluates
thresholds, opens/updates/closes alerts → notifies the status change → the UI updates without
polling. Workers keep a cursor per endpoint (result ids are monotonic per endpoint because an
agent sends one batch at a time, but not globally in commit order) and sweep for endpoints with
newer results, so a lost notification makes alerts late and loses nothing. One endpoint gets at most 10 batches at a time
(`CheckEvaluationOptions.MaxRoundsPerPass`), then waits behind the endpoints queued meanwhile. The target of a result is the word of
the agent, so `CheckTargets` limits them: one state for a check of one thing (a result under another name counts for that state, and a
changed check goes on under its new name while the alert of the old one is resolved), at most 100 for a check that lists what it finds
(all drives, disks, arrays, certificates). At 100, a target without results for 2 days and three intervals makes room; otherwise the
result is left out of states, history and alerts. After 250 alerts of checks opened or escalated on one endpoint in 24 hours
(`CheckAlertLimits`, 0.9.1) an alert of a check and target that already opened twice in that time stays open when the check is OK, with a
line that says why, and keeps its worst severity; it resolves with an OK result once the endpoint is below the limit. The first alert of a
check always opens, notifies and resolves as usual, so no new problem is missed; a status page shows what stays open like any open alert.
Escalations are counted in memory and start again with the workers. The sweep resolves alerts of checks that no longer apply in batches with a transaction
each, and a clean-up that fails never stops the evaluation. When Postgres is down, the gateway does not
acknowledge and agents keep buffering on disk.

**Process list of CPU and memory usage (0.6.0).** The configuration builder gives a CPU or memory usage check the
parameter `process_list_at`: the lowest of its effective thresholds (endpoint overrides included), never a value from the
check definition. A result at or above it, and every run started with Run now, carries the 10 processes using the most CPU
or memory in `CheckResult.processes`: name, PID, user, memory (working set or resident set) and, for CPU, the share of the
whole machine over the sample window of the check (the agent reads the CPU time per process before and after the window,
and names, users and memory only for the listed processes). A result below it carries nothing, so a healthy endpoint stores
nothing and the ingest stays as it was. The gateway stores the list with the result (at most 10 processes, names and users
cut to length, CPU within 0 to 100 percent). The workers put the first three, with their CPU share or memory but never their
user, in the alert detail, which goes out by email and webhook; the check state keeps the agent's detail. The check history
marks every bucket that has a list with a dot, taken from the highest result in that bucket that has one; hovering or
clicking the bucket shows the list below the chart. An agent before 0.6.0 ignores the parameter and sends no list.
"Copy" above the list (0.7.0) copies it as a PNG for a mail or ticket, the same way as the storage summary: web reads the
list again with the caller's scope, formats every text (`ProcessListReportImage`) and gives the chart of the period shown as
the geometry of the same `HistoryChartLayout` (SVG path data, ticks, thresholds, the dots with the copied one filled), and the
browser draws it with the shared
report painter of `fleeto.js` (`fleeto.copyProcessImage`), downloading it where the browser refuses an image on the clipboard.
It needs View checks and is audited as `check.process_list_exported` with the check and the time of the result, never a
process or user.

**Output of script checks (0.9.0).** A script check keeps what its script wrote, not only the first line: the agent reports
stdout and stderr in `CheckResult.script_output`, up to the output limit of the check (`output_limit_kb`, 1 to 256, default 8;
stdout first, stderr in what is left), as valid UTF-8 cut on a character boundary, with the bytes the script wrote in total and
the limit it applied. Output that is the same as in the last result the check's runner sent with output (a SHA-256 over both
streams) is left out with `unchanged`, at most a day, so a script that prints the same every run costs a few bytes per result
and the server always holds the output within the retention of check results; a changed check or an agent restart sends it
again. The gateway stores it in four nullable columns of `CheckResults` (`Output`, `ErrorOutput`, `OutputBytes`,
`OutputLimitBytes`), bounded to the largest limit whatever the agent sends, with the partial index `IX_CheckResults_ScriptOutput`
on the results that carry output; retention, compression, purging and the client scope are those of check results. The workers
project the results they evaluate without the two output columns. Web (`ScriptOutputService`) shows the output of the latest run
from the status of the check, and from the check history: a block of the status timeline lists its runs (at most 200, newest
first, each judged with the exit codes of the script) and a run opens its output; a run without output shows that of the latest
earlier result with output at or before it (time and id, because the results of one batch share their ingest time), within two
days. A run whose script wrote more than the limit says how much it wrote, how much is kept and where to raise the limit (the
monitoring template or the Checks tab of the endpoint); at 256 KB it says to write less. An agent before 0.9.0 sends no output and
its runs show the first line. To keep the result buffer and the batches bounded with large outputs, the agent buffer also holds at
most 256 MB (the oldest pending results go first) and a batch at most 2 MB of results, at least one. Script output can hold
personal data and secrets the script prints: it needs View checks on a managed endpoint the user sees, is never logged or put in
an alert, and every time it is shown is audited as `check.script_output_viewed` with the check and the time of the run, never the
output.

**Checks Fleeto evaluates itself (0.6.0).** A check type marked `EvaluatedByFleeto` in the catalog is left out of the
agent's configuration. Its results come from the workers, which insert them into `CheckResults` (the one table the
workers write results to, with `INSERT` granted for that) and notify `fleeto_check_results`; from there the path above is
the same, so thresholds, failures before alert, maintenance, acknowledge and hold behave as for any check. The first is
**Missing updates** (decided 2026-09-27): after every patch sync the workers write, per endpoint with patch state and per applying check, the
number of days since the release of the oldest missing update that counts (minimum severity from the check, never a
declined update or one without a release date; `MissingUpdateAge`), or 0 when the endpoint is compliant. An endpoint whose
missing updates were not read completely in that same pass gets no result (after 0.9.1), because the counts alone and an older list say nothing about
its age now; neither does an endpoint whose state is not current (§9). When Action1 stops
reporting an endpoint, the states of its missing updates checks are removed and their open alerts resolve. Such a check
stores a fixed interval (4 hours, the patch sync), and "run now" and "reset" are refused. The second is **Folder growth**
(below, *Storage analysis*), written after every storage scan. The third is **Scheduled patching**: per endpoint that an
automation of Fleeto targets (`EndpointPatchState.AutomationId`), the days since a scheduled deployment last succeeded on
it, counted from `ScheduledSince` (when the automation of its current patch policy first targeted it) while none did;
written after every patch sync, every sync of one endpoint and every change of a scheduled deployment. An endpoint without
such an automation gets no result, and its checks of this type lose their state. The fourth is **Action1 agent**: 1 when
Action1 reports the endpoint, 0 with the reason when its agent is missing or an installation failed, written by
`Action1AgentInstallService` when what it says changes and every 4 hours; nothing while an installation runs, and no
result for an endpoint whose agent was removed through Fleeto (below, *Installing the Action1 agent*). The fifth is **End of
life** (0.9.0): the days until the operating system gets no security updates any more, from `EndOfLifeReleases`, written by
`EndOfLifeService` every 4 hours and after "Refresh now" (`EndOfLifeChecks`, `PATCHING.md` §18.2).

**Instance health (0.6.0, decided 2026-09-28).** Every 5 minutes, and at once when web notifies `fleeto_instance_health` after the backup
setting is saved, `InstanceHealthService` in the workers takes a sample: disk, memory, swap,
CPU and load of the VPS from /proc (a container shares it with the host, so no Docker socket is needed; the disk is the file
system of the container root, which holds the Docker data directory; CPU is the average since the previous sample), the
database (`pg_database_size`, client connections against `max_connections`, the 15 largest tables with
`pg_total_relation_size`, a hypertable with TimescaleDB's `hypertable_size` because its rows live in chunks; measured once an
hour since 0.7.0 and reused by the samples in between, because table sizes decide no finding), and the instance (worker tasks that stopped reporting to `WorkerHeartbeat`, the last successful
backup, emails and webhooks that wait, unprocessed endpoint events, endpoints online). `InstanceHealthRules` judges it with
fixed thresholds: disk 80 and 90% used or full within 14 and 3 days at the growth of the last week (a least-squares line),
memory under 10 and 5% available or swap half in use, CPU 85 and 95% on average over 15 minutes, connections 80 and 95%, a
stuck worker task, an installer link of the Action1 agent no admin confirmed (`integration.action1.installer`, 0.9.1, `InstallerLinkHealth`), no backup destination or no successful backup for 36 hours (neither when the backups are made outside
Fleeto, 0.6.0), and notifications or events that wait
longer than 30 or 10 minutes. A finding opens an `InstanceHealthIssue` whose title and detail state cause and next step; a
worse one escalates it; it resolves once the finding has been away for 15 minutes, so a value around a threshold does not
flap. Every transition is queued in the same transaction for the notification channels with `InstanceHealth` switched on
(minimum severity and resolves as for alerts, never in a digest), by email and webhook (`instance_health.opened`,
`.escalated`, `.resolved`). It is deliberately not an `Alert`: alerts belong to a client and an endpoint, with client scope,
maintenance and hold. Once an hour the workers read the ten costliest statements from pg_stat_statements (normalized by
`SqlFingerprint`, through `StatementStatisticsReader`, the reader the performance monitor uses as well) into the setting
`instance-health.queries`, ranked by what they did in the last 24 hours: counted from the `PerfStatementSnapshots` row set of a
day ago (at most 2 hours older, never from before `pg_stat_statements_info.stats_reset`), else everything since that reset, which
the report then says (0.8.0); the compose command preloads the library and install.sh creates the extension and grants
`pg_monitor` to `fleeto_workers` (0.7.0; `pg_read_all_stats` before) as the superuser over the local socket, a failure being
a warning only. Web measures nothing: the admin-only dashboard tile and the page Settings, Instance health read the samples
and issues, show 7-day hourly trends with the check history chart, and say so when no sample is younger than 15 minutes
(the workers are not measuring). The diagnostics are a Markdown report built from the same data (components, issues, days,
tables, statements, instance counts), copied or downloaded by an admin, to give to a person or an AI, and audited as `instance.diagnostics_exported`;
they carry sizes, counts and normalized statements, never host names, users, secrets or other personal data.

**Performance monitor (0.7.0, steps 1 to 3).** Where Fleeto itself is slow and why, for admins in Settings, Performance, with
an export to hand to Claude Code in this repository. It measures Fleeto, never the endpoints: check results and
inventory are product data with their own pipeline. The generic rules are `performance-monitoring.md`, how they map onto
Fleeto `PERFORMANCE.md`.
- *Collection, in every component.* `AddFleetoInfrastructure` registers a `PerfRecorder` per process (the tool gets a
  disabled one): collectors record into an in-memory window of the current minute (`PerfWindow`, lock-free aggregates per
  kind, key and sub key, at most 300 keys per kind), and `PerfFlusher` swaps the window on every minute boundary and writes it
  with one binary COPY into `PerfMinutes`, with one `PerfRuntimeMinutes` row and the slow events; on shutdown the unfinished
  minute is written too. Never a write per request. A failed write is dropped with a warning. Every call first reads one
  immutable settings snapshot (`PerfSettingsCache`), refreshed by `PerfSettingsLoader` on `fleeto_performance` and every 30
  seconds, so level Off or a collector switched off costs a field read. A `PerfScope` flows with the async context
  (`PerfContext`) and collects the database and external time of the work inside it. `PerfMeterListener` hooks the metrics of
  Npgsql (`db.client.operation.duration`, the pool) and of every `HttpClient` (`http.client.request.duration`), so no repository
  or connector code changed, and counts first-chance exceptions by type name (cancellations left out: they end waits, they are no failures). `PerfRuntimeSampler` samples CPU, memory, GC,
  thread pool, lock contention, connections and the pool every 10 seconds. The monitor measures its own cost.
- *Web.* `PerfCircuitHandler` measures every inbound message of a circuit as an interaction of its page, keyed by the route
  template (`PageRoutes`, from the `@page` directives, matched by `RouteTemplates`), sub key `event`;
  `FleetoPageBase.LoadAsync` measures a page loading its data, sub key `load`, because a navigation does not wait for
  `OnInitializedAsync`. `PerfDialogService` replaces MudBlazor's dialog service and leaves the time a dialog stays open out of
  the interaction that opened it. `PerfHttpMiddleware`, right after routing, measures `/api`, `/account` and the agent download
  per route template, method and status class with the response size. `LiveUpdates` counts every live update and the pages it
  reaches. The page's own work counts under `perf-dashboard`. The connection ping of the navigation and the browser's reports
  discard their scope (`PerfScope.Discard`), so they are no interactions of the page they happen on.
- *Browser (step 3).* For a share of page loads (10% by default, decided once per page load; every page in Diagnose, and a page
  opened before Diagnose started joins within a minute without its page load) `startVitals` in `fleeto.js` measures with
  `PerformanceObserver`: largest and first contentful paint, time to first byte and connection setup of the page load, per view
  (a path, until the path changes or the tab is hidden) the layout shift as its largest session window and its slowest
  interaction, every long task, and the round trip of the 5-second ping of the live connection. It sends them every 30 seconds
  and when the tab is hidden over the circuit (`SidebarStatus.ReportVitals`), so only a signed-in page can report and there is no
  endpoint to call from outside. `PerfVitalsReceiver` keeps what passes `PerfVitals`: a whitelist of metrics with their ranges,
  at most 60 items a report and 6 reports a page a minute, the path only choosing a route template web knows (`PageRoutes`),
  the minute the server's. Stored as kind `Vital` (key the route template, sub key the metric; a layout shift times 1000) and
  `Network` (`circuit`, `connect`) in `PerfMinutes` like every other flow.
- *Edge check and benchmark (step 3).* On an admin's click only. Web may not reach the internet, so it writes a `PerfProbes` row
  and notifies `fleeto_performance_probes`; `PerfProbeService` in the workers claims it with an update, runs it and writes the
  result as a JSON list of items, each with its value, whether it is as it should be and what to do when it is not. The edge
  check (`PerfEdgeCheck`) times DNS, TCP and TLS to the instance URL through the host Caddy, reads the TLS version, whether
  HTTP/2 was agreed and the certificate, then loads the sign-in page and a fingerprinted stylesheet without cookies and judges
  the HTTP version, keep-alive, compression, caching and the HSTS and CSP headers. The benchmark (`PerfBenchmark`) hashes 64 MB
  on one core, writes 64 MB with fsync and 50 small writes each with fsync to the work directory (and removes the file), and
  times 200 trivial queries. One of a kind a minute; a request not picked up within 10 minutes expires with that reason;
  probes are kept 30 days.
- *Gateway.* Every agent and watchdog message per type: size and time from receiving it to its durable write and
  acknowledgement, with its database time; connections accepted, refused, duplicate and closed per minute; connected agents;
  job delivery from the moment a job could be delivered (signed, agent online); relayed connections with their bytes each way;
  the online-state batch (0.9.0: retried disconnects and reconciled rows).
- *Workers.* `WorkerLoop` measures every run of every loop as `worker:<Name>` with its interval as sub key, leaving out idle
  runs (under 25 ms, no query, nothing waiting). After a start each loop waits a share of 20 seconds fixed by its name (at most its
  interval) before its first run, so some 40 first runs do not queue on the thread pool at once; a notification runs it at once. `PerfHostService` writes the VPS every minute (`PerfHostReader`: CPU busy,
  steal and iowait from /proc/stat, latency and utilization of whole disks from /proc/diskstats, throttling from the cgroup's
  cpu.stat). `PerfSnapshotService` stores statement statistics (the 50 costliest in total and the 20 slowest per call, folded
  per query id) and a database snapshot every 15 minutes and every table every hour. `PerfMaintenanceService` rolls finished
  hours up, applies retention in batches and adds a deploy marker when the workers start on a new version.
- *Diagnose (step 2).* Basic with an end on server time (`PerformanceSettings.DiagnoseUntil`), evaluated on every check, so it
  always ends by itself; never a stored level. While it runs, Npgsql's tracing on the one data source of each process
  (`PerfStatementTracer`, whose filter answers false outside Diagnose) gives every command at its start: `PerfStatements` turns
  its text into a fingerprint (`SqlFingerprint`, literals to `?`, a 16-character hash) and, under 50 stack walks a second,
  finds the first method of Fleeto on the stack that sent it. The statement is recorded per fingerprint and source, counted in
  the innermost scope, and a scope that sent one statement more often than the threshold (10) is recorded as `NPlusOne`; a
  slow event keeps its three heaviest statements, an exception the class that threw it. The fingerprints seen in a minute are
  upserted with that minute into `PerfFingerprints`. The workers read statement and table statistics every 5 and 15 minutes.
  Diagnose may cost three times the overhead threshold of Basic.
- *Signer.* Per request kind the wait before it was claimed, the time to decide and sign it, and its outcome.
- *Notification bus.* Per channel what was published, and per handled notification the time from its arrival to the end of
  its handler.
- *Reading and judging.* `PerformanceReader` builds the dataset of a period: minute rows up to 6 hours, hour rows up to the
  rollup and minutes after it beyond, sums and histograms added up in the database; statement and table differences between
  the snapshot before the period and the last in it, reset-aware; the minutes of loops and pages for the overlap rule up to 24
  hours. `PerformanceRules` (Core, pure) turns it into findings with evidence, cause, action, code references and an impact
  estimate (the extra waiting above a threshold, from the histogram), ranked by impact, and a score per category (100 minus a
  penalty per finding, no score without data). Thresholds are settings. Web Vitals are judged on their 75th percentile per
  page, as Core Web Vitals are, with at least 10 samples. Budgets (step 3) are lines such as `page /clients load = 800` or
  `api GET /api/v1/endpoints = 300` in the settings (`PerfBudgets`): a flow over its budget is a finding. The reader also
  compares the period with the one of equal length before it and, when a new version started in it, the stretch of the version
  before with the stretch since (`PerfComparison`, from `PerfRuntimeMinutes`); a 95th percentile 25% and 20 ms slower than
  before is a regression finding. The page has the tabs Overview, Pages and API, Database, Server, Background, Agent channel,
  Frontend and Settings; a row of a page, route, loop or message opens its latency over the period, its distribution, its
  slowest occurrences and the statements it sent. The Database tab reads the settings, I/O and indexes of PostgreSQL live as
  web; sessions and lock waits come from the snapshots of the workers, which may see every role's sessions.
- *Instance health (step 3).* Every 15 minutes `InstanceHealthService` judges the last hour with the same rules; a critical
  finding becomes a problem of component Performance (`PerformanceHealth`, key `performance:` and a hash of the finding id),
  as a warning, at most 5 at once, through the usual issues and notification channels of instance health. A finding whose
  problem resolved does not open again within the cooldown (24 hours by default). An admin switches it off in the settings.
- *Access and export.* Permissions `performance.view` and `performance.manage` (administration of the instance, admin by
  default). Settings changes are audited with the old and new values (`performance.settings_changed`), every export too
  (`performance.exported`), starting and stopping Diagnose (`performance.diagnose_started`, `performance.diagnose_stopped`),
  a manual marker (`performance.marker_added`, its length only), a plan (`performance.planned`), ANALYZE
  (`performance.table_analyzed`) and an edge check or benchmark (`performance.probe_requested`). `PerformanceReport` writes
  the Markdown in the order of the spec (with the Web Vitals per page, the network, the budgets, the comparisons and the latest
  edge check and benchmark), at most 100 KB, the JSON
  with a `schemaVersion`, and the ZIP with both and the generic plans of the top statements, everything through
  `PerfRedactor`: SQL normalized, values, addresses, tokens and host names masked, and the client codes and endpoint host
  names of the instance masked wherever they slip in. A plan is the generic plan of a statement the monitor stored, looked up
  by its id, never text from the browser, and only of a statement web sent itself (`WebMayPlan`, or its own fingerprint): planning can
  already evaluate a function, so the text of a component with fewer rights is never planned with the rights of web. It is checked to
  read only (`PerformancePlanner`) and made through the database function
  `fleeto_perf_explain` with web's own rights in a read-only transaction of 5 seconds (Npgsql binds every `$1`, which a
  generic plan must leave open); ANALYZE goes through `fleeto_perf_analyze`, owned by the migrator, which takes a table name
  of the public schema and does nothing else. Both are granted to web only (`DatabaseGrants.FunctionGrants`). The nightly
  backup dumps the performance tables (and the chunks of the hypertable) without data; the settings are kept.

**Storage analysis (0.6.0).** Which folders fill a drive, and which grow, without a TreeSize on every server:
- *On the endpoint.* The agent scans every fixed drive (those of the Disk free check) on the interval of its policy
  (`AgentConfig.storage_scan_interval_hours`, default daily, 0 is only on request, servers and workstations alike, only on a managed
  configuration; decided 2026-09-28) and on a
  `StorageScanRequest`. One scan at a time, 15 minutes at most per drive, on a goroutine locked to an OS thread that runs
  in background mode on Windows (`THREAD_MODE_BACKGROUND_BEGIN`: lowest CPU and I/O priority) and with the idle I/O class
  and nice 19 on Linux. On NTFS it reads the master file table from the raw volume (as SYSTEM), which takes seconds where a
  walk takes minutes and touches no file; elsewhere, or when the table cannot be read, it walks the folders without
  following links or reparse points and without leaving the volume. Sizes are size on disk. The whole tree is added up in
  memory (folders only, plus a heap of the 50 largest files), and the report holds the 300 largest folders, root first:
  a folder is never smaller than one inside it, so every listed folder's parent is listed. Any user can make folders and files, so a
  scan never holds a whole folder or the full paths of waiting folders, and stops as incomplete above 2 million folders or 128 MB of
  folder names. A request within 15 minutes of
  the previous scan is ignored. Logs hold counts and durations, never paths.
- *To the server.* One `StorageScanReport` per drive, spooled on the agent's disk (at most 20, 7 days) until the gateway
  acknowledges its `scan_id` after the commit, as for check results. The gateway stores it once per scan id, cleans and
  caps paths and lists, drops (and acknowledges) the report of an agent-only endpoint and anything above 100 scans per
  endpoint per day, and notifies `fleeto_storage_scans`.
- *Requests.* "Scan now" (permission `storage.scan`, admins and technicians by default, managed endpoints, an agent of 0.6.0 or newer, once per 15 minutes,
  audited) and the workers (a managed endpoint whose Disk free check is in warning or critical, without a scan or request
  in 12 hours) insert a `StorageScanRequest`; a trigger notifies `fleeto_storage_scan_requests`, and the gateway sends one
  message that answers every pending request of the endpoint, at once or when the agent connects, never to an agent-only
  endpoint.
- *Folder growth.* `StorageScanService` in the workers reads the scans stored since its previous pass (woken by
  `fleeto_storage_scans`, every 5 minutes otherwise; at most a batch per pass, oldest first, and at once again while there are more) and writes, per applying check and drive, how much the root grew
  since the newest complete scan at least the period old (6 hours of tolerance; before one exists, the oldest complete
  scan a day or older). The detail follows the child that holds at least half of its parent's growth down to the deepest
  such folder; a folder the older scan did not list is left out, because it may only have been below the cut-off. Alert
  titles never name a folder: they go out by email and webhook.
- *In the UI.* The Storage tab of an endpoint shows the drives, the folder tree with size, share of the drive and change
  since the previous scan, 7 and 30 days, the largest files, and per folder its size in every stored scan.
- *For the customer (0.7.0, decided 2026-10-19).* "Copy summary" copies the drive and its 10 largest folders directly below the drive (so no folder
  counts twice) and 10 largest files as a PNG for a mail or ticket: web formats every text (`StorageReportImage`) and the
  browser draws it on a canvas in the branding of Fleeto with the bundled Inter font (`fleeto.copyStorageImage`), and downloads
  the PNG where the browser refuses an image on the clipboard. "Export PDF" adds every folder of the scan as a tree with its
  growth and every file. The PDF is written by Fleeto itself (`Reports/PdfDocument`): A4, the standard Helvetica fonts in
  WinAnsiEncoding (no font embedded, a character outside it prints as `?`), filled shapes and lines, no library, so no
  dependency. Both need the permission of the Storage tab and are audited as `storage.report_exported` with the drive and the
  format, never a path; what the report holds is personal data the user hands on.

**Checks of an endpoint.** One rule decides which checks run on an endpoint, implemented once
in C# (`EffectiveChecks`, used by the configuration builder in the signer, the check evaluation
in the workers and the Checks tab in web) with a SQL twin for set-based statements
(`EffectiveCheckResolver.AppliesSql`); a test proves both agree:
- a template check applies when it is enabled, its template is linked to the endpoint's client (0.6.0), its site or
  the endpoint itself (templates add up over the levels; a template linked twice runs once and reports the widest
  level as its source), it matches the endpoint class, and no override disables it on the endpoint;
- an endpoint-only check applies when it is enabled;
- either kind applies only when its type runs on the endpoint's platform (`CheckCatalog.IsSupported`, SQL
  twin `CheckCatalog.PlatformSql`), so a Windows event log check in a template linked to a mixed site never
  reaches a Linux endpoint;
- overrides replace the interval (signed into the configuration), thresholds and failures before
  alert (applied by the workers) for that endpoint only.
Tier is applied on top by each caller. Every change (link, override, endpoint check) writes a
configuration change event for the endpoint; the signer re-signs only when the content changed.
Alerts of checks that stop applying resolve on the next sweep. The Checks tab lists every
applying check straight away, as "Not run yet" until its first result.

**Run now and reset.** A technician clicks Run now or Reset and run on a check of a managed
endpoint → web checks role, tier and that the check applies, refuses a second request for the
same check within 30 seconds and more than 6 requests per user per endpoint per minute, writes a
`CheckRunRequest` (expires after 10 minutes) and an audit entry → a database trigger notifies
workers and gateway →
- for a reset, the workers take the same per-endpoint advisory lock as check evaluation, resolve
  the open alerts of the check ("Reset by …") at once, whatever its successes before resolve, set
  its states to Unknown without a value, zero the failure and OK counts and stamp `ResetAt`, then mark the reset applied (notifying the gateway
  again). The state shows "Re-run requested", never a made-up OK. Results ingested before
  `ResetAt` are ignored by the evaluation, so a result already on its way cannot overwrite the
  reset; the first newer result sets the real state, and an alert needs the configured number of
  failures again;
- the gateway delivers the request to the live agent once (marked delivered in the database; at
  session start and on the 5-minute catch-up as well), only to managed sessions and, for a
  reset, only after the reset was applied; an offline agent receives it if it connects before
  the request expires, otherwise the check runs at its next interval;
- the agent runs the check within its limits (§3) and the result follows the normal path.

**Alert hold.** A technician puts an unresolved alert on hold until a time (1 hour, 4 hours,
24 hours or a chosen time, at most 7 days) → `HeldUntil` is set and an audit entry written →
while the hold lasts, the alert is left out of open alert lists and counts (dashboard, clients
panel, endpoint list) and shown under the "On hold" filter; the notification service sends no
escalation or resolve email for it; the alert itself stays real and still escalates and resolves
with its check → a technician can end the hold early (audit entry) → the workers clear holds
whose time passed every 30 seconds and, for an alert that is still unresolved, send one "still
open after hold" email. Acknowledging, holding and resolving by hand need a comment (0.6.0, decided 2026-10-16), kept as an
`AlertActivity` and shown under the alert in the alert list and the History tab of the endpoint. An endpoint whose only
unresolved alerts are on hold shows like maintenance: green icon, counted in the maintenance badge of its client and site (decided
2026-10-18). Pages already treat a hold in the past as ended. The UI never calls this
snooze or mute (branding §6). Maintenance mode (below) is the tool for planned work on a whole
endpoint, site or client.

**Alert notifications (0.2.0).** An alert opens, escalates, resolves or leaves its hold → in the same
transaction the notification service picks every channel that receives it: enabled, the alert's client
among the channel's clients (or all clients), the severity at least the channel's minimum, and for a resolve
only channels that want resolves (`NotificationRouting`, decided 2026-09-15: routing rules, no time-based
escalation) → it adds one `OutboxEmail` per recipient and one `OutboxWebhook` per webhook channel, with the
request body built there and stored → a database trigger wakes the delivery loops, which also poll every
30 seconds. Both outboxes claim a batch by moving its next attempt ten minutes ahead, retry after 1, 5 and
15 minutes, 1 hour and then every 6 hours, give up after 10 attempts (at once for a permanent refusal such
as an invalid recipient or an HTTP 4xx other than 408, 425 and 429) and keep the last error. A refused sender and a refusal for now are never
permanent, and a name that resolves to a private address is not connected to but tried again (0.9.1). What was given up in the last 24
hours is an instance health problem with its last error, without email addresses (0.9.1). Email has one
circuit breaker; webhooks have one per channel, so a receiver that is down does not hold up the others. Every webhook
channel gets a turn of its own in a pass (`DeliverPassAsync`): up to 8 channels at once, one delivery at a time per channel, at most 50, and no new
one after 10 seconds, so one that answers slowly or has many waiting takes only its own time. A
webhook is a POST with `X-Fleeto-Event`, `X-Fleeto-Delivery` (the outbox id, the same on every attempt, so a
receiver can drop duplicates) and, for the generic format, `X-Fleeto-Signature: t=<unix seconds>,v1=<hex>`,
HMAC-SHA256 over `<t>.<body>` with the channel's signing secret. Slack gets an incoming webhook message and
Teams an adaptive card for a workflow; their URL is the secret. Notifications carry hostnames, client and
site names, the alert title and detail and a link, never check output. A delivery whose channel was
disabled or deleted before it went out is dropped. The notification channels page shows the last delivery
per webhook channel and can send a test message.

**Acknowledging from a chat (0.9.0, asked 2026-12-16).** When several technicians share a Slack or Teams chat, the chat shows
who picked an alert up. A message about an open alert carries a second link, Acknowledge, next to Open the endpoint:
`/alerts?acknowledge=<alert id>`. Following it changes nothing (Safe Links and link previews open links by themselves): the
alerts page opens the acknowledge dialog for a user with that permission, who acknowledges with a comment as always; when
somebody was first, the page says who and when. A link in a card cannot say who in Teams clicked it, and a workflow webhook
cannot change a card it posted, so Fleeto does not claim an alert on a click. Acknowledging queues, in the same transaction,
`Acknowledged by <name>: <title>` (`alert.acknowledged`, `AlertAcknowledgedNotifications`) for every Slack and Teams channel that
receives the alert under the routing rules (not tied to resolves); not while the alert is on hold, never by email and never to a
generic webhook, whose payload stays version 1 without the link. The comment stays in Fleeto. Buttons that act inside Teams would
need a Teams bot with a route into the instance: not built.

**Notifications during a flood (0.6.0).** Every pass of the email and webhook outbox starts by combining alert
notifications (`NotificationBundler`, rule in `NotificationDigest`, decided with the developer on 2026-09-24): per email
address, and per Slack or Teams channel, the first 5 within 10 minutes go out on their own; what comes after is written
into one digest per 10 minutes in the same outbox, for as long as the flood lasts. Opened, escalated, resolved,
hold-ended and (chat only) acknowledged notifications all count. However many wait, a pass counts and combines all of them, per address and channel
on its own. A generic webhook always gets every notification on its own, and an email that is
not an alert is never combined. Each alert notification carries its digest line (JSON) from the moment it is queued; a
combined row is marked with its digest (`BundledInto`) and counts as done, and the digest is delivered, retried and given
up like any other row. The digest email lists at most 100 alerts grouped by client and site, a chat digest at most 30
(`DigestSelection`: the severest first, spread over the endpoints, then the newest) and as many as fit in 2,000 characters, the rest counted
(`MessageLines`, 0.9.1: whole lines only, and a name is always one line, so it never looks like a line of another alert), each with a link to the alerts page. An advisory lock keeps two workers processes from bundling the
same rows; when bundling fails, the notifications go out one by one.

**Email delivery (0.2.0).** Settings, Email chooses SMTP or Microsoft Graph. Graph uses an app registration
with the `Mail.Send` application permission, limited to the sending mailbox by an Exchange application
access policy, and the client credentials flow: a client secret (its end date entered with it, since Entra
ID does not reveal it) or, recommended, a certificate Fleeto creates (RSA 3072, two years). The certificate
waits as pending until the admin has downloaded its public part, uploaded it to the app registration and
switched to it, so sending never stops during a renewal; the private key never leaves the instance. The
workers request one token per delivery pass and send HTML through `sendMail` without saving to Sent Items.
The token comes from `MicrosoftGraphClient`, the one place that asks Microsoft for an app-only token and
translates its refusals, shared with the tests in Settings and the sign-in (0.6.0).
While the Graph credential has expired and SMTP is configured as well, email goes through SMTP, so the
warning about the expired credential still arrives. Graph can only be chosen when complete and must stay
complete while chosen.

**Expiring credentials (0.2.0).** Every stored credential in use that has an end date is listed by
`ExpiringCredentials` (the Graph client secret or certificate and the client secret of the Entra ID
sign-in; a credential of an integration with an end date adds its own entry). From 30 days before the end date the dashboard shows a warning to every user (the next step
for admins), red after expiry with what stopped and whether a fallback is in use. The workers email the
admins once per stage (30, 14, 7 and 1 days left, expired; a skipped stage sends only the most urgent) and
remember the stage per credential together with its end date, in the same transaction as the emails, so a
renewed credential starts over and nothing is sent twice.

**Check history (0.2.0).** Per check of an endpoint, an overview of the last hour, day, week, month
and year (History in the check menu, or a click on the time of the last result): a line chart for
numeric checks (average as a line, lowest to highest as a band, thresholds as dashed lines, a red mark
where the check could not run or got no response) and a status timeline for yes/no checks (service,
process, pending restart, file, antivirus and firewall). The hour (1-minute buckets) and day (10-minute
buckets) are read from raw `CheckResult` rows (kept 30 days); the week (hourly), month (6-hourly) and
year (daily) from the rollup tables `CheckResultsHourly` and `CheckResultsDaily` (minimum, maximum, sum
and count of values, errors and missing responses per endpoint, check, target and bucket, and from 0.9.0
`ProblemCount`: the results whose status was a warning or critical when the workers evaluated them), kept 13
months. The status timeline of a script check judges a block by what the exit codes of its script mean: the
last hour and day from the distinct exit codes of the raw results, longer periods from `ProblemCount`; a
bucket that started before 0.9.0 has none (null, and adding to it keeps it null) and is judged as before,
fine only with exit code 0. Decided while building: the workers maintain the rollups in both setups, inside the evaluation
transaction that advances the per-endpoint cursor, so every result is counted exactly once and local
development without TimescaleDB behaves the same as the VPS; continuous aggregates could not judge
"no response" per check type. A result is placed at the agent's collection time when that lies at most 7
days before and 5 minutes after ingest (buffered results of an agent that was offline land where they
belong), otherwise at ingest time; ordering and evaluation keep using ingest time only. Every bucket of a
range is returned, so a gap in the chart is a real gap: the line breaks at a bucket where the check could not
run or got no response, and across empty buckets longer than 1.5 times the check's interval plus one bucket
(results missing). Shorter empty stretches only mean the check runs less often than the buckets are wide, and
the line goes straight across them (0.6.0). Charts are inline SVG drawn by a small component; no chart library.

**Maintenance mode (0.2.0).** A technician puts a client, a site or one managed endpoint in
maintenance, with an optional end time and (0.6.0, decided 2026-10-16) a required reason. Every period is kept as a
`MaintenanceRecord` by a database trigger, and the History tab of an endpoint lists those of the
endpoint, its site and its client. An endpoint is in *effective maintenance* when its own,
its site's or its client's maintenance is active, or a maintenance window of its policy runs (below). One domain rule (`MaintenanceRules`, with the EF Core predicate
`EndpointInMaintenance`) defines it, and its SQL twin `MaintenanceSql.EndpointInMaintenance` serves
the set-based statements in the workers; a test proves the three agree. When sources overlap, the one
that lasts longest is shown (until turned off beats any end time). Endpoint maintenance is for managed
endpoints only (an agent-only endpoint raises no alerts); clients and sites can always be put in
maintenance. Effects:
- Check evaluation keeps updating check states and failure counters, and still resolves alerts
  whose check recovers, but opens and escalates nothing. When maintenance ends, the next failing
  result opens the alert right away.
- Offline detection opens no offline alert; an endpoint still offline after maintenance gets one
  on the next sweep. Fleeto does not hide a real problem once maintenance is over.
- Open alerts stay open. Duplicate identity alerts are never suppressed: they are a security signal.
- No alert transition means no email; the notification path needs no maintenance logic.
- Start, end and expiry are audit entries. A worker notices expired end times (watermark) and
  publishes an endpoint status notification so open pages update; client- and site-level changes
  publish a resync. Maintenance on an endpoint cannot be ended at endpoint level while its site
  or client keeps it in maintenance.

**Maintenance windows (0.2.0).** A policy holds up to 20 recurring windows: days of the week, a local
start time, a duration (15 minutes to 7 days), an IANA time zone and whether they apply to all
endpoints, servers or workstations. A running window is the fourth source of effective maintenance
for the managed endpoints of the sites that use the policy (the site's linked policy, else the default
policy), with the same effects as maintenance mode. Decided while building: occurrences are computed in
C# only (`MaintenanceWindows.Occurrences`, with .NET time zone rules: a start time the clock skips starts
after the jump, a start time that occurs twice starts at its first occurrence, the duration is elapsed
time) and stored ahead in `MaintenanceWindowOccurrence` (policy, window, start and end in UTC, class) for
8 days: web replaces them when a policy is saved, the workers recompute every policy every hour. So the
rule stays a plain time comparison in C#, EF Core and SQL, and the agreement test covers it. The workers
publish a resync when an occurrence starts or ends so open pages update. Windows are not audited per
occurrence (they are scheduled); the policy change that creates them is.

**Job.** A user with the permission Run scripts (admins and technicians by default) runs a library script on a managed endpoint (Jobs tab of the endpoint or
the right-click menu of the endpoint list), or on a selection of endpoints checked in that list (0.2.1, at most 500 per
run; only scripts that run on every chosen endpoint are offered), and picks a validity window (1 hour, 24 hours or 7 days) → web
checks permission, tier, platform, client and approval, and writes one `Job` per endpoint in state
`pending_signature` with a snapshot of the current script version, a `SigningRequest` of kind `job` (only
the web role may create one, origin trigger) and an audit entry, all in one transaction. Endpoints that cannot run the
script are skipped with their reason and reported to the technician; a run on more than one endpoint also writes one audit
entry for the batch, and above the threshold of Settings, Scripts (0.2.1, default: more than 10 endpoints, 0 turns it off)
the same transaction queues an email to every admin naming the technician, the script, the endpoint count and the first ten
host names, so a large run cannot happen unseen → the signer locks
the job and checks again from the database: still `pending_signature` and within its validity window; the
initiator exists, has 2FA and holds the permission for this type of job (`scripts.run`); the endpoint is managed with the
license; the body of the stored version still has the snapshot hash and the language; the script is global
or of the endpoint's client; the language runs on the endpoint's platform; and, when the policy of the
endpoint (endpoint, site or client link, else the default policy) requires approval, the version is the script's current one and
approved by a user with the permission to approve scripts who is not its author → it signs a `JobPayload` (`JobId`, `InstanceId`, `EndpointId`,
`Type`, `ValidUntil`, `InitiatedBy`, timeout, output cap, the account it runs as, and the script: language, name,
version, body, SHA-256) with the context `fleeto-job-v1` and sets `queued`, or sets `refused` with the reason → the
gateway sends queued, signed, valid jobs to managed sessions when they connect, on a notification and in
its 5-minute catch-up, and records `DeliveredAt` → the agent verifies the signature against the pinned
key, that instance and endpoint are its own, that `ValidUntil` has not passed (5 minutes clock tolerance)
and lies at most 7 days ahead, that its applied configuration is managed, the body hash and that the
language runs on its operating system. It dedupes on `Job.Id` (a seen list kept until 7 days after the
job's validity, plus the job directory) → it stores the signed job on disk, runs the script as the account the payload
names (below) and streams output as chunks (below) → it sends `JobCompletion`, and a refusal is a `JobCompletion`
with result `refused` and the reason.

A job that is not signed within 15 minutes becomes `refused` (the signer did not answer); a queued job whose
`ValidUntil` passed more than 10 minutes ago becomes `expired`; both show in the job history. A job can be
cancelled while it waits for its signature or is queued and not yet delivered; delivery and cancel are
atomic, so a delivered job cannot be cancelled. Scripts run at most 4 at a time per agent, with a timeout
from 30 seconds to 24 hours set per version (default 10 minutes); the whole process tree ends at the timeout
(a job object on Windows, a process group on Linux). A script as the signed-in user on Windows is in its job object before it runs, and
does not run when that fails. A job that was running when the agent
stopped is reported as `interrupted` after the restart and becomes `lost`: it is never started again, since
running it twice could be worse than not knowing.

**The account a script runs as (0.2.1).** The technician chooses it per run: the agent's own account (SYSTEM on Windows,
root on Linux) or the signed-in user. The choice is part of the signed payload, so the agent never decides it. For the
signed-in user the agent takes the active session — the console session first on Windows, a graphical session first on
Linux, never root — and fails the job with "No user is signed in on this endpoint" when there is none; it never falls
back to its own account. With several active sessions (a remote desktop server) that is the console session or else the first one Windows lists, so the agent reports the account it used with the start of the job and the job history shows it.

**Choosing the user (0.2.2).** The agent reads the users with an active session every 30 seconds, off the session loop,
and sends the list with the next heartbeat when it changed on the connection (`SignedInUsers`: per user the SID on Windows
or the uid on Linux, the account name and the sessions, at most 200 users). The gateway stores only the latest list on the
endpoint; a watchdog cannot report one. When a script runs on one endpoint as the signed-in user, the run window lists
those users with the time of the report, and the technician picks one or keeps "whoever is signed in". Web accepts only a
user from the stored list; the signer signs the SID or uid into the payload (`run_as_user_id`) only with run as the
signed-in user, only in the form of a SID or uid, and only for an agent from 0.2.2, because an older agent would ignore
the field and run the script as whoever is signed in. The agent runs the script only in a session of that user (the
console session first) and fails the job with "The chosen user is not signed in on this endpoint" otherwise. The user is
matched by SID or uid, not by session number, so a session that another user took over in the meantime is never used.

**All signed-in users (0.2.2).** A run for all signed-in users, on one endpoint or a selection, is split in web: every
endpoint gets one job per user in its stored list, each with that user's SID or uid, all in the same batch. Every job is
signed, delivered, deduplicated and reported like any other, so result, exit code and output stay per user without a
change to the protocol or the agent. The list is the one of the moment the run starts: a user who signs in later gets no
job, and a user who has left fails their job with the reason above. Endpoints with an empty list or an agent older than
0.2.2 are skipped with the reason; a run holds at most 500 jobs and is refused whole above that. The admin notice threshold
counts endpoints, not jobs.

The script is staged in a directory that user may read and not change (Windows: under
`C:\ProgramData\Fleeto`, with a protected DACL for SYSTEM, the administrators and that user; Linux: a root-owned
directory under `/tmp` with the script owned by the user, mode 0400), and runs from the user's own profile or home
directory with that user's environment. On Windows the process is created with `CreateProcessAsUser` in
`winsta0\default`, so it can show a window; Go's process API cannot name a desktop, so the agent calls Win32 itself. The
output cap, the timeout and the process tree work the same in both cases. Script checks from the signed configuration
always run as the agent's own account.

**The output cap (0.2.1).** The policy of the endpoint's site sets how much output one job may send back, in whole
mebibytes between 1 and 200 (default 50). The signer reads it from the effective policy when it signs, so the value web
wrote on the job row never decides it; the gateway refuses chunks beyond the cap on the job row, and the agent stops
sending and marks the output truncated. Agent and gateway hold 200 MiB as an absolute ceiling whatever a policy or a
payload says.

**Job output.** Output is never one message. The agent writes stdout and stderr to disk and
sends them as `JobOutputChunk` messages of at most 64 KiB, each carrying `JobId`, `Stream`
(`stdout`/`stderr`) and a `Sequence` number per stream starting at 0 → the gateway stores
each chunk idempotently (unique on `JobId`, `Stream`, `Sequence`; a duplicate is
acknowledged and ignored, and wakes no page; of stored chunks every 16th does) and acknowledges it after the write → the agent deletes a chunk
from disk only after its ack and, after a reconnect, resends every unacknowledged message
(started, chunks, completion). When the database write fails the gateway sends no ack, so
the agent sends the message again on the next connection.
When the process exits the agent sends `JobCompletion` with the exit code and, per stream,
the final chunk count, total byte count and SHA-256. Execution state and output state are
separate:

- **Execution**: `JobCompletion` sets `State` at once, whatever the output looks like:
  `succeeded` for an exit code the script lists as success, info or warning and `failed` for one it lists as an error (0.6.0;
  the gateway reads the lists of the script, a column grant of only those columns, and stores what the code meant as
  `ExitStatus`; a code the script does not list, a deleted script and a job without a script: 0 succeeds and any other code
  fails), `failed` for a timeout or a script that could not start, `refused` for an agent refusal and `lost` for `interrupted`. Only the
  first completion counts. A job that stays `running` without a `JobCompletion` for 15
  minutes beyond its timeout becomes `lost`: the result is unknown, and the UI says so rather
  than guessing.
- **Output**: `OutputState` is `receiving` while chunks arrive and becomes `complete` when
  every chunk up to the announced counts is stored and the byte counts and hashes match,
  or `incomplete` when they do not. The agent keeps unacknowledged output on disk for 7
  days and sends it again on every reconnect; when output is still not complete 7 days after
  the completion, `OutputState` becomes `incomplete` for good. So a job can be `succeeded`
  with output `incomplete`.

Output per job is capped at 50 MiB (a constant for now, not per policy); beyond the cap the
agent stops sending, records the truncation in `JobCompletion` (`OutputTruncated`) and the
UI says so. The gateway also stops storing a job's chunks past the cap plus one chunk, so a
hostile agent cannot fill the database. The UI shows the first 1 MiB per stream, updated live
while a job runs. Execution is never repeated to recover output. Output is kept 90 days and
the job history 13 months (retention).

**Script approval.** When a site's policy has script approval required, jobs for its
endpoints may only run the current version of a library script, and only when it is approved. An
author saves a version → another user with the permission to approve scripts reviews the body and approves it after entering a
fresh TOTP code (a code is accepted once: the same code within 3 minutes is refused, a wrong code
counts towards the account lockout and is audited) → the approval is stored with the version's
SHA-256 → any change creates a new version that needs approval again. Jobs only run library
scripts, so there are no ad-hoc scripts to refuse. Switching approval off in a policy needs the permission to approve
scripts, and so does every change that takes an endpoint out from under a policy that requires approval (0.9.0, security
review): linking a policy without approval on a more specific level, unlinking, deleting the policy, narrowing the endpoints it
is for, moving an endpoint to another site, overriding its class and changing a client template. `ScriptApprovalGuard` lists the
endpoints that require approval before the change and refuses, rolling back, when any of them no longer does after it. A
script check of a monitoring template or an endpoint runs a library script on every endpoint it reaches, so adding, editing,
switching on, adjusting or copying one needs View scripts and Run scripts (`ScriptChecks`). So does saving, switching on or linking a task with a
script step, and everything that brings a script check or such a task to an endpoint: creating a client from a client template, moving an
endpoint and overriding its class (`ScriptPlacementGuard`, after 0.9.1); losing them is always allowed. A script holds no characters a reader does
not see (control, format and bidirectional characters, `ScriptLanguages.Validate`), so who approves it reads what runs; a stored version
shows them by their code. The setting is off by default and recommended
for server sites. Scripts live under Settings, Templates, Scripts: View scripts lets a user read
them, Edit scripts write them and Approve scripts approve them (by default every role, admins and technicians, and admins). Who a script
is available for (one client or every client) never changes; a copy gives it to every client or another client.

**Tasks (0.6.0, decided 2026-10-14).** A task has one or more steps (decided 2026-10-15), each a library script with the account it
runs as, or a restart of the endpoint with how long Fleeto waits for it to come back; it is for a class, and is linked to clients, sites and endpoints (`ClientAutomationTasks`, `SiteAutomationTasks`, `EndpointAutomationTasks`) and to monitoring
templates (`MonitoringTemplateAutomationTasks`, 2026-10-15); the links add up like those of monitoring templates, and
`AutomationTaskTargets.Linked` is the one rule for which endpoints it reaches (only endpoints with an agent, of its client and class).
Through a monitoring template it reaches every endpoint that gets the template: linked to its client, site or itself and for its
class, as for the checks of the template, also where the template is linked later. Linking a task to a template changes what the
template does wherever it is used, so it needs Edit tasks and Edit monitoring templates and, for a global template, access to
everything the template is used on; a global task linked to a template counts as used wherever the template is. Whoever links the
template to a client, site or endpoint thereby also starts its tasks there, as it starts its checks (script checks included).
Tasks are linked on the task page, to one endpoint on its Tasks tab (link a task, unlink it, or create one linked to it), and to a
monitoring template on its page, which lists the tasks linked to it. It
starts in four ways:

- *Schedule*: once, every N days, every N weeks on chosen days or every N months on a day (the last day of a shorter month),
  optionally again every 15 to 720 minutes until midnight, in an IANA time zone between a start and an optional end date.
  `AutomationTasks.Occurrences` computes them with the daylight saving rules of maintenance windows.
- *Check alert*: an alert of one of its chosen template checks opens on an endpoint (at most once an hour per endpoint).
- *Managed*: an endpoint is switched to managed (`Endpoint.ManagedSince`, set by the tier change).
- *Run now*: a user with Run tasks now and Run scripts (and Restart endpoints for a task with a restart) starts it; web writes the
  run, which names that user, and a waiting target per endpoint; the workers run its steps like those of any run.

The workers (`AutomationTaskService`, every 30 seconds and on `fleeto_tasks`, `fleeto_alerts` and `fleeto_jobs`) keep per task an
`AutomationTaskState`: the occurrences handled and how far they read alerts and managed switches. A task they see for the first
time, or whose schedule changed, counts from that moment, so nothing from before starts it. Alerts and switches are read in pages until
there are none left, so many at one moment leave none out. Each start is an `AutomationTaskRun`
per client with an `AutomationTaskRunTarget` per endpoint: due at the run plus the endpoint's share of the random delay
(`AutomationTasks.DelayFor`, the same for a run and endpoint), valid until the next occurrence when the task catches up (between
an hour and 7 days, a day for a run that is not scheduled) or an hour when it does not. Agent-only endpoints are left out; one
that cannot run every step (a script's language does not run on its platform, a script of another client, or a restart step on an
agent before 0.6.0 or another platform than Windows and Linux) is listed as skipped with the reason before the first step starts.
When a target is due the workers write the job of the first step without a user (`AutomationTasks.AutomaticInitiator`) and its
signing request, unless a previous run of the task is still busy there, between steps included (skipped, or waiting until it
ended, as the task says), the endpoint can no longer run it, or the run expired. A scheduled occurrence runs once per client
(unique index), whatever the workers retry. `TaskPlan` loads the steps of a task in order; a task without step rows (written by
the build before steps) runs its own script as its one step, whose job carries no step.

The workers follow every ended job of a run (before they start new runs in the same pass, so an endpoint that just finished is free
for the next run). The step passed when its job succeeded, which for a script the exit codes of the script decide (success, info
and warning; 0.6.0), or, for a job that ended before those existed, when it exited with a code the step counted as success; a
restart passes only when the agent reported the endpoint back. When the step passed, or may fail and its job was not
cancelled, and a next step exists, they write the job of that step at once (woken by `fleeto_jobs`), valid for a day when the task
catches up and an hour when not; a next step that cannot start ends the run with the reason. Otherwise the run ends on the
endpoint (`FinishedAt`, `Outcome`): succeeded when every step passed, failed otherwise, and `HasWarning` when a step ended with a
warning. A failed run opens an alert of kind `Task` on the endpoint (target: the task id) when the task asks for it and the
endpoint is not in maintenance, naming the step for a task of several steps, or raises an open warning of the task to its
severity; a run that succeeded with a warning opens a warning when none is open; a run that succeeded without one resolves it, and so does deleting the task or switching its alert off. An expired first step
is a missed run, not a failure; an expired later step is a failure. Settings, Tasks shows per run every endpoint with how far it got
(`Running step 2 of 5`, `Failed at step 3`) and every step with its state, exit code and the start of its output, and exports the
run as CSV, a row per endpoint and step (the first 64 KB of the output and 16 KB of the errors per step; a value a spreadsheet would
read as a formula is kept as text).

*Restart (steps).* A job of type `Restart` has no script; fleeto-signer composes it with `RestartJob {}` and the wait of the step as
its timeout, for a Windows or Linux endpoint whose agent knows it (`RestartRules`). The agent records the boot time and the
deadline in the job's directory, reports the start, and runs a fixed command (`shutdown.exe /r /t 60` on Windows, `shutdown -r +1`
on Linux) with a notice to a signed-in user. When the agent stops for the restart it leaves the job open; after the start it
reports success with one line of output once the boot time is newer than recorded, or keeps waiting until the deadline when the
agent restarted without the endpoint. Without a restart before the deadline it cancels the planned restart and reports a timeout.
The server marks the job lost as for every job when nothing comes back, and the step fails. The Tasks tab of an endpoint
(`TaskService.GetForEndpointAsync`) lists the tasks that apply to it by the same targeting rule, with the levels they are linked
on, the next run (a run already waiting there, else the next occurrence) and the last run, and the newest 50 runs on the
endpoint; the output opens with the permission View jobs.

*A step run again (0.9.0, decided 2026-11-05).* On the Tasks tab a user with Run tasks and Run scripts starts a new run of a task on
that endpoint only (Run now, `TaskService.RunNowAsync` with the endpoint), acts on the alert of the task there (acknowledge, hold,
resolve, each with its comment), and runs one step of the last run there again: any step, one that did not pass, did not run or
passed (decided 2026-12-04; Restart endpoints for a restart step). Web writes an `AutomationTaskStepRetry` only when the run ended there, it is the last run of
the task on the endpoint, nothing of the task is busy there and the endpoint can still run the task; the workers write the job of
that step in the same run with `TaskRetryId` and the user's name, point the target at it and clear its outcome, and close the retry
with its reason when it cannot start. No next step follows a step run again. The run is judged on the newest job of every step: it
succeeds once every step of the task has a job that passed, which resolves its alert; a step that passes while later steps never ran
leaves the run failed with "Step 5 has not run in this run", and those steps can be run one by one. A retry that fails again keeps
the alert open, or opens one when the alert was resolved by hand; so does a step that passed before and fails when run again, which
turns the run into a failure. Every request is audited as `task.step_retried`.

Only the workers write a job without a user (§5): a trigger lets them write one only for a step of an enabled task as the step says
(its script and account, or a restart for a restart step) in a run of that task that Fleeto started or that names the user who
started it by hand (`TR_Jobs_Origin`), and ask for its signature only for such a job; nobody else writes a restart. Web writes
tasks and their steps and the workers only read them. Before it signs, fleeto-signer checks again that the task exists and is on,
that the step is one of its steps and matches the job, that the task applies to the endpoint, and:

- for the first step of a run Fleeto started, that it starts on what started the run (an occurrence of its schedule, an alert of
  one of its checks on that endpoint at that moment, the endpoint becoming managed at that moment), that no other job of the run is
  there, and that no job of the task was signed for the endpoint for another run in the last 15 minutes;
- for a later step, that the job of the step before it in the same run ended and passed, or may fail and was not cancelled, judged
  from the jobs the gateway completed and the steps as they are now, never from what the workers wrote about the run;
- for every step of a run started by hand, that its user still holds Run tasks now and Run scripts (Restart endpoints for a
  restart) and still reaches the endpoint, within a day of the start;
- for a step run again (0.9.0), that its retry names this job, run, endpoint and step and was asked within a day, that the user who
  asked still holds the same permissions as for Run now and still reaches the endpoint, and that no other job of the task is busy
  there. What started the run and the order of the steps do not count: the user decided to run this step.

Script approval of the policy follows for a script step as for every job. A script a task or a step runs cannot be deleted.

**Remote session (0.3.0).** Screen takeover is built into Fleeto: no external tool, no third-party account. Two kinds, each in its own
popup window opened from the right-click menu of the endpoint list (the buttons on the endpoint detail were removed in 0.6.0): **remote
control** (the screen, served by the agent; from step 3) and **remote background** (terminal, files, services and
processes, served by the watchdog; the terminal from step 1). Opening remote control again brings its window to the front;
opening remote background again opens another window with a session of its own (0.7.0, decided 2026-10-26), on the same endpoint or another, up to
`MaxSessionsPerEndpoint` (8) sessions per endpoint, which the gateway and the endpoint both hold. Transport, decided 2026-09-16 without a prototype: a
WebSocket relay through the gateway on port 443, no WebRTC. Traffic passes the VPS either way (TURN would too), UDP is
often blocked at customers, and every session gets its own sockets, so screen traffic never blocks an agent's control
connection. The flow for one technician (a participant):

1. The technician opens the window of a managed endpoint and starts the session, with an optional reason → the browser
   generates an ephemeral X25519 key pair; the private key is not extractable → web checks permission, client scope, tier and
   that the serving service is online and new enough, then writes the `RemoteSession`, the `RemoteSessionParticipant` with
   the browser's public key, a `SigningRequest` (`RemoteSessionToken`, web only) and the audit entry
   `remote_session.requested` in one transaction, and waits up to 20 seconds.
2. fleeto-signer decides again from the database (participant still requested and at most 60 seconds old; user exists, has
   two-factor authentication and holds `remote.control` or `remote.background`; endpoint managed, license included; valid
   browser key) and signs a `RemoteSessionToken` (context `fleeto-remote-session-v1`): participant, session, instance,
   endpoint, kind, serving service, technician, browser key, issued at, valid until (60 seconds), and the policy's idle
   timeout and file size cap. Audited as `remote_session.signed`. A request web gave up on is never signed.
3. Web returns the token, its signature and the public key fingerprints (SHA-256 of the SubjectPublicKeyInfo) of the
   serving service's valid certificates. The browser opens `wss://<fqdn>/relay/v1/sessions/<participant>` (Caddy passes
   it to the gateway's relay port) and sends the token as its first message.
4. The gateway checks the Origin (the instance's web URL only), a per-address rate limit, a place to wait (§5), the token signature against the
   instance signing keys, the participant in the path, the instance and the validity on its own clock, then **claims the
   participant once**: `Signed` becomes `Connecting` only while the stored token is byte for byte the one presented and
   still valid. It refuses an endpoint whose stored tier is not managed, and sends `RemoteSessionOffer` with the token over
   the control session of the serving service (at most 8 sessions per endpoint).
5. The service verifies the token against its pinned instance signing key (instance, endpoint, service, kind, validity with
   5 minutes clock tolerance), checks that its own verified configuration is managed, remembers the participant id so the
   token opens one session, generates its own ephemeral X25519 key and signs, with its certificate key (TPM or CNG where
   available), `fleeto-remote-endpoint-key-v1` || 0x00 || SHA-256(token payload) || its public key. It opens
   `wss://agents.<fqdn>/v1/relay/<participant>` with its client certificate and sends `RelayEndpointHello` (its key, the
   signature as r || s, and its certificate's SubjectPublicKeyInfo). A refusal goes back as `RemoteSessionRefused` over the
   control session and reaches the browser.
6. The gateway pairs the socket only with the certificate of exactly that endpoint and service (allow list), records the
   participant `Connected` and the session started, audits `remote_session.joined` (and `remote_session.started` for the
   first technician of the session, 0.8.0), and gives the browser the key,
   signature and certificate key. The browser accepts the certificate key only when its fingerprint is one web gave,
   verifies the signature with it, and derives the keys.
7. Keys: X25519 shared secret → HKDF-SHA256 with salt SHA-256(token payload) and info `fleeto-remote-v1` || browser key ||
   endpoint key, 64 bytes: browser to endpoint, then endpoint to browser. Every frame is AES-256-GCM with a 96-bit nonce of
   four zero bytes and a 64-bit big-endian counter per direction, starting at 0 and never sent, so a changed, replayed,
   dropped, reordered or reflected frame fails and ends the session. From here the gateway passes binary messages of at
   most 1 MiB unread in both directions.
8. Inside the session every decrypted frame starts with a type byte: Hello (what the endpoint offers), Open and Opened (a
   terminal on a channel), Data (a 16-bit channel and raw bytes), Resize, CloseChannel, Closed (exit code), IdleWarning,
   End and Activity; bodies are JSON except Data. Without input for the policy's idle timeout (default 30 minutes) the
   endpoint warns 2 minutes before and ends the session. There is no maximum duration.
9. When either side closes, the relay closes the other; the gateway ends the participant (`Ended`, with the reason) and the
   session once nobody is connected, and audits `remote_session.left` and, when the session ends, `remote_session.ended` with
   its reason and duration in seconds (0.8.0; by the technician who left last, or by the system after a gateway restart or when the
   workers end a session left without technicians). Audit details are camelCase like every other entry. Revoking the certificate or the endpoint, switching
   it to agent-only (checked on every endpoint status notification and every minute) and a gateway restart end the relay;
   at its start the gateway ends every connection left from before. The workers end participants that never connected
   within 5 minutes.

**Proxmox web interface (0.8.0, `PROXMOX-WEB.md`).** A third kind of remote session, `ProxmoxWeb`, served by the agent, and a fourth, `SynologyWeb`, for the web interface of DSM on a Synology NAS (`PROXMOX-WEB.md` §8, fixed target `127.0.0.1:5001`), whose participant is
**Fleeto Connect** on the technician's PC instead of the browser. The window in web writes a claim and starts a `fleeto-connect:` link;
Fleeto Connect posts the claim with its own ephemeral key to `/connect/v1/claim`, and web writes the session, the participant and the signing
request as in step 1 above, so steps 2 to 9 are the same. Inside the session the frames are tunnel channels (`0x20` to `0x23`), which the
agent connects to `127.0.0.1:8006` on the Proxmox VE host and nothing else; Fleeto Connect speaks TLS to pveproxy over them, pinned to the
certificate the agent read from pveproxy, and serves the browser on `http://<name>.localhost:<port>/`, a name of its own per session, behind
a one-time cookie. Unlike the browser in step 6 it takes the certificate key fingerprints from the token, where the signer puts them for these
two kinds with the host name of the endpoint, and verifies the token with the instance signing key it pinned (0.9.1). The browser
shows the pages of Proxmox itself; Fleeto sees none of them. When nothing claims the link within 8 seconds the window proposes to install
Fleeto Connect (Windows: a per-user exe; Ubuntu: a `.deb`), served by web from `/app/connect` of the web image and listed in the release
manifest as `connectFiles`. Ending it in the window marks the participant revoked, which the gateway ends.

**Remote control (0.3.0 step 3, Windows).** Windows 10 and Server 2016 or newer. The technician chooses the Windows session when opening:
by default the console (sign-in screen and UAC included), or a signed-in RDP session. Served by the agent, not the watchdog, because showing and using the screen needs a
process in the Windows session. The token carries the Windows session to show (`windows_session_id`, 0 for the console). The
session is the same in every way as remote background — token, relay, key exchange, AES-256-GCM frames, idle timeout — but it
carries the screen only: the agent ignores terminal, file, service and process frames on a remote control session, and the
watchdog refuses a remote control token (it serves remote background only). The agent runs as SYSTEM, so it can start a helper in
any session, including the console with the sign-in screen and UAC.

- The agent starts one helper process for the session, `fleeto-agent remote-helper`, as SYSTEM in the chosen Windows session (its
  own token, duplicated and moved to that session; needs `SeTcbPrivilege`, which SYSTEM has). The helper talks to the agent over
  anonymous pipes only it inherits, and lives in a job object that ends it when the agent stops. It attaches its thread to the
  input desktop and follows it as it switches (Default, Winlogon for the sign-in screen and UAC), so those are shown and usable,
  and it follows the console to another Windows session (fast user switching). A helper that stops is started again a few times.
- **Capture** (step 5): a whole monitor comes from DXGI desktop duplication (a few milliseconds where GDI needs tens of them for a
  large screen); "All monitors", a rotated monitor, an RDP session and anything duplication refuses use GDI (`BitBlt` into a DIB
  section), which works on every desktop, RDP sessions and VMs without a GPU. The first image of a new duplication comes from GDI
  (duplication's own first frame is black), a lost duplication (desktop switch, display change) is made again after a second, and
  the cursor is drawn in with GDI either way. With **tiles** the image is cut into 64-pixel tiles; only changed tiles
  travel (the browser decodes an image only when the size in its header is that of its tile), a run of changed tiles in a row as one rectangle, PNG when it has few colors (text, windows) and JPEG otherwise, at a
  quality that drops on a slow link. The endpoint sends the next frame only after the browser acknowledges the last, so a slow
  link never floods the relay. Frame types are a separate range (`0x10`–`0x1F`) next to the remote background frames.
- **H.264** (0.3.0 step 5, decided while building 2026-09-18). The browser names the codecs it decodes in `FrameStart`
  (`codecs: ["h264"]` where WebCodecs decodes H.264 Main profile); the hub passes the helper only the codecs every technician in
  the session named, so one browser without H.264 keeps everyone on tiles, and gives the helper a new Start when such a browser
  leaves. The helper encodes with Media Foundation: the GPU's hardware encoder first (an asynchronous transform driven by its
  events), the Microsoft H.264 encoder that ships with Windows otherwise; both run on a thread of their own with COM, so the capture
  thread can still follow the input desktop. The image is converted to NV12 (BT.709, limited range) in the helper. The encoder runs
  Main profile, no B pictures, low-latency mode, constant bit rate, key frames only when asked: on a Start (a technician joined or
  changed monitor), a desktop switch, a new size, an acknowledgement timeout, or a browser that asks again after a decoder error. A
  frame is one access unit (Annex B, SPS and PPS in front of every key frame) cut into `FrameVideo` parts of at most 768 KiB; the
  header carries the frame number and flags where `FrameUpdate` has them, so the hub's flow control treats both alike, plus the
  size and two timings for the browser's latency estimate (capture and encoding on the endpoint, time waited after the previous
  acknowledgement). An unchanged screen is encoded 8 more times so the picture sharpens, then nothing is sent until it changes.
  The **bit rate** starts at half of about 0.1 bit per pixel at 25 frames a second (2 to 16 Mbit/s) and follows the link: the
  round trip is learned from small frames, the bandwidth from frames of the planned size, and the bit rate aims at 70 percent of
  it, dropping at once and climbing 15 percent after 10 frames with room. **Fallback to tiles** is automatic: an endpoint without
  Media Foundation (Windows Server without the feature, N editions) or an encoder that fails while it runs (a failing hardware
  encoder first hands over to the software one) puts that helper on tiles and says why in `FrameInfo.fallback`; a browser whose
  decoder fails twice asks for tiles with an empty codec list. `FrameInfo` names the codec, the encoder and the capture, and the
  window shows them with frames a second, bit rate and the latency estimate. Measured on a developer laptop (Intel Core Ultra 5,
  3840 x 1080): capture 5.5 ms (DXGI) against 42–51 ms (GDI); 1920 x 1080 NV12 conversion 2.2 ms, encoding 6 ms (software) or
  16 ms (Intel hardware); the output decodes in Edge with WebCodecs. Older browsers and agents keep working: a Start
  without codecs gets tiles, and a `FrameInfo` without a codec shows as tiles.
- **Keyboard**: a key that produces a character is sent as that character and typed with the key of the endpoint's active layout
  and the modifiers it needs there (so AZERTY against QWERTY and the sign-in screen keep the character), a Unicode character when
  the layout lacks a key for it; named keys and Ctrl/Alt shortcuts go as the physical scan code. The helper remembers what it holds
  and releases everything when the window loses focus or the session ends, so no key stays stuck. **Mouse**: absolute position in
  the shown image, buttons and wheel. **Type clipboard** enters the browser clipboard as keystrokes. **Ctrl+Alt+Del** is sent by
  the agent service (`SendSAS`), which needs `SoftwareSASGeneration` to allow services; the agent sets it to 1 when it is missing
  (a group policy that sets it otherwise wins), and the button says why when it is off.
- **Reconnect** (decided 2026-09-17): a dropped session opens a **new** session in the same window with the same reason and Windows
  session, up to three tries; the audit log then shows two sessions. Resuming the same session is not done, because the token is
  single use and a session ends the moment nobody is connected.

**Remote control only where there is a desktop (0.6.0, decided 2026-09-25).** The agent reports with its inventory whether the
endpoint has a graphical desktop (`Inventory.desktop`). On Linux it is `graphical` when a display manager is installed
(`/etc/systemd/system/display-manager.service` or `/etc/X11/default-display-manager`), the active session of seat0 is X11, Wayland
or Mir, or an X server runs; `none` otherwise, which is the usual Linux server. On Windows it is `none` for Server Core and Nano Server
(`InstallationType` in the registry) and `graphical` otherwise. The gateway stores only those two values. Where it is `none`, the
right-click menu of the endpoint list leaves remote control out and web refuses to open it, with remote background as the way in;
an empty value (an agent older than 0.6.0) keeps remote control as before. The signer does not check it: a desktop is a capability,
not a permission, a session on an endpoint without one only fails to show anything, and the signer then needs no access to inventory
(personal data). Remote control and remote background open from the right-click menu only; the endpoint detail has no buttons for
them (0.6.0).

**Remote control on Linux (0.3.0 step 6, X11, decided 2026-09-19).** The same session, hub, frames, tiles, keyboard plan, clipboard and
consent as on Windows; only the platform layer differs. The X11 protocol is spoken in pure Go with `github.com/jezek/xgb` (the agent
is built without cgo). Remote control on Linux needs agent 0.3.0-alpha.16 or later; web and the signer refuse an older one.

- **Only the console** is shown: the active session of seat0 (`loginctl show-seat seat0`), including the sign-in screen when it runs
  on X11 (LightDM, SDDM). Web offers no session choice for Linux, and the signer refuses any other session number. A Wayland session
  (and the GDM sign-in screen, which is Wayland) cannot be shown: the technician is told so in the window, and remote background
  works. A text console gets the same kind of message.
- **The display and its cookie**: the agent (root) finds the X server of that session in `/proc` (its display, `-auth` file and VT),
  and reads the display's MIT-MAGIC-COOKIE-1 from the server's own authority file, else from the session's `XAUTHORITY`, the user's
  `~/.Xauthority` or GDM's file. Some of those paths come from the user, so a file is read only when it is a regular file, opened
  without blocking, and at most 1 MiB; only a 16-byte cookie is taken from it.
- **Children drop root before they talk to X.** The agent starts `fleeto-agent remote-helper`, `remote-clipboard` and
  `remote-consent` as root with pipes, and gives each its display, cookie and account in the first pipe frame (`FrameX11`), never in
  its environment or command line. Each switches the whole process to its account before it connects: the helper to **nobody**, the
  clipboard and the consent prompt to the **user of the session**. A child that would stay root refuses to run. Children end when
  their input closes (the agent stopped), without a parent-death signal, which Go ties to a thread.
- **Screen**: `GetImage` of the root window (24-bit TrueColor, 32 bits a pixel, the format every PC X server gives; anything else is
  refused with the reason), the cursor from XFIXES blended in, monitors from RandR 1.5 (the whole screen without it), tiles as on
  Windows. H.264 is Windows only for now.
- **Input** through XTEST. The keyboard plan of keys.go is shared: a character is typed with the keycode and level (plain, Shift,
  AltGr as ISO_Level3_Shift, both) the X keyboard mapping has for it in the active XKB group; a physical key is its evdev code plus
  8. A character no key has is typed through a spare keycode mapped to its keysym for the moment and given back when the helper
  stops. Wheel notches are buttons 4 to 7. Ctrl+Alt+Del does not exist on Linux: the button is not shown.
- **Banner**: an override-redirect window at the top of the primary monitor in the brand's teal with white text (a core font, so
  nothing has to be installed), with an empty input shape so clicks pass through, raised every 2 seconds.
- **Consent**: a window in the middle of the primary monitor, as the user of the session, with Allow and Deny and the seconds left;
  Deny is the default (Enter and Escape refuse), and the keyboard is grabbed while it shows. No answer grants access (as on Windows).
  Nobody signed in (the sign-in screen) grants access at once.
- **Clipboard**: the CLIPBOARD selection, watched with XFIXES. Copied files are read as `x-special/gnome-copied-files` or
  `text/uri-list` (local `file://` paths only), text as `UTF8_STRING` or `STRING`; only what is copied during the session is offered.
  Text from the technician and pasted files are offered by owning the selection (`UTF8_STRING`, `STRING`, `TEXT`,
  `text/plain;charset=utf-8`, and for files `text/uri-list` and `x-special/gnome-copied-files` as a copy). Data over 64 KiB travels in
  INCR pieces both ways. Pasted files wait in `/run/fleeto-remote-clipboard` (memory; root-owned folders that others may pass through
  but not list or write), and are handed to the user of the session (owner, mode 0600) when they go on the clipboard.

**Several technicians (0.3.0 step 4, decided 2026-09-17).** Each technician gets their own participant, token and key exchange with
the endpoint; there is at most one remote control session per Windows session. When web opens remote control on a Windows session where
a session still has a technician in it or on the way, it adds the participant to that session (audited `remote_session.requested` with
`JoinsRunningSession`) instead of starting another.

- The agent joins every connection that names the same session id into one **hub** (`screen.Sessions`) with one helper: one screen,
  one monitor choice (a Start of any technician changes it for all and gives everyone a whole frame), one banner, and input from each.
  Every frame of the helper goes to each technician over their own queue. The hub acknowledges a frame to the helper when every
  technician drew it, except a technician who is more than 3 seconds behind someone who did; a technician whose queue reaches
  512 frames is disconnected ("too slow to follow the screen") so the others keep their screen. A technician who leaves releases
  every key and button; the last one ends the helper.
- Each technician gets the list of technicians (`FrameParticipants`) and the pointer positions of the others (`FramePeerPointer`, at
  most 25 per second), drawn over the screen with their names.

**Consent and banner (0.3.0 step 4).** The signer decides from the effective policy and the endpoint class and puts the result in the
token: `consent_required` and `banner_visible` only on a workstation, `consent_timeout_seconds`, and `clipboard_enabled` on every
endpoint (a missing field means off). Web and the signer refuse remote control for an agent older than 0.3.0-alpha.7, which would
ignore consent and banner.

- Only the **first technician** of a session is asked (decided 2026-09-17). Until the answer, nothing of that session reaches the
  screen: no helper starts, and the technicians who wait (the first and whoever joined meanwhile) see a countdown (`FrameConsent`).
  The agent service starts `fleeto-agent remote-consent` (0.8.0) as the user signed in on the Windows session, in that session on its
  default desktop, with the same pipes and kill-on-close job as the clipboard process; it draws a window in the style of Fleeto with
  plain Win32 and GDI (title, the technician, the message, a teal bar counting down, Deny as the default button and Allow). Enter, Escape
  and closing refuse; only a click on Allow (or Tab and Space) grants; no answer grants. When the process cannot start or show its window,
  the service falls back to a message box (`WTSSendMessage`, Yes/No, default No, topmost) with the same texts. The window runs as the
  user, never as SYSTEM on the user's desktop, so another process of that user could answer it: accepted, because only that user could
  allow the session that way anyway.
- **Texts (0.8.0, decided 2026-11-04).** The title, message and button labels come from the effective policy, signed in the token (`consent_title`,
  `consent_message`, `consent_allow_label`, `consent_deny_label`) only when the workstation asks for consent; empty is the English
  default. Web, the signer and the agent each clean and cut them (60, 400 on 8 lines, 20 characters); they are drawn as plain text only,
  and the agent always draws the technician's name itself, so a policy cannot hide who is asking. Under a custom message the prompt shows
  only the seconds left; under the default one it says access is granted without an answer. The technician's window shows a card with
  who is asked and a bar counting down (`FrameConsent` with `user` and `secondsLeft`). With nobody signed in on the Windows session (the sign-in screen)
  access is granted at once; when the prompt cannot be shown the session ends, because the policy asked for consent. On Linux a desktop session of
  root is somebody signed in as well; the prompt never runs as root, so such a session ends. The outcome is
  reported for the audit log (`consent.granted`, `consent.refused`, `consent.timeout`, `consent.not_asked`, `consent.failed`, target the
  signed-in account). Everyone who joins a granted session sees the screen at once.
- **Consent belongs to the person who gave it (0.9.1).** Where the policy requires it, the agent checks who uses the shown session before
  every start of the helper and while it runs (every half second on Windows, every 2 seconds on Linux). When somebody else comes on the
  screen, by a console switch or a sign-in on the same session, the helper and the clipboard process stop, input and files are
  refused, and that person is asked with the same prompt, which names every technician in the session; a refusal ends the session, no
  answer grants. The sign-in screen, and the same person coming back from it, need no new answer. A technician who signs in at the
  sign-in screen is asked too, so they wait for the timeout. A session whose user cannot be read counts as somebody being there.
- The **banner** (when the first technician's token says so) is a click-through, topmost window at the top of the primary monitor
  naming every technician in the session, in the brand's teal. The helper shows it on a desktop thread of its own (a thread that owns
  windows cannot follow the input desktop), so it is part of the captured screen too.

**Clipboard (0.3.0 step 4).** Only for technicians whose token enables it; the endpoint refuses clipboard frames and requests otherwise.
The clipboard of a Windows session belongs to the user signed in on it: Windows Explorer hands its copied files out through OLE, and a
process running as SYSTEM gets nothing from it and cannot replace what is there (measured on the test endpoint, 2026-09-18). The agent
therefore starts a second process for the session, `fleeto-agent remote-clipboard`, with that user's own token (`WTSQueryUserToken`, their
environment, the same pipes and job object as the helper). It does nothing but the clipboard, so it can do no more than the user it runs as;
the screen, mouse and keyboard stay with the helper that runs as SYSTEM, because those need the sign-in screen and UAC. Without a signed-in
user (the sign-in screen) there is no clipboard, and the technician is told so when they use it. The clipboard process starts when the
screen does, so a copy on the endpoint is offered without the technician asking, and it moves along when the console switches sessions.
Its user can suspend it, as they can the consent prompt and the restart notice. So the agent never waits for a process that runs as the user:
frames wait in a short queue, and a process that does not read for 15 seconds is ended (0.9.1).

- **Text** both ways as UTF-8 (`FrameClipboard`, at most 512 KB). The clipboard process watches the clipboard of its window station with a
  clipboard format listener, and checks its sequence number every second so a notification that does not arrive costs a second instead
  of the whole session; a change that holds nothing is read again on the next tick, because a program copying files empties the clipboard
  before it fills it. What it cannot find on the plain clipboard it asks the clipboard's data object for (`OleGetClipboard`), because a
  program that copies files, Windows Explorer among them, leaves a marker on the clipboard and renders the files only when asked. It sends
  what another program copied; what a technician placed is never echoed back. The browser writes
  the text to the technician's clipboard when the window has the focus, otherwise at the next focus or click. The browser reads the
  technician's clipboard from the paste event (no clipboard permission): the paste shortcut (Ctrl+V, Shift+Insert) is held until the
  text went out, and the helper sets the clipboard before it injects the next input.
- **Files to the endpoint**, pasted or dragged into the window: the browser asks for a batch (`clipboard.begin`), uploads each file into
  it with the transfers of remote background (`clipboard.upload`, at most the policy's file size cap, at most 100 files) and places the
  batch (`clipboard.place`); the clipboard process puts them on the clipboard as `CF_HDROP` with the preferred drop effect copy, so pasting
  copies them. The **agent service** writes the files, into `%ProgramData%\Fleeto\RemoteClipboard\<session>\<batch>` with a protected DACL
  (SYSTEM and administrators full, the user signed in on the Windows session read only), and deletes the folder when the last
  technician leaves; the agent clears the whole folder when it starts. The helper takes its files off the clipboard when it ends.
- **Files copied on the endpoint** are offered to the browser by index (`FrameClipboardFiles`: names and sizes, folders counted but not
  offered); the technician downloads one with `clipboard.download`, only a file that is on the clipboard now. Uploads and downloads are
  audited as `clipboard.upload` and `clipboard.download` with the path.

**Client creation from template.** Technician picks a client template, enters code and
name → the sites in the template are created under the new client with their policy and
monitoring template links (references to the shared templates, not copies) → one audit
entry describes the whole operation. The dialog chooses the default client template first (0.9.0,
`ClientTemplates.IsDefault`, at most one by a unique partial index, audited as `client_template.default_changed`);
the server never applies it by itself, so a client created without a template has none; another template or none can still be chosen, and the
default changes no existing client (decided 2026-11-28). A client that follows no template
can follow one later (decided 2026-11-28: its sites are adopted by name or created, its own links that equal the template's follow it,
and the ones that differ stay and win unless the user replaces them; 0.9.0, `ClientService.FollowTemplateAsync`, planned by `ClientTemplateFollow`): the plan marks the
client's own links that equal the template's (and, when asked, the ones that differ) as links of the template, then
`ClientTemplateSync` applies the template as for a new client, in one transaction with the script approval guard. Settings, Client templates lists
the clients per template and those without one.

**Integration poll.** Worker runs each integration on its own schedule with timeout, retry
and circuit breaker → results are translated into the same check/alert model as agent
data → hypervisor hosts and VMs that exist only in Proxmox or vCenter are created with
`Source = integration` under the mapped client and site.

**API call** (0.2.1). Rate limiter per client address (before anything else, so key guessing is capped) → client
sends `Authorization: Bearer <api key>` (only that header counts; a session cookie never authenticates an API call) →
web parses `flt_<id>_<secret>`, reads the key by its id on every call (so revocation is immediate), compares the SHA-256
of the secret in constant time (a wrong secret for an existing key writes an `api_key.authentication_failed` audit entry)
and checks revocation and expiry → rate limiter per key (token bucket, applied after authentication so nobody can use up
another key's budget) → the endpoint runs as a `Caller` with the read-only role, the key's client scope and actor type
`ApiKey`, through the same context factory, global query filters, tier rules and, where the shape fits, the same
application services as the UI → an `api.request` audit entry (method, path, query, status) is written before the
response leaves; when it cannot be written the data is withheld with a 500.

**Backup.** Nightly, worker runs `pg_dump` per instance →
the file is encrypted on the VPS (ephemeral X25519 with the backup public key, HKDF,
chunked AES-256-GCM; see §5 Backups) before it touches the network
→ uploaded to the off-VPS destination with write-only credentials → the destination's own
lifecycle rule deletes backups after the retention period. The VPS can create backups but
cannot read or delete them; that it cannot overwrite one either takes versioning with Object Lock on the bucket (§5, Backups). A file above 128 MB goes to S3 as a multipart upload (0.6.0; one PutObject stops at 5 GB),
in parts of 64 MB or more, each with its own attempts and time limit; the multipart calls need `s3:PutObject` only. The
parts of a failed upload are aborted when the credentials allow it, otherwise a second lifecycle rule on the bucket
removes incomplete uploads.

## 5. Security architecture

### Keys and who holds them

```
Steaan, offline (hardware token, never on a VPS, never in CI secrets)
  ├─ release signing key (ed25519)   signs agent binaries, install.sh and the release manifest (image digests)
  └─ license signing key (ed25519)   signs license documents

Per instance, on the VPS
  root key (KEK)                     Docker secret, mounted in fleeto-web and fleeto-workers only
    └─ wraps → data keys (DEKs)      in the DB, one per purpose
                  └─ encrypt →       integration credentials, SMTP, Microsoft Graph secret or certificate key,
                                     webhook URLs and signing secrets, Action1, backup destination credentials,
                                     license document, the data protection key ring of web (0.6.0)
  web key                            Docker secret, mounted in fleeto-web only (0.9.1)
    └─ encrypts →                    TOTP seeds, hashes of the recovery codes
  signer key (KEK)                   Docker secret, mounted in fleeto-signer only
    └─ encrypts →                    instance signing key (ed25519): jobs, policies, check definitions, session tokens
                                     internal CA key: agent certificates, gateway server certificate
  backup public key (X25519)         in the DB; used for key agreement only (see Backups); private half offline
```

- The data protection key ring of web (the keys behind authentication cookies and antiforgery tokens) lives on a volume
  only web mounts, and every key in it is sealed with the `keyring` data key (0.6.0), so the volume alone cannot forge a
  session. A key stored unencrypted by an earlier version is revoked and deleted when web starts; its sessions sign in again.
- Hashed, not encrypted (verification only, high-entropy input): API key secrets and
  enrollment tokens, both SHA-256. User passwords: Argon2id.
- **The web key** (0.9.1, `WebKey`, `SecondFactorSecrets`): the workers hold the root key and make the backup of the whole database, so a
  data key under the root key does not keep the second factor of the users from them. A key that only web mounts does, and it also covers
  the hashes of the recovery codes, which are too short to be safe as a hash alone. Each value is bound to its user. For 24 hours after the
  first start with the key (setting `auth.web-key-since`) web writes these values as the release before did, so an image rollback leaves
  nobody without a second factor; then `SecondFactorSealing` seals what is stored. That start is written once, by web, and never again: a
  value that cannot be read or lies in the future ends the 24 hours at once. Without the key (a restore that lost it) the passwords
  still work, and the two-factor authentication of every user has to be reset.
- **Lockout** (0.9.0): 5 wrong passwords or codes lock an account for 15 minutes. The attempts on one account go one at a time
  (`SignInGate`, in memory, at most 10 waiting), so a burst cannot outrun the count. A lockout stops new sign-ins and fresh TOTP codes and
  nothing else: anybody who knows an email address can cause one, so it never ends a session and fleeto-signer does not look at it. A new
  password or a reset of two-factor authentication by an admin ends it. The sign-in form gives an unknown address, a linked user, a wrong
  password and a locked account the same answer after the same work (`Argon2idPasswordHasher.NoAccountHash`), and attempts that run together
  wait for each other on every address, whether it has an account or not (0.9.1).
- **Limits on the sign-in form over all callers** (0.9.1): a password check takes 46 MiB and a processor on purpose, and a limit per address
  does not bound the total. So at most half the processors check passwords at the same time (`PasswordCheckLimit`): others wait up to 5
  seconds, at most 200 of them, and then hear that it is busy, the same for every kind of address, without counting as a failed sign-in. The
  networks of one IPv6 /48 share 100 attempts in 5 minutes, next to the 10 of each address or /64.
- **Failed attempts in the audit log** (0.9.1, `FailedAttemptAudit`): the audit log is append-only and nothing removes its entries, so failed
  sign-ins and wrong API key secrets are written one by one up to a number per 10 minutes: 30 per account or API key, and 100 per way to sign in
  for everything that names no account. What comes above it is counted in one entry with the number and how many addresses it came from,
  without an address or a name. The limit per account is apart, so attempts on addresses without an account never hide those on one that has
  one, and it is above what the rule for an attack on an account needs. The signals of the security monitor count every attempt.
- Algorithms: AES-256-GCM for data and key wrapping, ed25519 for every signature, X25519
  for key agreement (remote control, backups), mTLS with per-agent certificates.
- **Rotation is not built** (the roadmap has it): not of the root key, the data keys, the signer key, the web key, the instance signing key or
  the internal CA. The format allows it: data keys are wrapped, so another root key only rewraps them.
- **After a leaked instance key** (the signer key, or the instance signing key or CA key it protects, for example through an image of the
  VPS): agents pin both public keys, so the leaked key counts until every endpoint enrolled again. Install a new instance under a new FQDN,
  or remove the old one first, with new secrets; enroll every endpoint again with its install command, which replaces what the agent pins;
  and take the old instance off the network. Replacing `signer.key` in place does not help: the signer then cannot read its keys. After a
  leaked root key, renew every credential stored in Settings as well.
- Decided: the root key, the signer key and the web key live in Docker secret files on the VPS,
  generated by `install.sh`, each with an offline backup made during the key ceremony. Compose
  mounts file secrets as bind mounts that keep the host owner and mode, so the files are
  `0440 root:10001` (10001 is the container user) inside a `secrets/` directory with mode
  `0700 root`: no other account on the VPS can reach them, and each file is mounted only into the
  containers that need it.

### Signing: release key versus instance key

Two keys with two jobs, strictly separated, and one that only guards the first installation:

- The **release signing key** belongs to Steaan. Release builds run in CI; CI produces the
  artifacts and their hashes, and a Steaan release manager signs them from the hardware
  token. The public keys (current and standby) are compiled into the agent and into
  `install.sh`. A compromised instance, VPS or CI runner cannot produce an agent binary that
  an installed agent or watchdog will install.
- The **install key** (RSA 3072) belongs to Steaan as well and is kept and used like the release key, outside CI. It signs the same release
  manifest once more (`manifest.json.installsig`) for the install commands and Intune packages, because neither Windows PowerShell 5.1 nor every
  openssl can verify ed25519. Web carries only the public key (§4, The first program is checked). In a build without it, the first program is not
  checked: the web address then decides what a new endpoint runs. There is no standby key: a saved command or package holds one key.
- The **instance signing key** belongs to one instance. It can sign jobs for that instance's
  managed endpoints and nothing else: it cannot sign binaries, and no other instance's agents
  trust it.
- **Agent updates (0.2.1).** The binaries carry no signature of their own: the signed release manifest lists each binary
  with its SHA-256 and size, and the agent and watchdog install one only after verifying that manifest against the release
  keys compiled into them. The instance distributes but adds no trust, so a compromised instance can withhold an update,
  hold back a ring or pause a release, and never install a binary of its own. Downgrades are refused (strictly newer
  versions only, and a missing watchdog only from a release at least as new as the agent), so an attacker cannot push an older signed
  release with a known flaw to an installed agent; a rolled back version is not tried again. The release workflow builds the binaries reproducibly and fails when those in the web and gateway images differ
  from the ones listed in the manifest. Authenticode signing of the Windows binaries is a separate, later step and does not
  replace this check.
- **Accepted risk:** a release that installs and connects but misbehaves later is not rolled back automatically; pausing
  the release stops it from spreading, and a fixed release has to be newer. An endpoint whose agent and watchdog are both
  broken needs the install command again.

### The signer

Whoever holds the instance signing key can run code as SYSTEM or root on every managed
endpoint of that customer. That is inherent to an RMM, so the key sits in its own minimal
container:

- **fleeto-signer** is the only container that mounts the signer key. It has no
  listening port and no outbound network access; it watches the database (LISTEN/NOTIFY)
  for `SigningRequest` rows. Its database role reads what it needs to decide and writes only
  signatures, request states and audit entries.
- Before signing it enforces rules independently of web: the permission of the initiator for the job (0.6.0, before that its role), that the groups of the initiator still give
  it the endpoint (0.6.0; admins always), managed tier of every target (a fourth layer of tier enforcement), script approval, validity window, rate
  limits (3,000 jobs per minute). The UI runs a script on one endpoint at a time; notifying every
  admin about bulk jobs arrives with running a script on a selection of endpoints.
- **What the signer signed is remembered where only the signer writes** (0.9.1): `SignedTaskSteps` (100 days) and `SignedPatchRounds`
  hold the steps of tasks and the rounds it signed, and `EnrolledKeys` the certificate keys it certified at an enrollment. The
  limits on task runs, one signature per step, round or planned restart and the refusal of an earlier enrollment do not depend on rows that
  the workers or the gateway may change or remove. A task runs only for a recent moment and only with the current version of its scripts.
- **One request never holds up the others** (0.9.1): the signer takes requests by id, configurations after everything else, and marks one it
  cannot read as failed. Refusals are audited up to 300 a minute; the next entry says how many were left out.
- **Every configuration that brings other script checks to an endpoint is in the audit log** (0.9.1, `agent_config.scripts_signed`), since
  those scripts run as SYSTEM or root. The signer refuses a configuration larger than the agent accepts (1 MiB); web and the workers fit it
  first by leaving out script checks above 768 KiB together, which then report an error.
- Optional four-eyes approval for scripts per policy (see §4, Script approval).
- **Accepted residual risk**: the signer decides on database content, and web can write to
  the database (what the other containers may change is limited by the triggers above). An attacker with full control of web can create jobs that pass the checks
  and have them signed, within the rate limits and, where approval is required, only for
  already approved scripts. What the signer does guarantee: the key cannot be stolen from
  web, a bug in web cannot skip the rules, every signature goes through one audited choke
  point, and the attack ends when web is cleaned up rather than when every agent is re-keyed.
- **Script approval does not hold against full control of web** (0.9.1, accepted risk): web checks the authenticator code and writes the
  approval, so whoever controls web can write one for a script nobody approved. Approval protects against a colleague, a stolen session and
  a mistake. To hold against web as well, the approver has to prove it to the signer directly, for example with a passkey whose public key
  the signer knows; that is on the roadmap.
- **What each container may change is limited in the database** (0.9.1, `RoleWriteLimitSql`), for the application roles only: a revoked
  certificate stays revoked, web included; the workers cannot change the class, site or tier of an endpoint, the updates a user chose or a
  signed job, and write no audit entry in the name of a user; only web does that. The audit log gives every entry its id and time itself.
  Only the workers write the link of the Action1 installer. A new column or action has to be added there, or it is refused.
- **The workers write only their own settings** (after 0.9.1, `RoleWriteLimitSql.Settings`): what they record themselves (license state, expiry
  warnings, statements of instance health, the state of the status host), a request of web they empty, and the default schedule of the
  end-of-life report. Everything else in `Settings`, such as the sign-in with Entra ID and the choice of patch management, is written by web
  alone, and `auth.web-key-since` once. A new setting the workers write has to be added there; a test names every setting. The workers can
  still read every setting, and they hold the root key, so the secrets in them are not hidden from the workers.

### What a compromised gateway cannot do (security review of 0.3.0 step 7)

The gateway is the container every agent and every browser reaches, so it is the most exposed one. It keeps no key that signs anything,
but it does write to the database and it carries the relay. The review of 0.3.0 found three ways it could still have reached further, and
each is now closed:

- **What the signer signs cannot change after it was asked for.** The gateway updates jobs, remote sessions and participants (delivery,
  state, the join, the end), and the signer builds what it signs from those rows. Database triggers (migration `ImmutableSigningBindings`)
  now keep the binding columns as they were inserted, for every role: a job's endpoint, script, version, run-as and validity; a session's
  endpoint, kind, component and Windows session; a participant's session, endpoint, user and browser key; and in all three the name of
  the technician, which the person at the endpoint reads in the consent prompt and the banner (migration `GatewayWriteLimits`). A signed payload or token cannot
  be replaced, and nothing goes back to waiting for a signature. Web also writes what it asked for into the signing request, which only web
  may create and nobody may update, and the signer refuses when the rows differ from it.
- **A watchdog certificate needs the agent.** A watchdog certificate is requested by the gateway over the agent's session. The agent now
  signs the request with the key of its own certificate (`fleeto-watchdog-csr-v1`), the gateway passes on the public key of the certificate
  the connection authenticated with, and the signer issues only when that key belongs to a current agent certificate of the endpoint and
  the signature verifies. Without it the gateway could have obtained a watchdog identity of its own and, with it, played the endpoint in a
  remote session (the browser trusts the fingerprints the instance knows). Agents older than 0.3.0-alpha.17 get no new watchdog
  certificate; their existing one keeps working and renews. The agent checks the watchdog identity every 10 minutes and replaces one that
  is missing, revoked, within a week of its end or does not match its key; one that cannot be read only after three checks in a row
  (0.9.0). Issuing revokes the certificate before it while the watchdog may still be connected with that one, so the watchdog marks a
  revocation only on its own certificate, and the agent checks the stored identity again once the previous process has ended.
- **The gateway cannot change what an endpoint is.** A trigger refuses a change of tier, client, site or class by the gateway role, so the
  tier the signer and web check cannot be raised from the connection side. Since 0.9.0 (security review, migration `EndpointColumnsPerRole`)
  the trigger is an allow list: the gateway may change only the online state and what the agent reports (`IsOnline`, `LastSeenAt`, the
  watchdog columns, `AgentVersion`, `Hostname`, the OS columns, `Architecture`, `ReportedClass`, the public address, the signed-in users,
  `AppliedConfigVersion`, `UpdatedAt`); every other column, and every column a later migration adds, is refused, so it can no longer write
  `ManagedSince` (which starts the tasks for an endpoint that becomes managed) or fake maintenance. A test makes every new column of
  `Endpoints` a decision. The workers cannot change the tier or `ManagedSince` either. The class decides policies and the consent prompt of
  remote control, so the gateway stores only what the agent reports (`ReportedClass`, migration `EnrollmentProof`): the trigger moves a change
  of `DetectedClass` there, which also lets the gateway of the previous release run after a rollback.
- **The gateway cannot use an enrollment token it sees, nor work from before an enrollment** (§4, Enrollment): the token signs one request
  and is not in it, and the instance CA signs from when signed jobs and configurations count. The endpoint also decides itself that a round
  (`PatchInstallJob.round`) never restarts a Proxmox VE host, whatever operating system the gateway reported.
- **The gateway cannot hand new agents its own signing key** (security review of 0.9.0). The enrollment response carries a signature of
  the instance CA key, which only the signer holds, over the instance id, key id and signing public key, and the agent pins the key only
  when it verifies against its pinned CA (§4, Enrollment). The CA key signs this message and the one about the enrollment besides
  certificates; the ASCII context at their start keeps them apart.
- **The gateway cannot write another audit entry than its own** (security review of 0.9.0, migration `GatewayWriteLimits`). The audit log
  cannot be corrected, so a trigger lets the gateway role insert only the actions it performs: the start, join, leave, refusal and end of
  a remote session, an accepted uninstall, the daily storage limit and an installed agent release. It writes them in its own name, or for a
  remote session in the name of a technician who takes part in that session, and the database sets the time. A test compares the
  list with the source of the gateway. The security monitor skips an entry with a time in the future, and one it cannot read stops nothing.
- **Of a request to run a check the gateway changes only `DeliveredAt`** (column grant), so it cannot turn one into a reset.

- **The gateway cannot stop agents for good or fill their disk** (security review of 0.9.0). An agent or watchdog that is told it is revoked
  asks again every hour (§4), so it returns by itself once the gateway is in order. Text from messages that are not verified is cut before
  it is stored, sent back or logged: a value in the log is at most 4 KiB, and each service logs at most 20 MB a day, with a last line that
  says so. **Accepted remainder:** a flood of messages can use up the log of that day, so what the service does afterwards is not in its
  own log; the audit log on the server does not depend on it.

Remaining by design: the gateway relays session traffic it cannot read, it can refuse or drop sessions, and it sees which technician works
on which endpoint. A compromised gateway that keeps a valid relay open is still a denial of service, never a way into a session. It can
still write a wrong moment or outcome in the audit log for a remote session somebody asked for, because only the gateway sees it happen.

### Agent identity and revocation

- Per-agent certificates, 90 days, automatic renewal, TPM-backed keys where available (§3).
- Recovery of an expired certificate (0.2.0, §4): the agent TLS port accepts an expired agent
  certificate in the handshake, because only a certificate can prove the key; the allow list,
  the recovery path and the signer each refuse it for anything but one renewal of a never
  revoked, most recent certificate within 365 days after expiry. `AgentRecovery` signing requests
  may only be created by the gateway role, and the origin trigger now refuses unknown kinds for
  every container role.
- Revocation uses an allow list in the database (`AgentCertificates`: issued, `RevokedAt` null,
  not expired), checked by the gateway on every handshake and pushed to live connections at
  once. No CRL or OCSP infrastructure. Deleting an endpoint removes its certificates, so it can
  never reconnect, except, for 30 days, to receive its signed uninstall command (§4, 0.6.0).
  Retention removes an expired certificate after 30 days, but keeps the newest one of every service of an endpoint for as long as
  an agent that was off may get a new certificate with it (`ProtocolLimits.RecoveryGrace`, 365 days; 0.9.1).
  Revoking an endpoint, deleting it and deleting a client lock the endpoint rows as the signer does to
  issue a certificate (`EndpointRevocationService.LockAsync`, 0.9.0): a renewal, recovery or watchdog
  certificate issued at that moment is revoked or removed with the others and its fingerprint reaches
  the uninstall request, and one asked for afterwards is refused.
- Certificates (internal CA, agents, gateway) use ECDSA P-256: Windows SChannel and the Windows
  platform key store do not support ed25519 certificates in TLS. Every application signature
  (configurations, licenses, releases) is ed25519.
- A certificate connecting twice at the same time is refused and raises an alert (§4).
- Watchdog certificates (0.2.1, §3) are separate certificates with the role *watchdog*: the gateway lets them open only a
  watchdog session, the recovery path refuses them, and `WatchdogCertificate` signing requests may only be created by the
  gateway role (origin trigger).
- The gateway has no persistent private key: at start it generates one in memory and gets a
  24-hour server certificate for `agents.<fqdn>` from the signer, renewed well before expiry.
- **The state of the agent on Windows belongs to the system** (0.9.0, security review). A standard user may create folders
  under `C:\ProgramData`, and the owner of a folder can always change its access. So `C:\ProgramData\Fleeto` gets owner
  Administrators and a protected DACL (SYSTEM and Administrators full control, Users read), and every state folder
  (`Agent`, `Watchdog`, their `updates`) is created with its owner and protected DACL at once. **An install never uses a folder
  that was there before**: it renames an existing `C:\ProgramData\Fleeto` away, creates a new one and deletes the old one, whoever
  owned it, because Windows checks access when a handle is opened and a handle from before keeps its rights under a new DACL.
  A folder that is in use cannot be renamed; the install then stops with its next step. It also stops when the folder holds an
  enrollment of the system that still works. A running agent or watchdog that finds a state folder of somebody else replaces it the
  same way (the watchdog then gets a new identity); only `C:\ProgramData\Fleeto` itself is taken over in place there, because the
  state in it is in use. A junction or symlink is always refused. On Linux the state folders are owned by root and a symlink is
  refused.
- **What the services read from those folders is limited too**: the update journal may only name the binary the service replaces, the
  `uninstalling` marker counts only when SYSTEM or Administrators (root on Linux) own it, and a marker or journal that started
  in the future (more than 5 minutes) does not count. The Windows install scripts download the agent to a new folder below
  Program Files, never to a temp folder, which other users can write when SYSTEM installs.
- **An agent starts only from a state its CA vouches for**: the stored certificate must be issued by the pinned CA, name the
  endpoint and no other instance (dates are not checked, so an expired certificate can still be recovered). The CA is in the
  same file, so this stops a state that was changed in part, not one that was forged as a whole: only the protection of the
  folder keeps another account from writing that.

### Jobs

- Every signed payload carries `InstanceId`, `EndpointId` and `ValidUntil`, so a signature is
  valid for one endpoint of one instance for a limited time and cannot be replayed elsewhere
  or weeks later.
- Default validity 24 hours, maximum 7 days, enforced by the signer, the gateway and the agent.
- The job carries the script body. The signer reads it from the stored version and checks its hash
  against the snapshot web took, so the body that is signed is the body that was approved.
- One user has at most 1,000 jobs waiting for a signature (`SigningBacklog`, after 0.9.1), because fleeto-signer signs one after the other for the
  whole instance. A run started from a dialog names the version it showed and is refused when the script has another by now.
- Agent-only endpoints get no jobs at any layer: web refuses to create them, the signer refuses to
  sign them, the gateway sends jobs only to managed sessions and the agent refuses them unless its
  applied signed configuration is managed.
- Grants: web creates and cancels jobs and reads output; the signer only updates jobs; the gateway
  updates jobs and inserts output chunks; the workers expire, mark lost and remove old rows. No
  container but web writes scripts.

### Licensing

- Steaan holds the license signing key (see Keys). The public key is compiled into the
  server build.
- A license document contains customer name, instance FQDN, managed endpoint count, issue
  and expiry dates, and a serial. The instance verifies the signature and the FQDN match
  offline on every start and once a day. No call home is required to keep working. The
  instance remembers the latest time it has seen, so setting the system clock back does not
  extend a license. A clock that is suddenly more than two days ahead is recorded only after it ran on for a day (`ClockRules`),
  and loading a valid license puts a recorded time that lies in the future right. Threat model, stated precisely: this stops accidental or casual clock
  rollback, not someone with control of the host who restores an older database. Licensing
  is a commercial control, not a security boundary; nothing in the security model depends
  on it.
- Agent-only endpoints are unlimited; the license only counts managed endpoints.
- Delivery: in v1 the document is loaded in Settings by hand. Later a **Steaan management
  server** issues, renews and revokes licenses and instances fetch them over an API (the
  instance polls; the management server never needs inbound access to an instance). The
  document format and the verification code are the same in both cases, so the management
  server replaces only the manual upload step.
- Expiry: 14 days before expiry the dashboard warns. After expiry a **grace period of 14
  days** starts: everything keeps working, every page shows a banner with the end date and
  admins get a daily email. When the grace period ends every endpoint behaves as agent-only
  until a new license is loaded. Nothing is deleted.
- Tier enforcement lives in four places: the domain layer (every operation checks the
  endpoint tier), the signer (never signs for an agent-only endpoint), the gateway (never
  delivers managed-only messages to an agent-only endpoint) and the agent (refuses them
  anyway). Tests cover all four.

### Remote control

- Session token (0.3.0): signed by the signer with the instance signing key, valid 60 seconds to open the relay, single use
  (claimed once in the database by the gateway, remembered by the endpoint), bound to technician, endpoint, instance,
  session, participant, serving service and the browser's ephemeral public key.
- End-to-end encryption between browser and endpoint with the key exchange anchored outside the relay (§4 Remote session):
  the browser's key is in the signed token, the endpoint's key is signed with its certificate key, and the browser accepts
  that certificate key only by the fingerprint web gives it. A compromised gateway can drop a session but cannot read it,
  inject into it or take part in it; tests prove it against a hostile relay in Go and in the browser implementation
  (tampered, replayed, reordered and reflected frames, swapped keys, a token for another participant, endpoint or instance).
- Limit, stated plainly: the browser learns the fingerprints from web, and web can start sessions anyway. End-to-end
  encryption protects against the gateway and the network, not against a compromised web container.
- Tier enforcement in all four places: web, the signer, the gateway (stored tier at the claim, and a live relay ends when the
  endpoint leaves managed) and the endpoint (its own verified configuration).
- Visible on the endpoint (remote control, decided 2026-09-16): servers never prompt and show no banner; workstations follow
  the policy: consent prompt (default off, access granted after the timeout, an explicit refusal ends the session) and a
  banner naming every technician (default on). Remote background never prompts. Recording of sessions is not scheduled.
- Agent runs as SYSTEM on Windows to reach the console session, the login screen and UAC
  secure desktop; the same privilege is why the session token and signature checks are
  never optional. Remote control (0.3.0 step 3) runs a helper the agent starts as SYSTEM in
  the chosen Windows session, over pipes only it inherits, in a job object that ends it with
  the agent; it captures and injects input, never terminals, files or the network. A remote
  control token is served by the agent only, a remote background token by the watchdog only,
  and each service refuses the other's kind (§4 Remote session).
- Every process the agent or the watchdog creates with another token on Windows goes through `winproc.CreateAsUser` (a test enforces it): it
  inherits its own three standard handles and nothing else, so a script of the signed-in user never holds a pipe of a script, check or
  terminal that runs as SYSTEM.
- Clipboard (0.3.0 step 4): text both ways and files to the endpoint, disabled per policy on every endpoint. It is served by a process with
  the token of the user signed in on the Windows session, which can do no more than that user and never touches the screen, the input or the
  network; the agent starts it only for a session a technician is allowed into. Pasted files are readable
  only by SYSTEM, administrators and the user signed in on the shown Windows session, and deleted when the session ends; a technician
  downloads only files copied on the endpoint, by index, never a path of their choice (remote background serves the file explorer).
- Several technicians (0.3.0 step 4): each has their own token, key exchange and audit entries; joining a session the person at the
  endpoint allowed does not ask again, and the banner names every technician. A relay slot per endpoint is taken atomically, so sessions
  that arrive together never exceed the limit of 8.
- **Against the person at the endpoint (security review of 0.3.0 step 7).** The clipboard and the files of a session are what an untrusted
  user at the endpoint could turn against the technician, so: text copied on the endpoint goes on the technician's own clipboard only right
  after they copied in the window, and is otherwise offered with a button; a file copied on the endpoint is opened with the rights of the
  user who copied it (impersonation on Windows, a thread with their credentials on Linux), so they cannot have the technician fetch a file
  they may not read; the clipboard process, which runs as that user, may send the agent clipboard frames only, never the screen; and an
  upload writes its part file without following a link, in a folder that is not a link, and only replaces the destination when the whole
  file arrived. Files pasted into a session wait in folders the agent creates with their access list in one step (Windows: inside a base
  folder owned by Administrators; Linux: root-owned, in `/run`), so nobody can put a link in their place.
  Every user a session shows gets a folder of their own there (0.9.1), readable by that user, SYSTEM and administrators only.
  A folder copied on Linux is never more open than its source: it is made closed and gets the permissions of the source, without write
  access for others, once it is filled (0.9.1).
- **A script that runs as the signed-in user, accepted risk (0.2.1).** That user can read the script text while it runs:
  the interpreter has to open the file as them. The script is staged so that they can read it and not change it, and the
  run window says so before the run starts. A script that carries a secret must run as the agent's own account.
- **Proxmox and Synology web interface (0.8.0).** The agent connects the tunnel of a `ProxmoxWeb` session to pveproxy on its own loopback interface only, and that of a `SynologyWeb` session to the default HTTPS port of DSM (`127.0.0.1:5001`) only, chosen by the kind of the signed token;
  no frame names a host or port, so the session cannot become a way into the client's network. The token, relay, end-to-end encryption and
  tier checks are those of the remote sessions, with Fleeto Connect holding the key the browser holds there, and the TLS of pveproxy runs
  end to end between Fleeto Connect and the host, so the Proxmox password never reaches Fleeto. Fleeto Connect connects only to an instance
  the technician allowed, accepts a relay on that instance's host only, and lets only the browser that used its one-time address in, on Linux
  only of the same user. The keys of the endpoint are in the token fleeto-signer signs, and Fleeto Connect verifies it with the instance
  signing key it pinned at the first session (0.9.1), so a compromised web container cannot pose as the endpoint afterwards.
  **Limits**: the first use still trusts web, web can still open a session to another managed endpoint, and the download of Fleeto Connect and
  the SHA-256 beside it both come from web (`PROXMOX-WEB.md` §1 and §5).
  **Accepted risk**: the secret of the claim is on the command line of Fleeto Connect for the moment it takes to claim it (one use, 50
  seconds, audited with the claiming address); another local user of a Linux PC could race for it, and would still need a Proxmox account.
- **Remote terminal (0.3.0), accepted risk.** The interactive terminal (§3) is available to
  every user with the permission remote background (0.6.0; admins and technicians by default) on every managed endpoint, also
  where the policy requires script approval. On those endpoints script approval therefore only governs library scripts run as
  jobs: a technician who may open a terminal can run any command as SYSTEM. This is a deliberate
  product decision; the controls are the per-session signed token, end-to-end encryption and the
  audit entries per session and participant. Terminal transcripts are not recorded (recording is not scheduled).
  A library script run in the terminal (0.6.0) follows the approval of the policy, but only as far as web enforces it: the script
  is not signed, because the terminal it runs in could run the same commands typed by hand. A compromised web container can send
  any script to a session it opens anyway; the endpoint checks only that the body matches the hash it was sent with.
- **The uninstall command (0.6.0).** fleeto-signer signs it only after the endpoint was deleted by a user who may
  delete endpoints or clients, which is in the audit log; it names one instance and endpoint and expires within 31 days, and the agent
  and watchdog accept it only with that signature. It can only remove Fleeto, so it also reaches an agent-only endpoint:
  removing the agent is the one thing the instance may do there that it may not do otherwise. A compromised gateway can
  withhold or replay the command to the endpoint it was signed for, never forge one or send it to another endpoint.
- **Backups made outside Fleeto (0.6.0), accepted risk.** An image of the VPS, for example by Veeam, holds the database
  together with the root key, the signer key and the web key, so whoever reads it can read every secret of the instance and sign as it;
  a Fleeto backup holds only the database, encrypted to a public key whose private half is offline. The choice is an
  admin's, audited, and the form says that the image belongs in an encrypted repository with restricted access and needs a
  tested restore. Fleeto trusts the description and cannot check that a backup exists.
- **A job without a user (0.6.0), accepted risk.** The automatic installation of the Action1 agent is signed without a
  user behind it, because the developer chose a system initiator over the user who switched the patch
  policy on. What it can do is the same fixed body as the installation by hand, composed by the signer from the link of
  the client's organization, and only on a managed Windows endpoint whose patch policy has the switch on. Full control of
  the workers can therefore get that installation signed on such an endpoint, and nothing else: the database lets the
  workers write no other job, the signer refuses every other type without a user, and switching a patch policy on is an
  audited change in web. Which organization that agent reports to is not theirs to choose either (0.9.1): the signer uses a link only
  after an admin confirmed it for that client and organization, in columns only web may write.
- **A run of a task without a user (0.6.0), accepted risk.** The developer chose a system initiator for the runs Fleeto starts by
  itself, over the user who last changed the task: a task keeps running when that user leaves. Full control of the workers can
  therefore get the first step of an enabled task signed on an endpoint it applies to, at a moment its own trigger names (an
  occurrence of its schedule, an alert of one of its checks, the endpoint becoming managed), at most once in 15 minutes per task
  and endpoint, and each later step once per run in order, after the gateway reported the step before it as ended in a way that
  lets the run go on; only with the current version of the task's own scripts under the script approval of the policy, and a
  restart only where the task has a restart step. It can also pretend a run started by hand, but only for a user who may still
  run the task, within a day. It cannot choose another script, account or endpoint: the workers cannot write tasks, their steps or
  their links (grants), the database lets them write no other job without a user, and the signer checks the task, the step, the
  run and its trigger again. Creating, changing and linking a task are audited changes in web.
- **Exit codes are not approved (0.6.0).** What the exit codes of a script mean lives on the script, outside its versions, so
  changing it needs no approval: it changes how a result is read, never what runs. A user who may edit scripts can therefore
  make a failing script look successful (and a task go on after it); the change is in the audit log with the lists. The
  gateway reads only the id and the four lists of a script, never its name or body.
- **Restarts from a task (0.6.0, steps).** A restart step ends the work of a signed-in user after the notice of one minute;
  consent and banners of remote control do not apply. Who may add or run it is the permission Restart endpoints, which the
  technician role has by default.
- **Restarts by a user (0.9.0).** Restart now closes the work of a signed-in user without a warning on the endpoint; the confirmation
  says so. Full control of the workers can start a restart a user planned, once and only within its 30 minutes, and no other.

### Workers that get stuck, a wrong clock and a restored database (0.9.1)

- **A run has a limit.** `WorkerLoop` cancels a run that passes `MaxRunDuration` (5 minutes unless the loop says otherwise) and tries again
  with backoff, so a server that stops answering never holds a loop. A loop whose run goes on all the same for 10 more minutes makes the
  process stop, and Docker starts the container again; Compose does not restart a container that is only unhealthy. A new loop that can take
  longer than 5 minutes sets its own limit.
- **The clock of the VPS can be wrong.** Loops wait on the monotonic clock. The workers restart when the clock is set back by more than 5
  minutes, so nothing that is kept in memory waits for the old time. A time in the database that lies in the future is never believed
  (`StoredTimes`): a loop that stores when it last did something, or until when it looked, reads it with `StoredTimes.IsDue` or
  `StoredTimes.IsInFuture`. The workers compare with the furthest time they saw, so a clock that ran ahead while they ran and is then put
  right counts as set back too. A last seen in the future is put back to the last write of that endpoint, so its offline alert is not held
  back; the signer starts its limits again; and the gateway looks every minute whether its server certificate is valid at the time it is now.
- **A clock that is suddenly more than two days ahead** may be right (the VPS was off) or wrong. For a day `ClockGuard` does not believe it:
  retention and the automatic rejection of waiting endpoints do nothing, the license clock is not recorded, and Instance health says so.
  Work that deletes for good asks it first. That is why TimescaleDB has no retention policies of its own: they would follow a wrong clock at
  once. The workers drop whole days with `fleeto_drop_old_chunks`, which only they may call and which takes only `CheckResults`,
  `SecuritySignals` and `PerfMinutes`.
- **Switched off is not postponed.** What a patch policy or a task missed while it was switched off does not start when it is switched on: the
  workers forget how far they looked (`PatchRoundStates`, `AutomationTaskStates`) and count from then. What was missed because the workers
  were down is still made up for, within the window of the policy or the task.
- **A restored database still holds open work.** `fleeto-tool after-restore` (deploy/README.md, Restore) ends the jobs, task runs,
  installations and planned restarts that had not started, before the containers start, and policies and tasks count from the restore. A
  task run that was under way starts no further step. Open changes in Action1 (removing or moving something) wait for an admin as "Not
  carried out", a removal of the integration stops with the integration switched off, and `SyncedHash` of every automation is emptied, so
  what Action1 holds is written once more instead of trusted.
- **A rehearsal of a restore** (`install.sh --rehearsal`) has an egress network without a way out, so the copy never sends the open messages,
  polls Action1 or Microsoft, or writes to the backup storage of the real instance.

### Backups

- A dump that a stopped process left in the work directory is removed at the next start of the workers: it is not encrypted (0.9.1).
- Nightly `pg_dump` per instance. No WAL archiving (removed in 0.2.2, decided 2026-09-16): archived WAL cannot be
  restored without physical base backups, so a restore returns to the last nightly dump and up to 24 hours of changes
  can be lost. WAL archiving returns together with base backups for point-in-time recovery (ROADMAP.md, Not yet scheduled).
- Encrypted on the VPS before upload, using the instance's **backup public key** for key
  agreement only. Per file: generate an ephemeral X25519 key pair → X25519 with the backup
  public key gives a shared secret → HKDF-SHA256 derives a file key (the HKDF input includes
  both public keys) → the file is encrypted in chunks of 1 MiB with AES-256-GCM → the
  ephemeral public key is stored in the file header. Never "encrypt with X25519" directly.
- Nonces: the 96-bit nonce is an 88-bit big-endian chunk counter plus one final byte that
  is 1 for the last chunk and 0 otherwise, so truncation or reordering is detected. The
  counter starts at 0 for every file. This is safe only because every file gets a fresh
  ephemeral key pair and therefore its own file key: a file key is never used for a second
  file, a retry of an upload re-encrypts with a new ephemeral key, and a (key, nonce) pair is
  never used twice. Tests assert that two encryptions of the same file produce different
  keys. The private key never exists on the VPS, so neither a
  compromised VPS nor the storage provider can read a backup.
- Destination: S3-compatible object storage in the EU, configured per instance in Settings
  (first-admin setup asks for it). Credentials are write-only (no read, no delete) and stored
  encrypted; retention is a lifecycle rule on the destination, which also covers the GDPR
  rule that backups expire on their own schedule.
- **Versioning with Object Lock on the bucket is required** (0.9.1). The permission to write a file is also the permission to write it
  again, so without versions somebody who controls the VPS can replace every earlier backup. With a lock for the retention period an
  overwritten file keeps its earlier version. The lock is the default retention of the bucket, with a lifecycle rule that deletes after it; every
  upload carries the MD5 of its bytes, which S3 asks for in such a bucket. Fleeto cannot check it, because its credentials may not read the settings of the bucket; the
  form and `deploy/README.md` say so. A directory as destination needs the same from the file system behind it.
- Until a destination is configured the dashboard shows a warning tile and backups exist on
  the VPS only.
- **Backups made outside Fleeto (0.6.0).** Instead of a destination an admin can choose "Made outside Fleeto" with a
  description (for example "Veeam, daily image of the VPS"). It is stored in the backup setting as destination `None`
  with `ExternalDescription`, a field a release before 0.6.0 ignores, so a rollback reads it as no destination. The
  workers then make no nightly or manual backup and log no warning; instance health, the dashboard tile and the Backups
  page show the description and count the backups as healthy, because Fleeto cannot see them. The backup `install.sh`
  makes before an update is not affected. See the accepted risk in §5.
- Restoring onto a fresh VPS needs four things kept offline: the backup private key, the
  root key, the signer key and the web key, plus read credentials for the destination.

### Key ceremony (to be written before 0.1.0)

- Steaan: generation and storage of the release signing key and the license signing key on
  hardware tokens, standby keys, who may sign, and the procedure when a key is compromised. The same for the install key (RSA 3072,
  0.9.1), which signs the manifest a second time for the command that installs an agent (`deploy/RELEASING.md`).
- Per instance: generation of the root key, signer key and web key on first install, their offline
  backups, generation of the backup key pair with the private half offline, who holds what.
- A rehearsed restore of an instance backup onto a fresh VPS using those keys.

### Sign-in with Microsoft Entra ID (0.5.0)

Sign-in with Entra ID is for the customer that owns the instance and its own Microsoft tenant. The people of the clients that
customer manages, and any external identity, sign in with a local account (`CLAUDE.md`, Sign-in). An admin configures the tenant,
client id and client secret in Settings, Sign-in. The secret is stored encrypted like every other secret and uses the
expiring-credential warnings of 0.2.0 (§4); after expiry the warning states that sign-in with Entra ID stopped working. Settings tests
the app registration of the sign-in and of Graph email through the workers and shows a set-up guide for each (2026-09-24). Configuring
the sign-in, linking or unlinking a user and the way each sign-in came in are all in the audit log.

The flow is the authorization code flow with PKCE, split over two containers because **web has no outbound access** (§1):

1. Web builds the redirect to `login.microsoftonline.com/<tenant>/oauth2/v2.0/authorize` itself — nothing secret travels in
   it — and keeps the state, the nonce and the PKCE verifier in one data-protected cookie (`__Host-fleeto-entra`, ten minutes,
   `SameSite=Lax` so the redirect back carries it while a cross-site post does not).
2. Microsoft sends the browser back to `/api/account/entra/callback` with the code. Web checks the state against its cookie
   and writes a `SignInExchange` row: the code and the verifier as one ciphertext bound to that row, and a notification on
   `fleeto_sign_ins`. It then waits for the row, at most twenty seconds.
3. The workers exchange the code at the token endpoint with the client secret they read from the settings themselves, so the
   secret never travels to web. They validate the id_token against the signing keys from the tenant's OpenID Connect metadata
   (issuer, audience, lifetime, signature; a key they do not know yet makes them read that metadata again for the same sign-in, at most
   once in five minutes) and then apply Fleeto's own rules (`SignInTokenRules`): the `tid` claim must be the
   tenant of the discovered issuer, and a guest of that tenant (`acct=1`, or an `idp` that is not the issuer) is refused,
   and so is a nonce longer than one of Fleeto.
   They write back only what Fleeto needs — object id, tenant, account name, display name, whether `amr` proves MFA, and the
   nonce — encrypted and bound to the row. Never a token, never a refresh token, never directory data. At most four exchanges run
   at once and each writes its own result, so a slow answer, a row web gave up on or a token with claims nobody expects never costs another sign-in its result; a row
   older than the twenty seconds web waits is not sent to Microsoft any more.
4. Web compares the nonce with its cookie, finds the user whose `EntraObjectId` matches, and deletes the row: an
   authorization code and the claims never outlive the sign-in. A row nobody finished is deleted by the workers after ten
   minutes.

- **An admin links a user**, Fleeto never creates one from a token, and the link is the object id (`oid`) of the account, not
  an email address: an address changes and can be given to somebody else, which would hand over the account with it. One
  Entra account belongs to at most one user (a unique index). An admin picks the account from the tenant, or adds a new user
  from it with its roles (linked and without a password), when the app registration of the sign-in holds the application
  permission `User.Read.All`; without it, the admin enters the object id by hand.
- **Questions from Settings to Microsoft** follow the same split. The request is typed rather than a proxy, so the client secret stays with
  the workers. Testing the app registration of the sign-in or of Graph
  email, and searching the users of the tenant, are a `MicrosoftRequest` row that web writes and announces on
  `fleeto_microsoft_requests`; the workers (`MicrosoftRequestService`) answer with the credential they read from the settings,
  and web reads the answer and deletes the row. A test gets an app-only token, reads the application permissions from its
  `roles` claim, asks Graph for one user to see whether `User.Read.All` really works, and warns about permissions the
  registration holds beyond what it needs. A search asks Graph for members with an enabled account (`userType eq 'Member'`,
  an advanced query), never guests, at most 25, with the search text reduced to letters, digits and the characters of an
  account name, so it cannot change the query. The token is reused while it is valid, so typing does not cost a token request
  per keystroke. Rows older than two minutes are deleted by the workers, answered or not: names from the directory do not
  linger. Web has `SELECT, INSERT, DELETE` on the table and never writes an answer.
- **Two factors either way.** A sign-in with Entra ID gets the authenticator step of Fleeto on top, exactly as a password does, unless the
  customer leaves the second factor of linked users to its tenant ("Microsoft handles the second factor of linked users", off by default).
  **Only that switch skips the code of Fleeto** (after 0.9.1): what the token says about multi-factor authentication reaches web through the
  workers and never replaces it. With the switch on, the session carries `fleeto:second-factor=entra` when `amr` proves two factors and
  `fleeto:second-factor=microsoft` when it does not say so, for the audit log; `TwoFactorGate` accepts either only while the
  user is still linked, so unlinking ends the exemption on the next request rather than when the session expires. `amr` proves two factors
  when it holds `mfa`, or `pwd` together with one other method: a single method, such as a code by text message, is one factor. The
  v2.0 id_token carries no `amr` in practice, also after MFA (found testing, 2026-09-24). Switching it off rotates the security stamp of every linked user, so those
  sessions are refused at once (switching it on, or changing the tenant or application while it is on, needs an admin with a fresh code): every page, the Blazor circuit and every service call compare the security stamp of the session
  with the stored one (`TwoFactorGate.HasCurrentStamp`, 0.9.0, security review; the user row was read there already), and the
  5-minute cookie validation stays as the second line. The same holds after a two-factor reset, a password an admin sets, an
  Entra ID unlink and a role change. Enrolling an authenticator and showing recovery codes need a session with the current
  stamp, and every sign-in that leads to the setup page creates a new authenticator key and a new stamp, so an earlier session, also
  one from before a two-factor reset, can never enrol an authenticator of its own or see the key of a later one. Every page and service reads the same rule as the gate
  (`TwoFactorGate.HasSecondFactor`); the signer, which sees no session, counts a user linked to Entra ID as having two
  factors. Approving a script keeps asking a fresh code of the Fleeto authenticator, also of a linked admin. The test in Settings reads whether the tenant has Security Defaults or
  Conditional Access policies on (optional `Policy.Read.All`) and fails when the switch is on while the tenant asks for no
  second factor. The audit entry and the log of
  every sign-in through Entra ID name the `amr`, `acr` and `acrs` of the token (short names only), so an admin can see how Microsoft
  says the person signed in.
- **A linked user has no local password.** Linking removes it, which also changes the security stamp, so sessions that signed
  in with it end. The password form answers a linked account the same way it answers a wrong password, so it never reveals
  which accounts sign in with Microsoft. An admin gives a user a password again in Settings, Users, which is also the reset
  the sign-in page points at.
- **Break-glass.** At least one admin keeps a password of the instance (not linked, password set, counted in the database):
  the last such admin cannot be linked, demoted or deleted. A problem at Microsoft therefore never locks a customer out of
  its own instance, and the rule cannot be walked around by linking admins one after another. A linked user has one way in and one place
  to disable the account.
- **The sign-in page may send a form on to Microsoft.** "Sign in with Microsoft" posts to web, which answers with a redirect
  to `login.microsoftonline.com`; browsers apply the CSP `form-action` to that redirect as well, so the sign-in page, and only
  that page, adds `https://login.microsoftonline.com` to `form-action`. Every other page keeps `form-action 'self'`.
- **Accepted risk: the workers are trusted for the sign-in with Microsoft** (0.9.1). They are the only container that can reach Microsoft, so
  web believes the claims they write. Full control of the workers therefore gives a session of any linked user, also an admin. It does not
  give a session of a local account, and **while Fleeto asks its own code** not the second factor of a linked user either: web alone can
  check that code (the web key), the switch that skips it cannot be written by the workers, and a linked user without an authenticator sets
  one up only with a code of an admin (below). **While "Microsoft handles the second factor" is on, their word is enough**: for a full
  session of any linked user, and for setting up an authenticator for one that has none, which then also gives the codes that approve a
  script. Leave the switch off for the strongest protection. Letting web check the token itself is on the roadmap; keys of Microsoft that
  arrive through the workers would prove nothing against them.
- **The first authenticator of a linked user** depends on who asks the second factor:
  - **Fleeto asks its own code** (after 0.9.1, `AuthenticatorSetupCode`): the user needs a **setup code** once, next to the code of the app. A
    user manager creates it in Settings, Users for a linked user without an authenticator, never for itself, and gives it to the person. 100
    random bits, shown once, 7 days, replaced by a newer one, used up by the enrollment. Stored as a hash over the user, its Entra ID account
    and the code, so linking the user to another account makes it worthless; audited as `user.2fa_setup_code_created` and reported by the
    security monitor like a reset. A local user needs none: its password is something the workers cannot make up. After a reset of
    two-factor authentication a linked user needs a new one.
  - **Microsoft handles the second factor** (0.9.1): the user is sent to Microsoft with `prompt=login`, and only a token with a recent
    `auth_time` counts, so a session somebody left open cannot give itself a second factor.
- Why a refusal stays vague in the browser: the page says the sign-in did not work and names the local account as the way in,
  while the reason (another tenant, a guest, no linked user) goes to the audit log. A precise message would tell an outsider
  which accounts exist in this instance.

### Signing out (after 0.9.1)

Every sign-in puts a random session id in the cookie (`fleeto:session`, `SignInSession`). Signing out writes that id to `EndedSignInSessions`,
and from then on every request, page and circuit with it is refused, so all tabs of the browser and every copy of the cookie end; its remote
session connections and unfinished links to a web interface end with it, in the same transaction. Other browsers of the user go on: a new
security stamp ends all of them. Ids are kept two days, longer than a cookie is valid. A cookie without an id, from before, is refused.

### Security monitor (0.7.0)

Fleeto watches for attacks itself, per instance, and refuses the addresses they come from, so admins hear about an attack while it
runs instead of finding it in the audit log afterwards (decisions of 2026-10-22). There is no blocking by country. Nothing runs on the host: no firewall
rule, no fail2ban, and the host Caddy stays as it is. Built in three steps (`ROADMAP.md`): step 1 the signals and blocking by
hand, step 2 detection, incidents and automatic blocking, step 3 blocklists.

- **Signals.** Web and the gateway count what they see of attacks in a `SecuritySignalRecorder`, in memory, per minute, kind,
  attacker network and optional subject (an API key id, never a user name or path), and a `SecuritySignalFlusher` writes the
  minute in one binary COPY to `SecuritySignals`, as the performance monitor does: never a database write per request. An IPv4 address counts on its own, an
  IPv6 address with its /64. A window holds a limited number of keys, and no caller can use them all up (0.9.1): 5,000 for what anybody can
  cause, 1,000 of their own for failed sign-ins and invalid API keys, 500 for revoked certificates. One line (an IPv4 address, an IPv6 /48)
  gets 250 keys in a minute; what is over that counts for its network without the subject, or for the whole /48 once 16 of its /64
  networks sent signals. What still does not fit is stored as the signal `Lost` with its number and no address, and opens the incident
  "The security monitor cannot count every signal". Kinds: refused rate limits (every limiter of web and the gateway), failed sign-ins, failed
  two-factor setups, invalid setup links, invalid API keys, revoked and unknown agent certificates (the allow list now also
  holds the revoked fingerprints that have not expired, to tell them apart), agent connections that never complete their TLS
  handshake, scanner paths, scanner tools, exploit patterns, other 404s of anonymous callers without a route, and refusals of a
  blocked address. `TR_SecuritySignals_Component` lets each role write only its own rows; the table is a hypertable
  where TimescaleDB is installed, and the workers delete after 30 days (90 until 0.9.1; incidents and blocks keep their own
  time). They also keep at most 2 million signals, oldest removed first (0.9.1), so an attack from many addresses never fills the disk; whole
  days go through `fleeto_drop_old_chunks`, which only the workers may call. Detection reads the last hour, which always fits.
- **Limits for one endpoint** (`GatewayOptions`, `DailyLimit`): the endpoints of an instance share the disk of the database, so the gateway
  stores at most 512 MB of check results of one endpoint in a day, 100,000 remote session actions, and 2,000 events each for connections and
  for a duplicate identity. An agent keeps at most 256 MB of results during an outage, so a full backlog and a normal day fit together. More
  results are acknowledged and not stored, because an agent that keeps them would send them for good; that is recorded once a day in the log
  and, as `endpoint.storage_limit`, in the audit log. The online state is always written. The limits are kept in memory: they hold over
  reconnects and start again with the gateway. A result that is sent again counts once. The workers keep at most 100 targets of a check per
  endpoint (§4, Check result), recorded the same way with the kind `check targets`; after 250 alerts of checks opened or
  escalated on an endpoint in 24 hours they hold repeats back (kind `check alerts`, §4, Check result); and they keep at most 10,000 ended vulnerability findings per
  endpoint, the newest (kind `ended vulnerability findings`). Certificate requests: see Enrollment in §4.
- **Work on what endpoints send is shared out per endpoint** in the workers: of the waiting patch scans of an endpoint only the newest is
  read, each endpoint in a transaction of its own (`PatchScanWriter`); an endpoint is matched against the advisories at most once in 10
  minutes (`RematchGap`), with at most as many packages as an agent sends (`PackageInventory`), unless it only waited for its feed; and late results for the status pages are read per endpoint with a time limit (`StatusSettlement`).
- **Limits for callers without a certificate or session** (0.9.1). Every limit per address counts an IPv6 address with its /64. The relay of
  remote sessions also limits the WebSockets that wait for the message with their token: 1,000 in total and 100 per IPv4 address or IPv6 /48,
  a place that is free again once the message arrived. Enrollment: see the flow in §4.
- **Probes a browser makes for another web site** (0.9.0, security review): an `<img src="https://<fqdn>/.env">` on any page
  makes a visitor's browser send a probe without credentials. Such requests (`Sec-Fetch-Site: cross-site`,
  `Sec-Fetch-Mode: no-cors`, or (0.9.1) an `Origin` of another host, which a WebSocket always carries, unless the browser says `same-origin`; `SecuritySignal.SubjectOf`, in
  web, the public API and the gateway) are counted with the subject `cross-site`, raise their incidents, and never lead to an automatic
  block on their own: a block needs the threshold reached by requests without those headers. Trade-off: a scanner that sends the header
  itself is reported, not blocked automatically. A visit to the setup page with a wrong link keeps that subject too (0.9.1); a failed
  sign-in through a form never does, because its antiforgery token shows that it came from a page of the instance. TLS connections to
  the agent port that are broken off never block on their own either (0.9.1), because a browser does that when a page makes it open that
  address: a block needs the threshold reached by requests without a valid certificate.
- **The sign-in limit and other web sites** (0.9.1): the sign-in endpoints share 10 requests per 5 minutes and address (`AuthRateLimit`).
  A form another web site posts gets 403 before the limiter counts it (`CrossSiteSignInMiddleware`), and the way back from Microsoft has
  limits of its own, so a page elsewhere cannot use up the attempts of the address of its visitor.
- **Scanner detection** (`ScannerPatterns`, pure): after routing, so a request that matches a route is never judged by its
  path, only by exploit fragments in its path or query (traversal, also double encoded, null bytes, Log4Shell, SQL and script
  injection) and the User-Agent of scanning tools. A request without a route is also judged by its path (`/.env`, `/.git/`,
  WordPress, phpMyAdmin, Spring actuator, Exchange, `*.php`, backups and more) and by fragments a search may contain
  (`cmd.exe`). A match gets a bare 404 without the not-found page; the not-found page re-executing the pipeline is not counted
  twice.
- **Blocked and allowed addresses** (`IpBlocks`, `IpAllows`): canonical CIDR text, at most one row per network. `IpBlockList`
  in web and the gateway holds them in memory as sorted ranges per address family with a running maximum, so a lookup is a
  binary search; it reloads every minute and at once on `fleeto_ip_blocks`, raised by a statement trigger on both tables. An
  allow always wins; a manual block outranks an automatic one. Reserved ranges (private, loopback, link-local, carrier-grade
  NAT, unique local, documentation and the other special ranges, `IpNetworks.Reserved`) are left out on load whatever the
  table holds, so the containers and the host proxy can never be cut off. The list **fails open**: until it was loaded once,
  nothing is blocked, because refusing every caller while the database is unreachable would be worse than the attack.
- **Enforcement.** Web: `IpBlockMiddleware` right after the forwarded headers answers 403 with the address and the next step.
  Gateway: `AgentConnectionGuard` after the PROXY protocol header and before TLS drops a manually blocked address and counts a
  handshake that never completes; enrollment, recovery and the CA endpoint refuse any block, and so does the relay for the
  browser address from X-Forwarded-For of the trusted proxy. **Accepted risk:** an automatic block or a blocklist does not drop
  an agent connection before TLS, and does not refuse the session of an agent with a valid certificate. Such an address can be
  the shared address of an office with managed endpoints behind it, and refusing it would take those endpoints offline and make
  Fleeto show a state that is not true; a certificate on the allow list is stronger evidence than an address on a list. A
  manual block applies everywhere.
- **Blocking by hand** (Settings, Security, permissions `security.view` and `security.manage`, administration of the instance):
  refused for a reserved range, a network wider than /8 or /19, and a network that holds the admin's own address. Web writes
  only manual blocks (`TR_IpBlocks_Source`); automatic blocks are the workers'. Every change is audited (`ip_block.*`,
  `ip_allow.*`); retention removes a block 30 days after it ended.
- **Sign-ins.** The attempt that locks an account writes `user.locked_out` once. A sign-in's audit entry holds the User-Agent
  (256 characters). `UserSignInNetworks` keeps the networks a user signed in from (IPv4 /24, IPv6 /64) with the first and last
  time, forgotten after 400 days, so step 2 can tell a sign-in from a new network cheaply and never blocks a network a user
  signed in from.
- **Detection** (`SecurityMonitorService`, a `WorkerLoop` of one minute, step 2): reads the signals of the last hour summed per
  kind and network over 10, 30 and 60 minutes, the failed sign-ins and a fixed set of actions of the last hour of the audit log
  (an index on `AuditEntries (Action, Time)` keeps that cheap), the networks privileged users signed in from for the first time,
  and once an hour the set-up of API keys and admins. `SecurityRules` (pure, in Fleeto.Core) turns that into findings; the
  service keeps `SecurityIncidents` in step in one transaction, as instance health does: at most one open incident per key
  (unique index), a repeat updates its count and last seen, a higher severity escalates, and an incident whose finding stays away
  for a day (15 minutes for set-up findings) resolves. An incident is not an alert: it belongs to no client. An admin acknowledges or
  resolves one with a required comment. Notifications go out in the same transaction to the channels with
  `SecurityIncidents` switched on (email and webhook, `security_incident.opened/escalated/resolved`, never in a digest), except
  for a scanner, enumeration, flood or agent-port scan that was blocked, and for broken off TLS connections alone: those would arrive all
  day. Anybody can cause incidents about an address, in any number, so (0.9.1) at most 10 of a kind in an hour are announced one by one and
  at most 500 of a kind are open; one incident "Many addresses at once" stands for the others. `NotifiedAt` records what was announced:
  only that is announced as resolved.
- **Automatic blocking** (step 2): a finding that asks for it upserts the row of its network in `IpBlocks` as `Automatic`, with
  `Times` counting the blocks within 30 days: 1 hour, 24 hours, then 7 days, a scanner at least 24 hours, never permanent, at most
  10,000 active, and only while `security.monitor` has automatic blocking on. Never for an allowed address, a reserved range, a
  network (IPv4 /24, IPv6 /64) a user signed in from or a managed endpoint connected from in the last 30 days (read every 10
  minutes; an endpoint that is online counts as connected now, however long its session lasts); the incident then says why it was not blocked. **A whole /48** (0.9.1): when a 16th /64 of one IPv6 /48 has to be blocked, one
  automatic block of the /48 takes the place of the others, at least as long as the longest of them, so one caller with 65,536 networks
  cannot use up the maximum. What to keep free is read again at that moment, and a /48 that holds an allowed address or a network to keep
  free is never blocked whole; it then gets at most 256 blocks. Signals counted for a whole /48 block it at once, under the same rules. Accepted: a caller with a much larger range can still take many blocks. A manual block is never touched. Each automatic block is audited
  with the security monitor as actor. Web acknowledges and resolves incidents (`SELECT, UPDATE`); only the workers write them.
- **Blocklists** (`IpFeeds`, `IpFeedEntries`, `IpFeedService`, step 3): the catalog (`Fleeto.Core.Domain.IpFeeds`) names each
  list, its addresses and format: Spamhaus DROP, abuse.ch Feodo Tracker and FireHOL level1 are on by default, blocklist.de is optional; a row per list holds whether an admin switched it on and the state of the last fetch. Only the
  workers fetch, every 6 hours, an hour after a failure (CrowdSec once a day, also after a failure: its community plan allows one
  pull of an integration a day and answers 429 to more; decided 2026-11-03), at once on `fleeto_ip_feeds` (raised by a trigger when web sets
  `RefreshRequestedAt`), with a minute per list, at most 16 MB and 1,000,000 lines for a list with all its addresses together, and a circuit breaker per list. Whatever
  goes wrong with one list is recorded as its attempt and never holds up the others (0.9.1). `IpFeedParser` keeps only
  networks Fleeto may block (no reserved range, nothing wider than /8 or /19); a list of more than 500,000 networks, or one that
  shrank below half of a list of at least 100, is refused and the previous list stays; so is (0.9.1) one whose networks together cover more
  than 2% of all IPv4 addresses, or more IPv6 addresses than a /18. A good list replaces its entries with a
  DELETE and a binary COPY in one transaction and raises `Version`; the trigger on `IpFeeds` then wakes web and the gateway,
  whose `IpBlockList` reads the entries of the lists that are on only when the versions changed. A list blocks like an
  automatic block (`BlockedFeed`): never an allowed address, never an agent with a valid certificate, and (0.9.0) never a network
  a user signed in from in the last 30 days (`UserSignInNetworks`, of which the gateway may read only the network and when it was
  seen). Switching a list on is refused when its entries cover the admin's own address, unless that address is allowed. CrowdSec: a Console
  firewall integration, Basic Auth with the credentials an admin entered (encrypted setting `security.crowdsec`), always at
  `admin.api.crowdsec.net/v1/integrations/<id>/content`; nothing is shared with CrowdSec (checked 2026-10-23): its
  community blocklist in exchange for signals is only for its own Security Engine with unmodified Hub scenarios, so signals of Fleeto
  would not count; the developer had asked for sharing.
- **Locked out.** `install.sh --fqdn <name> --unblock` deletes every row of `IpBlocks` as the database superuser and audits it;
  the statement trigger wakes web and the gateway. With `--allow <address>` (0.9.0) it also adds that address as an allowed
  address, audited, which also lets it past a blocklist.

### Security advisories (0.8.0)

The warnings a national CSIRT or a vendor publishes, on the dashboard as information for the team (design and what is still open
in `VULNERABILITIES.md` §2). Instance-wide, never matched to endpoints.

- **Sources** are a catalog in code (`Fleeto.Core.Domain.AdvisorySources`), each with its feed URL, format, language and the one
  host its links may point to; `AdvisorySources` holds whether a source is on and the state of its last fetch. In 0.8.0 the only
  source is the CCB: its RSS feed (`https://ccb.belgium.be/advisories.xml`, its 10 latest warnings, English only) gives a title,
  a link, a guid and a date, no summary and no CVE identifiers. Its pages answer 403 to a client that is not a browser, and
  Fleeto does not get around that, so it reads the feed only.
- **Fetching** (`AdvisoryFeedService` in the workers): every hour, with a User-Agent that names Fleeto, at most 2 MB, no
  redirects (a feed that moves is followed by a release), at most a minute, and a circuit breaker. The attempt is stored before the feed is
  read, and a feed nested deeper than 32 levels is refused before its text is read (0.9.1). `AdvisoryFeedParser` reads the
  feed without DTD or external entities, turns every text into one line of plain text, takes CVE identifiers from the title and
  summary, and keeps a link only when it is https on the host of the source (`AdvisoryRules.SafeLink`, checked again when web
  shows it). An item is matched on its guid: new ones are added, changed ones updated, and one the feed drops stays. A failed
  fetch keeps the advisories and records why and since when (`FailingSince`); after 48 hours that is an instance health problem
  of the component Security advisories.
- **The dashboard panel** (`AdvisoriesPanel`, `AdvisoryService`): the advisories of the last 30 days for every user with
  `advisories.view` (every built-in role; not an administration permission, so a user limited to clients has it too). One is new
  when Fleeto stored it after the user last opened the panel (`AspNetUsers.AdvisoriesSeenAt`). A user with `advisories.handle`
  (admins and technicians) marks one as handled with a required comment of at most 1,000 characters (`AdvisoryHandlings`, one per
  advisory); the audit entry `advisory.handled` holds the length of the comment, never its text.
- **Retention**: 13 months after publication, the handling with it. Web reads the advisories and their sources and inserts a
  handling; only the workers write the rest.

### Dashboards (0.8.0)

Dashboards an admin designs and links to roles (design, decisions and build plan in `DASHBOARDS.md`). A dashboard is a layout, not a
permission: it decides how a role's users see things laid out, never what they may see.

- **Catalog** (`Fleeto.Core.Dashboards.DashboardTiles`): every tile type with its key, the permissions it needs, its sizes, the settings it
  offers, its data source and the live events after which it reloads. The built-in default dashboard is code (`DefaultDashboard`).
- **Placement** (`DashboardGrid`): 12 columns, no overlap, push down and pull up; the designer script (`wwwroot/js/dashboard-grid.mjs`)
  only proposes a cell, the server places the tile and renders every position. The medium (6 columns) layout is computed by the same
  class; the small layout stacks the tiles in reading order with CSS.
- **Validation** (`DashboardRules.Validate`) on every save, publish and import: known tile types (an unknown one is kept on save and
  skipped on screen, so an image rollback loses nothing; an import refuses it), sizes and places inside the grid, no overlap, at most
  60 tiles, settings of the right type and range (cleared when the type does not offer them), link tiles to a path of Fleeto or an
  https address only, text tiles of at most 4,000 characters rendered through the sanitizing markdown of notes. Scopes keep only
  clients, sites and tags that exist (`KeepExistingAsync`).
- **Showing** (`DashboardView`): tiles the viewer's permissions do not allow are left out and the rest pulled up; each visible tile
  asks its source (`DashboardTileSources`), with the caller's own scope narrowed by the tile scope (`DashboardScopes`, an
  `AccessScope` intersected with the groups), so every query filter applies as for any page. Tiles with the same source and scope share
  one read, at most four reads run at once, a failing tile shows that on its own, and each read is measured by the performance monitor
  as `tile:<source>`. Instance-wide tiles (licenses, instance health, security, backups) ignore scopes and need their own
  administration permission, except Backups, which every user sees as before.
- **Designing** needs `dashboards.manage` (administration, so only for a user whose groups give every client). Changes are a draft
  until published; creating, changing, publishing, importing, deleting and reordering are audited, never the text of a text tile.
  The expiring-credential warnings stay above every dashboard and are not a tile.

### Column layouts of the endpoint list (0.8.0)

Which columns the endpoint list shows and in which order, decided 2026-11-04. The same model as dashboards: a layout is presentation,
not a permission. Besides the default columns there are IP address, public IP address, agent version, open alerts, patches, CPU, memory,
disk free and uptime. An admin makes layouts in Settings, Column layouts (permission Column layouts) and links them to roles.

- **Catalog** (`Fleeto.Core.Domain.EndpointColumns`): every column with a stable key, its name and the permission it needs besides
  `clients.view` (Open alerts: `alerts.view`; Patches: `patches.view`). The host name is in every layout. The default layout is code
  (`EndpointColumns.Default`).
- **Picking** (`ColumnLayoutRules.Pick`): the first layout in priority order linked to one of the user's roles, otherwise the default.
  Users never change their own columns. `EndpointColumns.Visible` leaves out what the viewer's permissions do not give, an unknown key
  (so an image rollback loses nothing), Client outside the list of all clients and Site in the list of one site.
- **Data**: the list query is unchanged for the default layout. Inventory columns (IP address, CPU, Memory, Disk free, Uptime) and
  Patches are read in one query each for the page of at most 500 rows, and only when the layout shows them
  (`EndpointService.LoadExtrasAsync`).
- **Managing** needs `columnlayouts.manage` (administration, so only for a user whose groups give every client). The server checks the
  columns whatever the editor sent (`ColumnLayoutRules.Validate`); creating, changing, reordering and deleting are audited.

### Vulnerabilities on Linux endpoints (0.8.0)

Which known vulnerabilities affect the distribution packages of a managed Linux endpoint (design and decisions in
`VULNERABILITIES.md`). Matched inside the instance: only public feeds come in, the inventory never goes out.

- **Agent** (`inventory/packages.go`, `packages_linux.go`): every software item carries its source package and version, epoch,
  architecture, origin and module stream (`SoftwareItem` fields 5 to 10), and `Inventory.packages` (`PackageInfo`) the distribution,
  the package manager, the Ubuntu Pro services, Livepatch or kpatch, whether a restart is required and the state of the apt lists.
  Not on `OsInfo`, which the agent reads once per process. The origin of a Debian package is decided by name against the apt lists
  (cached until a list changes); an rpm package's origin is its vendor (`AlmaLinux`, or `CloudLinux` for the early AlmaLinux 8
  builds), and its enabled module streams come from `/etc/dnf/modules.d`. The gateway stores the package state as
  `InventorySnapshots.PackageInfoJson` (`PackageInventory`) and the new fields in `SoftwareJson`.
- **Feeds** (`VulnerabilityFeedService`): only what the managed Linux endpoints need, from their package state: the OVAL file of each
  Ubuntu release in use (bzip2 through SharpCompress, read as a stream; kernel records only for the flavours that run, matched by the
  `uname -r` pattern of the file), the newest Ubuntu LTS when a Debian endpoint borrows its priorities, the Debian security tracker
  JSON and the AlmaLinux OSV zip (read in memory, about 7 MB). Every 6 hours, an hour after a failure, and an hour after the last
  attempt when the releases or kernel flavours in use change, since that is the word of an endpoint and every client shares the feed;
  conditional requests, no redirects, at most 256 MB received and 1 GB unpacked, a circuit breaker. A release with too few records or less
  than half of the ones before, a file older than the stored one and a format Fleeto does not know are refused; the limits are in
  `VULNERABILITIES.md` §5. A download whose records (with Ubuntu's priorities, in a fixed order) hash to the stored `VulnerabilityFeeds.ContentHash`
  changes nothing but the state of the fetch: the files change several times a day, mostly outside the releases in use. Otherwise its
  records replace the previous ones in `VulnerabilityFeedRecords` in one transaction: a binary COPY into a temporary table, then only
  the records that are gone are deleted and only the new ones inserted (compared on a hash of the whole row, 0.9.0), Ubuntu's
  priorities are upserted into `VulnerabilityCves`, and `VulnerabilityFeeds.Version` rises. A feed failing for 48 hours, one whose
  data no longer changes (7 to 21 days, by source) and one last fetched in the future is an instance health problem of the component
  Vulnerability feeds.
- **Matching** (`VulnerabilityMatchService`, rules in `Fleeto.Core.Domain.Vulnerabilities`, versions in `PackageVersions`): every minute,
  200 endpoints a pass, each managed Linux endpoint whose inventory hash or feed versions differ from its summary. The records of a
  release are cached in the workers until their feed version changes. New findings are written with COPY, in one transaction with the
  changed and ended ones and the summary; findings that stay the same are read without tracking. Measured at 10,000 endpoints: 5
  minutes for the first match, 80 seconds after a feed change (`VULNERABILITIES.md` §11). A finding is one CVE on one source package
  (`EndpointVulnerabilities`, at most one open per CVE and package); one that disappears ends as fixed (only
  by comparing versions), removed or withdrawn. What could not be checked (`EndpointVulnerabilitySummaries.NotChecked`: no records for the
  release, an unreadable package list, a running kernel that is not identified) keeps its findings and is never shown as clean. The counts
  go to `EndpointVulnerabilitySummaries` with the packages the feeds do not cover (at most 500 listed). An endpoint that is no longer a
  managed Linux endpoint loses its findings and summary. Ended findings are kept 13 months, or what Settings, Vulnerabilities says (1 to
  60, `retention.ended-vulnerabilities-months`).
- **Counts per site and CVE** (`VulnerabilityCveCounts`, step 2): rebuilt by the matcher from the open findings in one transaction once
  nothing is due, at most every 2 minutes while matches open, change or end findings (a match that leaves every finding as it was does
  not count), and otherwise every 10 minutes only when a fingerprint of the managed
  Linux endpoints (id, client, site) and the versions of the feeds changed, so a deleted or moved endpoint or a new list of exploited
  CVEs leaves them too (rebuilding regardless took about 40% of the database time of the test instance): first one row per endpoint and CVE, then per site, the packages grouped apart, each reading the findings itself (a shared
  CTE is materialized); after an ANALYZE of the findings (`fleeto_perf_analyze`, granted to the workers as well) when a tenth of them
  and at least 1,000 changed since their last analysis (`pg_stat_user_tables.n_mod_since_analyze`), because a large first match leaves
  them without statistics, and without nested loops. 23 seconds right after the first match (15 afterwards; measured before step 3 added the count of actively exploited findings) at 10,000 endpoints with 3.1 million findings. Its
  query filter shows a row only with the whole client or the whole site. In the same transaction, before nested loops are switched off,
  `EndpointVulnerabilitySummaries.Exploited` is counted again (step 3): the open findings of actively exploited CVEs, read through the
  index on (Cve, ClientId) for the few exploited CVEs, and written only where it changed, so a change of the KEV list reaches the
  summaries within minutes without matching an endpoint again.
- **KEV and EPSS** (`ExploitFeedService`, step 3): while a managed Linux endpoint reports its packages, once a day (an hour after a
  failure, at once on "Refresh now") CISA's KEV catalog (JSON, about 1,800 CVEs, conditional on its ETag) and the EPSS scores (gzip CSV,
  about 395,000 CVEs; the current file redirects to the file of the day, and only that one hop on the same host is followed). When
  CISA's catalog cannot be fetched, the exploited vulnerabilities of ENISA's EUVD stand in (`/api/search?exploited=true`, 100 a page,
  about 18 pages, the CVE among its aliases), and the feed records that as a note instead of a failure. Both are written per CVE to
  `VulnerabilityExploits` (temporary table, binary COPY, upsert of what changed, clearing what is no longer listed, deleting a row
  neither says anything about), with the state in `VulnerabilityFeeds` under `kev` and `epss`; `VulnerabilityFeedService` leaves these
  two rows alone, and no endpoint is matched again for them. A list that is empty or shorter than half of the one before, an EPSS file
  with fewer than 100,000 scores, a list that is incomplete by its own count or dated before the stored one, or a redirect to another host is refused and the previous data stays; 48 hours of failure is an
  instance health problem. Web joins the table to the findings it shows, by CVE.
- **UI** (`VulnerabilityService`, steps 2 and 3): the Vulnerabilities tab of a managed Linux endpoint (findings per source package with the
  version to update to, the running kernel apart, "Not open" and "Not covered" collapsed, links only to advisory pages of the
  distribution for identifiers that look like theirs), the overview `/vulnerabilities` per client and site from the counts (a user with
  part of a site gets its own endpoints counted over the findings), the dashboard tile, and Settings, Vulnerabilities (feeds, "Refresh
  now" through `VulnerabilityFeeds.RefreshRequestedAt` and the trigger on `fleeto_vulnerability_feeds`, retention). Permissions
  `vulnerabilities.view` (every default role) and `vulnerabilities.manage` (administration). The refresh and a change of the retention
  are audited; viewing is not. Step 3 orders the findings of the tab and the CVEs of the overview by fixable, actively exploited,
  severity and EPSS, shows the CVSS score, KEV with its date and ransomware use and the EPSS score, filters the overview on actively
  exploited CVEs, counts them on the tile, and lists the findings of an endpoint as they were found and ended in its History tab (newest
  200, searched on CVE or package, findings that are not open left out).

### End of life (0.8.0)

Step 4 of vulnerability reporting (`VULNERABILITIES.md` §12): per client the managed endpoints whose operating system no longer gets
security updates, or soon will not.

- **Rules** (`EndOfLife` in Fleeto.Core, pure): the product from `OsPlatform` and `OsName`, the release from the name (Linux, DSM), the year
  in the name (Windows Server) or the build of `OsVersion` with the edition (Windows: Enterprise and Education `-e`, LTSC `-e-lts`, IoT LTSC
  `-iot-lts`, others `-w`), so no agent change is needed. The status of a day: supported, ending soon (within the period, 1 to 24 months,
  default 6), extended (past end of life, the extension running and either `Endpoints.EndOfLifeExtensionRelease` equal to the release or,
  on Ubuntu, `esm-infra` in the Ubuntu Pro services of the inventory), end of life, no date announced, not recognised. The catalog
  `SupportedProducts` lists per operating system what Fleeto offers; a test fails when a product has no source or no line.
- **Sources**: the workers (`EndOfLifeService`, a `WorkerLoop` named `end-of-life`) fetch `endoflife.date/api/v1/products/<slug>` for
  Windows, Windows Server, Ubuntu, Debian, AlmaLinux and Proxmox VE once a day (after a failure every hour, behind a circuit breaker, no
  redirects, at most 2 MB), and store the releases of a product in `EndOfLifeReleases` in one transaction; an answer without releases or
  with fewer than half of the stored ones is refused and the dates before stay. A release, date or build the source gave before and now leaves
  out is kept, and what goes wrong with one product never stops the others, the checks or the report. `EndOfLifeSources` holds the state; 7 days without a
  fetch is an instance health problem (`end-of-life:<product>`). Synology DSM is not on endoflife.date: its dates are
  `EndOfLife.SynologyDsmReleases`, from Synology's Software Life Cycle Policy (2026-10-13), the day after the last month it names.
- **Report**: on the schedule (setting `end-of-life.schedule`: off, daily, weekly or monthly at an hour in a time zone; it starts from the
  moment it was saved, or from the last scheduled report, so a run missed while the workers were down runs once) or on a row in
  `EndOfLifeRefreshRequests`, which web writes and a trigger notifies on `fleeto_end_of_life`. One transaction writes `EndOfLifeReports`,
  the counts per site and status (`EndOfLifeReportCounts`, read only with the whole site) and a row per managed endpoint that is not
  supported (`EndOfLifeReportRows`, endpoint-owned, cascading with the endpoint). Reports are kept 13 months by the retention loop.
- **Message**: after a scheduled run, one email per recipient or one webhook per channel that has `NotificationChannels.EndOfLifeReports`,
  holding the clients the channel routes, at most 100 endpoints listed (`end_of_life.report` in webhook payloads). A refresh by hand sends
  nothing.
- **UI** (`EndOfLifeReportService`): the tabs Linux packages, End of life and Supported products on `/vulnerabilities` (`?tab=`), the
  counts and rows of the newest report in the scope of the caller, "Refresh now" (View vulnerabilities, once a minute for the instance),
  the mark of a paid extension (Edit endpoints, managed endpoints whose release has an extension; asks for a new report), the PDF per client
  (`EndOfLifeReportPdf`, written by Fleeto like the storage report) and the schedule and period in Settings, Vulnerabilities
  (`vulnerabilities.manage`). The refresh, the mark, the settings and every PDF are audited (`end_of_life.*`); viewing is not.

### Status pages (0.9.0)

The public status pages are on a separate status host, outside every instance (`STATUS-PAGES.md`). No route without sign-in was added to
fleeto-web. The workers push one signed snapshot a minute and read the measurements in the answer, which are untrusted input. The **status
key** (ed25519, its own table and data key) signs only these messages; web reads its public columns and never the private one, and it signs
nothing an endpoint runs. The status host holds no key to Fleeto, no database and no token. Accepted risks: a compromised workers
container can publish a false status, and a public page shows an attacker what a client runs and when it is down.

### Other controls

- **Text of an endpoint never stops the work of others** (after 0.9.1). PostgreSQL refuses a NUL and half a surrogate pair, and one refused
  value fails everything saved with it. So text that is stored is cut only with `SafeText.Cut` (Fleeto.Core), also in the gateway
  (`DbText`) and for emails; a test fails on a plain `value[..max]`. As a second layer the workers loops that save rows of many endpoints
  together (installations by Fleeto, folder growth, missing updates after a scan, task outcomes, the Action1 agent) save through
  `IsolatedBatch`: a refused value (SQLSTATE class 22 or text that cannot be encoded) splits the batch until only the endpoint it belongs
  to is left out; matching vulnerabilities does the same per endpoint. An installation ends there as unknown and a task run as failed,
  with the reason; the Action1 agent and the vulnerabilities of that endpoint are tried again after an hour. The loops that take tasks, rounds
  and deployments one by one do the same with one that fails (`IsolatedWork`), and what only waits (a previous run, a poll of Action1) never
  takes the place of what can start. An email whose content the mail server refuses does not count for the pause of the email, and the
  notifications of a refused digest go out one by one. A refusal after the message counts as one of its content only when the server says so
  (an enhanced code 5.6.x, or 5.3.4 for the size) or when it took another message since; until then it may be the sender or a quota, and the
  email is tried again. Any other failure, such as a
  database that is down, still fails the whole pass, which is tried again.
- **A check stays on its endpoint** (after 0.9.1): the agent runs as SYSTEM or root, so a file or certificate check opens no network path (web and
  the agent both refuse it; a mapped drive or a link to another machine is not recognised), and a service name is never read as an option.
- Containers non-root, read-only filesystems where possible, no Docker socket in app
  containers, egress from agents limited to the gateway host.
- Instances on one VPS: separate Compose projects, networks, volumes and secret directories.
  The host Caddy is the only shared component and it is **not secret-free**: it holds the
  TLS private keys and ACME account for every instance FQDN on the VPS. A compromised Caddy
  can impersonate the web UI of every instance on that VPS. It cannot impersonate a gateway
  to agents (agent traffic passes through untouched and agents pin the instance CA) and it
  has no access to instance databases or keys. Mitigations: pinned Caddy version, admin API
  on a local socket only, minimal configuration written by `install.sh`, HSTS on every FQDN.
- **Agent addresses behind the host proxy.** Caddy sends a PROXY protocol v2 header before the
  passed-through TLS connection. The gateway reads it in a connection middleware before TLS, and
  only from the trusted proxy (`Gateway:ProxyProtocol:TrustedNetworks`); from anywhere else the bytes go to TLS
  unread. Since 0.9.0 (security review) that is one address: Caddy runs on the host network and reaches web
  and the gateway on their fixed address in the edge network (`.10` and `.11`, 0.9.1; published loopback ports before), always from the
  gateway address of that network, so `install.sh` gives the edge network
  of every instance a fixed /24 from `10.211.0.0/16` (outside Docker's own pool `10.210.0.0/16`, kept in `instance.conf` as
  `EDGE_SUBNET` and `EDGE_GATEWAY`, the network recreated on the first update), and web (X-Forwarded-For and -Proto, never
  -Host: every absolute URL comes from the configured base URL) and the gateway (PROXY v2 and the X-Forwarded-For of the relay
  port) trust only `EDGE_GATEWAY/32`. Before, whole private ranges were trusted, so a peer that could route to the container
  addresses could set its own address, make itself unblockable with a reserved one or get a stranger blocked. A trusted connection without a header keeps its own address, a malformed header closes
  the connection. The address sets the endpoint's Public IP (shown as a connection address in a private network when it is private), the logs and the per-address
  enrollment rate limit; it never grants an identity (mTLS does). Residual risk: a process on the
  VPS or a compromised container of the instance could forge the header and so the address it
  appears to come from. Off for local development.
- **Outgoing requests to admin-entered URLs** (webhooks, 0.2.0) go only to public addresses: https
  only, no credentials in the URL, no redirects, no proxy, and the workers check every address a host
  name resolves to at connect time (`NetworkAddressPolicy`: no loopback, private, carrier-grade NAT,
  link-local or cloud metadata, multicast or reserved ranges, also when embedded in IPv6), so a
  webhook cannot reach the database, other containers or the host, also not through DNS rebinding.
  The certificate of the receiver is judged with what the receiver sends alone: nothing is fetched from an address in it, so a receiver that
  leaves out its intermediate certificate fails.
  Webhook URLs and signing secrets are write-only and never written to the audit log.
- One database role per container with the minimum grants; the gateway has no access to
  encrypted secrets and does not mount the root key. On the database itself PUBLIC has nothing:
  every role gets `CONNECT`, and only `fleeto_workers` also `TEMPORARY`, because the imports of
  the vulnerability feeds stage their rows in temporary tables (granted by `10-fleeto-roles.sh` and
  again by `DatabaseGrants` on every update, for `current_database()`, which also takes from PUBLIC what a restore by hand gave it).
- **No database password in the statement statistics** (0.9.1): `pg_stat_statements` keeps the text of a statement without parameters and the
  workers may read it, so every script that sets a role password switches `track_utility` off first. An instance from before 0.9.1 gets new
  role passwords once, at the end of its update (`renew_role_passwords`), and the recorded statements are removed.
- Every privileged action writes an `AuditEntry`; the table has no update or delete path.
  Audit details never copy personal free text such as note bodies (only ids and lengths), so
  deleting an endpoint really removes that data.
- Notes are rendered from markdown with raw HTML disabled; images are shown as text and links
  are kept only for absolute http, https and mailto addresses, with
  `rel="noopener noreferrer nofollow"`.
- Per-endpoint rate limiting, strict input validation, parameterized queries only, CSP
  with a per-request nonce and without unsafe-inline for scripts (styles allow inline because
  MudBlazor renders style attributes), TOTP 2FA for every user, API keys hashed and scoped.
- Cross-client isolation is enforced in the data layer (global query filters on the
  `ClientId` that every client-owned table carries, composite foreign keys that keep it
  consistent, see §2) and proven by tests that attempt cross-client reads. From 0.6.0 the same filters and the write guard
  also limit a user to the part of a client its groups give (§2, *User groups and the scope*); the signer checks the groups
  again for every job and remote session token.

## 6. Public API

Built in 0.2.1, **read-only** (decided 2026-09-15). The contract for integrators is `API.md`; features not in the API yet
are on `API-WAITLIST.md`, which every feature commit keeps up to date (CLAUDE.md, Public API).

- Base path `/api/v1` on the instance FQDN, served by fleeto-web (`src/Fleeto.Web/Api`). JSON only, `GET` only.
- OpenAPI 3.1 document at `/api/v1/openapi.json`, generated at runtime from the minimal API endpoints
  (`Microsoft.AspNetCore.OpenApi`), anonymous and rate limited per address. A test compares its operations with the
  `### GET /api/v1/...` sections of `API.md` in both directions, so an endpoint cannot ship undocumented and the
  documentation cannot describe an endpoint that does not exist.
- Authentication: `Authorization: Bearer <api key>`. Keys are created by admins in Settings, API keys: named, all
  clients or chosen clients, expiring after 30 days, 90 days, 1 year or never, revocable, shown once.
- Key format: `flt_<id>_<secret>`, where the secret is 32 random bytes (256 bits) from a cryptographic random generator.
  Only the SHA-256 of the secret is stored, which is enough because the input is long and random. The fixed `flt_` prefix
  lets secret scanners, ours and GitHub's, recognise a leaked key.
- A key acts as the read-only role within its client scope: other clients are invisible (lists leave them out, single
  objects are 404), and managed-only data (checks, notes) of agent-only endpoints answers 409 `endpoint_not_managed`.
- Resources in v1: clients, sites, endpoints (status, inventory, checks, notes), alerts, jobs (with output). Patch
  compliance follows with Action1 (0.4.0); everything else is on the waiting list.
- Response contract: separate types (`PublicApiModels.cs`) with explicit maps from the entities, so a renamed C# member
  can never change a field name or value. camelCase fields, snake_case enumeration values, ISO 8601 UTC timestamps,
  explicit nulls. A test walks every value of every mapped enumeration. Where their shape fits the API uses the application services of
  the UI, so it cannot drift from what the UI shows.
- Keyset pagination (`limit` up to 200, opaque `cursor`, `nextCursor`); an invalid cursor is a 400, never a silent
  restart at page one. The job list has its own index on `(CreatedAt, Id)`.
- Errors are problem details with a stable `code`, `title` (cause) and `detail` (next step). API paths bypass the HTML
  status code pages; an empty error response (unknown path, wrong method, a parameter of the wrong type) gets a problem
  body. `Cache-Control: no-store` on every response (personal data).
- Rate limits: 300 requests per minute per address (IPv6 per /64) before authentication, 120 per minute per key after;
  both configurable (`PublicApi` section). 429 with `Retry-After`.
- Audit: one `api.request` entry per authenticated call (key id and name as actor, route pattern as target, method, path,
  query, status, address); `api_key.created`, `api_key.revoked` and `api_key.authentication_failed` for key changes and
  wrong secrets. Audit details never contain the key or its hash. Volume is bounded by the per-key rate limit.
- Field names are stable from 1.0.0; breaking changes mean `/api/v2`.
- Not built from the earlier plan: `read_write` keys (write access waits for demand), `ETag` on single resources and
  rate-limit headers other than `Retry-After`; audit entries and license usage as resources (on the waiting list).

## 7. Install and update flow

`install.sh` is the only supported way to install or update the server. It operates per
instance; a VPS can hold several. Steaan runs every instance (SaaS, decided 2026-09-15), so
releases are GitHub Releases of the repository and the images are private packages on
ghcr.io. `install.sh` is never piped from `curl` into a shell: it is downloaded from the release
with the release token, its signature is checked against the release public key taken from the
key ceremony record (never from GitHub), and only then run (`deploy/README.md`, First install).

```
openssl pkeyutl -verify -rawin -pubin -inkey steaan-release.pub -in install.sh -sigfile install.sh.sig &&
sudo ./install.sh --version 0.1.0                                    # asks for the FQDN and, once, the GitHub tokens
sudo ./install.sh --fqdn rmm.customer.example --version 0.1.0        # pin a version for that instance
sudo ./install.sh --fqdn rmm.customer.example --check                # show installed vs. latest, change nothing
sudo ./install.sh --list                                             # instances on this VPS
sudo ./install.sh --github-tokens                                    # replace the GitHub tokens
```

After the first run `install.sh` carries the release public keys itself.

**Release source and access.** `install.sh` reads the published releases through the GitHub API
with a fine-grained token (Contents read-only on the repository) and pulls images with a classic
token that has only `read:packages`; both are asked once and stored root-only under
`/opt/fleeto/credentials/`, the registry login lives only in the run's temporary directory. The
newest published release is the target; a pre-release only when no release exists yet or an
instance on the VPS already runs a pre-release. The API decides nothing on its own: what it names
is used only after its manifest verifies. A signature says who made a release, not that it is the newest, so the list never moves a VPS
back (0.9.1): without `--version` a release older than install.sh itself is refused, and always one older than the host proxy or the
instance, before anything of it runs. The status host does the same. Residual risk: the release token can read the source
code, so a root compromise of a VPS exposes the code (not the keys); GitHub serves the release files, there is no separate release host; tokens expire and are one
pair per VPS (`deploy/README.md`, GitHub tokens).

**Release manifest.** Every release carries a manifest listing the version, the image
digests of every container, the hash of `install.sh` and (0.2.1) every agent and watchdog binary with its SHA-256 and
size (`agentBinaries`), signed with the release key outside CI. `deploy/sign-release.ps1` signs only what the workflow run of a commit on
`main` that passed CI has made, and only a script that trusts the expected release keys (0.9.1, `deploy/RELEASING.md`). `install.sh` verifies the
manifest, pulls images by digest only (never by tag) and replaces itself only with a version whose hash is in a verified
manifest. It copies the verified manifest and its signature to `/opt/fleeto/<instance>/release/` (mounted read-only in
the gateway and web, restored with the previous release on a rollback), so the gateway can offer that release to agents and web can hand it
to the first installation of one.

First run on a VPS: install Docker → install the host-level Caddy (pinned version with the
layer4 module, admin API on a local socket) with an empty routing table → create
`/opt/fleeto/`.

New instance: ask for or take the FQDN → check that both the FQDN and `agents.<fqdn>`
resolve to this VPS (fail early with the DNS records to create; an address that is not on the VPS
counts only after the operator confirms once that a firewall or NAT forwards TCP 80 and 443 on it) → derive the instance name
from the FQDN → create `/opt/fleeto/<instance>/` with Compose files → generate the root
key, signer key, web key and DB passwords into `/opt/fleeto/<instance>/secrets/` (see Keys for
ownership and modes; never part of a backup) → verify the release manifest and pull images by
digest → run migrations → start the stack → the signer creates the instance signing key and
internal CA → regenerate the host Caddyfile from all instances: the layer4 module runs as a
listener wrapper on Caddy's own :443 server, sends `tls sni agents.<fqdn>` untouched (after a
PROXY protocol v2 header with the agent's address) to the gateway's address in the edge network and lets
everything else fall through to Caddy's TLS, which serves the FQDN with HSTS and proxies to the
web's address there, over HTTP/1.1 and HTTP/2 only (0.9.1: HTTP/3 would pass the wrapper by) and with time limits (0.9.1: a request or
answer that stands still for a minute ends, and every one ends after an hour, enough for an agent download on a slow line; a WebSocket has
no limit; the connection of an agent whose gateway side ended closes within 10 seconds) (no second internal hop; real client IPs reach the web through
X-Forwarded-For), except `/relay/*`, which goes to the gateway's relay port (0.3.0). An instance on a release from before 0.9.1 is
still reached on its loopback ports (`service_address` in install.sh), also after a rollback to one → print the URL, the one-time first-admin setup link
and a reminder to run the key
ceremony (offline copies of root key, signer key and web key, backup key pair). First-admin setup
asks for the backup destination and the backup public key.

Update run for an instance: verify the new release manifest → detect installed version →
back up the database (kept locally, 0600, until the next successful update; the nightly
off-VPS backup is separate) → pull the requested images by digest → run migrations →
restart the stack → regenerate the proxy routes → health check → on failure roll back to the previous images.
`install.sh --all` updates every instance on the VPS in turn. Operational details (VPS
requirements, DNS, networks, restore outline, per-instance footprint) are in `deploy/README.md`;
release signing steps in `deploy/RELEASING.md`.

The proxy image builds the layer4 module with a small patch of our own (0.9.1, `deploy/caddy/caddy-l4.patch`, whose tests the image build
runs): an accept error that passes never stops port 443, and one write to a client may take a minute at most. With a new version of the
module, renew the patch or drop it.

**Local development** needs no Docker: `tools/dev/setup-dev.ps1` creates the roles, database,
secrets and development keys against a local PostgreSQL 17, and `tools/dev/start-dev.ps1` runs
signer, gateway, workers and web as plain processes. Without TimescaleDB the check results
table stays a plain table and the workers enforce retention with deletes.

**Migration compatibility policy.** Image rollback only works if the previous release still
runs on the migrated schema, so migrations follow **expand/contract**:

- A release may only *expand* the schema in ways the previous release tolerates: add tables,
  add nullable columns or columns with defaults, add indexes, backfill data.
- Renames and type changes are split over releases: add the new column, write both, read
  the new one, and only *contract* (drop the old column or table) in a later release once no
  supported version uses it.
- CI runs the previous release's test suite against the new schema to prove it.
- A release that cannot follow the policy is marked `rollback: restore` in the release
  manifest. `install.sh` then shows that before starting, asks for confirmation (or
  `--yes`), and on a failed update restores the pre-update backup together with the previous
  images instead of swapping images only.
- Before an update, install.sh checks free disk space for the pre-update backup, a second copy of the database and the
  new images, and changes nothing when it is short (0.2.2). A restore waits for a healthy PostgreSQL, checks that
  `pg_restore` can read the backup, restores into `fleeto_restore` and only then swaps it in (`fleeto` becomes
  `fleeto_replaced`, which is dropped afterwards), so a restore that fails leaves the database it had. When a restore
  fails, the instance stays stopped in state `rollback-failed`, the backup moves to `backups/kept/`, and the next run
  starts the update again from the previous configuration.
- **Which backup a rollback uses** (0.9.1): before the migrations install.sh writes `state/update.conf` with the version whose schema the
  database gets and the dump from before it. A run after an interrupted update goes back to that dump, never to one it made itself after
  the migrations, and refuses a version older than that schema. The record goes once the update or a restore is complete; after a rollback
  of images only the schema version stays.
- `rollbackMinimumVersion` in the manifest (`deploy/release-minimum-version`) is the lowest version that runs on the new schema. An older
  instance, which skipped releases, is always rolled back by restoring.
- The host proxy changes as a whole: image, Compose file and Caddyfile together, checked against the container that runs, and together back
  when the new one does not become healthy.

Agents self-update from their instance (0.2.1), staged by the update ring of the site policy: see §4, Agent update. The
instance only distributes the binaries; the agent and watchdog install one only when the release manifest that lists it
verifies against a Steaan release public key compiled into them.

**Rename to Fleeto (0.2.1).** Until 0.2.1 the code, images, database and endpoint services used the internal name Fleetify
(`MD-Files/branding-fleeto.md` §7). The move of a VPS and of an endpoint from the old layout was removed in 0.9.1: no installation from
before the rename exists any more. An agent from before it is uninstalled and enrolled again; a certificate
that names its endpoint the old way is refused.

- **Data read under the old names**, never written: license
  documents signed with `fleetify-license-v1`, backup files encrypted with the old HKDF salt, and key files with the old
  prefixes. `LegacyNames` holds these names; the branding check allows the old name only in the migration files. They are
  removed once no installation from before 0.2.1 exists.
- **Development** (`tools/dev/setup-dev.ps1`): moves `%LOCALAPPDATA%\Fleetify\dev`, renames the database `fleetify_dev` and the
  roles, and runs the migrations as above.

## 8. Repository layout

```
/CLAUDE.md                     rules, priorities, conventions, product model
/MD-Files/                     the rest of the documentation set (this folder)
/Fleeto.slnx                 solution; Directory.Build.props and Directory.Packages.props hold shared settings
/src/Fleeto.Core/            domain model, enums, pure domain rules (tiers, licensing, check evaluation), interfaces
/src/Fleeto.Protocol/        agent protocol v1 (agent.proto) and generated C#
/src/Fleeto.Infrastructure/  EF Core model and migrations, grants, crypto, CA, licensing, notifications, shared services
/src/Fleeto.Web/             Blazor Server UI and the read-only public REST API (Api/, 0.2.1)
/src/Fleeto.Gateway/         agent endpoint (.NET): enrollment, mTLS WebSocket sessions, ingest, the remote session relay (Remote/, 0.3.0)
/src/Fleeto.Web/wwwroot/js/  browser helpers; remote.js and remote-crypto.mjs run remote sessions (0.3.0)
/src/Fleeto.Web/wwwroot/lib/ vendored browser libraries with their source and hash (xterm.js, 0.3.0)
/src/Fleeto.Signer/          signing service: instance signing key, internal CA, signing rules
/src/Fleeto.Workers/         background jobs: config fan-out, check evaluation, alerts, email, license, backups, retention
/src/Fleeto.StatusPages/     the message to the status host, its rules, and the code that makes a status page (0.9.0); no dependency on the rest
/src/Fleeto.StatusHost/      the status host (0.9.0), with its own version and release
/src/Fleeto.Tools/           fleeto-tool: migrate, license, release and backup key utilities
/agent/                        Go agent (one module, per-platform builds); cmd/fleeto-connect is Fleeto Connect (0.8.0), packaging/ its .deb
/tests/Fleeto.Testing/       shared test fixture: a real PostgreSQL database per test project
/tests/Fleeto.*.Tests/       unit and integration tests per component, cross-client and tier enforcement tests
/tests/Fleeto.LoadTest/      simulator for 10,000 agents
/tests/browser/                Node tests of the browser's remote session encryption against the Go vectors (0.3.0)
/tools/dev/                    local development without Docker: setup-dev.ps1, start-dev.ps1, build-agent.ps1
/deploy/                       Compose stack, host Caddy, install.sh (Dockerfiles live next to each project)
/.github/workflows/            CI: build, test, vulnerability scan, secret scan, branding grep
```

The gateway is .NET (decided for 0.1.0): it shares the domain model, EF Core and tier
enforcement with the rest of the server. `Fleeto.LoadTest` provides the 10,000-connection evidence.

## 9. Integrations

One interface (`IIntegration`) per connector type. It holds `TestConnection` and `ListTenants`; the Action1 client adds
`ListEndpoints` and `ListMissingUpdates` (step 2) and `StartDeployment` and `ListDeploymentResults` (step 3), which stay
on the connector until a second product needs the same shape. Each connector runs in
the workers with its own schedule, timeout, retry with backoff and circuit breaker. An
integration being down never degrades agent-based monitoring.

**Action1 (0.4.0).** One enterprise per instance, in the region of the customer's Action1 account (`app.eu.action1.com`
for the EU), with OAuth2 client credentials stored encrypted and bound to the integration row. The client holds the bearer
token (one hour, renewed five minutes early and once more when a call is refused) and paces every call through a
`RequestBudget`, a token bucket that allows a burst and then refills: Action1 counts its whole API against one budget per
enterprise and recommends staying under 30 requests a minute, so Fleeto uses 20 (`IntegrationBudgets`). A 429 is answered
by waiting `details.retry_after` and trying again, at most three times per call.

What the Action1 documentation and a test endpoint told (decisions of 2026-09-20):

- The credentials are OAuth2 client credentials created in the Action1 console, scoped by role, and reach every organization of the
  enterprise; the instance stores one set and maps organizations to clients. Credentials per client are not built until a customer
  needs them. Use the EU region so patch data stays in the EU.
- The REST API works on the free plan (verified 2026-09-20 on the development account): `POST /api/3.0/oauth2/token` with `client_id`
  and `client_secret` returns a bearer token that lasts 3600 seconds, with a refresh token. The token is a Cognito ID token issued in
  `eu-central-1` for the EU region, so Fleeto sends it on and renews it on `expires_in` rather than validating it.
- Action1 publishes no hard limit and offers no webhooks, so Fleeto polls within the budget above: the full patch sync per
  organization every 4 hours, missing-update detail only for endpoints that are not compliant, Sync for one endpoint at most once a
  minute, and a running deployment once a minute until it ends.
- Action1 patches Windows 8.1 and Server 2008 or newer, macOS and Linux x64. Windows 7 and Server 2003 are out and are the platforms
  that show "not covered by patch management".
- There is no downloadable OpenAPI document to pin the contract against. So an answer is never taken for more than it says (after 0.9.1): a listing
  without a list of `items`, one that ends before its `total_items` or passes 200 pages, a single record without an id, and a body that
  breaks, stalls or cannot be read are failures, never an empty list or "gone". A record without a readable id, or one listed twice, makes a
  listing partial: what is in it counts, what is missing from it proves nothing. A field that is missing or worded otherwise is unknown. The
  time limit of a call covers its whole answer. A change whose answer was lost says so (`IntegrationResult.OutcomeUnknown`), because
  Action1 may have carried it out.

**Every call is made by the workers**, which are the only containers on the egress network; web has no outbound NAT at all
(§1 and `deploy/compose/compose.yml`). Settings therefore never calls Action1: saving credentials or pressing "Test
connection" sets `Integration.SyncRequestedAt` and notifies `fleeto_integrations`, `IntegrationSyncService` in the workers
makes the call and writes the status, the message and the organizations back (found while testing 0.4.0-alpha.1), and the page follows the row until the answer
is there. The same service refreshes the organizations every four hours, so the names an admin maps stay current, and keeps
a circuit breaker for the refreshes it starts by itself (a test an admin asked for is always attempted). This is how every
integration works from here on. Paging is offset-based (`from`/`limit`, 50 per page)
and timestamps arrive as `2026-09-20_14-11-14` without a timezone, read as UTC (`Action1Api.ParseTime`).

Endpoints are matched on the id of the Action1 agent, which the Fleeto agent reads on the endpoint itself
(`HKLM\SOFTWARE\WOW6432Node\Action1`, value `agent.guid`) and reports with its inventory; a value that is not a GUID is
dropped rather than reported. From 0.6.0 the id is reported only while the installed programs hold the Action1 agent: Action1
leaves the value behind when it is uninstalled, and the jobs that install and remove the agent remove such a left-over value
(found testing 0.6.0 on 2026-10-14). A 400 of Action1 that says the endpoint was not found counts as not held, like a 404. Host names are not unique across clients and change, so they are never the join: a wrong match would show one machine's patch state on
another. Action1
does not document the relation between that local value and the endpoint id of its API, but a test endpoint showed them
to be the same value (2026-09-20), which is what the patch steps match on. An endpoint whose id Fleeto does not know (no
Action1 agent, or an agent older than 0.4.0) has no patch state from Action1, and
says so rather than guessing; from 0.9.0 the Fleeto agent scans it where its engine is Fleeto (below, *Patching by Fleeto*).

**Patch state (0.4.0 step 2).** `PatchSyncService` in the workers reads the endpoints of every mapped organization every
four hours: one listing per organization gives the counts of missing updates, and only endpoints that miss something cost
a second call for their detail, at most 200 endpoints per pass: one of every client in turn, so one large client cannot spend the budget of the
instance, and within a client the endpoint that was never tried or tried longest ago, critical ones first (after 0.9.1). State is stored per endpoint (`EndpointPatchStates`, `EndpointMissingUpdates`), always replaced, never kept as
history: Action1 has the history. An endpoint Action1 stops reporting loses its state rather than keeping one that was
true a week ago. When two endpoints of one client report the same Action1 id (a clone, a machine enrolled again, or an agent that names
another machine), one of them gets the state (`Action1Claims.Holder`): the endpoint that has it keeps it while it is online, whoever
reported last; once it is offline, one that is online takes over. While both are online the other one gets a patch state alert with target
`claim`. A sync by hand follows the same rule.

Every organization is read and stored on its own (after 0.9.1), the one read longest ago first: one that Action1 refuses or that cannot be stored
holds up no other, and its outcome stays on the mapping (`PatchReadError`), shown per organization in Settings, Integrations. While one is
unread the integration stays failing, also after the connection itself was tested, and after 2 days it is an instance health problem
(`workers.action1`).

**Unknown is never good (after 0.9.1).** Coverage, last contact or counts that Action1 leaves out, words otherwise or dates in the future keep what
was read before, and `ScanProblem` says what is unknown. `PatchStateRules` (C# and EF Core kept equal by a test) decides whether a state says
something about now: for Action1 only when the integration is on, nothing is unknown, Action1 patches the endpoint and saw it in the last 7
days; for Fleeto only while the last scan read the updates and scans arrive. Anything else is shown as "Unknown" or not current with its reason, and counts nowhere as compliant.

**A state that nobody reads any more is forgotten (after 0.9.1)** within minutes, with its alert and its check results: when the integration is
removed, the client is not mapped any more or is mapped to another organization, or the endpoint moved to a client with another organization.
While the integration is only switched off the states stay, shown as not current. Forgetting a state never makes Fleeto patch an endpoint
where the Action1 agent still runs (`PATCHING.md` §2).

**Deployments (0.4.0 step 3).** A technician deploys updates from the Patches tab of an endpoint (everything missing, or
the updates they tick in the list) or from the endpoint list on a selection (everything missing). Web writes a
`PatchDeployment` per client with a target per endpoint and notifies `fleeto_patch_deployments`; it may only insert those
rows, so every later state comes from the product. `PatchDeploymentService` in the workers hands the deployment to
Action1 as a policy instance that runs once (`POST /policies/instances/{orgId}`, action `deploy_update`), stores the id it
gets back and reads `endpoint_results` once a minute until every endpoint has an end state, at most ten deployments per
pass so one busy moment cannot spend the request budget. "Every missing update" is `scope: "All"` with
`require_update_approval: "no"`: Action1 defaults that to "yes", which installs only updates approved in its console and
answered "No updates are applicable" on an endpoint missing seven (found testing 0.6.0 on 2026-09-25). Chosen updates are
`scope: "Specified"` with the packages and their versions, which never passed Action1's approval either. Update
approval in Action1 is therefore not a gate for deployments started from Fleeto. A status Action1 words differently than Fleeto knows becomes
`Unknown` with Action1's own word as the message, never a guess at success. A deployment the product refuses fails with
its message and nothing is installed; one that is not finished after a day is abandoned, with its open endpoints on
`Unknown`, because an endpoint that was offline all day never reports. When a deployment ends, the patch state of the
instance is read again instead of showing for up to four hours what was just installed.

**A start whose outcome is unknown (0.9.1).** No answer after the request was sent, an error of Action1 (5xx) or an answer Fleeto cannot read
does not say whether the deployment runs, so Fleeto never sends it again. `StartAttemptedAt` is saved before the call and the name in Action1
holds the id of the deployment (`Action1AutomationRun.Carries`): the workers look for it in the runs of the organization for 10 minutes and
follow it when it is there; otherwise the deployment ends as abandoned with the text that Action1 may have installed the updates. A
connection that was never made, a refusal and a 429 are certain and handled as before. Every deployment is saved on its own, and a pass stops
after two passing failures in a row.

**Deployment history (0.6.0).** Per endpoint of a deployment the workers read what Action1 logged
(`GET /automations/instances/{orgId}/{instanceId}/endpoint-results/{endpointId}/details`: time, action name, status and
description, the lines of its "Automation History") and replace the `PatchDeploymentStep` rows of that endpoint in one
transaction. A read is due when the state of the endpoint changed since the last one (a change clears `StepsReadAt`) and,
while it runs, every 5 minutes; a pending endpoint has nothing to say. At most 10 reads a pass, newest change first, for
deployments of the last two days, so the budget stays with the sync. A read that fails for good is not repeated until the
state changes again; one that fails for the moment waits 5 minutes, doubling to an hour, and three failures in a row pause the history alone
for 15 minutes, never the start or the progress of deployments (0.9.1). The Patches tab of an endpoint opens the history of each deployment, newest line first, and it
refreshes live. A deployment that is no longer
running is part of the patch history of its endpoints and is kept as long as the job history.

**Patch policies (0.6.0, decided 2026-09-25).** A patch policy says when and how Action1 installs updates; it is linked to a client, a site
or an endpoint like a policy, and the most specific link applies (`EffectivePolicyRules`). `PatchAutomationService` in the
workers, woken on `fleeto_integrations` and running every minute, keeps one scheduled automation per mapped client and per
patch policy that applies to at least one of its managed endpoints Action1 reports in the client's own organization
(`EndpointPatchState`): `POST /automations/schedules/{orgId}` with a single `deploy_update` action, `settings` in Action1's
notation (`ENABLED WEEKLY:Tue,Sat AT:22-30-00`, `MONTHLY:15`, `MONTHLYWEEK:2:Tue`; Action1 has no daily schedule, so every
day is weekly with all seven days; it takes no description either, so the one of a patch policy stays in Fleeto), `settings_timezone` (`LOCALTIME` or `UTC`), `retry_minutes`, the filters
(`update_sources`, `update_types`, `update_security_severities` included; `update_names`, `update_vendors` excluded),
`require_update_approval` with `automatic_install_delay_days`, and `reboot_options` (timeout in minutes). The targets are the
endpoints by Action1 id (`type: Endpoint`), never a site group, so an endpoint with a patch policy of its own is never in
two automations. A hash of the body decides whether the automation is out of step; a change is sent whole with
`PATCH .../{automationId}`, and one that Action1 no longer has is created again. An automation without targets, of a deleted
patch policy or of a client that is no longer mapped is removed (`DELETE`). Once an hour the workers list the automations
of every mapped organization: one of Fleeto's that is gone is created again, and the others are stored on the mapping and
shown as a warning when the client is edited, because an endpoint they target can be patched twice. Fleeto knows its own
automations by the id it stored, never by the name (which starts with `Fleeto: `). While the license lets no endpoint be
managed, Fleeto wants no automations and removes them. A refusal is kept on the row with its reason and shown on the
patch policy; the same body is tried again after 30 minutes. At most 10 calls a pass, with the shared request budget. The
credentials need `view_automations` and `manage_automations`.

Creating one is safe against a lost answer (0.9.1): `CreateStartedAt` is saved before the call, the name ends in the id of Fleeto's row, and
after an unknown outcome Fleeto looks for that name in the list of the organization instead of creating a second one. Only when a complete
list does not hold it 30 minutes later it is created again. An automation written before 0.9.1 gets the id in its name the next time it is
written. Every outcome is saved at once, one organization that fails does not hold up the others, a pass stops after two passing
failures in a row, and at most 5 removals go in one pass, a failed one waiting for its next turn. A row is only changed in the organization
it was made in. What is not in step says so: the Patches tab tells that Action1 goes on with the last schedule until a change, also switching
the policy off, reached it, and Settings, Integrations counts the automations with a problem.

**Switching off and removing the integration (0.9.1).** Switched off, Fleeto leaves Action1 as it is: the automations go on there with their last
schedule, which the page and the Patches tab say. Removing it is confirmed with the number of automations of Fleeto. While there are any,
web only switches the integration off and sets `RemovalRequestedAt` (audited as `integration.removal_requested`); the workers delete the
automations and then the integration, audited as `integration.removed`. The page shows how many are left and why it does not go on. "Keep the
integration" stops it, and "Remove it anyway" (admins only) removes the integration at once with the warning that the automations go on in
Action1; the audit entry holds their ids.

After every pass the workers record on the patch state of each endpoint which automation targets it (`AutomationId`), but
only once Action1 holds the automation as Fleeto last wrote it; while a change waits, the endpoint keeps what it had. A
different patch policy restarts `ScheduledSince`.

**Scheduled deployments (0.6.0).** The listing of the automations also gives, per automation, `next_run` (stored as
`IntegrationAutomation.NextRunAt` and shown on the Patches tab) and `last_instance`, the run Action1 started last. A run
that is not yet a deployment becomes one (`ScheduledDeployments`): a `PatchDeployment` of scope `PatchPolicy` with the
policy's id and name, the automation id, the instance id as its external id (unique per client for scheduled ones), and a
target per endpoint that the automation targets in Fleeto. From there `PatchDeploymentService` follows it like any other
deployment (endpoint results, history), but until `FollowUntil`: the retry window of the policy plus an hour, at least a
day. A schedule runs at most once a day, so reading `last_instance` finds every run. On the test VPS Action1 never gave a usable
`last_instance` (found 2026-10-19, 0.7.0), so when it is empty the workers read the runs of the organization once
(`automations/instances`, at most 10 pages) and take the newest run of the automation from the last 8 days: named by its
`schedule` link, or else by its id, which Action1 builds as `{automation-id}_{start time}` (`ScheduledDeployments.WithRun`).
A sync of an endpoint does the same for its automation. The automations of an organization are
read every hour, right after Fleeto wrote one of them, and 5 minutes after a planned run (`RunReadDelay`). Action1 writes
`next_run` and `last_run` without a time zone; for a policy in UTC they are UTC, for a policy in the endpoint's own time the
tab shows `next_run` as endpoint time and a run starts at the moment Fleeto found it. A round that fails or never runs is not an alert
of its own but the "Scheduled patching" check of a monitoring template (§4).

**Requests about one endpoint (0.6.0).** A technician asks from the Patches tab; web writes a `PatchRequest` (a trigger
notifies `fleeto_patch_requests`) and `PatchRequestService` in the workers carries it out, at most 5 a pass, and writes the
outcome on the row, which the tab shows live (decided 2026-10-13). Action1 offers no way to make an endpoint scan for missing updates,
so **Sync** reads the endpoint (`GET /endpoints/managed/{orgId}/{endpointId}`,
which may leave out the counts of missing updates; they are then taken from the list), its missing updates, and the
automation that targets it (`GET /automations/schedules/{orgId}/{automationId}`: next run and a run that just happened),
through the same code as the patch sync (`PatchStateWriter`); one request per endpoint a minute. An endpoint Action1 no
longer holds loses its patch state. Every request is carried out on its own (after 0.9.1): one that cannot be stored ends with that reason. **Remove agent** calls `DELETE /endpoints/managed/{orgId}/{endpointId}`: Action1
removes the endpoint from the organization and uninstalls its agent (permission `manage_endpoints`); Fleeto forgets the
patch state at once and audits the outcome. Right before the call the workers check again (after 0.9.1) that the user still has the permission and
reaches the endpoint, and that no other endpoint of any client, online or not, reports the same Action1 id or holds its patch state
(`Action1Claims.RemovalProblemAsync`): the removal would take the agent from that machine. Otherwise nothing is removed and the request says
why, without the name of a machine of another client. For an agent the Fleeto agent reports but Action1 does not hold in the
client's organization, web writes a job of type `Action1AgentRemoval` instead: like the install, fleeto-signer composes
its fixed body (`Action1AgentRemoval`: `msiexec /x` of every installed "Action1 Agent" by product code, silent, no
restart).

**Following clients and sites (0.6.0, decided 2026-09-25).** With `Integration.FollowClients` on, Action1 is kept in step with Fleeto by
`IntegrationFollowService` in the workers, woken on `fleeto_integrations` and running every minute. What cannot be read
from the current state is an `IntegrationOperation` that web writes in the same transaction as the change: a new client
(`CreateTenant`: map the unmapped organization named exactly `[CODE] Name`, the name Fleeto gives, or `POST /organizations`, and write the
mapping. An unmapped organization that has only the name or the code of the client is never mapped by itself (0.9.1): the operation waits
until an admin chooses under "Waiting for Action1" to map it, with a fresh code as for any mapping, or to create a new one, audited as
`integration.new_tenant_chosen`; the client itself exists at once),
a deleted mapped client (`DeleteTenant`: `DELETE /organizations/{orgId}`, which Action1 refuses while the organization
holds endpoints, and never done when the organization is mapped to another client since) and a deleted site with a group
(`DeleteGroup`). A refusal is kept with its reason and tried again every 6 hours; a passing failure backs off from
2 minutes to an hour. A passing failure of one client or site leaves only that one alone for a while, and after four in a row counts as a
refusal (0.9.1). A name Action1 refuses holds back only its own client or site for those 6 hours, or until it changes. Another account or
mapping needs an admin with a fresh code. Everything else is compared with what the workers last sent: an organization name made of the client
code and name (`[ACME] Acme Corporation`, cut at 200 characters; the code is unique and never changes) that differs from
`SyncedName` renames the organization; a site of a mapped client without an `IntegrationSiteGroup` gets an endpoint group
(`POST /endpoints/groups/{orgId}`, or the unfollowed group with its name), a renamed site renames it; and the members of a
group are the Action1 ids of the site's endpoints in `EndpointPatchState` for that organization, compared by hash when
something changed and at least once a day, changed with `POST .../contents` (only members added by hand are removed, never
ones the group's own filters bring in). A group of a client that is no longer mapped, or mapped to another organization, is
let go and left in Action1. At most 10 pieces of work a pass, with the shared request budget. A refusal while comparing is
shown in Settings (`FollowMessage`) and pauses that part for 30 minutes. The credentials need the permissions
`manage_organizations` and `manage_endpoints`.

An endpoint can be enrolled again under another client (an endpoint a user moves is described below), while its Action1 agent
stays in the old organization. The patch sync therefore notes, for every endpoint a mapped organization reports, which
Fleeto endpoint reported that Action1 id most recently (inventory `ReceivedAt`, so a record left behind under the old client
never pulls it back). When that endpoint is managed and its client is mapped to another organization, it queues a
`MoveEndpoint` operation (once per Action1 id). The Action1 id comes from an agent, so it proves nothing on its own (0.9.0,
security review), and neither does a record of the old client that went offline: a machine that is switched off looks the same. So **every
move between clients waits for an admin** (decided 2026-12-25) under "Waiting for Action1", with what `Action1Claims` knows: the
record of the old client and when it was last seen, that a user moved the endpoint in Fleeto, or that there is only the word of one
agent. While an endpoint of another client that reports the id is still in use, it cannot be confirmed. "Confirm move"
(`IntegrationService.ConfirmMoveAsync`, admins only, audited as `integration.move_confirmed`) holds for the endpoint that was shown
(`ClaimedByEndpointId`, which only the workers change). The workers judge the move again right before they call Action1 and clear the
confirmation when another endpoint claims the id or it is in use elsewhere; a waiting move is judged again every 6 hours. The gateway
stores an Action1 agent id only in the form of a GUID. The workers check the mapping again and call
`POST /endpoints/managed/{orgId}/{endpointId}/move` with `target_organization_id`, audit it and clear `PatchSyncedAt`, so
the patch state is read again under the new client at once. An endpoint in an organization that is not mapped is not seen
and not moved. When a user moved the endpoint itself to another client (0.9.0), web queues the same operation: already confirmed when
that user is an admin and no other endpoint reports the same Action1 id, and otherwise waiting for an admin.

Restarting is a choice per deployment, off by default: with it on, Action1 shows the signed-in user Fleeto's own message
and restarts after 30 minutes (`timeout` is in minutes; before 0.6.0 Fleeto sent seconds, which made Action1 wait 30 hours). With Action1 the
restart is always Action1's; where Fleeto patches, its agent restarts the endpoint (`PATCHING.md` §5 and §17). Starting a deployment is an
ordinary privileged action (permission Deploy updates, admins and technicians by default, managed endpoints only). It needs no approval by a
second admin, because Action1 installs only what is in its own catalog. It is audited like a job: one entry when the technician starts
it, one when the product accepts it and one when it ends, with the counts per outcome.

**Installing the Action1 agent (0.4.0 step 3).** An endpoint without the Action1 agent has no patch state at all, so
Fleeto can put it there as a job of type `Action1Agent`. It is the one job whose script nobody writes: **fleeto-signer
composes the body itself** from the installer link of the client's organization (`IntegrationMapping.AgentInstallerUrl`,
read from Action1 with `GET /endpoints/agent-installation/{orgId}/WindowsMSI` once a day, once an hour while there is
none (apart from the refresh of the organizations) and at once on a connection test, which needs `manage_endpoints`; 0.9.1: nobody can enter one, because it decides what runs as SYSTEM, and only the workers may write it), and signs that. Web
names the endpoint and binds the job to the body that link gives at that moment (its SHA-256 in `ScriptSha256`, which
`TR_Jobs_Binding` freezes); the signer composes the body again and refuses when the link has changed since, so nothing
runs that the technician did not ask for. A link is only accepted when it is https, on Action1's own domain and an MSI,
with nothing in it that could end the quoted string it lands in (`Action1AgentInstall`).

The answer of Action1 holds only the link, nothing that says of which organization it is, and an agent installed with the link of another
organization is managed by whoever manages that one. So a new or changed link **waits for an admin** (0.9.1): Settings, Integrations shows the
links, the admin compares them with the Action1 console and confirms them with a fresh code
(`IntegrationService.ConfirmInstallerLinksAsync`, audited as `integration.installer_confirmed` with the link). What is stored is a hash of the
client, the organization and the link (`Action1AgentInstall.ConfirmationHash`), so another link or organization asks again, and the same one
does not. Web, the workers and fleeto-signer each refuse an installation without it, by hand and automatic, and instance health shows the
links that wait. Links from before 0.9.1 are not confirmed. The job runs as SYSTEM, installs
silently and never restarts. Windows only; Linux is not covered yet. There is no script in the library, so script
approval does not apply — the same accepted risk as the agent update itself, documented in §5. From 0.6.0 web refuses the
install when the Fleeto agent reports an Action1 agent, and the job itself stops without changes when it finds one (the
key the Fleeto agent reads, or an "Action1 Agent" in the installed programs). The job passes on the exit code of msiexec,
and ends with 10 when the download failed, so a failure can be named (`Action1AgentInstall.ExplainExitCode`).

**Automatic installation (0.6.0, decided 2026-10-13).** A patch policy with `AutoInstallAgent` on asks Fleeto to install the agent by itself.
Every 5 minutes `Action1AgentInstallService` in the workers judges every managed Windows endpoint of a mapped client and
keeps one `Action1AgentInstallState` per endpoint: `Installed` once Action1 reports the endpoint (it has a patch state from Action1, not one of a scan by Fleeto),
which is the only proof; `Installing` while the job runs, while the Fleeto agent has to report the new agent (3 hours after
the job) and while Action1 has to report the endpoint (2 hours after that; Fleeto asks for a sync of the endpoint the
moment the Fleeto agent reports the agent); `Failed` with the reason of the job (exit code, expired, refused, lost) or of
the wait, and the next attempt after 1, 6 and 24 hours; `Stopped` after the fourth failure; `Missing` and `NotReported`
when nothing installs one or an agent runs that Action1 does not report; `Removed` after a removal through Fleeto (a
completed `PatchRequest` or a succeeded removal job), which only an installation by hand undoes. An installation by hand
is followed the same way and starts the count of attempts again. The workers start an installation only for an endpoint
that is online, at most 50 a pass. They write the job with `InitiatedByUserId` all zeros
(`Action1AgentInstall.AutomaticInitiator`) and the policy's name as the initiator name, then its signing request and an
audit entry with the system as actor, in one transaction. Two database rules keep this narrow: `TR_Jobs_Origin` lets the
workers write no other job and nobody else a job without a user, and `TR_SigningRequests_Origin` lets the workers ask
the signature of nothing but such a job. fleeto-signer signs it without the initiator check, and instead checks that the
patch policy of the endpoint now (`EffectivePolicies`) has the switch on and that the agent was not removed through
Fleeto; everything else (tier, platform, link, body) as for a technician's installation. The Patches tab shows the state
with its reason, the patch policy list counts installed, pending and failed endpoints.

**Patching by Fleeto (0.9.0, `PATCHING.md`).** Where Action1 is not used the Fleeto agent patches the endpoint itself, with the
Windows Update Agent (COM), apt or dnf of the endpoint; Fleeto keeps no catalog. `PatchEngineRules` gives every endpoint one engine
(none, Action1 or Fleeto), so one endpoint is never patched by both.

- **Scans**: the signed configuration of a managed endpoint whose engine is Fleeto carries `patch_scan_interval_hours` (6); the agent
  scans at the lowest priority, on that schedule, after every installation and on "Scan now" (`PatchScanRequests`, unsigned, once per
  15 minutes), keeps the report on disk until `PatchScanAck`, and the gateway writes it to `PatchScans` before the ack.
  `PatchScanWriter` (workers) turns the newest scan into `EndpointPatchStates` and `EndpointMissingUpdates`, joins the vulnerability
  findings of a Linux endpoint for CVEs and severity, keeps `FirstSeenAt`, evaluates "Missing updates" and raises the patch state alert
  of stale scans (7 days) or failing ones (2 days). A feature update is stored but not counted. A scan changes nothing on the endpoint.
  A scan is stopped for good after 2 hours; on Windows the search runs in a process of its own (`fleeto-agent patch-search`) in a job
  object, so one that hangs is ended and never blocks the agent. The agent reports `PatchScanStatus` on every change, and
  `PatchScanProgress` turns it into what the Patches tab shows; no state keeps "Scan now" off without a limit (`PATCHING.md` §19).
  An installation on Windows runs in a process of its own too (`fleeto-agent patch-install`), which the agent never ends while it installs;
  a crash of it costs neither the agent nor a result it already reported (`PATCHING.md` §21).
- **Installations**: a job of type `PatchInstall` bound to one endpoint of one deployment of engine `Fleeto` (`TR_Jobs_PatchOrigin`,
  `TR_Jobs_PatchBinding`), whose body fleeto-signer composes from the deployment and, for a round, the policy: identifiers, filters and
  switches, never a command. The agent scans again, selects, runs the package manager in argv form (on Linux in a systemd scope of its
  own, writing to a file, so stopping the agent never stops it), writes a `fleeto-patch:` line per update and for the restart, restarts
  after the notice when allowed (never a Proxmox VE host in a round), and never kills the package manager at the timeout.
  `FleetoDeploymentService` follows the jobs into the targets, steps and restart of the deployment.
- **Rounds**: `PatchRoundService` (workers, every minute) writes for every enabled policy of engine Fleeto the occurrences of its
  schedule (`PatchRounds`, per time zone of its endpoints, daylight saving as maintenance windows) as one deployment of scope
  `PatchPolicy` per client and occurrence, a target per managed endpoint the policy applies to whose engine is Fleeto, due at the
  occurrence plus its share of the random delay; a due target gets its job without a user and its signing request in one
  transaction. fleeto-signer signs it only while the policy is enabled, of engine Fleeto and the endpoint's effective patch policy, and
  the round is an occurrence of its schedule within its retry window; filters and the wait after release become a list of allowed
  update ids from the last scan, with a wait on Linux together with the version that was judged (`PATCHING.md` §6). `PatchRoundService` also keeps `ScheduledSince` of the patch states, so "Scheduled patching" counts
  the rounds by Fleeto as those of Action1.
- **Switches through the signed configuration**: `microsoft_update` (Windows: register Microsoft Update unless a WSUS serves the
  endpoint), `patch_include_drivers` (Windows: the scans also search drivers), `turn_off_distribution_updates` (Linux: unattended-upgrades
  or dnf-automatic off, reported in `Inventory.distribution_updates`) and `turn_off_windows_update` for an endpoint Fleeto patches. The
  agent only undoes its own change, recorded in a marker, and undoes it at uninstall.

**Automatic Windows Update off (0.7.0).** Action1 can switch automatic Windows Update off ("Deactivate updates in Windows
settings"), but only in its console: its API has no such option, on automations or in its enterprise-wide advanced settings
(checked 2026-10-19). A patch policy with `TurnOffWindowsUpdate` on therefore has the Fleeto agent do it. `AgentConfigBuilder`
sets `AgentConfig.turn_off_windows_update` only for a managed Windows endpoint whose effective patch policy is enabled and asks
for it and whose `Action1AgentInstallState` is `Installed`, so Action1 really patches it (`WindowsUpdateRules.Applies`);
fleeto-signer refuses to sign an agent-only configuration that carries it. The agent (`internal/winupdate`) checks again that
the Action1 agent is installed, then sets `NoAutoUpdate` = 1 under `HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU`
only when that value is missing, writing first a marker `WindowsUpdateTurnedOff` under `HKLM\SOFTWARE\Fleeto`. A value it did
not set, from a domain or local group policy above all, wins: the agent never changes it and reports `policy`; when its own value
was changed it forgets the marker. When the configuration no longer asks for it, or the Action1 agent is gone, it deletes its own
value (only while it is still 1) and the marker; `fleeto-agent uninstall` does the same after the services stopped. It applies
the switch with every inventory and right after a configuration that changes it, and reports the state in
`Inventory.windows_update` (`InventorySnapshots.WindowsUpdate`), which the Patches tab shows. The configuration is signed again
when a patch policy turns the switch on or off for its endpoints or changes their class (`ConfigChangeScope.Instance`, rare, the
signer skips unchanged configurations), when the patch policy link of a client, site or endpoint changes, and when an endpoint
starts or stops being `Installed` (`Action1AgentInstallService`, also when its client is no longer mapped). The value is a
group policy setting, so a Home edition, which does not apply group policy, may not honour it.

**An endpoint that leaves patch management (0.6.0, decided 2026-10-13).** Deleting an endpoint and switching it to agent-only offer to remove
its Action1 agent too, checked by default, when Action1 reports the endpoint or the Fleeto agent reports an Action1 agent
and the client has an organization. Web writes an `IntegrationOperation` of kind `RemoveEndpoint` with the organization
and the Action1 id: for a deletion inside the transaction that deletes the endpoint (`EndpointRevocationService`), so the
request outlives it; for agent-only after the switch, only for endpoints that really left managed. It is not tied to
following the clients: `PatchRequestService` carries it out (`DELETE /endpoints/managed`, which uninstalls the agent),
`IntegrationFollowService` leaves it alone. On success an endpoint that still exists loses its patch state and gets
`Action1AgentStatus.Removed`, only for the organization the endpoint was removed from and the endpoints of the client mapped to
it: an answer that the id is gone in one organization says nothing about an endpoint of another client (0.9.0). A failure waits in Settings, Integrations under "Waiting for Action1" with its reason (after
6 hours again when Action1 refused, sooner when it did not answer) until it succeeds or an admin dismisses it. The removal is judged again right before every attempt (after 0.9.1): it
is not carried out while another endpoint has the same Action1 agent, as above, or when the endpoint is managed again while the instance
patches with Action1. It then stays in that list as "Not carried out" with the reason, is audited, and is not tried again by itself.

The alert kind `patch_state` covers what makes the state untrustworthy, not the updates themselves: Action1 no longer
patches the endpoint (`subscription_status` inactive, which happens above the licensed number of its subscription: Action1 gives 200 endpoints
free per enterprise and stops patching the ones above its quota; Fleeto polls the usage, so an unpatched endpoint never looks compliant), or it
has not seen the endpoint for more than a week, or how the endpoint is doing is unknown for more than a week (after 0.9.1, target `unknown`), or the endpoint reports the Action1 agent of another one while both are online. Missing updates are state the UI shows, not an alert, because a patch
window that has not run yet is normal. An open alert resolves only when everything is known and good. The alert follows the ordinary rules: maintenance opens none, an agent-only
endpoint has none, and a license without the managed tier resolves the ones that are open.

| Integration | Data in | Actions out |
|---|---|---|
| Action1 | Patch compliance, missing updates, deployment status per endpoint, scheduled runs and next run of patch policy automations | Start deployment, keep patch policy automations, install or remove the Action1 agent (signed job or removal of the endpoint) |

| Sophos Central | Endpoint health, detections | None in v1 |
| Veeam | Backup job status | None in v1 |
| Proxmox VE | Host and VM inventory and health | None in v1 |
| VMware vCenter | Host and VM inventory and health | None in v1 |

## 10. UI structure

Where everything is in the web UI. What a user sees of it follows the permissions of its roles and the access of its groups. A feature
that is not built has no button, tab or menu item (`CLAUDE.md`, Conventions).

- **Dashboard**: tiles from the catalog of `DASHBOARDS.md` §3. The built-in default dashboard (`DefaultDashboard`) shows endpoints online and
  offline, open alerts by severity, agents out of date, patch compliance, vulnerabilities on Linux endpoints (0.8.0), license usage (used and
  available licenses), instance health, security, backups, endpoints that wait for approval, the open alert list, the security advisories,
  recent activity and recent jobs. A tile for the health of integrations comes with the integrations after Action1 (`ROADMAP.md`).
- **Clients**: one workspace. Left, a clients panel with search: All clients, and every client expandable to its sites. It shows per client
  and site whether all or some endpoints are in maintenance, and filters on tags. Right, the endpoints of the selection (all clients, a
  client or a site) with tabs **Servers**, **Workstations** and **Mixed** (all endpoints together), search and filters. The columns follow
  the column layout of the user's roles (§5, *Column layouts of the endpoint list*). Selecting an endpoint shows its detail below the list
  (resizable split); the same detail opens as a full page with its own URL. The tier switch lives in the right-click menu of the list.
- **Endpoint detail**: tabs that grow with the features that exist: Summary, Checks, Software, Notes, Jobs, Tasks (0.6.0), Patches,
  Vulnerabilities (0.8.0, Linux only), Storage (0.6.0) and History.
- **Status pages** (0.9.0): the list of pages, and per page its components, layout editor, incidents, planned
  maintenance, preview and publishing.
- **Navigation**: a persistent sidebar that collapses to icons; the choice is remembered per browser. It lists Dashboard, Clients, Alerts,
  Vulnerabilities (0.8.0) and Status pages (0.9.0); its footer holds the settings, profile and create buttons.
- **Settings**: opened from the settings button in the sidebar footer. One workspace like Clients: left, a settings panel; right, the
  selected page. The group **Templates** (client templates, monitoring templates, policies, patch policies, scripts, tasks) is for every user
  with the permission to view them; the administration pages are users, roles, groups, dashboards (0.8.0), column layouts (0.8.0), sign-in,
  tags, licensing, email, notification channels, integrations, API keys, agent updates, agent uninstalls, backups, audit log, instance,
  instance health, performance (0.7.0), security (0.7.0), vulnerabilities (0.8.0) and status host (0.9.0), each behind its own permission. The list is in code:
  `SettingsPages`.
