# Fleeto — Roadmap

> Planned versions and what each one delivers. Version rules are in `CLAUDE.md`
> (Versioning and changelog). Scope per version is a target, not a promise: a version
> ships when its items are done and tested, and items may move between versions. Dates
> are added only once a version is in progress.

## Current

Released versions, from 0.0.0 to 0.9.1, are described in `CHANGELOG.md` and `CHANGELOG-ARCHIVE.md`; this file keeps only
what is not released yet. The latest release is **0.9.1** (2026-12-30, `v0.9.1`), the fixes of a security
review of all of 0.9.0. Before it came **0.9.0** (2026-12-22, `v0.9.0`): patch management by the Fleeto agent itself next to
Action1, the public status pages with their status host, deployment tokens for Intune and Autopilot, moving an endpoint to another client
and recovering an agent, tested through `v0.9.0-alpha.1` to `alpha.34`.

The version after 0.9.1 is not decided yet: it is chosen from "Not yet scheduled" below.

**Platforms**: Windows and Linux. macOS is not supported for now; it may come later when there is demand (decided
2026-09-15, see Later).

**Deployment**: Steaan runs every instance (SaaS, decided 2026-09-15); releases are GitHub Releases of the public
repository, with the images as private packages on ghcr.io (public since 2026-09-21).

Marker: [open] still to do. What is finished leaves this file.

## 1.0.0 — General availability

- Everything above complete, tested and documented, including the subjects under "Not yet scheduled": they are part of the
  v1 scope below and each one needs a version of its own before 1.0.0 (decided 2026-09-23).
- Product name, trademark and domain checks done.
- Pricing per managed endpoint decided.
- API field names frozen.

### Product scope (v1)

- One instance per customer with its own FQDN, installed and updated by `install.sh`
- Licensing per endpoint: agent-only (free) and managed
- Clients, sites, endpoints; client templates, monitoring templates, policies
- Dashboard with tiles, alerts and recent activity
- Endpoint inventory (hardware, OS, software, patch level) per site
- Checks with per-check intervals (seconds → monthly), thresholds, maintenance windows; checks adjustable per endpoint, run now and
  reset; check history with charts
- Alerting with acknowledgement, hold, deduplication and escalation via email/webhook
- Script library + remote execution with output capture
- Remote control with two-way clipboard and file transfer, built in; remote background with terminal as SYSTEM, files, services and
  processes (file transfer inside remote sessions moved into 0.3.0 on 2026-09-16)
- Watchdog service that keeps the agent running and alerts when it cannot
- Patch compliance and deployment through Action1, or by the Fleeto agent itself where Action1 is not used (0.9.0)
- Log and event search
- **Notes**: markdown notes on managed endpoints, with author + timestamp, searchable, included in the audit trail (without the body); a
  Servicedesk ticket reference follows later (not yet scheduled, see below)
- Users, roles (built-in admin / technician / read-only and custom roles with permissions, 0.6.0), groups, 2FA
- Public REST API with scoped API keys and OpenAPI document
- Integrations: Action1, Sophos, Veeam, Proxmox, vCenter

What is explicitly out of scope for v1 is in `CLAUDE.md` (Product scope).

## Not yet scheduled

Wanted, but not in a version yet: the version is chosen once the open questions are answered. These subjects stay part of
the v1 scope above (decided 2026-09-23), so each one gets a version before 1.0.0.

