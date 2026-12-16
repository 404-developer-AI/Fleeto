# Fleeto — Roadmap

> Planned versions and what each one delivers. Version rules are in `CLAUDE.md`
> (Versioning and changelog). Scope per version is a target, not a promise: a version
> ships when its items are done and tested, and items may move between versions. Dates
> are added only once a version is in progress.

## Current

Released versions, from 0.0.0 to 0.8.0, are described in `CHANGELOG.md` and `CHANGELOG-ARCHIVE.md`; this file keeps only
what is not released yet. The latest release is **0.8.0** (2026-11-04, `v0.8.0`): vulnerability reporting, the Proxmox and
Synology web interfaces, the dashboard designer, column layouts and the end-of-life report, tested through `v0.8.0-alpha.1` to
`alpha.16`.

**0.9.0** — in test: patch management by the Fleeto agent itself on Windows, Windows Server, Ubuntu, Debian, AlmaLinux and Proxmox
VE, next to Action1 (designed in `PATCHING.md`), with deployment tokens for Intune and Autopilot, moving an endpoint to another
client, recovering an agent and feature updates of Windows. Everything is built and runs on the test VPS, the latest build being
`v0.9.0-alpha.24` (2026-12-16); `CHANGELOG.md` (Unreleased) lists it. Released as `v0.9.0` once the developer approves it there
(decided 2026-11-05). To do before the release:

- [open] **1. Check `v0.9.0-alpha.21` on the test VPS** (installed 2026-12-14). LP-DW-07 got its first patch scan. Still to see: the first scan
  of LP-DW-03, which was offline, and a scan of NUC (client 304) that ends. With alpha.21 and alpha.22 its scans still ran to the limit of
  2 hours, while Windows Update seemed to answer within minutes (2026-12-15); the next alpha logs every step of the search and reports
  before it closes the session of the Windows Update Agent (`v0.9.0-alpha.23`). Check its agent log for "the Windows Update search" after its next scan.
- [open] **2. Test following a patch scan, and scans that hang** (built 2026-12-14, `PATCHING.md` §19) with `v0.9.0-alpha.21` on the test VPS: a
  refused request says why at once; a scan shows its time; a laptop that is shut down during a scan scans again by itself after it
  starts; and a search process that is held up is gone after the limit and the next scan works.
- [open] **3. Entra ID links for users limited to clients**: the rule says a user limited to clients is never linked to an Entra ID account
  (`CLAUDE.md`, Sign-in), but linking in `UserAdminService` does not check it (found 2026-12-14). Decide whether the rule still holds now
  that groups give the access (0.6.0), then enforce it with a test or change the rule.
- [open] **4. A round that a shutdown interrupts** (found on LP-DW-05 and built 2026-12-14, `PATCHING.md` §20): test it on the
  test VPS with `v0.9.0-alpha.22`. A laptop that is restarted during its round names the cause and installs the rest after its scan; one that is
  shut down in the evening does so the next morning within the window; and a second interruption ends the round.
- [open] **5. Release `v0.9.0`** after the approval of the developer on the test VPS.

The separate test rounds, the load test of patch scans at 10,000 agents and the captures of Debian and of a Proxmox VE host without a
subscription were dropped from this list by the developer on 2026-12-14: some were tested, the others are taken up again when a
problem or such an endpoint turns up.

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

- A code signing certificate for Fleeto Connect on Windows. Until Steaan has one, SmartScreen warns on its first run; its
  integrity comes from the signed release manifest (decided 2026-10-27; moved out of
  0.8.0 on 2026-11-04, because it waits on Steaan and blocks no release).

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
