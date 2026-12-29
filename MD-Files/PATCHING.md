# Fleeto — Patch management by Fleeto (0.9.0)

> The design and build plan of patch management by the Fleeto agent itself: on Linux (Ubuntu, Debian, AlmaLinux and
> Proxmox VE) and on Windows, servers and workstations, for endpoints where Action1 is not used (`ROADMAP.md`, 0.9.0). Like
> `VULNERABILITIES.md` and `DASHBOARDS.md`, this file states what is decided, where the code goes and in which order it is
> built; once a step is built, what it delivers moves into `ARCHITECTURE.md` and this file keeps what is still open.
>
> Written 2026-11-04 as a proposal, from the code and the documentation as they are at `v0.8.0-alpha.16`, and **decided with the
> developer on 2026-11-04**: every recommendation of §14, with four changes from the review (§14, decisions 2, 7, 8 and 11). The rules
> are in `CLAUDE.md` (Patch management). Every step of the build plan (§13) is built (2026-11-05) and released in 0.9.0 (2026-12-22); what
> was not checked on real endpoints is in §15. One choice of patch management for the whole instance was added
> on 2026-11-27 (§16); postponing the restart after updates was decided on 2026-11-30 (§17) and is built in `v0.9.0-alpha.13`, before the release.

## 1. What it is, and what it is not

Fleeto today shows patch state and starts deployments, and Action1 does the work (`CLAUDE.md`, Patch management). From 0.9.0 the
Fleeto agent can do that work itself, for the endpoints the customer does not put under Action1. Patching through Action1 started with
Windows (0.4.0); Linux was planned as 0.4.1, moved to "Not yet scheduled" on 2026-09-23 and to 0.8.0 on 2026-10-26, and came with the Fleeto
agent in 0.9.0 (decided 2026-11-04). Until then a Linux endpoint without an Action1 agent showed no patch data at all and was left out of the
compliance counts.


- **Scanning**: the agent reads which updates are missing, with the tools of the operating system (the Windows Update Agent on
  Windows, apt on Ubuntu, Debian and Proxmox VE, dnf on AlmaLinux), and reports them. The Patches tab, the dashboard tile, the
  "Missing updates" check and the public API show them in the shape they already have for Action1.
- **Installing**: a technician deploys updates from the Patches tab or the endpoint list, or a patch policy installs them on its
  schedule in rounds, as a signed job the agent carries out and reports on, with a restart when the policy or the technician allows it.
- **Next to Action1, never on top of it** (§2): one endpoint is patched by Action1 or by Fleeto, decided by its patch policy.

Fleeto keeps **no package catalog and no update files**: the Windows Update Agent, apt and dnf of the endpoint decide what exists,
exactly as they do for an administrator at the keyboard. Fleeto adds the schedule, the selection, the restart rule, the record and
the overview. That is the honest scope of an RMM, and it is why this stays small enough to secure (§11).

It is not:

- **Third-party applications on Windows** (Chrome, Adobe, 7-Zip): Action1 covers those today ("Applications" source); Fleeto's own
  engine covers what Microsoft offers through the Windows Update Agent, which includes Office and SQL Server through Microsoft Update
  (§4). winget from a service account is unreliable (it runs per user) and is not planned for 0.9.0; noted under "Not yet
  scheduled" (§14, decision 6).
- **A WSUS**: an endpoint that a group policy points at a WSUS server keeps using it; Fleeto installs what that server approves (§4).
- **The guests of a Proxmox VE host**: a VM or container is an endpoint of its own when it runs the agent (as `VULNERABILITIES.md`
  §1). Hosts and VMs discovered through an integration, without an agent, get nothing.
- **Synology DSM**: DSM updates itself; the agent never touches its packages (`SupportedProducts`).
- **Feature updates of Windows** (24H2 to 25H2) and **drivers**: left out by default, a patch policy can include drivers; a feature
  update is installed on a workstation only, by hand (§18.4) or by a patch policy that allows its version (§18.6).
- **Rollback**: Fleeto shows what was installed; uninstalling an update is a job or a remote terminal, as it is for an administrator.
- **Snapshots before patching**: not in 0.9.0; a task before the round can do it where the customer wants it.

## 2. Next to Action1

*Decided 2026-11-04* (§14, decisions 1 to 3):

- **The engine is a property of the patch policy.** `PatchPolicy.Engine` is `Action1` (every existing policy) or `Fleeto`. The
  effective patch policy of an endpoint, the most specific link for its class (`EffectivePolicyRules`, unchanged), decides who
  patches it, so one endpoint can never be in a round of both: it has at most one patch policy, and that policy has one engine.
  No new switch on clients, sites or endpoints, and the links on three levels, the class slots and the client templates stay as
  they are.
- **One rule says which engine an endpoint has** (`PatchEngineRules.EngineFor`, built in step 0, in C#, SQL and EF Core kept equal
  by `PatchEngineRuleTests` like `EffectivePolicyRules`): *none* for an endpoint without a Fleeto agent or one that is (or behaves as)
  agent-only; *Action1* when the agent reports an Action1 agent on the endpoint or Action1 reports the endpoint (a patch state with an
  Action1 id); otherwise *Fleeto* on Windows, Windows Server, Ubuntu, Debian, AlmaLinux and Proxmox VE (`EndOfLife.ProductOf`); *none*
  on Synology DSM (it updates itself) and on anything else, each with its reason (`PatchEngineReason`). Whether the agent is new enough
  to scan and install is a separate check (`PatchRules.Problem`, step 1), so the rule holds in plain SQL. The engine of the policy only
  decides what Fleeto *does*; what Fleeto *knows* follows the endpoint:
  - **Scanning follows the endpoint, not the policy**: every managed endpoint with engine *Fleeto* is scanned, also without a patch
    policy, so the Patches tab, the compliance tile and "Missing updates" work on a Linux server that nobody schedules yet, as they
    do on a Windows endpoint Action1 reports without a policy. Without a patch policy nothing is installed by itself, as today.
  - **A Fleeto policy on an endpoint with an Action1 agent installs nothing.** The tab says "Patched by Action1; this patch policy
    is for patching by Fleeto" and offers the existing "Remove the Action1 agent"; the moment the Fleeto agent no longer reports
    the Action1 agent, the policy takes effect. Fleeto never patches an endpoint twice, and it never removes an Action1 agent by
    itself, except when an admin chooses Fleeto for the whole instance and confirms the removal (§16). An Action1 policy on a Linux endpoint keeps doing what it does today: nothing, shown plainly.
  - **"Turn automatic Windows Update off"** keeps its meaning for both engines: only the rounds of the policy install updates. For
    an Action1 policy `WindowsUpdateRules.Applies` stays as it is (the Action1 agent must be installed); for a Fleeto policy it
    applies when the engine of the endpoint is *Fleeto*. The agent code (`internal/winupdate`) does not change.
- **Compliance counts both engines.** `covered` on the dashboard tile and in the summary counts endpoints with patch state from
  either engine; `notPatched` becomes the managed endpoints of a supported platform without an engine, each with its reason on the
  tab. A Linux endpoint is no longer left out of the counts: once its agent scans, saying it is covered is true.
- **The rule in `CLAUDE.md`** ("Fleeto does not maintain its own package catalog or patch engine") becomes: Fleeto keeps no catalog
  of its own; it patches with the package manager or the Windows Update Agent of the endpoint where Action1 is not used, and
  delegates to Action1 where it is. `SupportedProducts` gets a patching line per operating system (§9); the test that every
  operating system has one keeps it honest.

## 3. Principles that shape it

From `CLAUDE.md` (security, robustness, performance, in that order), applied to patching:

- **Nothing a user types reaches an endpoint as a command.** A scan has no input. An installation is a signed job of a new type whose
  body fleeto-signer composes itself from the deployment and the policy, like the Action1 agent installation and the restart step:
  identifiers, filters and switches, never a script. The agent passes package names and update identities to apt, dnf or the
  Windows Update Agent as arguments after validating their form (§11), never through a shell string.
- **Only the workers write a job without a user**, and only for a round of an enabled Fleeto patch policy that applies to the
  endpoint, enforced by the origin triggers and checked again by the signer before it signs (§8), exactly as for automatic Action1
  agent installations and task runs.
- **Managed endpoints only, at every layer**: web, the signer, the gateway and the agent each refuse. The scan interval is part of
  the signed configuration and is never set on an agent-only configuration (the signer refuses one that carries it), like the
  storage scan interval; the agent ignores a scan request on an agent-only configuration.
- **Never lie about state.** Everything the tab shows comes from a scan the agent did, with its time; a scan that failed shows its
  cause (a held apt lock, an unreachable repository, a Proxmox enterprise repository without subscription, an interrupted dpkg) rather
  than an empty list that looks clean. Patch state older than the alert threshold is a `patch_state` alert, as it is for Action1.
- **Degrade gracefully.** A scan waits for the package lock and gives up with its reason. An installation the agent asked a restart
  for survives the restart (§5); an installation the agent did not finish for another reason is reported as such, never run again
  by itself, and the next scan tells the truth about what was installed. The package manager is never killed mid-transaction.
- **Nothing new leaves the VPS**: web and the workers fetch nothing for this feature. The endpoint talks to its own repositories or
  Windows Update, as it does today for an administrator.
- **No database write per request**: scan reports are stored once per scan, missing updates are replaced per endpoint with COPY as
  the vulnerability findings are, and every loop is a `WorkerLoop`.

## 4. Agent: scanning

A scan reads what is missing and reports it. It is scheduled by the signed configuration, runs after every installation, and runs on
request. It never installs anything.

Protocol, additive in `agent.proto` so an older agent keeps working and the tab says "Update the agent to see missing updates":

| Message | Meaning |
|---|---|
| `AgentConfig.patch_scan_interval_hours` | Hours between two scheduled scans; 0 is none. Set by `AgentConfigBuilder` only for a managed endpoint with engine *Fleeto* (§2). Never on `TIER_AGENT_ONLY`. |
| `AgentConfig.turn_off_distribution_updates` | Linux: turn unattended-upgrades or dnf-automatic off while the policy asks for it (§5, §14 decision 9). |
| `AgentConfig.microsoft_update` | Windows: register the Microsoft Update service while a Fleeto patch policy asks for it (§4, §14 decision 15). Applied with the configuration, never by a scan. |
| `PatchScanRequest { request_id }` | "Scan now", unsigned like `StorageScanRequest`: it can only start the scan the agent already does. Honoured on a managed configuration only, at most once per 15 minutes, one scan at a time. |
| `PatchScanStatus { state, reason, request_id, elapsed_ms }` | Where the scans stand, for the Patches tab (§19): running, refused with the reason, or idle. Sent when it changes and after every connect. |
| `PatchScanReport` | One scan: `scan_id` (the idempotency key), `started_at`, `duration_ms`, `engine` (`windows_update`, `apt`, `dnf`), `problem` (empty when the scan read everything), `restart_required`, `source` (§4, Windows: `windows_update`, `microsoft_update`, `wsus` with the server name), `updates[]` (at most 2,000) and `request_id`. Kept on the agent's disk until `PatchScanAck` arrives after the durable write. |
| `PatchUpdate` | One missing update: `id` (Windows: `UpdateID:RevisionNumber`; Linux: `name:architecture`), `title`, `version` (Linux: the candidate version; Windows: empty), `installed_version` (Linux), `kb_numbers[]`, `classification` (Windows: the category name; Linux: `security` or `other`), `severity` (Windows: `MsrcSeverity`; Linux: empty, the server knows it, below), `released_at` (Windows: `LastDeploymentChangeTime`), `cves[]` (Windows: `CveIDs`), `advisories[]` (Linux: the USN, DSA or ALSA when the tool names one), `origin` (Linux: the archive, such as `jammy-security`, `stable-security`, `baseos`), `size_bytes`, `downloaded`, `restart_required`, `held` (apt hold, dnf versionlock), `mandatory` (Windows `IsMandatory`), `is_driver`, `is_feature_update`. |
| `PatchScanAck { scan_id }` | Sent after the report is committed; the agent then deletes it. |
| `Inventory.time_zone` | The time zone of the endpoint, for rounds in the endpoint's own time (§7): the IANA name on Linux (`/etc/timezone`, else the target of `/etc/localtime`), the Windows name on Windows (`GetDynamicTimeZoneInformation`), converted on the server with `TimeZoneInfo.TryConvertWindowsIdToIanaId`. |

Per platform (`agent/internal/patch`, one file per engine behind one interface, so the job and the scan share the code):

- **Windows**: the Windows Update Agent through COM. `go-ole` is already in the module graph (`yusufpapurcu/wmi` depends on it), so no
  new third-party package: `Microsoft.Update.Session`, `CreateUpdateSearcher`, `Search("IsInstalled=0 and IsHidden=0 and Type='Software'")`,
  and `Type='Driver'` only when the policy includes drivers. The search runs on a goroutine locked to its thread with
  `CoInitializeEx(COINIT_MULTITHREADED)`, for a scan in a process of its own that the agent can end (§19), as SYSTEM in session 0, which the agent already is (the API refuses installations from a
  remote session, not from a local service). **Source**: by default `ServerSelection = ssDefault`, which follows what the endpoint
  has: a WSUS from a group policy, else Windows Update. With the switch "Also Microsoft Update" on a Fleeto patch policy (default on,
  §14 decision 15) the signed configuration carries `AgentConfig.microsoft_update`, and the agent registers the Microsoft Update
  service when it applies that configuration (`IUpdateServiceManager2.AddService2` with the service id
  `7971f918-a847-4430-9279-4a52d1efe18d` and flags 7), which brings Office, SQL Server and .NET updates that plain Windows Update does
  not offer; never when a WSUS is configured. **A scan changes nothing on the endpoint** (decided 2026-11-04, §14 decision 2): it
  searches the services the endpoint already has, so an endpoint scanned without a patch policy is never registered with Microsoft
  Update. On Linux the scan refreshes the package lists (`apt-get update`, the metadata cache of dnf), as unattended-upgrades and
  dnf-automatic do every day; it installs and configures nothing. Per update the fields of the table above, `RebootRequired` from
  `Microsoft.Update.SystemInfo`, and the pending-restart reasons the agent already reads for the "Pending restart" check. Windows
  10, 11, Server 2016 or newer; Server Core included.