- **The release date of Ubuntu updates is wrong** (found 2026-12-26, to pick up after the running security review): a new update can get a
  date years in the past. Seen on three Ubuntu 24.04 servers: `libheif` 1.17.6-1ubuntu4.12, published on 2026-12-23, counted as released on
  2024-03-05, so the "Missing updates" check went critical with "released 1025 days ago" days after a complete installation.
  - **Cause**: `UbuntuOvalParser` stores the day the CVE became public, not the day of the advisory, and keeps only the first USN of a CVE,
    also when a later one brought the fix (here USN-7952-1 instead of USN-9916-1). `PatchScanWriter.FindingsAsync` then takes the oldest
    date of every CVE under that USN, also of CVEs the update does not fix on the endpoint.
  - **Effect**: false alerts, the wrong advisory on the Patches tab, and a patch policy with a wait after the release (`InstallDelayDays`,
    `PatchRounds.Allows`) can install a new update without that wait.
  - **Direction**: count an Ubuntu update from the day Fleeto first saw it missing, until the real publication date of its advisory is
    available; show the USN that brought the fixed version. Check whether Debian and AlmaLinux have the same problem, add tests with a CVE
    that has two USNs, and correct `PATCHING.md` §4.

- **Microsoft Defender next to another antivirus** (asked 2026-12-18, not in a version yet): on Windows Server, Defender does
  not step back by itself when another antivirus (such as Sophos) is installed, so both scan in real time. Found on a server
  where the download of a cumulative update stopped halfway and every retry failed with a sharing violation (0x80070020).
  Starting point:
  - **Show it**: the agent reports the running mode of Defender (`Get-MpComputerStatus` AMRunningMode: normal, passive,
    EDR block, disabled) and the other antivirus products it finds; an endpoint with two real-time scanners gets a warning.
  - **Fix it from a policy**: a setting that puts Defender in passive mode (`ForceDefenderPassiveMode`) or turns it off when
    another antivirus runs, and back on when it is gone, so an endpoint is never left without one.
  - **Exclusions**: list the Defender exclusions per endpoint and flag the ones of software that is no longer installed (a
    previous RMM agent, for example); unused exclusions are holes in the protection.
  - Open questions: passive mode or off (passive needs Defender for Endpoint onboarding to mean anything), whether a
    restart is needed, and whether Fleeto should touch Defender at all when a group policy manages it.

- **Stronger proof between the containers** (from the security review of 0.9.0; accepted risks in `ARCHITECTURE.md` §5 until then):
  - an approval of a script that the approver proves to fleeto-signer directly, for example with a passkey, so full control of web
    cannot make one;
  - web checks the signature of a Microsoft token itself, so full control of the workers gives no session, also while Microsoft handles the
    second factor. Open question: how web gets the signing keys of the tenant without outbound access and without trusting the workers for
    them;
  - rotation of the keys of an instance (root key, signer key, web key, instance signing key and CA), with agents that accept a new
    signing key only with a proof that a leaked old key cannot give.

- **An alert in Fleeto for a web site or internet line of a status page that is down** (left out of 0.9.0): the page and its incident show it,
  but `Alert.EndpointId` is required, so an alert without an endpoint needs a decision of the developer first (`STATUS-PAGES.md` §2).

- A code signing certificate for Fleeto Connect on Windows. Until Steaan has one, SmartScreen warns on its first run, and only
  a technician who compares its SHA-256 with the release page on GitHub knows that it is the released program (`PROXMOX-WEB.md` §1; decided
  2026-10-27, confirmed 2026-12-28; moved out of 0.8.0 on 2026-11-04, because it waits on Steaan and blocks no release).

- The integrations other than Action1 (planned as 0.5.0, moved here on 2026-09-23): Sophos Central (endpoint health,
  detections), Veeam (backup job status), Proxmox VE and VMware vCenter (host and VM inventory and health), and
  integration health on the dashboard. The connector architecture and the rules they follow are in `CLAUDE.md`
  (Integrations) and `ARCHITECTURE.md` §9; Action1 is the worked example.

- Third-party applications on Windows (Chrome, Adobe, 7-Zip) by the Fleeto agent itself, left out of 0.9.0 on 2026-11-04
  (`PATCHING.md` §1): Action1 covers them today. Open question: whether winget, which runs per user, can be used reliably as SYSTEM.
  Also later: a limit per site for a round ("at most N endpoints of a site at once", for clusters).

