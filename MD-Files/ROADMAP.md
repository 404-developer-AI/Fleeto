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
`v0.9.0-alpha.31` (2026-12-19); `CHANGELOG.md` (Unreleased) lists it. Released as `v0.9.0` once the developer approves it there
(decided 2026-11-05). To do before the release:

- [open] **Release `v0.9.0`** after the approval of the developer on the test VPS.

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

- **Public status pages** for the clients of a customer (asked 2026-12-16, taken up once `v0.9.0` is released): a page without
  sign-in, like the status page of Microsoft or Telavox, where a client follows the uptime of its servers, the virtual machines on
  them, its web sites and its internet line, with a history of 90 days, incidents and planned maintenance. Starting point:
  - **Fleeto measures, a separate status host shows.** Per client, a user names the components that are published ("Mail
    server", "Web site", "Internet line Ghent office"), each linked to endpoints or checks; host names, addresses and sites never
    reach the page. The workers push a snapshot once a minute to a status host outside the instance (another provider or a CDN),
    one way only: the status host holds no key to Fleeto. So no route without sign-in is added to fleeto-web, the page keeps
    working when the VPS is down, and a rush of visitors during an outage never reaches the instance.
  - **Never lie**: without a recent snapshot the page says that the monitoring is interrupted (wording below), never
    green. A running virtual machine is not a working service; a component should rest on a check of the service (HTTP(S) URL, TCP
    port) where there is one.
  - **Hosts and virtual machines**: the agent on a Hyper-V or Proxmox VE host reads the state of its virtual machines locally.
  - **Internet line**: every endpoint of a site going offline at once points to the line or the power of that site; a ping or TCP
    check from outside to the public address of the firewall confirms it. One VPS is one place to measure from, so a line
    counts as down only when a second place (the status host) agrees.
  - **Maintenance is managed in Fleeto only** (decided 2026-12-19) and appears as planned maintenance; a restart inside it is not
    downtime, one outside it is. Maintenance mode and the maintenance windows of a policy exist already. New: a single period
    planned ahead ("Saturday 22:00 to 02:00") and announced on the page, and a public text of its own, because the reason in
    Fleeto is internal and never published by itself.
  - **The status host** (decided 2026-12-19): one small VPS for all instances, at another provider than the instances, in the EU, run
    by Steaan. It serves the pages and measures web sites and internet lines itself. Each instance pushes signed snapshots; the
    data is kept strictly apart per instance. It holds only what is meant to be published and the addresses it measures, an
    accepted exception to "instances never share data". Fleeto watches it and reports it when it is gone. The developer chooses
    the provider, probably a small Azure VPS (2026-12-19); nothing in it depends on one provider.
  - **What is published** (decided 2026-12-19): a user chooses the endpoints and checks of a page in Fleeto, managed endpoints only;
    nothing is published by itself. Everybody with the address can open a page: no sign-in and no limit to some visitors.
  - **Incidents** (decided 2026-12-19) come both ways: opened and closed by Fleeto from the measurements, and written or added to by a
    technician.
  - **The status host is dumb** (decided 2026-12-19): no admin portal, no sign-in and no settings of its own. Pages, components,
    texts and maintenance are managed in Fleeto and pushed, never fetched: fetching would need a key and a route to Fleeto on the
    status host. Its only local configuration is, per instance, the public key that signs the snapshots and the domains that
    instance may use, set at installation. A hacked status host can show a false status, and nothing more towards Fleeto.
  - **One general page and one page per client** (decided 2026-12-19), under a domain of the customer, for example
    `uptime.example.be` and `uptime.example.be/<client>-<random>`. The general page shows only the shared services of the
    customer and never lists its clients, and the address of a client page ends in a random part that can be renewed, because
    `/client1` can be guessed. In Fleeto these are "status pages": "dashboard" already means something else.
  - **Its own version and updates** (asked 2026-12-19): an update of Fleeto does not update the status host. It never reads the
    database of Fleeto, only snapshots in a format with a version number, so a change of that database does not touch it. New
    fields are ignored by an older status host; only a new format version needs an update. Either side can go first: the status host keeps accepting the
    previous format, and Fleeto keeps sending it until the status host says it knows the new one. A test in CI proves both
    directions. Releases are signed like those of Fleeto.
  - **Installed and updated with one line** (asked 2026-12-19), on a clean Ubuntu VPS. Proposal:
    - One script does both, like `install.sh`: it installs the packages it needs (Docker and the rest), asks for the FQDN, checks
      the DNS record and ports 80 and 443, arranges the TLS certificate and starts the status host. Safe to run again; a failed
      update rolls back; `--check` changes nothing.
    - The line downloads the script with its signature, verifies it against the Steaan release public key and only then runs it:
      one line to paste, but never `curl | sudo bash`.
    - No GitHub token on the status host: what it needs is downloadable without one, and verified by signature and digest.
    - Fleeto shows the line that links an instance, with its public key and domains.
  - **Fleeto says when the status host needs an update** (asked 2026-12-19). Proposal: the status host answers each snapshot with its
    version and the formats it knows, which Fleeto treats as untrusted input. An update that is needed or available is an
    instance health notice with the line to run, and `install.sh` says it at the end of an update of Fleeto. Until then the
    pages keep working; only what is new is missing.
  - **Only an outage at the client counts** (decided 2026-12-19). The uptime percentage is about the servers and services of the
    client, as its own people experience them:
    - *At the client* (a server, virtual machine or service is down): counts.
    - *At Fleeto* (an update, a failed update, the VPS or its internet line): never counts.
    - *At the status host*: never counts. The instance keeps the measurements and sends what was missed afterwards.
    - *The internet line of the client*: counts for the component "Internet line" only, not for the servers behind it: the people
      in the office can still work on them.
    - Offline in Fleeto is therefore never downtime by itself. The agent keeps measuring without a connection and delivers its
      buffered check results later, so a gap is filled in afterwards: a server that really was down during an outage of Fleeto
      still counts. Agent time is only informational today, so using it for this needs its own rule.
  - **An update of Fleeto is never downtime of a client** (asked 2026-12-19): while Fleeto updates or restarts, it measures nothing,
    and not measured is not down.
    - That time counts neither as up nor as down in the uptime percentage, and the history of a day shows no mark for
      it. It builds on the central outages (`GatewayOutages`, `MD-Files/ARCHITECTURE.md` §4), which hold the offline alerts
      already; an update of the agent or watchdog on an endpoint is treated the same way.
    - **`install.sh` asks "Announce this update on the status pages?"** (decided 2026-12-19). With yes the status host gets a start
      before the containers stop and an end once the new version is healthy, so the period is as long as the update. In between
      the pages keep the last known status with the time it was checked, and the start and end are kept.
    - Also decided: the end is sent by itself, also after a failed update that was rolled back, so nobody can forget it; an option
      answers the question for an update without a terminal; and without an end after 2 hours the notice changes to "temporarily
      interrupted" (below), because an update that never ends is an outage of Fleeto.
    - **A visitor never reads "unknown" or "not measured"** (2026-12-19): a client takes that for downtime. During an
      announced update the page shows one neutral notice (blue or grey, never red) above the last known status; when the snapshots
      stop without one, or the 2 hours are over, the notice takes the place of the status per
      component: "Our monitoring is being updated. This does not affect your services. Last checked at 14:02: all services
      working." Without an announced update the first two sentences become "Our monitoring is temporarily interrupted. This says
      nothing about your services."
    - A component that was down before the update stays down, and one that does not come back after it counts as down from the
      first failed measurement. What the status host measures itself (web sites, internet line) goes on during the update.
  - No open questions left but the proposals above. When built: into the public API or onto `API-WAITLIST.md` in the same commit.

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