- **Ubuntu, Debian, Proxmox VE** (dpkg): `apt-get -q update` first, with `-o DPkg::Lock::Timeout=300` so a running unattended-upgrades
  or apt-daily is waited for rather than failed on, then `apt-get -s -q -o Debug::NoLocking=1 dist-upgrade` and the `Inst`, `Conf` and
  `Remv` lines: package, installed version, candidate version, origin and archive
  (`Inst libssl3 [3.0.2-0ubuntu1.10] (3.0.2-0ubuntu1.12 Ubuntu:22.04/jammy-security [amd64])`). **`dist-upgrade`, never `upgrade`**:
  Proxmox VE requires it (a plain upgrade can leave a host half updated), and on Ubuntu and Debian it is what unattended-upgrades
  computes as well; a package the simulation would remove is reported as such and shown on the tab. `security` when the archive
  ends in `-security` or the origin is `Debian-Security`, `UbuntuESM` or `UbuntuESMApps`; `held` from `apt-mark showhold`. The
  existing `PackageInfo` fields (restart required, Pro services, the apt lists) are read again with the scan. An `apt-get update`
  that fails on one repository (the Proxmox enterprise repository without a subscription answers 401) is a scan with a `problem`
  naming that repository; the other lists are still used. An interrupted dpkg (`dpkg --configure -a` needed) is a `problem` too.
- **AlmaLinux** (rpm): `dnf -q check-update` (exit code 100 means updates; 0 none; 1 a problem, reported) for the packages with
  their candidate version and repository, `dnf -q updateinfo list` for the advisory, type and severity per package, and the CVEs
  per advisory from the server (below); `held` from the versionlock plugin where it is installed; restart required from
  `needs-restarting -r` as today. AlmaLinux 8, 9 and 10 all ship dnf 4 (AlmaLinux 10 checked 2026-11-05, not dnf 5 as assumed); the exact output formats are captured when
  building, like the inventory captures in `agent/internal/inventory/testdata`.
- **What the server adds on Linux** (`PatchScanWriter`, §7): the severity and the CVEs of a package update come from the vulnerability
  findings the instance already keeps (`VULNERABILITIES.md` §7): every open finding of the endpoint whose fixed version is at or below
  the candidate version is fixed by the update, so the update carries those CVEs, the highest of their severities, and the advisory of
  the finding; its release date is the published date of that advisory where the feed record carries one
  (`VulnerabilityFeedRecord.PublishedAt`, checked 2026-11-04), otherwise the date Fleeto first saw the update missing (§6). An update that fixes no
  finding is `other` with severity `Unspecified`, as an Action1 update without a severity. Nothing leaves the instance for it.
- **Cost and pacing**: one scan at a time, at the lowest CPU and I/O priority like the storage scan; a scan runs at most 2 hours
  (`apt-get update` on a slow mirror included) and is then stopped with a `problem` (§19). Default interval 6 hours (Action1 syncs
  every 4), always after an installation, and on "Scan now". A report is sent after every scan, also when nothing changed (it is
  small); the server replaces the state per endpoint.

## 5. Agent: installing

An installation is a job of the new type `JOB_TYPE_PATCH_INSTALL` with `JobPayload.patch_install`, carried, verified, deduplicated,
reported and audited like every job (`ARCHITECTURE.md` §4, Job). The body:

```
PatchInstallJob {
  scope: ALL_MISSING | SPECIFIED
  updates[]: { id, title, version }        // SPECIFIED: exactly these, nothing else
  filter {                                  // ALL_MISSING: what the policy or the deployment selects
    classifications[], severities[], excluded_titles[], security_only,
    include_drivers, released_before (deferral, §6), microsoft_update
  }
  restart: NEVER | IF_REQUIRED             // with notice_seconds and message
  timeout_seconds                           // for the whole job; the package manager is never killed (below)
}
```

The agent:

- **Verifies** the job as every job (signature, instance, endpoint, validity, managed configuration) and refuses it with the reason
  when its applied configuration does not scan (`patch_scan_interval_hours` 0): patch management by Fleeto is not on for the
  endpoint, so no installation runs on it, whoever signed it. An agent older than `PatchRules.MinimumAgentVersion` refuses the type,
  which the server knows and says before it writes the job (`PatchRules.Problem`, like `RestartRules.Problem`).
- **Selects** fresh: it scans again first, then takes the named updates (SPECIFIED; a named update that is no longer missing is
  reported as already installed, never an error) or applies the filter to what is missing (ALL_MISSING). The selection rules are pure
  functions (`patch/select.go`), tested on captured scans. What it selected is the first lines of the output.
- **Windows**: accepts the EULA of each selected update (`AcceptEula`; an installation without it fails), downloads with
  `IUpdateDownloader` (progress as output lines), waits while `IUpdateInstaller.IsBusy`, refuses with "Restart the endpoint first"
  when `RebootRequiredBeforeInstallation` is set, installs with `IUpdateInstaller.Install`, and reports per update the
  `ResultCode` and `HResult` of its `IUpdateInstallationResult`, with `RebootRequired` of the whole result. One line per update,
  `Installed KB5031354 Cumulative Update ... — Succeeded`, in the shape the deployment history shows (§6).
- **Windows, files that are missing** (2026-12-18): after the download the agent reads `IsDownloaded` of every update. One without files is
  left out of the installation and reported as failed: in the collection it fails with `0x80246007` and Windows then does not start the
  updates after it. Not when the download failed with `0x8024001E` or `0x8007045B`, so a shutdown is still recognised (§20). The causes
  of the common codes are in words, with the next step, in the output and in the error of the job (`install_reason.go`), which the
  Patches tab shows after the number of failed updates; an unknown code gets no guess.
- **Windows, restart first** (2026-12-18): an update that Windows cancelled (`0x8024000B`, `0x80242008`) while the endpoint waits for a
  restart is reported with "Restart the endpoint first". SQL Server setup refuses to start in that state, and `RebootRequiredBeforeInstallation`
  does not tell so beforehand.
- **Windows, in a process of its own** (2026-12-18): see §21.
- **Ubuntu, Debian, Proxmox VE**: `DEBIAN_FRONTEND=noninteractive apt-get -y -q -o Dpkg::Options::=--force-confdef
  -o Dpkg::Options::=--force-confold -o DPkg::Lock::Timeout=600`, then `install --only-upgrade name=version ...` for the exact
  selection (SPECIFIED, and ALL_MISSING with a filter), or `dist-upgrade` for ALL_MISSING without a filter (what Proxmox VE asks of
  its administrators; it also installs the new dependencies a kernel or pve-manager needs). Held packages are left alone and listed.
  No `autoremove` unless the policy asks (§6). The output of apt is the output of the job, so a technician reads what dpkg said.
- **AlmaLinux**: `dnf -y -q upgrade name-version ...` for the exact selection (SPECIFIED, and ALL_MISSING with a filter that left
  something out or a list of the signer, `restrict_to_ids`), `dnf -y -q upgrade` or `upgrade --security` for ALL_MISSING otherwise;
  excluded names as `--exclude=`; versionlock respected by dnf itself. A dependency of a selected update can still bring in another package.
- **Restart**: when the result says a restart is required and the job says `IF_REQUIRED`, the agent restarts the endpoint the way the
  restart step of a task does (`internal/jobs/restart.go`): it records the boot time and the deadline next to the job, shows the
  notice to a signed-in user (the message of the policy, or `PatchRules.RebootMessage`), runs the fixed restart command after the
  notice, and completes the job after it started again with a newer boot time, then scans. With `NEVER`, the job ends with "Restart
  required" as its last line and `restart_required` in its result; the tab shows it, and the "Pending restart" check does what it
  does today. Fleeto restarts no endpoint outside a patch policy that allows it or a deployment a technician started with the restart on.
- **The notice on a workstation is never skipped** (decided 2026-11-04, §14 decision 7): on a workstation with a signed-in user the
  agent always shows the notice for the time of the policy (`RebootTimeoutMinutes`) before it restarts, also when the policy switches
  the message off (`RebootMessage` off only silences servers and workstations nobody is signed in to). There is no consent prompt: the
  owner of the patch policy decides, as with a deployment through Action1, and `CLAUDE.md` records it. The user can postpone
  the restart within a limit of the policy (§17, decided 2026-11-30).
- **A Proxmox VE host is never restarted by a round** (decided 2026-11-04, §14 decision 11): the agent refuses it by itself for a round (`PatchInstallJob.round`), and a round sends `NEVER` to a Proxmox VE host
  whatever the policy says, because two nodes of one cluster restarting in the same round lose the quorum of the cluster. The host
  installs and its tab says "Restart required"; a technician restarts it, or starts a deployment by hand with the restart on, which is
  a choice for that one host.
- **Recovery after a start**: `recover` in `internal/jobs/manager.go` treats a patch job like a restart job: a boot time newer than the
  recorded one completes it (the installation survived the restart it asked for; on Windows the "Working on updates" phase is part of
  that restart), the deadline not yet passed keeps waiting, otherwise it times out. A patch job without a restart record that was
  running when the agent stopped is `interrupted` and `lost` as every job (`CLAUDE.md`, Robustness): running it again could be worse
  than not knowing; the scan after the start shows what was installed. When the endpoint itself went down, the agent says so, and a
  round gets one more attempt with a new job (§20).
- **Timeout**: the job's timeout comes from the policy or the deployment (default 4 hours, at most 24 as for scripts). At the timeout
  the agent reports `timed_out` with "The package manager was still working; the next scan shows what was installed", and lets apt, dnf
  or the Windows Update Agent finish: killing dpkg or msiexec mid-transaction leaves an endpoint that no longer updates at all (§14,
  decision 8). One patch job runs at a time per endpoint, in one of the four job slots. **The slot is freed at the timeout** (decided
  2026-11-04): the agent keeps watching the process it started, refuses a new patch job with "An earlier installation is still
  running" while that process lives, and scans as soon as it ends, so a package manager that hangs costs one slot for the length of the
  timeout and never for good.
- **Distribution updates off** (Linux): with `turn_off_distribution_updates` the agent does what `internal/winupdate` does
  on Windows: on dpkg it writes `/etc/apt/apt.conf.d/99fleeto` with `APT::Periodic::Unattended-Upgrade "0";` and a marker, and removes
  the file when the configuration no longer asks for it or at uninstall; on rpm it stops and disables `dnf-automatic.timer` and
  `dnf-automatic-install.timer` where they were enabled, records which in the marker, and enables them again the same way. A file or
  timer the agent did not write is never touched; the state is reported with the inventory like `windows_update` (§14, decision 9).

## 6. Data model

Additive and expand-only (`ARCHITECTURE.md` §7): 0.8.0 must still run on the schema. Names follow the existing patch tables, every
client-owned row with its own `ClientId` and composite foreign keys.

- **`PatchPolicies`**: `Engine` (`Action1`, `Fleeto`; default `Action1`, so every existing policy keeps its meaning). What the
  existing columns mean for engine `Fleeto`:

  | Column | Fleeto engine |
  |---|---|
  | Schedule (`ScheduleKind`, `WeekDays`, `MonthDay`, `MonthWeek`, `MonthWeekday`, `StartMinute`, `EndpointLocalTime`) | The rounds (§7), computed by Fleeto with the daylight saving rules of maintenance windows; endpoint time from `Inventory.time_zone`, UTC when the agent does not report one, which the tab says |
  | `Scope`, `UpdateTypes`, `Severities`, `ExcludedNames` | The filter of the installation job. `UpdateTypes` are mapped to the categories of the Windows Update Agent (`PatchPolicyRules.WindowsCategories`); `Severities` to `MsrcSeverity` on Windows and to the severity of the fixed findings on Linux; `ExcludedNames` match the title (Windows) or the package name (Linux) |
  | `UpdateSources`, `ExcludedVendors`, `RequireApproval`, `AutoInstallAgent` | Not offered for engine `Fleeto` (no third-party source, no vendors, no approval console, no Action1 agent); the dialog hides them, the validation refuses them (no placeholder UI) |
  | `InstallDelayDays` | Deferral: an update is installed only `InstallDelayDays` after its release date or, without one, after Fleeto first saw it missing (`EndpointMissingUpdates.FirstSeenAt`) on Windows. On Linux every version of a package waits by itself (`VersionSince`): from the published date of the advisory that names exactly this version, otherwise from when Fleeto first saw the version; at most twice the days after the package was first seen missing, so a package that is renewed all the time is still updated (`PatchRounds.WaitsUntil`). Pilot policies with 0 days and production policies with 7 are the rings |
  | `AutoReboot`, `RebootMessage`, `RebootMessageText`, `RebootTimeoutMinutes` | The restart of §5; the timeout is the notice |
  | `RetryHours` | The validity of the round's jobs (`ValidUntil`, at most 7 days, which is already the maximum): an endpoint that is off at the start gets its job when it connects within the window |
  | `TurnOffWindowsUpdate` | As today, for engine *Fleeto* of the endpoint (§2) |

  New columns for engine `Fleeto`, each with a check constraint and ignored by engine `Action1`: `FeatureUpdateMaxVersion` and
  `FeatureUpdateDelayDays` (§18.6), `LinuxSecurityOnly` (default off:
  `security_only`), `IncludeDrivers` (default off), `MicrosoftUpdate` (default on, §4), `TurnOffDistributionUpdates` (default off),
  `AutoRemove` (default off), `InstallTimeoutMinutes` (30 to 1,440, default 240), `RandomDelayMinutes` (0 to 720, default 30, like a
  task: the share of an endpoint spreads the start of a round). `PatchPolicyRules.Validate` validates per engine.
- **`EndpointPatchStates`**: `Engine` (`Action1`, `Fleeto`), `ScannedAt?`, `ScanProblem?` (1,000 characters), `ScanSource?`,
  `ScanRequestedAt?`, `AgentVersion`. For engine `Fleeto` the `External*` columns stay empty (they are strings), `ProductLastSeenAt`
  is the last scan, `RebootRequired` is what the scan said. `ScheduledPolicyId` and `ScheduledSince` keep their meaning for the
  "Scheduled patching" check; `AutomationId` stays null. The row exists from the first scan and is removed when the engine changes
  to *none* or Action1 takes over, as it is removed today when Action1 stops reporting. A row of Action1 also goes when nobody reads its
  organization for the client any more (after 0.9.1, `ARCHITECTURE.md` §9); an endpoint where the Action1 agent still runs keeps engine Action1.
- **`EndpointMissingUpdates`**: `FirstSeenAt` (also set for Action1 updates from now on, harmless), `Advisory?`, `Classification`
  (`Security`, `Other`, or the Windows category), `Origin?`, `SizeBytes?`, `Downloaded`, `Held`, `IsDriver`, `IsFeatureUpdate`. The
  id of a Fleeto update is its `PatchUpdate.id`; `ApprovalStatus` stays empty. Replaced per endpoint per scan with COPY; rows that
  stay keep their `FirstSeenAt` and `Id` (matched on the update id), so a chosen update survives a scan. `VersionSince` (Linux) starts again
  when the version changes and counts for the deferral.