- Windows endpoints in the vulnerability overview (left out of 0.8.0 by the developer on 2026-10-27): Action1 shows vulnerabilities
  with their CVEs per organization in its console. Open question: whether its API offers them, and with which permission of the
  credentials. If it does, the workers read them within the Action1 budget and the overview counts Windows and Linux endpoints per CVE
  together (`VULNERABILITIES.md` §9); until then the overview is Linux only and says so. For endpoints Fleeto patches itself (0.9.0)
  the CVEs of their missing updates are already known from the patch scans and can be used without Action1 (`PATCHING.md` §15).

- Logs, search and retention (planned as 0.6.0, moved here on 2026-09-23): log and event collection by the agent with
  full-text search under a second at 10,000 endpoints, retention policies per data type with continuous aggregates for
  the dashboards, and a global search across clients, sites, endpoints and notes.

- Point-in-time recovery (removed WAL archiving on 2026-09-16 until this exists): physical base backups (`pg_basebackup`)
  plus WAL archiving to the off-VPS destination, both encrypted like the nightly dump, a bounded spool on the VPS, and a
  restore procedure that is rehearsed. Open questions: how often a base backup runs, the storage it needs per instance, and
  the recovery point the customers need.

- Recording of remote control sessions and remote terminal transcripts (moved out of 0.3.0 on 2026-09-16; 0.3.0 keeps the
  audit per session, participant and action). Open questions: video or events only, storage per hour in PostgreSQL,
  retention, who may watch a recording.

- Servicedesk ticket reference on notes (moved out of 0.2.1 on 2026-09-15). **Not yet scheduled**: the developer works out
  with the Servicedesk team how both products should work together before anything is built. Starting point from
  2026-09-15, to be confirmed in that alignment:
  - an integration with the **Steaan Servicedesk**, configured in Settings, Integrations (URL and API credential, stored
    encrypted);
  - Fleeto fetches the ticket number through the Servicedesk API and shows it on the note as a clickable ticket number
    that opens the ticket in the Servicedesk;
  - open questions for the alignment: how a note finds its ticket (and whether the Servicedesk creates or links notes),
    whether the link goes one way or both ways (ticket to endpoint, alerts to tickets), which API the Servicedesk offers
    and how it authenticates, and how this relates to the Ticksy hook for alert-to-ticket under Later.
  - When built: the ticket reference on notes goes into the public API or onto `API-WAITLIST.md` in the same commit.

## Later (not planned for 1.0)

- macOS: not supported for now; it may come when there is demand (decided 2026-09-15). It would need an Apple Developer
  account for signing and notarisation, a launchd agent and watchdog, and the Screen Recording and Accessibility
  permission flow for remote control.
- Write access in the public API for the resources a technician can change in the UI: only when there is demand
  (decided 2026-09-15).
- Authenticode code signing of the Windows agent and watchdog binaries (decided 2026-09-15, 0.2.1); it comes next to
  the release manifest check, not instead of it.
- Wayland support on Linux.
- Synology DSM: the agent, the checks for a NAS and the Synology web interface shipped with 0.8.0 (`CHANGELOG.md`, `PROXMOX-WEB.md` §8).
  Still unknown: which of `/etc/systemd/system`, `/usr/local`, `/opt`, `/var/lib` and `/volume1` survive a DSM update, so whether the
  agent does (its units may have to move to `/usr/local/lib/systemd/system`), and what the auto block of DSM does after failed
  sign-ins through the web interface, which all come from `127.0.0.1`.
- Whitelabel beyond the FQDN: customer logo and product name in UI and email.
- Steaan management server: central issue, renewal and revocation of licenses, fetched by
  instances over an API; later also an overview of all instances and their versions.
- SNMP for network devices.
- Ticksy hook for alert-to-ticket.
- Mobile device management, network topology mapping: noted, not planned.