- **`PatchScans`**: one row per report (`Id` = `scan_id`, `ClientId`, `EndpointId`, `StartedAt`, `ReceivedAt`, `DurationMs`,
  `Engine`, `Source`, `Problem?`, `RestartRequired`, `UpdateCount`, `RequestId?`, `UpdatesJson` capped at 2,000, `ProcessedAt?`).
  The gateway writes it idempotently and acks (`PatchScanAck`), then raises a new notification `fleeto_patch_scans`; the workers turn
  it into patch state (§7) and sweep for unprocessed rows, so a lost notification delays the state and never loses it. The newest row
  per endpoint stays; older ones go after 7 days.
- **`PatchDeployments`**: `Engine`. For engine `Fleeto` the `External*` columns stay empty and the states are owned by the workers
  from the jobs (§7); `Scope` keeps its three values. **`PatchDeploymentTargets`**: `JobId?` (the installation job), `Restart`
  (`NotRequired`, `Required`, `Restarted`, `Refused`). **`PatchDeploymentSteps`** are written from the lines of the job (§7), so
  the history on the tab works unchanged. **`PatchDeploymentUpdates`** name the chosen updates for `Specified`, as today.
- **`Jobs`**: `Type` gains `PatchInstall`; `PatchDeploymentId?` and `PatchDeploymentTargetId?` bind the job to its deployment (a
  job of a deployment runs at most once per target: unique index, with one second attempt for a round, §20), frozen by
  `TR_Jobs_PatchBinding`. `ScriptName` is "Install updates",
  `ScriptSha256` the hash of the composed body as for the Action1 jobs, so the history can show that what ran is what was signed.
- **`InventorySnapshots`**: `TimeZone?`, `DistributionUpdates?` (the state of §5, like `WindowsUpdate`).
- **`PatchRequests`**: kind `Scan` next to `Sync` and `RemoveAgent`; for engine `Fleeto` a sync *is* a scan.
- **Audit**: `patch_deployment.started` (a technician), `patch_round.started` (the system, per client and round, with the policy),
  `patch_deployment.completed` with the counts, `patch_scan.requested`; a changed engine on a policy as a policy change. Never a
  package list in the audit log.
- **Retention**: missing updates are current state; deployments, their targets and steps are kept as the job history (13 months), the
  job output 90 days, scans 7 days. Deleting an endpoint or client removes everything of it.

## 7. Workers

- **`PatchScanWriter`** (woken on `fleeto_patch_scans`, every minute as a sweep): per endpoint with unprocessed scans, in a transaction of
  its own and for the newest scan only (the older ones are marked as processed unread), on Linux joins the findings
  of the endpoint for severity, CVEs and advisory (§4), writes `EndpointPatchStates` and replaces `EndpointMissingUpdates`, keeps
  `FirstSeenAt`, evaluates the "Missing updates" checks with the existing `MissingUpdateAge` (the check loses its "Windows only"
  platform in `CheckCatalog`; its minimum severity and release date rules apply as they are), rebuilds the compliance counts the
  dashboard reads, and resolves or opens the `patch_state` alert (no scan for more than 7 days, or scans that keep
  failing for 2 days, while the agent is online; only a scan that read the updates resolves it, §18.3). `PatchStateWriter` of Action1 is not touched; both write the same tables.
- **`PatchRoundService`** (a `WorkerLoop`, every minute, woken on `fleeto_jobs` and a new notification `fleeto_patch_policies` that
  web raises when a patch policy or a patch policy link changes): for every enabled
  patch policy with engine `Fleeto`, the occurrences of its schedule per time zone (`PatchPolicies.Occurrences`, written like
  `AutomationTasks.Occurrences` with the daylight saving rules of `MaintenanceWindows`; for `EndpointLocalTime` one occurrence per
  distinct endpoint time zone). At an occurrence it writes, in one transaction per client, one `PatchDeployment` of scope
  `PatchPolicy` and engine `Fleeto` with a target per endpoint the policy applies to (`EffectivePolicies`, managed, engine *Fleeto*
  by `PatchEngineRules`, agent new enough), and per target a `Job` of type `PatchInstall` with `AutomationTasks.AutomaticInitiator`
  and the policy's name as initiator, due at the occurrence plus the endpoint's share of `RandomDelayMinutes` (`AutomationTasks.DelayFor`),
  valid until the occurrence plus `RetryHours`, its signing request and the audit entry. An occurrence runs once per client (unique
  index like `AutomationTaskRuns`), whatever the workers retry; an endpoint whose previous round is still open is skipped with the
  reason. The gateway delivers the job when the endpoint connects (today's catch-up), so an endpoint that is off at 20:00 gets its
  round when it comes back within the window.
- **Limits per engine**: `PatchRules` holds the limits of Action1 today (at most 200 endpoints and 100 updates per deployment, followed
  for 24 hours, retried for 1,440 minutes) and says that Fleeto patches nothing itself. In step 3 it gets the limits per engine: a
  deployment a technician starts keeps 200 endpoints and 100 updates for both engines; a round of engine `Fleeto` has no endpoint limit
  (one per occurrence and client, written in batches) and is followed for the validity of its jobs plus an hour (`RetryHours`, at most 7
  days), not 24 hours; its comment is rewritten then.
- **Following a deployment of engine `Fleeto`**: `PatchDeploymentService` gets a branch per engine (or a sibling, decided when
  building): a target follows its job (`queued` and `delivered` are *Pending*, `running` *Running*, `succeeded` *Succeeded* with
  the restart state from the result, `failed` *Failed* with the last line of stderr, `refused`, `expired` and `lost` *Unknown* with
  the reason); the steps of the target are the per-update lines of the job output (`PatchDeploymentSteps`: position, time, `Install`,
  the result word, the title), read when the job ends; the deployment completes when every target ended, with `FollowUntil` the
  validity plus an hour, and the counts in the audit entry. The Action1 path is unchanged.
- **"Scheduled patching"**: `ScheduledPatchingChecks` counts from `ScheduledSince` of the endpoint's current Fleeto policy and resets
  on a succeeded target of a round, as it does today from an Action1 run; `PatchRoundService` sets `ScheduledPolicyId` and
  `ScheduledSince` when a policy first applies to an endpoint.
- **`PatchRequestService`**: kind `Scan` (and `Sync` on an endpoint with engine `Fleeto`) sets `ScanRequestedAt` on the patch state
  and notifies `fleeto_patch_scan_requests`; the gateway sends `PatchScanRequest` to the live agent while the request is under 15
  minutes old and no scan arrived after it, like `InventoryRequest` and the storage scan request; one per endpoint a minute.
- **`AgentConfigBuilder`**: `patch_scan_interval_hours` and `turn_off_distribution_updates` from `PatchEngineRules` and the effective
  patch policy; a configuration is signed again when the engine of an endpoint changes (an Action1 agent appears or disappears in
  the inventory, a patch policy link changes, a policy changes engine or its switches: the existing `ConfigChangeScope` cases of
  `TurnOffWindowsUpdate`), and the signer refuses an agent-only configuration that carries either. An endpoint on Linux or Windows
  whose engine became *Fleeto* without one of those changes (its Action1 agent left) is found by the sweep of `PatchScanWriter`, every
  15 minutes, which has its configuration signed again once while no scan arrived.
- **Performance**: at 10,000 endpoints with 100 missing updates each a scan every 6 hours is a million rows replaced a day, in COPY per
  endpoint like the findings; the tile and the summary read counts per site that `PatchScanWriter` maintains, never the rows. The
  ingest is measured with `Fleeto.LoadTest` before the step is done.

## 8. Signer

`JobHandler` accepts `PatchInstall` and, before it signs, checks from the database (never from what web or the workers wrote on the
job alone):

- **For a technician's job** (a deployment of scope `AllMissing` or `Specified` web wrote): the permission `patches.deploy`, the
  groups reaching the endpoint, the managed tier with the license, the platform and agent version (`PatchRules.Problem`), the engine
  of the endpoint *Fleeto* (`PatchEngineRules` in SQL), the deployment and target the job names (frozen by `TR_Jobs_Binding`), and
  for `Specified` the updates of the deployment present in `EndpointMissingUpdates` of the endpoint (a chosen update that is no longer
  missing is left out, not refused).
- **For a round** (no user, `TR_Jobs_Origin` lets the workers write a `PatchInstall` job only with a deployment of scope `PatchPolicy`
  that the workers wrote, and `TR_SigningRequests_Origin` only ask the signature of such a job): the policy of the deployment is still
  the endpoint's effective patch policy, enabled, engine `Fleeto`, applying to its class; the occurrence of the deployment is within
  the retry window of the policy; the endpoint is managed and its engine is *Fleeto* now (so a round never reaches an endpoint that got
  an Action1 agent since); and no other job of the same round is signed for the endpoint.
- **It composes the body itself** (`PatchInstallJob` of §5) from the deployment (scope, the chosen updates with their titles and
  versions, the restart choice; for a technician's `AllMissing` on Windows `include_drivers` follows the endpoint's enabled Fleeto
  patch policy, the same switch as `patch_include_drivers`, so it installs what the Patches tab lists) and, for a round, the policy (filter, `released_before` from `InstallDelayDays`, restart, timeout),
  signs it with the context `fleeto-job-v1` as every job, and stores the hash. A deployment that changed since web or the workers asked
  (impossible by the binding trigger, checked anyway) is refused with the reason. The output cap is 1 MiB, the timeout the one of the
  policy or deployment, the validity at most 7 days.
- Rate limits and audit as for every job. The accepted risk of `ARCHITECTURE.md` §5 holds: whoever controls web can get installations
  of what the operating system vendor offers signed, within these rules, which is the class of action Action1 deployments already are.

## 9. UI

- **Patches tab**, one tab for both engines, managed endpoints only. A line states the engine and its source: "Patched by Fleeto
  (Windows Update, Microsoft Update)", "Patched by Fleeto (apt, Proxmox VE 8)", "Patched by Action1", or why neither ("Agent-only",
  "Update the agent to 0.9.0 to patch this endpoint", "Patched by Action1; this patch policy is for patching by Fleeto", "DSM updates
  itself"), the last scan with its `problem`, "Restart required", the next round of the patch policy and the last one. The list of
  missing updates: Windows as today (KB, title, classification, severity, release, CVEs, size, downloaded); Linux per package (package,
  installed, candidate, origin, security or other, severity with the CVEs it fixes, advisory, held, removed by the upgrade). "Scan now"
  (permission `patches.sync`, relabelled "Sync or scan now"; once per endpoint a minute). "Deploy updates" opens the existing dialog
  (everything missing or the ticked updates, restart on or off, for engine `Fleeto` also "Security updates only" on Linux), which for
  engine `Fleeto` writes the deployment, its targets, the jobs and their signing requests in one transaction, like a script run on a
  selection; the admin notice above the threshold of Settings, Scripts applies. The history of a deployment shows the steps from the
  job and opens the job output (`jobs.view`). The endpoint list action on a selection does the same per client and engine.
  The Deployments table shows only the state of the endpoint itself, never of the whole deployment: a round covers every endpoint of the
  client and stays open until the last one ends (decided 2026-11-30). An endpoint whose installation failed but installed some of its
  updates shows "Partly installed" (a warning), derived from the steps and never stored as a state; its message counts the updates
  that failed ("4 of 22 updates could not be installed").
- **Patch policies** (Settings, Templates): the engine is chosen first in the dialog ("Patched by Action1" or "Patched by Fleeto") and
  shown as a chip in the list; the dialog offers only the options of the engine (§6). Changing the engine of a linked policy is allowed
  (`patchpolicies.edit`): the configurations of its endpoints are signed again and, for a policy that leaves Action1, its automations are
  removed by `PatchAutomationService` as for a deleted policy. The list counts endpoints per engine and shows the next round.
- **Dashboard**: the `patches.compliance` tile counts both engines (§2); the counter "not patched" opens the endpoints with their reason.
  No new tile in 0.9.0.
- **Endpoint list**: the column "patches" of `EndpointColumns` counts both engines; the tooltip names the engine.
- **Permissions**: none new. `patches.view`, `patches.sync`, `patches.deploy`, `patchpolicies.view` and `patchpolicies.edit` keep their
  roles; `jobs.view` opens the output of an installation.
- **Vocabulary** (`branding-fleeto.md` §6, in the commit of step 1): "patch policy" becomes "When and how updates are installed, by Fleeto
  itself or by Action1, linked to a client, site or endpoint"; new: **scan** (the agent reading which updates are missing: "Scan now",
  "Last scan"; never "check" for it, a check is a monitoring rule) and **round** (one scheduled run of a patch policy on its endpoints:
  "Next round", "Last round"; in the API and the data a round is a deployment of scope `patch_policy`).
- **Supported products** (`SupportedProducts`): Windows and Windows Server "By Fleeto, or through Action1"; Ubuntu, Debian, AlmaLinux and
  Proxmox VE "By Fleeto (apt, dnf)"; Synology DSM unchanged. The end-of-life report is not affected.

## 10. API

In the same commit as each step (`CLAUDE.md`, Public API):

- `GET /api/v1/endpoints/{endpointId}/patches` gains `engine` (`action1`, `fleeto`, `none` with `reason`), `scannedAt`, `scanProblem`,
  `scanSource`, `restartRequired`; every entry of `missing` gains `firstSeenAt`, `classification`, `advisory`, `origin`, `held`,
  `sizeBytes`, `downloaded`; the Linux `id` is `name:architecture`. Documented in `API.md` with the OpenAPI test.
- `GET /api/v1/endpoints/{endpointId}/patch-deployments` gains `engine`, and each target `jobId` and `restart`.
- `API-WAITLIST.md`: "Scan now" (`POST /api/v1/endpoints/{endpointId}/patch-scan`), the engine and the Fleeto options of a patch
  policy (added to the existing patch policy entries), and the summary's `covered` now counting both engines (the existing entry
  changes its note).

## 11. Security review

- **No new way to run code.** The agent gains calls into the Windows Update Agent, apt and dnf with validated arguments and nothing
  else: a Linux package name matches `^[a-z0-9][a-z0-9+.-]+$` (Debian policy; rpm names allow uppercase and `_`, checked per engine),
  a version the characters dpkg and rpm allow, a Windows update identity a GUID and a revision; a job whose body fails that check
  is refused before anything runs. Arguments are passed as an argument vector, never a shell line. The restart is the fixed command of
  the restart step.
- **What a compromised component can do**: web can get installations of vendor updates signed within the signer's rules (the same class
  as an Action1 deployment today); the gateway can trigger extra scans (unsigned, rate-limited, read-only) and never an installation;
  the workers can write rounds only for an enabled Fleeto policy that applies, which the signer checks again. They also write the scans
  and release dates the signer reads, so the agent judges a round by the limits of the policy itself, as far as it can (§15, rounds as built;
  §18.6). An agent-only endpoint gets nothing at any layer.
- **Untrusted input**: titles, advisories and problems from a scan are shown as text, cut to length, never as HTML or Markdown; at most
  2,000 updates per scan; `UpdatesJson` is capped on the gateway as job output is.
- **Personal data**: a scan carries none; job output can (apt prints user names of mail notifications, for instance) and follows the
  job output rules. The audit log holds counts and policy names, never a package list.
- **Restarts** happen only as §5 says, with the notice (never skipped on a workstation with a signed-in user), never by a round on a
  Proxmox VE host, and are audited through the job; a workstation gets no consent prompt (as a deployment through Action1 today; the
  policy owner decides), which `CLAUDE.md` records as a decision.
- **Egress**: nothing new from the VPS. Microsoft Update registration on an endpoint is the endpoint's own choice through its policy and
  is reported on the tab.

## 12. Tests

- **Go**: parsers on captured real output (`apt-get -s dist-upgrade` and `apt-get update` of Ubuntu 22.04, 24.04 and 26.04, Debian 12 and
  13, Proxmox VE 8 and 9, the enterprise repository without a subscription included; `dnf check-update` and `updateinfo list` of
  AlmaLinux 8, 9 and 10), the selection rules (filters, deferral, exclusions, held, SPECIFIED with an update no longer missing), the job
  recovery after a restart (reusing the restart tests with a patch record), the distribution-updates switch with the marker on a
  temporary root, and the Windows flow against an interface over the COM calls with a fake, so it runs on Linux too; the first real
  run is on the test endpoints.
- **C#**: `PatchEngineRules` in C#, SQL and EF Core kept equal by a test; `PatchPolicies.Occurrences` with the daylight saving cases of
  `MaintenanceWindows` and endpoint time zones; `PatchPolicyRules.Validate` per engine; the signer refusals (policy off, engine changed,
  Action1 agent appeared, agent too old, outside the retry window, a second job of the round, a technician without `patches.deploy` or
  without the endpoint in their groups, agent-only); the origin and binding triggers for every role; cross-client reads and writes on
  every new table; the state and step derivation from job states; the "Missing updates" and "Scheduled patching" results; the
  compliance counts; the API document test; the branding grep.
- **Load**: `Fleeto.LoadTest` with 10,000 simulated agents sending a scan of 100 updates each, measured on the gateway and on
  `PatchScanWriter`; a round of 10,000 endpoints written by `PatchRoundService` within a minute.
- **Test VPS**: every alpha on real endpoints: an Ubuntu server, a Proxmox VE host on the no-subscription repository, an AlmaLinux VM,
  a Windows 11 workstation without Action1 and a Windows Server; a scheduled round with a restart on each.

## 13. Build plan

Each step is an alpha on the test VPS; 0.9.0 is released as a whole. The order puts the read-only part first, so the most value
arrives with the least risk, and the part that changes endpoints last.

0. [done 2026-11-04] **Decisions** (§14), the vocabulary, the `Engine` column (`PatchPolicies.Engine`, default `Action1`, migration
   `PatchPolicyEngine`) and `PatchEngineRules` with `PatchEngines.Query` and `PatchEngineRuleTests`; `PatchAutomationService` makes
   automations only for policies of engine `Action1`; `CLAUDE.md` (Patch management, Product scope) and `ROADMAP.md` updated to what was
   decided. No agent change and no UI: the engine is chosen in the dialog from step 4.
1. [built 2026-11-04, not yet on the test VPS] **Scanning on Linux** (§4, §6, §7): the protocol, `agent/internal/patch` for apt and dnf with the captured outputs, `Inventory.time_zone`,
   the scan interval in the signed configuration, the gateway write and ack, `PatchScans`, `PatchScanWriter` with the join on the
   findings, the Patches tab for a Linux endpoint, "Scan now", the compliance counts, "Missing updates" on Linux, the `patch_state`
   alert for stale scans, `SupportedProducts`, `API.md` and the waiting list, the load test. Nothing is installed yet.
2. [built 2026-11-05, not yet on the test VPS] **Scanning on Windows** (§4): the Windows Update Agent through COM, the source switch, the tab for a Windows endpoint with engine
   *Fleeto*, the conflict line for an endpoint with an Action1 agent.
3. [built 2026-11-05, not yet on the test VPS] **Installing by hand** (§5, §8): the job type, `PatchRules`, the signer, the agent flows on apt, dnf and Windows, the restart
   inside a job and its recovery, the deployment, targets and steps from the job, the dialog and the endpoint list action, the audit
   entries, the API changes on deployments.
4. [built 2026-11-05, not yet on the test VPS] **Patch policies with engine Fleeto** (§6, §7): the dialog per engine, the new columns, `PatchPolicies.Occurrences`,
   `PatchRoundService`, the origin triggers for rounds, the signer rules for a round, "Scheduled patching", `TurnOffWindowsUpdate` for
   engine *Fleeto*, the distribution-updates switch, the next and last round on the tab and in the list.
5. [built 2026-11-05, release after the test VPS] **Finish**: drivers and "Security updates only" options, deferral by `FirstSeenAt`, the endpoint list column and tooltip, the
   vocabulary and tone pass, `ARCHITECTURE.md` §2, §4 and §9 with what was built, `CHANGELOG.md`, the release.

Every step has its tests before it is called done, and nothing in it has a button for a later step.

## 14. Decisions (2026-11-04)

Taken with the developer on 2026-11-04: every recommendation of the proposal, with four changes from the review (decisions 2, 7, 8 and
11, marked *changed*).

1. **Where the engine lives**: on the patch policy (§2). It reuses the links on three levels and the class slots, needs no new UI for
   linking, and makes "never both on one endpoint" true by construction.
2. **Scanning without a patch policy**: every managed endpoint with engine *Fleeto* is scanned. *Changed*: a scan changes nothing on
   the endpoint; registering Microsoft Update belongs to applying a Fleeto patch policy (`AgentConfig.microsoft_update`), never to a
   scan (§4).
3. **A Fleeto policy on an endpoint with an Action1 agent** installs nothing and says so (§2).
4. **Linux selection by default**: everything (`dist-upgrade`), with "Security updates only" as a policy option (§6).
5. **Drivers and feature updates on Windows**: drivers behind a policy option, feature updates not in 0.9.0.
   *Changed 2026-12-14*: on a workstation by hand, or by a round when the patch policy allows the version; never on a server (§18).
6. **Third-party applications on Windows**: not in 0.9.0, noted under "Not yet scheduled" in `ROADMAP.md`.
7. **Restart rules** as §5 (policy `AutoReboot`, the notice and the message; a manual deployment chooses; never otherwise; no consent
   prompt). *Changed*: on a workstation with a signed-in user the notice is always shown, whatever the policy says about the message.
8. **The timeout never kills the package manager** (§5). *Changed*: the job slot is freed at the timeout, and a new patch job is refused
   while the earlier process still runs.
9. **Turning unattended-upgrades and dnf-automatic off** (§5): a policy switch, off by default, with the marker approach of
   `internal/winupdate`.
10. **Endpoint time zones** from the agent (`Inventory.time_zone`), UTC until the agent reports one.
11. **Proxmox VE clusters**: a round spreads its start with `RandomDelayMinutes`; a limit per site ("at most N endpoints of a site at
    once") is noted for later. *Changed*: a round never restarts a Proxmox VE host; the tab says "Restart required" and a technician
    restarts it, or deploys by hand with the restart on (§5).
12. **Snapshots or backups before a round**: not in 0.9.0 (§1); a task before the round covers it where needed.
13. **Retention**: scans 7 days, the newest per endpoint kept; deployments as job history.
14. **Naming**: "Patched by Fleeto" and "Patched by Action1" in the UI, "scan" and "round" in the vocabulary (§9), this file as
    `PATCHING.md`.
15. **Windows Update source**: follow the endpoint (WSUS when a group policy sets it), with "Also Microsoft Update" as a policy option,
    default on.
16. **Default scan interval**: 6 hours, after every installation and on request.

## 15. Open

**What step 1 built differently from §4 to §7** (2026-11-04), so the next steps start from the code:

- The classification of a Linux update is stored in the existing `UpdateType` (`Security Updates`, `Regular Updates`, the words of
  `PatchPolicyRules.UpdateTypes`), not in a new `Classification` column; a new column follows only if Windows needs its own categories
  (step 2). `Downloaded`, `SizeBytes`, `IsDriver` and `IsFeatureUpdate` are Windows fields and come with step 2.
- "Scan now" is a table of its own, `PatchScanRequests`, like `StorageScanRequests`, instead of a kind `Scan` on `PatchRequests`: the
  workers of 0.8.0 read every pending `PatchRequest` and would fail on a kind they do not know, which breaks an image rollback.
- `EndpointPatchStates` got `ScanFailingSince`: the patch state alert counts from the first failed scan while no scan ever read the
  updates, so one failed scan of a new endpoint is not an alert at once.
- The compliance counts (dashboard tile, client and site, endpoint list column) read the patch state rows as before; a Fleeto state
  whose scans never read the updates is left out of them. No separate count table.
- Whether the agent is new enough is `PatchScanRules.AgentScans` (`MinimumAgentVersion` `0.9.0-alpha.1`), outside `PatchEngineRules`.
  The configuration carries the scan interval for every endpoint whose engine is Fleeto, also with an older agent (which ignores it); the
  workers ask for the configuration again when the engine of an endpoint becomes or stops being Fleeto.
- Windows endpoints without Action1 keep the Action1 view of the Patches tab (with "Install Action1 agent") until step 2 scans them.
- apt reports a package "kept back" (phased updates, or a held package) as held; the tab says "Held". On Debian the origin is the
  label of the release (`oldstable-security`), on Proxmox VE `Proxmox Debian Repository:stable`.
- The parsers of the agent are tested on real captures of Ubuntu 24.04, Proxmox VE 8 (no-subscription) and AlmaLinux 9 (2026-11-04) and AlmaLinux 10 and the update of Ubuntu (2026-11-05,
  `agent/internal/patch/testdata/captured`), which they read without a change, and on representative output for the rest. Still to
  capture: **Debian 12 and 13** (to do when a Debian endpoint runs; none does yet), Ubuntu 22.04 and `apt-get update` of Ubuntu, a Proxmox
  VE host with the enterprise repository answering 401 and with Proxmox packages pending, `dnf versionlock`. AlmaLinux 10 was captured on 2026-11-05: it ships dnf 4, not dnf 5, and its output reads like AlmaLinux 9.
- An upgrade Ubuntu defers due to phasing is listed as held and counted as missing; whether a phased update should count is to look at
  on the test VPS.
- The load test has its scenario (`Fleeto.LoadTest --patch-scans-per-hour --patch-updates`) but has not run at 10,000 agents yet.

**What step 2 built differently** (2026-11-05):

- The update classification is read by its category id and mapped to the English name, because `Name` is in the language of the
  endpoint ("Beveiligingsupdates"); an unknown id keeps its name. The server maps it to the update types of Action1
  (`PatchScanRules.WindowsUpdateType`), so a patch policy filters both engines alike. There is no `Classification` column.
- The search criteria are `IsInstalled=0 and IsHidden=0 and Type='Software'`: drivers come with the policy option of step 5, feature
  updates not in 0.9.0. Microsoft Update is searched with `ServerSelection` 3 and its service id only when it is already registered.
- The restart required of a Windows scan is `SystemInfo.RebootRequired` or the pending restart keys of CBS and Windows Update, the
  same keys the "Pending restart" check reads.
- A Windows endpoint whose engine is Fleeto in a client that uses Action1 keeps "Install Action1 agent" and the outcome of a sync on
  its tab; the tab says when its patch policy is for Action1 and so installs nothing yet. An endpoint Action1 patches whose patch
  policy is for Fleeto says that the policy installs nothing there.
- The search ran read-only on the development PC (Windows 11, signed-in user, Microsoft Update registered, nothing missing; the
  mapping was checked on its installed updates). Not yet as SYSTEM in session 0, on a Windows Server with missing updates or under a
  WSUS group policy: to do on the test VPS.

**What step 3 built differently** (2026-11-05):

- The installation job carries no body hash: `ScriptSha256` is frozen at insert and only fleeto-signer knows the body, so the signed
  payload stored on the job is the record of what ran. The binding of a job to its deployment and endpoint is enforced by two triggers
  of their own (`TR_Jobs_PatchOrigin`, `TR_Jobs_PatchBinding`) instead of a new version of `fleeto_job_origin` and `fleeto_job_binding`.
- Web writes a deployment by Fleeto as `Running` (there is nothing to hand over), with `FollowUntil` the validity of its jobs plus their
  timeout and an hour; `FleetoDeploymentService` follows it from the jobs. Action1's `PatchDeploymentService` reads only engine `Action1`.
- The agent writes one line per update and one for the restart (`fleeto-patch: <status> <id> <title>`, `fleeto-patch: restart <state>`,
  `agent.proto` `PatchInstallJob`); the workers read them into the steps of the history and the restart of the endpoint.
- The restart notice of a deployment by hand is `PatchRules.RebootTimeoutMinutes` (30 minutes) with `PatchRules.RebootMessage`.
- To check on the test VPS before step 3 is done: that `apt-get install --only-upgrade --` accepts `--` and `name:arch=version` for a
  foreign architecture; needrestart on Ubuntu, which can restart services during an installation; dnf upgrade without
  `skip_if_unavailable`, so one unreachable repository fails the installation (the scan skips it); the COM part of the Windows
  installation, which has only compiled; and that systemd kills apt or dnf when the agent stops mid-installation (`KillMode=mixed`,
  for example at an agent update) — running the package manager under `systemd-run --scope` would avoid it. On Windows a restart with
  a notice closes applications without asking, as the restart step of a task already does.
- A package's own scripts could print a line that looks like a `fleeto-patch:` line; it only changes what the history shows, never what
  is installed. The workers read the last restart line.
- Rollback: an image rollback to 0.8.0 reads jobs of type `PatchInstall` and deployments of engine `Fleeto` that it does not know. Until
  the release decides between `rollback: restore` in the manifest and leaving those rows to fail on their own, roll back an alpha of
  0.9.0 only on a test VPS.

**What steps 4 and 5 built differently** (2026-11-05):

- The occurrences are `PatchRounds.Occurrences` (not `PatchPolicies.Occurrences`), with `PatchRounds.Next`, `IsOccurrence`, `ZoneOf`
  (the endpoint's IANA or Windows zone, UTC when unknown), `DueAt`, `ValidUntil`, `Restarts`, `NoticeSeconds`, `Restricts` and `Allows`
  shared by the workers, the signer and web. How far the workers looked is `PatchRoundStates` (per policy, with the hash of the
  schedule), so a new or edited schedule starts counting from then. No `fleeto_patch_policies` notification: the loop runs every minute.
- A round is a `PatchDeployment` of scope `PatchPolicy` with `RoundAt` (unique per client, policy and occurrence) and no user; each target
  has `DueAt` and gets its job only when its turn came, in its own transaction with the signing request. The origin triggers were
  replaced (`fleeto_job_origin`, `fleeto_signing_request_origin`, `fleeto_job_patch_origin` in migration `PatchRounds`): a job without
  a user may name only an endpoint of a round of an enabled policy of engine Fleeto, and web may never write one.
- What a round with filters or a wait after release installs is decided by the signer from the last scan: the job then carries `PatchInstallFilter.restrict_to_ids` with `allowed_ids`, and the agent
  installs nothing else (an update the scan before the installation finds that is not listed is `excluded`). With a wait after release on
  Linux it also carries `allowed_versions`: the agent installs that version by name, and a package that got another version since is
  `excluded` until a next round. Filters alone name no versions: a newer security update is not held back. Without filters and without a
  wait the agent installs everything missing (a `dist-upgrade` on Linux).
- **The agent judges its own search by the same policy** (after 0.9.1, `PatchInstallJob.limits`), because the last scan and its list are data
  the workers can write: an update on the list that the policy leaves out is `excluded`, never installed. The limits only narrow the list. On
  Windows: update types, severities, names and the wait after release. On Linux: names only.
  What stays the word of the server: on Linux the type, the severity (from the security advisories) and the wait, and on Windows the wait
  of an update without a release date, which counts from when Fleeto first saw it. An agent older than this ignores the limits and goes by
  the list alone; the agent does not refuse a job of an older server that carries none.
- An endpoint whose last scan read everything and found nothing the policy installs is answered at once as succeeded ("Nothing to
  install"), without a job; one whose agent is too old or whose earlier installation is still open is answered as unknown with the
  reason. Endpoints Fleeto does not patch (Action1, agent-only) are not part of a round at all.
- `AutoRemove` was not built (no `autoremove` in 0.9.0). The new columns are `LinuxSecurityOnly`, `IncludeDrivers`, `MicrosoftUpdate`,
  `TurnOffDistributionUpdates`, `InstallTimeoutMinutes` and `RandomDelayMinutes`; `InventorySnapshots` got `TimeZone` and
  `DistributionUpdates`. `AgentConfig` got `microsoft_update`, `turn_off_distribution_updates` and `patch_include_drivers`.
- The agent's file for unattended-upgrades is `/etc/apt/apt.conf.d/99fleeto-no-unattended-upgrades`, recognised by its first line; on
  AlmaLinux it handles the four dnf-automatic timers and records them in `distribution-updates.json` in its state directory. Its
  Microsoft Update registration is marked by `HKLM\SOFTWARE\Fleeto\MicrosoftUpdateRegistered`.
- The package manager of an installation runs under `systemd-run --scope` where systemd runs the agent, and writes to a file the agent
  follows, so stopping the agent kills neither (no SIGPIPE).
- Rollback: `deploy/release-rollback` is `restore`, so a failed update to 0.9.0 restores the backup made before it.

Not checked one by one on the test VPS (dropped as a condition for the release by the developer on 2026-12-14; taken up again when a problem turns up):

- Windows: `AddService2` and `RemoveService` of Microsoft Update as SYSTEM, and that the next scan then searches Microsoft Update; the
  driver search and a driver installation.
- Ubuntu, Debian, Proxmox VE: `apt-config dump APT::Periodic::Unattended-Upgrade` shows 0 with the agent's file (a file sorting after it
  would win, which the agent does not see). AlmaLinux 8, 9 and 10: `systemctl is-enabled` of absent timers, disable and enable `--now`.
- `systemd-run --scope` under the sandboxing of the agent unit, and that apt or dnf survives `systemctl stop` of the agent and an agent
  update in the middle of a transaction; a scope of the same name that still exists fails the job with systemd-run's message.
- A round on every test endpoint, in endpoint time across a daylight saving change if possible, with and without a wait after release.

To check while building, in the step that needs it:

- Step 1: (done 2026-11-05: AlmaLinux 10 ships dnf 4)
  and of `apt-get -s dist-upgrade` on a Proxmox VE 9 host; how `/etc/localtime` is set on the test endpoints.
- Step 2: that the Windows Update Agent search from session 0 returns the same set as the Settings app on the test endpoints, with and
  without the Microsoft Update service; the behaviour on an endpoint a WSUS group policy covers.
- Step 3: how long "Working on updates" takes on the test Windows endpoints against the notice and the deadline; what apt prints to
  stderr during a normal upgrade (so a succeeded job does not look like a failure in the history).
- Step 4: whether a round should also count as maintenance for its endpoints while it runs (the offline alert during the restart, as
  for a restart step of a task today: not special-cased). Parked until a round has run on the test VPS.
- Later: Windows endpoints in the vulnerability overview can now come from the CVEs of missing updates for endpoints with engine
  *Fleeto* (`ROADMAP.md`, Not yet scheduled, lists it for Action1); third-party applications; a limit per site for
  clusters.

## 16. One choice for the instance (decided 2026-11-27)

Asked by the developer on 2026-11-27, after 0.9.0-alpha.9: one choice in Settings, Instance whether the instance patches with Fleeto or
with Action1, and with Fleeto chosen nothing about installing Action1, and the Action1 agents that remain removed after a confirmation
that lists every endpoint it reaches. Decided with the developer the same day, every recommendation of the proposal:

- **The choice** is the setting `patching.manager` (`PatchManagement`, `PatchManagers.GetAsync`), plain `Action1` or `Fleeto`; a missing
  or unknown value reads as Action1, the behaviour before the choice existed. The migration `PatchManager` gives an instance with an
  Action1 integration Action1 and every other one, a new instance included, Fleeto. Web, the workers and fleeto-signer each read it from
  the database.
- **Action1** keeps the behaviour of 0.9.0 before the choice: patch policies of engine Action1 become automations, Fleeto can install the
  Action1 agent, and patch policies of engine Fleeto patch the endpoints without it. The engine of the patch policy (§2) stays.
- **Fleeto**: every patch policy is of engine Fleeto. Choosing it converts every policy of engine Action1 in the same transaction
  (`PatchManagement.ConvertToFleeto`): schedule, update types, severities, names, the wait after release, the restart and its message, the
  retry window and Windows Update stay; update sources, vendors, approval in the Action1 console, installing the Action1 agent and the
  update type Feature Updates go. A filtered policy left without a filter installs every update; when it lost the update types it was
  limited to (only Feature Updates), it is also switched off, so a conversion never widens what an enabled policy installs. The
  automations go through `PatchAutomationService` as for a policy that changes engine (while the integration is switched off they stay in
  Action1 and go on there, which the confirmation says, 0.9.1), Action1 stops following clients and sites
  (`FollowClients` off, and it cannot be switched on), and the configurations are signed again.
- **Nothing installs the Action1 agent**: the patch policy dialog does not ask who installs the updates and offers no "Install the Action1
  agent automatically", the Patches tab offers no installation, `PatchService.InstallAgentAsync` and `PatchPolicyService` refuse, the
  workers start no automatic installation (`Action1AgentInstallService`), and fleeto-signer refuses a job of type `Action1Agent`. The
  Action1 agent check is not offered for a new check, refused by the services, and the existing ones lose their result (their alerts
  resolve); the statuses of the Action1 agent are still followed, so a removal and the Windows Update switch keep working.
- **The rule of §2 does not change**: an endpoint with an Action1 agent, or one Action1 reports, keeps engine Action1 and gets nothing from
  Fleeto until its agent is gone, so one endpoint is never patched by both, also during the removal. The Patches tab of such an endpoint
  says that Fleeto takes over once the agent is removed.
- **The removal** of the Action1 agents is part of choosing Fleeto, for every managed endpoint, and for the agent-only ones only when the
  admin ticks it (Fleeto patches no agent-only endpoint). Per endpoint: through Action1 (`IntegrationOperation` `RemoveEndpoint`, as when an
  endpoint leaves Fleeto) when the integration exists and Fleeto knows the organization and the Action1 id, by the signed removal job on a
  managed Windows endpoint otherwise, and by hand on the rest (a Linux endpoint Action1 does not report, an agent-only endpoint Action1 does
  not report), which the confirmation and Settings, Instance say. The workers carry the operations out within the Action1 budget of 20
  requests a minute and retry them with backoff while Action1 is unreachable or the integration is switched off. A removal is not carried out
  while another endpoint of any client has the same Action1 agent (after 0.9.1); the list below then says why, and it can be started again. Each removal has the audit
  entry of a removal, the choice one entry `patch_manager.changed` with the converted policies and the counts.
- **Confirmed**: the dialog warns, lists every policy with what it loses, the automations and every endpoint with its client, class and
  way of removal, and asks a fresh code of the Fleeto authenticator (`FreshTotp`, the rule of script approval). Admins only: it reaches
  every client.
- **Afterwards**: Settings, Instance lists every endpoint that still has the Action1 agent with where its removal stands (waiting for
  Action1 with its last error, Action1 uninstalls it when the endpoint is online, the job on its way, succeeded or failed, by hand). An agent
  that appears later, or whose job failed, is not removed by itself: "Remove Action1 agents" does it, with a fresh code, audited as
  `patch_agent.removals_requested`.
- **Back to Action1** is allowed and changes nothing else: every patch policy stays of engine Fleeto, no Action1 agent is installed and
  Action1 does not follow clients until an admin switches it on.
- **Public API**: on `API-WAITLIST.md` (the choice and the removals); the patch state of the API already tells per endpoint who patches it.

## 17. Postponing the restart (decided 2026-11-30)

Asked by the developer on 2026-11-30: a user who is in the middle of something that cannot be stopped can postpone the restart after
updates, in a window in the style of the consent prompt of remote control on workstations: a choice of how long (1, 5, 15, 30 minutes or
1 hour), a bar that counts down to the restart that follows when nobody answers, and a limit set in the patch policy on how long the restart
can be postponed in total, however the user splits it. Today (§5) the agent hands the notice to the operating system
(`shutdown.exe /r /t <seconds> /c <message>` on Windows, `shutdown -r +<minutes> <message>` on Linux, `agent/internal/jobs/restart_*.go`),
which shows a plain message of Windows with the time left and no way to wait longer. Written as a proposal and decided with the developer
the same day (§17.7); it is built in a new alpha of 0.9.0, before the release.

### 17.1 What the user sees

- **The restart notice of Fleeto** replaces the message of Windows: a card drawn by `fleeto-agent restart-notice`, the same window as the
  consent prompt (`agent/internal/screen/consent_window_windows.go`, `consent_linux.go`): plain Win32 and GDI on Windows, X11 on Linux, a
  white card centred on the primary monitor with the teal bar along the top, the title and the message of the policy. Every text is drawn as
  plain text (`DT_NOPREFIX`), never as markup, as in the consent prompt.
- **The countdown bar**, as in the consent prompt: a teal bar that runs down with the time left and the words "Restarts in 14:32 without an
  answer". When it reaches the end, the endpoint restarts without anybody acting. Its length is the answer time of the policy
  (`RebootTimeoutMinutes`, for example 15 minutes, §17.2). Only a button counts as an answer: moving the mouse over the card or typing
  elsewhere does not stop the bar, so a user who is away cannot keep the endpoint from restarting by accident.
- **A dropdown and two buttons**: the dropdown "Postpone for" with **1 minute, 5 minutes, 15 minutes, 30 minutes, 1 hour**, a **Postpone**
  button next to it, and **Restart now**. The dropdown offers only the durations that still fit in what is left (below); the others are not
  in the list. Its first choice is the shortest, 1 minute (decided 2026-11-30): the user picks a longer one on purpose. Postpone is the
  default button and has the focus, so a stray Enter or Space never restarts the computer: the safe choice for the user's work, as Deny is
  for the consent prompt.
- **What is left, under the buttons**: the time it can still be postponed in total, not a count, because the count depends on the durations
  chosen: "You can postpone the restart by 1 h 30 min more". With 2 hours in the policy the user can postpone once by 1 hour and twice by
  30 minutes, or 120 times by 1 minute. When less than a minute is left: "The restart can no longer be postponed", and the dropdown and
  Postpone are gone; the bar runs on to the restart.
- **After a postpone** the card closes and comes back when the chosen time has passed, with a full countdown bar again (or a shorter one at
  the end, §17.3), and the user can postpone again with what is left.
- **Restart now** restarts at once, without the final minute (decided 2026-12-02: a minute in which nothing seemed to happen made users
  think it had failed and carry on working). The agent asks the operating system for a restart without delay (`shutdown /r /t 0`, which
  does not imply `/f`, and `shutdown -r now` on Linux), so Windows restarts as from the Start menu and an application with unsaved work
  can still ask the user. On a workstation it is always shown (decided 2026-11-30), also with more than
  one user signed in. On a server it is shown only when one user is signed in, so one user never ends the RDP sessions of others on a
  terminal server.
- **Hiding**: the close button (and Escape) hides the card; hiding is not an answer and the bar runs on. The card comes back 5 minutes before
  the end of the bar and then stays on top of every window, as the consent prompt does. With an answer time of 5 minutes or less it cannot be
  hidden.
- **The final minute cannot be postponed**: when the bar ends, the agent runs the fixed restart command with 60 seconds
  and a fixed message ("This computer restarts in one minute to finish installing updates."), shown by the operating system as today. A user
  who stops that restart with `shutdown /a` gets what happens today: the job ends with "Restart required" after the grace time
  (`patchRestartGrace`), and the "Pending restart" check follows it.
- **Every signed-in session** gets the card (Windows: every active session, console and RDP; Linux: every X11 session the agent can reach,
  as for the consent prompt). One postpone counts for all: the due time and what is left belong to the endpoint, and every card follows them.
- **Where no card can be shown** the notice is the one of today, without postponing: nobody signed in (the restart follows after
  a minute, §17.9), a Linux endpoint without X11 or with Wayland (the wall message of `shutdown`), Windows Server Core, or a card that cannot
  start (the agent logs why and falls back to the message of Windows, as the consent prompt falls back to the message box). The job output
  says which, so the tab can say "Postponing was not possible: nobody can see a window on this endpoint".

### 17.2 Policy and job

- **`PatchPolicies`** (engine `Fleeto` only; the dialog hides the new field for Action1 and the validation refuses it):
  - `RebootTimeoutMinutes` keeps its column and range (1 to 1,440) and becomes, for engine Fleeto, the **answer time**: how long the
    countdown bar runs before the endpoint restarts without an answer ("Restart without an answer after"). Nothing changes for engine
    Action1.
  - New `RebootMaxPostponeMinutes` (0 to 1,440): the **postpone limit**, how long the user can postpone in total. 0 shows the card with the
    bar and Restart now, without the dropdown, which is today's notice in the window of Fleeto.
  - `PatchPolicyRules.Validate` refuses a policy whose answer time plus postpone limit is more than 24 hours (`MaxRebootTimeoutMinutes`), so
    a restart is never put off past a day. The migration is expand-only with a check constraint like
    `CK_PatchPolicies_RebootTimeoutMinutes`. Existing policies get 0, so nothing but the look changes on an endpoint until an admin
    chooses it; a new policy starts with an answer time of 15 minutes and a limit of 2 hours (decided 2026-11-30).
- **The durations** of the dropdown are fixed in code (`PatchRules.PostponeChoices`: 1, 5, 15, 30, 60 minutes, the same list in the agent),
  not per policy (decided 2026-11-30).
- **Texts**: the title, the "Postpone" and "Restart now" labels, like the consent texts of 0.8.0, so a client can have its own language:
  `RebootTitle` (60 characters), `RebootPostponeLabel` and `RebootNowLabel` (20 each), empty is the English default; the message stays
  `RebootMessageText`. The agent cleans and cuts them as `ConsentTexts.Effective` does and falls back to the defaults when the two labels
  read the same. The durations, the countdown line and the line with what is left stay English (decided 2026-11-30: the title and labels are
  configurable in this step).
- **A deployment by hand** with the restart on follows the answer time and postpone limit of the endpoint's effective Fleeto patch policy,
  and without one `PatchRules` (15 minutes, 2 hours). The dialog shows what applies, with a switch "Let the user postpone the restart", on
  by default, that the technician turns off for a fix that cannot wait (decided 2026-11-30); off sends a postpone limit of 0.
- **Signed**: `PatchInstallJob` gains `restart_postpone_limit_seconds`, `restart_title`, `restart_postpone_label` and `restart_now_label`;
  `notice_seconds` carries the answer time as it carries the notice today. fleeto-signer composes them from the policy or the deployment as
  it does the rest of the restart (§8); the agent bounds them again (`patch/validate.go`: answer time plus limit at most `MaxRestartNotice`)
  and refuses a body outside the bounds. A round on a Proxmox VE host still sends `NEVER` (§5), so the question never comes up there.

### 17.3 Agent

- **The agent keeps the timer**, not the operating system. When the updates need a restart, `restartAfterPatch` fixes the **latest
  restart**: now plus the answer time plus the postpone limit, which nothing moves. It writes the restart record with `LatestAt`, `DueAt`
  (the end of the current countdown bar) and `ShowAt` (when the card shows again after a postpone), starts the cards and waits.
- **What is left** is `LatestAt − now − answer time`, rounded down to whole minutes: the time the user can still postpone while a full
  countdown still fits before the latest restart. It is what the card shows, and it decides which durations the dropdown offers. The time a
  card stands open before the user answers therefore also counts: a user who answers at once can use the whole limit (120 times 1 minute
  with a limit of 2 hours), one who waits ten minutes before each answer gets less. That keeps the promise of the policy simple: the
  endpoint restarts at the latest at the end of the answer time plus the limit after the updates.
- **A postpone** of P minutes is accepted only when P is one of the durations and at most what is left. The agent sets `ShowAt` to now plus P
  and `DueAt` to `ShowAt` plus the answer time, but never later than `LatestAt` (so near the end the bar can be shorter than the answer
  time), writes the record atomically and only then closes the cards. An agent that restarts (an agent update, a crash) keeps every time:
  `recover` reads the record, shows the cards again at `ShowAt` (at once when it passed) and waits on (the existing branch "the deadline not
  yet passed keeps waiting"); `Deadline` is `LatestAt` plus `patchRestartGrace`. At `DueAt` the agent runs the final minute (§17.1). The
  fixed restart command stays the only command; nothing from the card ever becomes an argument of it.
- **The card process** is started like `remote-consent`: `spawnAsSessionUser` on Windows (as the user of the session, on its default
  desktop), the X11 child on Linux. The agent writes it one JSON message with the texts, `DueAt`, the answer time, what is left and the
  durations that fit, and a new one on every change; the card answers `postpone <minutes>` or `restart_now` and nothing else. The agent
  ignores and logs an answer about an earlier `DueAt`, a duration that is not in the list or does not fit, and `restart_now` on a server
  while more than one user is signed in. A user who closes or kills the process changes nothing: the timer is the agent's.
- **The dropdown is drawn in the style of Fleeto** (decided 2026-11-30), not the look of Windows or X11: the card draws it itself on both
  platforms, as it draws its buttons, with GDI on Windows and X11 on Linux. Closed, it is a field with the rounded border of the buttons, the
  chosen duration and an arrow; open, a white list with the same border under the field, the chosen duration marked in teal and the one
  under the pointer shaded. It opens with a click, Alt+Down or Space with the focus on it, moves with the arrow keys, chooses with Enter or a
  click and closes with Escape or a click elsewhere, without postponing; Enter only postpones while the list is closed. The list is drawn
  inside the card (the card grows when needed), never as a window of its own. The layout stays a pure function (as `layoutConsentWindow`),
  tested without a screen.
- **Reported as job output**, in the line format the workers already read (`fleeto-patch: restart <state>`, §15):
  `fleeto-patch: restart postponed <minutes> <due time in UTC> <minutes left>` for every postpone, `fleeto-patch: restart now` for the
  button and `fleeto-patch: restart no-answer` when the bar ran out; also `fleeto-patch: restart waiting <due time in UTC> <minutes left>`
  every time the cards show, and `fleeto-patch: restart no-card <reason>` (`nobody-signed-in`, `no-display`, `failed`) when the notice of the
  operating system was shown instead. The history of the deployment shows them as steps after the updates ("The user postponed the restart
  by 30 minutes; without another answer it restarts at 2026-11-30 14:30 UTC. 1 h 30 min left to postpone.", "Restarted when the countdown of
  the restart notice ended without an answer."; built 2026-11-30: a step names its time in UTC in its text, because the history has one time
  per step). While the job runs, the workers read only the end of its output for these lines, so the Patches tab shows *Waiting for an
  answer* or *Restart postponed* with the time it restarts (`PatchDeploymentTargets.RestartDueAt`), and Fleeto follows a deployment that may
  restart a day longer. Never the name of the user who clicked: the people at the endpoint are not Fleeto users, and their names are
  personal data the restart does not need.
- **The job stays running** while the restart waits, so the deployment shows *Restart pending* and a technician sees why. The wait runs
  outside the four job slots (built that way in alpha.13: a restart put off for hours never holds up scripts and tasks), and the agent
  refuses another installation while a restart after updates waits ("The endpoint waits for its restart after earlier updates").

### 17.4 Server and UI

- **Patch policy dialog** (engine Fleeto, restart on): "Restart without an answer after" (minutes, the answer time), "Let the user
  postpone the restart by at most" (hours and minutes, 0 is off), the texts, and a line with the latest restart ("The endpoint restarts at
  the latest 2 h 15 min after the updates are installed").
- **Patches tab and deployment history**: *Restart postponed until 14:30, 1 h 30 min left* while it waits, *Waiting for an answer, restarts
  at 14:45* while the bar runs, and the steps of §17.3 afterwards. `PatchDeploymentTargets` gains `RestartPostponed` (a bool, default false),
  `RestartDueAt` and `RestartPostponeLeftMinutes`, while `Restart` stays `Restarted` as the notice waits (built 2026-11-30: no new stored
  value of the enum, because the previous release reads `Restart` as an enum and would fail on an unknown value after a rollback; the state
  "postponed" is derived from the bool, as "Partly installed" is derived).
- **No new permission and no audit entry of its own**: the postpone is part of the job and its output; changing the policy is audited as
  every policy change.
- **Public API**: `restart` of a target in `GET /api/v1/endpoints/{endpointId}/patch-deployments` gains the value `postponed` in `API.md`;
  the new policy fields join the patch policy entry of `API-WAITLIST.md`. Both in the commit that builds it.
- **`CLAUDE.md`** (Patch management, Restarts): "with the notice first; the user can postpone it within the limit of the patch policy, never
  past a day, and without an answer the endpoint restarts when the countdown ends", in the same commit.

### 17.5 Security

- The card runs as the user and can only ask for what the signed job allows: postpones from the fixed list, never past the latest restart
  that the signer and the agent both bound. A program running as that user can press Postpone just as the user can; it cannot put the
  restart off past the limit, which is the same position as `shutdown /a` today. The agent never waits for the card (0.9.1), so
  suspending the program does not stop the countdown either.
- No new input reaches a command: the restart command and its message in the final minute are fixed, the policy texts are drawn as plain
  text and cut, and the card answers with one of two words and a number from the list.
- Servers keep their rule (the notice when the policy asks for it, and the policy decides whether it can be postponed); workstations keep
  "the notice is never skipped" (§5). *Changed 2026-12-16*: a server gets a warning without postponing, or the final minute alone (§17.8).

### 17.6 Tests and build

- **Go**: the layout of the card with the dropdown as a pure function, the texts and their fallbacks, the timing as pure functions (what is
  left, the durations that fit, `ShowAt` and `DueAt` capped at `LatestAt`, 120 postpones of 1 minute and 1 hour plus 2 of 30 minutes within a
  limit of 2 hours, a late answer that leaves less), the dropdown (opening, keys, Escape never postpones, the shortest chosen first), the
  answers that are ignored (old `DueAt`, a duration that does not fit or is not in the list, restart now with two users on a server, accepted
  on a workstation), the restart without an answer, recovery from the record after an agent restart during a postpone and
  during the bar, the fallback when the card cannot start, the bounds in `patch/validate.go`.
- **C#**: `PatchPolicyRules.Validate` (ranges, the 24-hour sum, refused for engine Action1), the signer composing the fields from policy and
  deployment, the step and state derivation of a postponed restart, the API document test.
- **Test VPS**: a round on the Windows 11 workstation with a signed-in user: postpone by 1 hour and twice by 30 minutes until nothing is
  left; let the bar run out without an answer; restart now, also with two users signed in; the Windows Server with two RDP users (no Restart
  now); the agent updated while a restart is postponed; the dropdown at 150 % scaling; an Ubuntu desktop with X11.
- **Order**: one step, in a new alpha of 0.9.0 before the release.

### 17.7 Decisions (2026-11-30)

Taken with the developer on 2026-11-30, on the proposal of the same day:

1. Existing patch policies get no postponing (limit 0); a new one starts with an answer time of 15 minutes and a postpone limit of 2 hours.
2. The durations of the dropdown are fixed in code: 1, 5, 15, 30 minutes and 1 hour; the shortest is chosen first.
3. The title and button labels are configurable per policy now, like the consent prompt.
4. A deployment by hand has a switch to forbid postponing; postponing is allowed by default.
5. *Changed*: on a workstation Restart now is always shown; on a server only with one signed-in user.
6. Built in a new alpha of 0.9.0, before the release.
7. The dropdown is drawn in the style of Fleeto, like the rest of the card (§17.3).
8. The latest restart is fixed (answer time plus postpone limit after the updates), so the time a card stands open counts against what is
   left (§17.3).
9. *Changed 2026-12-02*, after the test VPS: Restart now restarts at once instead of after the final minute (§17.1).
10. *Changed 2026-12-16*: servers no longer get this notice, but the warning of §17.8.

### 17.8 The warning of a server (decided 2026-12-16)

Asked by the developer on 2026-12-16, after a deployment by hand on a Windows Server with several signed-in users: the Patches tab said
*Waiting for an answer* for two hours, while the card offered nothing to answer (no postponing, and no Restart now with more than one user).
On a server the users are not the ones who decide when it restarts; the technician or the policy does. So a server gets one of two things,
and workstations keep §17.1 unchanged:

- **Warn signed-in users before the restart** (the switch `RebootMessage` of the policy, and a switch of the same name on a deployment by
  hand, `PatchDeployments.WarnServerUsers`, default on): the card of Fleeto shows the title and message of the policy, a bar and "Restarts
  in 14:32", and one button, **OK**, which hides it so the user can go on working. It shows again 15, 10 and 5 minutes before the restart
  (those that fall inside the warning), never on top of other windows; the final minute is the notice of the operating system, as on a
  workstation. The warning lasts `PatchPolicies.ServerWarningMinutes` (5 to 240, default 15, policies before it 15) from the installation
  to the restart; a deployment by hand takes it from the endpoint's patch policy of engine Fleeto, or 15 minutes without one. Nobody can
  postpone the restart of a server or restart it now.
- **Off**: the server restarts after the final minute of the operating system alone, whether somebody is signed in or not (rounds did this
  before; a deployment by hand used the answer time of the policy).

How it is carried:

- The signer sets `restart_warning` on the signed job (`agent.proto`, field 15) only for a server, with `restart_notice_seconds` the warning
  minus the final minute and no postpone limit (`PatchRounds.ServerNotice`). An agent before 0.9.0-alpha.25 ignores the field and shows its
  notice without postponing for that time; an agent that gets the field for a workstation ignores it.
- The agent shows the card on every session as in §17.3 (also on sessions that sign in later), ignores any answer, and writes
  `fleeto-patch: restart warning <restart>` with the moment of the restart, once. Without a session that can show it: `no-card <reason>
  warning` and the notice of the operating system, as in §17.3.
- The workers store the moment as `RestartDueAt` with no minutes left; the Patches tab shows *Restart announced, signed-in users are warned,
  restarts at 22:53* instead of *Waiting for an answer*. The history says "The signed-in users see the warning of Fleeto; the server
  restarts at …" and "Restarted when the warning of Fleeto ended."
- The patch policy dialog shows the part for workstations (answer time, postponing, button labels) and the part for servers (the switch and
  the warning time) according to whom the policy is for; the message and title count for both. The deploy dialog shows the switch for
  servers on a server, and both switches for a selection.
- Tests: the card model and layout of a warning (OK only, the reminders, never kept on top), the agent ignoring answers and restarting after
  the final minute, the rules of `PatchRounds` for rounds and deployments, the signer, the parsing of the line and the policy validation.
- Public API: `serverWarningMinutes` on the patch policy and `warnServerUsers` on starting a deployment, both on `API-WAITLIST.md`.

### 17.9 Nobody signed in (decided 2026-12-16, built 2026-12-18)

In the server round of 2026-12-15 endpoints with nobody signed in still waited out the answer time, up to 2 hours, for an answer nobody could
give. So when no card could be shown as the restart first comes due, the agent asks whether anybody is signed in at all:

- **Nobody**: the endpoint restarts after the final minute of the operating system, on a workstation and a server, in a round and in a
  deployment by hand. The output says `no-card nobody-signed-in`, as before.
- **Somebody, but no card can be shown**: unchanged, the notice of the operating system follows the answer time.
- **Somebody** is broader than the list of signed-in users of the endpoint, which holds active sessions only: on Windows every session that
  has a user token, so also a disconnected remote desktop session or a user who switched away; on Linux every session of systemd-logind of
  class `user` that is not closing, with root and SSH. Such a session can hold unsaved work, so it keeps the answer time, with the reason
  `no-display`. When the agent cannot tell, it waits too.
- A user who signs out while the notice runs or after postponing changes nothing: the countdown runs on.

## 18. Searching again, and Windows versions (decided and built 2026-12-14)

Asked by the developer on 2026-12-14 after two endpoints on the test VPS, and built the same day. Separate tests on the VPS were
dropped as a condition for the release by the developer on 2026-12-14; taken up again when a problem turns up.
Not proven yet: that the Windows Update Agent installs a real feature update through its API. What each one showed:

- **A Windows server** installed five updates, among them Office 2007 SP3, and then reported two Office updates of 2013 and 2015 as
  missing. Most likely they apply only once the service pack is installed. They are not a fault, but they wait for the next round.
- **A Windows 11 workstation** stayed on 24H2 past its end of support (2026-10-13). Its rounds of engine Fleeto failed because a group
  policy named a WSUS server that could not be reached (`0x80240438`), so it got no updates at all; that Fleeto skips feature updates was
  not the cause. It did show that a feature update is only visible as one more missing update.

### 18.1 Searching again after an installation (Windows, servers and workstations)

- Only for `ALL_MISSING`: a deployment of chosen updates installs exactly those.
- After a pass that installed something, the agent searches again and installs what the same filter of the signed job selects, up to
  **3 passes** per job. It stops earlier when nothing new is selected.
- It also searches after the restart, because some updates only apply then. Without a permitted restart (`NEVER`) it does not; the next
  round installs the rest.
- An update that was tried in this job, succeeded or failed, is never tried again in it, so a failing update cannot cause a loop.
- The passes share the timeout of the job. A further restart follows the rules of §5 and §17 like the first, with the notice.
- Feature updates are never part of a pass. The output names every pass and what it found.

As built (`PatchInstallJob.max_passes`, `repeat_filter`; `install_wua.go`, `jobs/patch_install.go`):

- fleeto-signer sets 3 passes for everything missing on Windows, by hand and for a round. An older agent does one.
- A round with filters or a wait after release installs a list of update ids that only knows the last scan. The later passes get the
  filters of the policy instead (`PatchRounds.RepeatClassifications`, `RepeatReleasedBefore`), never wider than that list; a policy whose
  update types are no classification of the Windows Update Agent (only "Unknown") does one pass.
- No pass starts while a restart is required: it waits for the restart, and without a permitted one the next round does the rest. No pass
  starts within 10 minutes of the timeout, which counts from the start of the job.
- The passes done and the updates tried are kept with the job over the restart. After it the agent verifies the signed job again before it
  continues, and continues at most once per restart, so a crash cannot repeat it.
- Every restart has its own notice and its own latest moment (§17). A failing search in a later pass is written in the output and does not
  make the installation fail.

### 18.2 A Windows version without support

- The Patches tab says that the version of the operating system no longer gets security updates, or until when it does, from the dates of
  the End of life report (`VULNERABILITIES.md` §12). A paid extension counts as it does there.
- A new check for monitoring templates, evaluated by the workers: the days until the end of support, with a warning and a critical
  threshold. It opens an alert, which the report, made on a schedule, does not.
- For servers and workstations, and for every operating system the End of life report knows.

As built: the tab warns for every managed endpoint, whoever patches it, within the period of the report ("ending soon"). The check is
**End of life** (`end_of_life`, warning 90 and critical 30 days by default, negative after the end), written by `EndOfLifeService` every 4
hours and after "Refresh now". An extension that is marked, or Ubuntu Pro, already counts before the end. An operating system without a
known date gets no result and loses an earlier state (a date the source gave before and now leaves out stays known); while the dates were never fetched nothing is judged. No monitoring template gets
the check by itself.

### 18.3 Scans that keep failing

The patch state alert opened when no scan read the updates for 7 days while the endpoint was online (`PatchScanWriter.AlertAsync`).
Two changes, built as `PatchScanRules.FailingAfter`:

- A scan that keeps failing opens it after **2 days** instead of 7, with the cause. An endpoint that simply was not scanned keeps 7 days.
- The alert no longer resolves because the endpoint goes offline. It did, with the reason of a fresh scan, and opened again when the
  endpoint was back, so a workstation that is switched off every evening opened it every day. Only a scan that read the updates resolves it.

- A first scan that **never arrives** opens it too (decided 2026-12-14): a Windows endpoint whose configuration was never signed again
  stayed on "Not scanned yet" without an alert. The sweep gives an endpoint whose engine is *Fleeto*, with an agent that scans, a patch
  state that only records since when Fleeto waits (`ScanFailingSince`, `EndpointPatchState.WaitsForFirstScan`); web and the API show it
  as no state, and no count includes it. The alert opens after the same 2 days, and only once the agent has been connected for 2 hours
  (`PatchScanRules.FirstScanGrace`), because the agent scans at a random moment in its first hour. A first scan that fails does not
  resolve it. The "Scheduled patching" check now counts for such an endpoint as well, from when its patch policy applies.

Still to check on the VPS: whether the alert opened for the workstation above, and who was notified.

### 18.4 A feature update by hand, workstations only

- Neither web, the signer nor the agent refused a feature update that was chosen by hand, on a server either. It is a rule now, enforced
  in all three (`PatchRules.FeatureUpdateProblem`, `PatchInstallJob.feature_update`). An endpoint that is a server by its class or by the
  name of its operating system is a server here, so overriding the class opens nothing; the agent looks at Windows itself.
- **Workstation**: allowed, alone in its deployment, after a confirmation that says it replaces the Windows version, can take an hour or
  more and needs a restart.
- **Server**: refused, with the reason (§18.5).

### 18.5 Servers

Windows Server has no yearly feature update like Windows 10 and 11, but Microsoft does offer one through Windows Update: the in-place
upgrade of Windows Server 2019 and 2022 to 2025, as an optional update with the classification Upgrades (`DeploymentAction=OptionalInstallation`).
In November 2024 patch management tools installed it on servers unasked. Microsoft paused the offer at some point; its state today was not checked. It is another
product version with its own license, and Microsoft advises against an in-place upgrade of a domain controller. So:

- Fleeto never installs it on a server, by a round or by hand. The existing rule already keeps it out of every round and of "all missing
  updates"; the tests get a case for it.
- It does not count as a missing update, or a fully patched Server 2019 or 2022 is never up to date. The same holds on a workstation: the
  Patches tab shows it apart as "Feature update available", and the "Missing updates" check leaves it out. A version that is too old is
  found by the End of life check instead (§18.2).

### 18.6 Feature updates by a patch policy (built 2026-12-14)

An option of its own on a patch policy of engine Fleeto, off by default and never implied by "all updates": the **highest version** a round
may install (such as 26H2) and a **wait after its release** (0 to 365 days, default 30), apart from the wait for other updates. The rule is
`FeatureUpdateRules`, judged by the workers, again by fleeto-signer, and by web for the note on the Patches tab.

- **Workstations only**, by the rule of §18.4; a policy that is for servers cannot switch it on.
- **Only the same Windows**: 10 never becomes 11 by a round, and an LTSC edition is left alone. A version Fleeto cannot read from the title
  of the update is not installed.
- **The wait counts from the release of the version**, from the dates of the End of life report (`EndOfLifeReleases.ReleasedOn`), because
  Microsoft publishes a version again with newer contents and the date of the update would move along. Without that date it is the date of
  the update, or when Fleeto first saw it.
- Names the policy leaves out count here too; its update types and severities do not.
- **Alone, after the other updates of the round**: the same occurrence gets a second deployment (`PatchDeployment.FeatureUpdate`) with the
  workstations that are offered an allowed version. Its job is written when the other installation ended on that endpoint, within the retry
  window. An endpoint with a policy that runs once a month has other updates every month, so "only when nothing else is missing" would never
  come. A failed update does not hold it; updates that were not installed at all, or a restart that is still needed, do.
- **At most 3 attempts** per endpoint within 90 days, because an upgrade that fails after the restart rolls back for an hour. A success
  counts too: while the version is still offered, it did not last. The tab then says so, and deploying by hand stays possible.
- The signer picks the version itself from the last scan and signs one update with `feature_update`, with the restart of the policy and at
  least 4 hours. Agents that install by §5 need no update for it.
- **The agent judges the update by its own title** (after 0.9.1, `PatchInstallJob.feature_update_limits`): the same Windows, a version up to the
  highest one of the policy, and no name the policy leaves out. Anything else is refused with the reason in the output, so a wrong scan on the
  server never becomes another Windows. An agent older than this goes by the identity alone. The wait after the release of the version stays
  the word of the server, from the dates of the End of life report. A feature update by hand carries no such limits.
- The counts of the last round and the "Scheduled patching" check look at the other updates only.
- The update type "Feature Updates" stays a filter of Action1: `WindowsUpdateType` gives it to the classification Feature Packs, while a new
  Windows version is "Upgrades".

## 19. Following a scan, and scans that hang (decided and built 2026-12-14)

For `v0.9.0-alpha.21`. Checked on the test VPS by the developer (2026-12-18).

### 19.1 What was wrong

Found on the test VPS with `0.9.0-alpha.20`, and by reading the code:

- The agent ignores a "Scan now" in four cases (not managed, scans not on, a scan started less than 15 minutes ago, an installation runs)
  and only writes that in its own log. `PatchScanRequestView.IsPending` has no end after delivery, so the tab says "Scanning" with the
  button off until a scan arrives or the request is deleted after a day. LP-DW-07 showed it while it was offline.
- A scan is stopped after 15 minutes (`ScanTimeout`). On Windows the search itself cannot be stopped: it runs on inside the agent and its
  result is dropped, so an endpoint that always needs longer never has a scan that succeeds.
- A search of Windows Update that hangs keeps `wuaBusy` set until the agent restarts. Searches cannot pile up inside the agent, but every
  later scan reports "The previous Windows Update search has not finished yet", and an installation fails after waiting 15 minutes.
- A scan that a shutdown interrupted is not repeated: the next one is due 6 hours after its start. After a power cut the server hears nothing.

### 19.2 The rules

1. **The agent always answers.** A new message `PatchScanStatus` says: running (with the time since the start), refused (with a reason from a
   fixed list), or idle. It is sent when that changes and after every connect, never on a timer. There is no progress in percent: the Windows
   Update Agent offers none for a search, so the tab shows steps and the elapsed time.
2. **Every scan ends.** A scan may take 2 hours (`ScanTimeout`); then it is stopped for good and reported as failed. Being connected proves
   that the agent lives, not that Windows Update makes progress, so no sign of life ever extends this limit. From 60 minutes the tab says
   that it takes unusually long. A scan of 70 minutes succeeds.
3. **The search of Windows Update runs in a process of its own**, which the agent can end. A new scan starts only when the earlier process is
   gone, so nothing piles up and a search that hangs no longer blocks later scans. The process logs every step (services read, each
   search sent and answered, the updates read, the restart state) with its seconds, and the agent writes them to its log; when it ends a
   search at the limit, the last step says where it stopped. The process writes its report as soon as it is ready and ends, without
   closing the session of the Windows Update Agent first: releasing its objects and `CoUninitialize` can wait on the service, and a
   report that is ready never waits for them (2026-12-15, after the event log of Windows Update on NUC, on the test VPS, seemed to show its searches
   answered within minutes while every scan ran to the limit).
4. **An interrupted scan is repeated once**, 5 to 15 minutes after the agent started. The first interruption is not reported as a failure; when
   the repeat is interrupted too, it is, and the normal schedule of 6 hours applies again. So an endpoint never scans in a loop.
5. **After 2 hard stops in a row** the problem of the scan says that Windows Update does not answer, with the next step, and scheduled scans
   run once a day until a scan ends by itself. "Scan now" stays possible. The patch state alert of §18.3 is unchanged (2 days).
6. **An installation goes first**: it stops a running scan instead of waiting for it, because it searches again itself and a scan follows it.
7. **Never**: ending an installation that runs, or restarting the Windows Update service by itself. Both can damage or interrupt Windows.

### 19.3 What the Patches tab shows

| Situation | Text (in English in the UI) | "Scan now" |
|---|---|---|
| Asked, not delivered | Asks the agent as soon as the endpoint is online, within 15 minutes (as today) | off |
| Delivered, no answer yet | The agent received the request | off |
| Running | Moving bar, the elapsed time and how long the last scan took | off |
| Running for more than 60 minutes | The same, with: takes longer than usual, for example by a slow connection; the page can be closed | off |
| Running, endpoint offline | The endpoint went offline during the scan; the result follows when it is online again | off |
| Interrupted, endpoint online | The scan was interrupted; the agent scans again within 15 minutes | on |
| Refused | The reason and what follows, such as: an installation runs and a scan follows it | on |
| Stopped after 2 hours | The problem of the scan, as any failed scan; the earlier list stays | on |
| No answer within 20 minutes of delivery | The agent did not answer (an agent older than this version, which stops a scan after 15 minutes) | on |

The outcome of a request stays on the tab for an hour. A result that arrives later is always processed. The tab shows scheduled scans the same way. The limit of one request per 15 minutes stays.

### 19.4 Design

- **Protocol**: `AgentMessage.patch_scan_status` = `PatchScanStatus { state, reason, request_id, elapsed_ms }`, with enums for state and reason.
  An idle agent that will repeat an interrupted scan says so with the reason `INTERRUPTED`; the server does not guess it. A request
  that arrives while a scan runs joins that scan. The server sets the start from its own clock minus `elapsed_ms`. A gateway of the previous release ignores a message it does not
  know (`AgentSessionManager`), so an image rollback with newer agents works.
- **Agent, all platforms** (`patch/manager.go`): `Request` returns the reason as a code; a status is queued on every change and after Hello. The
  agent state keeps, next to the last start, whether that scan ended, whether it was a repeat, and the hard stops in a row. The status
  goes after the spooled reports, so a scan that ended is never taken for one that was lost. "Scan now" may repeat an interrupted scan
  within the 15 minutes between scans.
- **Agent, Windows**: a hidden command of the agent's own binary (`fleeto-agent patch-search`, not in the help) does the search of
  `scanWUA` and writes the `PatchScanReport` to its standard output. The agent starts it from its own path with the one switch for drivers,
  in a job object with `KILL_ON_JOB_CLOSE` as `jobs/exec_windows.go` has, at low priority, caps the output and validates the report as
  before. It also ends itself when its standard input closes, which covers the moment before it is in the job object. It ends with the agent, so it never holds the binary during an agent update; `Close` waits until it is gone.
- **Agent, Linux**: apt and dnf are processes of their own already and get SIGTERM at the limit; only the limit changes.
- **Before an installation** (`BeforePatchInstall`, `Manager.StopForInstall`): the running scan is stopped and waited for, at most a
  minute. The search of an installation on Linux has a limit of its own, 30 minutes instead of 15.
- **Installations on Windows** search in the process that installs (§21), because the updates it finds are installed in the same session.
  The agent never ends that process, so a search in it that hangs still needs "Recover agent".
- **Data**: a table `PatchScanStatuses` (`EndpointPatchScanStatus`), one row per endpoint (`EndpointId`, `ClientId`, `Phase`: Idle,
  Running, Refused or Interrupted, `Refusal?`, `RequestId?`, `StartedAt?`, `UpdatedAt`), written by the gateway on a change only. Storing a
  report sets it to idle in the same transaction; an idle agent never clears a refusal. The duration of the last scan is `PatchScans.DurationMs`. The migration only adds; the grants, the client scope
  and `EndpointMoveSql` (the row goes along with the endpoint) are decided with it: web reads, the gateway writes, and the row goes along.
- **Server side of the limit**: a row that is running for more than 2 hours and 15 minutes while the endpoint is online counts as no answer.
- **Web**: one pure rule (`PatchScanProgress` in Core) turns the request, the status, the last scan and whether the endpoint is online into a
  row of §19.3; the tab only draws it, and updates live over the existing `fleeto_patch_requests` notification.
- **Security**: the status is shown and decides nothing else. The gateway accepts it from the certificate of a managed endpoint only, with
  values from the enums, and takes at most 60 per connection in 10 minutes. Nothing a user types reaches the search process.

### 19.5 Build plan (built and checked)

1. **Agent**: limits, reason codes, repeat after an interruption, once a day after 2 hard stops. Tests in `manager_test.go` with the fake clock.
2. **Agent, Windows**: the search process and an installation that stops a scan. Tests with a fake process that hangs, crashes, writes too much
   or writes nonsense, and that nothing is left after a stop; one whose closing hangs after its report still delivers it, and the log
   of one ended at the limit names its last step.
3. **Protocol, gateway and database**: message, table, migration, grants, move. Tests for every change, an interrupted scan, an agent-only
   endpoint, another client, and an agent that sends too many.
4. **Core and web**: `PatchScanProgress` with a test per row of §19.3, then the tab. `PatchScanRequestView.IsPending` goes.
5. **Documents**: §4 and §7 here, `ARCHITECTURE.md`, `CHANGELOG.md`, the "Scan now" row of `API-WAITLIST.md`.

Done when, on the test VPS: a refused request says why at once; a scan shows its time; a laptop that is shut down during a scan scans again by
itself after it starts; and a search process that is held up by hand is gone after the limit (shortened for the test) and the next scan works.

### 19.6 Left out

- A button that restarts the Windows Update service, for a technician, by a signed job. Wanted later when hard stops turn up in practice.
- A limit on the search of an installation (§19.4).

## 20. A round that a shutdown interrupts (decided and built 2026-12-14)

For 0.9.0. Seen on the test VPS in the round of 2026-12-16: LP-DW-05 installed the rest in a second attempt; LP-DW-03 and LP-DW-04 had nothing left.

### 20.1 What was wrong

LP-DW-05 on the test VPS, 2026-12-14, with an agent before `0.9.0-alpha.19`: the job of its round ran from 11:01 to 11:05 and reported 9 of 9 updates as
not installed, the downloads with `0x8024001E` (the Windows Update service stops) and the installations with `0x8007045B` (a shutdown is in
progress). The System log of Windows shows the restart at 11:05:07. So nothing was wrong with the updates, but:

- The tab said "9 of 9 updates could not be installed. The output of the job says why." The cause is only in the codes of the output.
- The round was over. The endpoint waits for the next one: two days here, a month with a monthly policy.
- The outcome depends on a race. When Windows Update answers before the agent is stopped, the job is *Failed*, as here; when the agent is
  stopped first, or the power fails, it is `interrupted` and the target *Unknown* ("The agent stopped while it installed").

A laptop that is closed or restarted during its round is ordinary use, so this comes back.

### 20.2 The rules

1. **An interruption is named, not counted as failed updates**: "The endpoint shut down or restarted while updates were being installed."
   This holds for a deployment by hand too.
2. **A round is tried once more after a shutdown**, on that endpoint only, within the retry window of its patch policy (`RetryHours`, the
   window that already gives an endpoint that was off its round later). No new setting.
3. **Only after facts**: the agent saw that the endpoint started again after the installation began, and a scan made after that start read
   the updates. When only the agent stopped and the endpoint did not restart, nothing is tried again: the package manager may still be at
   work (§5, Recovery after a start). A scan with a problem, such as an interrupted dpkg, stops it too, and the problem says the next step.
4. **It is a new job, never the old one again**: the workers write it, fleeto-signer judges everything again as for the first (policy on,
   engine, tier, what the policy selects now), and the agent searches again. Robustness in `CLAUDE.md` keeps its meaning: one job runs once.
5. **Once.** A second interruption ends the round for that endpoint; the next round does the rest. So no endpoint installs in a loop.
6. **Nothing left is a success**: when the scan finds nothing the policy installs, the target becomes *Succeeded* without a second job.
7. **Never for a feature update** (§18.6). An interrupted one counts as one of its 3 attempts, and the next round offers it again.
8. **Restarts are unchanged**: the second attempt follows §5 and §17, with the notice on a workstation.

### 20.3 What the user sees

| Situation | Text (in English in the UI) | State |
|---|---|---|
| Interrupted, the agent is not back yet | Running, with the endpoint shown as offline (as today) | Running |
| Back, waiting for the scan | The endpoint restarted while updates were being installed. Fleeto tries once more after the next scan. | Pending |
| Off for longer than the job lasts | The endpoint did not report the end of its installation yet. The result follows when it is online again. | Running |
| Second attempt | Second attempt, because the endpoint restarted during the first. | Running |
| Ended well | Installed in a second attempt, because the endpoint restarted during the first. The history shows both attempts. | Succeeded |
| Nothing left after the scan | The endpoint restarted while updates were being installed. The scan after it found nothing left to install. | Succeeded |
| Interrupted again, or the window passed | The endpoint restarted while updates were being installed, and the second attempt was interrupted too (or: the retry window passed). The next round installs the rest. | Unknown |
| A deployment by hand | The endpoint restarted while updates were being installed. Start the deployment again for what is still missing. | Unknown |

The "Scheduled patching" check is unchanged: only a success counts, so an endpoint that is interrupted in every round still opens its alert.

### 20.4 Design

- **Agent, seeing the shutdown** (`install_wua.go`, `jobs/patch_install.go`): an update that fails with `0x8007045B` is a sign that Windows
  shuts down. `0x8024001E` alone is not: the service also stops for other reasons. With that sign the agent does not complete the job yet. It
  leaves the record open, as for a restart it asked for, and starts no further pass. If the agent still runs 10 minutes later the shutdown was
  cancelled, and the job ends as *Failed*, as today. After any other failed installation the agent waits 5 seconds for its own stop, which
  covers Linux and a package manager that fails a moment before the agent is stopped.
- **Agent, after the start** (`recover` in `jobs/manager.go`): the start of the job now keeps the boot time next to it. With a newer boot time
  the job completes as `interrupted` with the new field `JobCompletion.interruption = ENDPOINT_RESTARTED`; without one with `AGENT_STOPPED`.
  This covers a clean shutdown, a crash and a power cut alike, on Windows and Linux. An agent that is stopped no longer answers the job at
  once: it keeps what the installation wrote (`interrupted.json`) and answers after its start. The scan after a restart starts when the server
  acknowledged the result, so it is always received after the interruption.
- **Sleep and Fast startup** do not end the agent, and the boot time stays the same, so the installation goes on afterwards. To prove on a
  laptop while building.
- **An older agent** sends no such field and behaves as today: no second attempt, and only the old message. Nothing is guessed from the codes.
- **Gateway**: stores the field with the result (`Jobs.Interruption`, null or one of the two). A job that was marked *Lost* after its timeout
  while the laptop was off overnight already takes its real result later (`CompleteJobAsync`).
- **Data**, only additions: `Jobs.Interruption?`; `Jobs.PatchAttempt` (default 1); `PatchDeploymentTargets.InterruptedAt?`. The steps of the
  second attempt follow those of the first in the history, after a line "Interrupted". The unique index on `Jobs.PatchDeploymentTargetId` becomes one on the target and the attempt, with a
  check constraint of 1 or 2. `TR_Jobs_PatchAttempt` lets only the workers write a second
  attempt, after an interrupted first job of a round; `TR_Jobs_PatchAttemptBinding` freezes the attempt and lets only the gateway write the
  interruption. No new value for a state column, because the previous release cannot
  read one it does not know.
- **Workers**: `FleetoDeploymentService` keeps the target of a round open when its first job was interrupted by a restart, with `InterruptedAt`,
  and does the same for a job that is *Lost* without a result while the retry window is open, because the laptop may only be off. One pure rule
  (`PatchRounds.JudgeSecondAttempt`) decides between wait, start, done and give up from the job, the last scan, the policy and the clock.
  `PatchRoundService` writes the second job and then points `JobId` at it. Until then `JobId` stays on the first job, so after an image
  rollback the previous release ends the target as *Unknown* instead of writing a job twice. `FollowUntil` of a round already counts from the
  end of the window, so it has room for the second job. The feature update of the same round waits as it does now, because the target is still open.
- **Signer** (`JobHandler`): attempt 2 only for a target of a round that is no feature update, whose first job ended as `interrupted` by a
  restart of the endpoint, and with a scan received after that. It reads this from the database, not from the new job.
- **Moving an endpoint** stays refused while the target is open (`EndpointMoveSql` looks at *Pending* and *Running*).
- **Security**: the interruption is only the word of the agent. A false one gives at most one more installation of updates the policy installs
  anyway, within its window, so it opens nothing.
- **Audit**: the second job is audited as the first, with its attempt. **API**: the row of the rounds in `API-WAITLIST.md` gets the attempt and
  the interruption.

**Not chosen: the agent continues the same job after the start**, as it does after a restart it asked for (§18.1). It needs less, but the
timeout of the job counts from its start (4 hours by default), so a laptop that is closed in the evening would still lose its round, and a
policy that was switched off meanwhile would not be looked at again.

### 20.5 Build plan

1. **Protocol and agent**: the field, the boot time with the start, the sign of a shutdown, a cancelled shutdown. Tests with a fake session and
   a fake boot time: failed before the stop, stopped first, power cut, only the agent restarted, cancelled shutdown, Linux.
2. **Database and gateway**: migration, index, trigger, the result stored, a late result after *Lost*.
3. **Core, workers and signer**: the rule with a test per row of §20.3; the signer refuses a third job, a second one for a deployment by hand, for a
   feature update, without an interruption or without a later scan; the previous release on the new schema.
4. **Web**: the texts on the Patches tab and both attempts in the history.
5. **Documents**: §5 and §7 here, `ARCHITECTURE.md`, `CHANGELOG.md`, `API-WAITLIST.md`, the rule in `CLAUDE.md` (Patch management).

Done when, on the test VPS: a laptop that is restarted during its round names the cause and installs the rest after its scan; one that is shut
down in the evening does so the next morning within the window; and a second interruption ends the round.

### 20.6 Decided with the developer (2026-12-14)

1. **In 0.9.0**, because without it a laptop can stay without updates until the next round.
2. **Deployments by hand** only name the cause. A technician started it on purpose and sees the result; a second installation without anybody
   asking would surprise.
3. **The second attempt starts right after the first good scan after the start**, usually within 15 minutes. The user is working by then, but the
   installation runs in the background and a restart always shows its notice on a workstation.
4. **Once per round.**

## 21. An installation on Windows in a process of its own (decided and built 2026-12-18)

**What was wrong.** On Hercules and WS-BCK-00 the agent ended in the same second as "patch installation ended" (event 7031), so the result it
already had was lost and the job became unknown. There was no crash report of Windows and the crash file was empty. Probable, not proven:
native code that the Windows Update Agent left in the process fails when the session is closed. The Go runtime writes such an
exception to standard error only, which a service does not have.

**The rules.**

1. The agent starts `fleeto-agent patch-install` (hidden, like `patch-search`) from its own path and hands the verified job and its options over on
   standard input. The process writes frames to standard output: the output of the job while it runs, then the result.
2. The process ends right after its result, without closing the session. A crash or a hang after the result changes nothing; one that hangs is
   ended after 10 seconds.
3. A process that ends without a result is a failed installation: "The installation process ended before it reported a result". What was
   installed shows in the scan that follows. Its standard error, with the trace of a crash, goes to the agent log.
4. **The agent never ends a process that installs.** When the agent stops it closes the standard input: the process then starts no installation.
   It ends with the agent (job object), as an installation inside the agent did, so §20 still holds and an agent update can replace the
   binary. Programs the process started itself are not in the job object.
5. Nothing of the job is decided in the process that was not signed: the agent verified the job, and only an administrator can start the
   command with effect.

Tests play the process in the test binary: output and result, a crash before and after the result, a hang after it, nonsense, a stop of the
agent. Open: an installation on a real endpoint, at best Hercules after its restart.
