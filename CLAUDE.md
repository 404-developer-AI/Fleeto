# CLAUDE.md — Fleeto

Fleeto is an RMM (remote monitoring and management) platform by Steaan, for IT teams
managing 1 to 10,000 endpoints across many clients. This file is the starting point for
all development work. Read `MD-Files/branding-fleeto.md` before touching any user-visible text.

## Working agreements

- **Language**: conversation with the developer is always in Dutch. Documentation, code,
  comments, commit messages, log messages and UI text are always in English.
- **Current phase**: 0.9.0 (patch management by the Fleeto agent itself on Linux and on Windows, servers and workstations, for
  endpoints without Action1, next to Action1; every choice in `MD-Files/PATCHING.md`, see Patch management) is built and in test on
  the first test VPS from `v0.9.0-alpha.1`; it is released once the developer approves it there (what is left is in
  `MD-Files/ROADMAP.md`). 0.8.0 is the latest release (2026-11-04).
  The other integrations moved to "Not yet scheduled" on 2026-09-23. Local development runs without Docker (see
  `README.md`); Docker is for the VPS and CI only.
- **Git**: always ask before committing, pushing or tagging. No intermediate commits while a version is being built.
  Tag a version only after its commits are pushed and CI is green.
- **Source control**: git, default branch `main`, public GitHub repository
  `404-developer-AI/Fleeto` as `origin` (public since 2026-09-21, so CI runs on free GitHub Actions minutes;
  the release images on ghcr.io stay private). Source-available under the Business Source License 1.1 (`LICENSE`):
  non-production use is granted, production use only to Steaan, and each published version turns into Apache-2.0 on
  2030-09-21. Vulnerabilities are reported privately through GitHub (`SECURITY.md`). Conventional commits. Secrets never enter the repository, not even in example
  files with real values; `.gitignore` blocks the usual suspects.
- **Documentation set**: this file in the repository root, everything else in `MD-Files/`.
  Keep each file to its purpose and update the relevant file in the same commit as the
  change it describes.

| File | Purpose |
|---|---|
| `CLAUDE.md` | Rules, priorities, conventions, product model. Start here. |
| `MD-Files/ARCHITECTURE.md` | Components, data model, data flows, security architecture, install and update flow. |
| `MD-Files/ROADMAP.md` | Planned versions and what each one delivers. |
| `MD-Files/CHANGELOG.md` | Unreleased changes plus the two most recent released versions. |
| `MD-Files/CHANGELOG-ARCHIVE.md` | Every released version older than the two in `MD-Files/CHANGELOG.md`. |
| `MD-Files/branding-fleeto.md` | Names, colors, typography, vocabulary, tone of voice. |
| `MD-Files/API.md` | The public REST API as a contract for integrators: authentication, conventions, errors and every endpoint. |
| `MD-Files/API-WAITLIST.md` | Features that are not in the public API yet, added in the same commit as the feature. |
| `MD-Files/performance-monitoring.md` | The generic spec of a built-in performance monitor, shared with other products; not edited for Fleeto. |
| `MD-Files/PERFORMANCE.md` | The performance monitor of Fleeto (0.7.0): how the spec maps onto Fleeto, its data model and build plan. |
| `MD-Files/VULNERABILITIES.md` | Vulnerability reporting (0.8.0): security advisories on the dashboard and CVEs on Linux endpoints, its sources, data model and build plan. |
| `MD-Files/PROXMOX-WEB.md` | The Proxmox web interface (0.8.0): the tunnel through a remote session, Fleeto Connect, security and build plan. |
| `MD-Files/DASHBOARDS.md` | The dashboard designer (0.8.0): dashboards linked to roles, the tile catalog, the grid, the designer and build plan. |
| `MD-Files/PATCHING.md` | Patch management by the Fleeto agent (0.9.0): next to Action1, scanning, installing, rounds, signer rules and build plan. |
| `MD-Files/fleeto-deployment-tokens.md` | Deployment tokens with endpoint approval (0.9.0): rolling the agent out with Intune and Autopilot, decisions and design. |

## Priorities (in this order)

1. **Security** — this product runs with high privileges on customer endpoints. A vulnerability here is a supply-chain attack on every client. Security beats features, always.
2. **Robustness** — the platform must degrade gracefully, never lie about endpoint state, and recover from crashes, network partitions and bad data without human intervention.
3. **Performance** — dashboards and log search must feel instant at 10,000 endpoints. Slow queries are bugs.

When these conflict, the higher one wins. When in doubt, ask before implementing.

## Versioning and changelog

Semantic versioning `MAJOR.MINOR.PATCH`. The project starts at `0.0.0`.

| Bump | Example | When |
|---|---|---|
| Patch | `0.0.1` | Small release: fixes, small additions, no migration risk. |
| Minor | `0.1.0` | Large release: a milestone from `MD-Files/ROADMAP.md`. |
| Major | `1.0.0` | First production release. Afterwards only for breaking changes. |

- Git tags are `vX.Y.Z`. Server and agent are released together under one version number. Test builds of a version
  that is not finished use a pre-release tag `vX.Y.Z-alpha.N` (decided 2026-09-15, first one `v0.2.0-alpha.1`).
- `MD-Files/CHANGELOG.md` follows the Keep a Changelog layout: an `Unreleased` section on top, then
  the two most recent released versions, newest first. Sections per version:
  Added, Changed, Fixed, Security, Removed (omit empty ones).
- When a third released version would appear in `MD-Files/CHANGELOG.md`, move the oldest one to the
  top of `MD-Files/CHANGELOG-ARCHIVE.md` in the same commit. Never edit an archived entry.
- Every release commit updates the version number, `MD-Files/CHANGELOG.md` and, if needed, `MD-Files/ROADMAP.md`.

## Deployment model: one instance per customer

A **customer** is an IT team or MSP that buys Fleeto from Steaan as a service: Steaan runs the
instances (SaaS). Every customer gets its own **instance**: a separate Docker Compose stack with its own database, root key, secrets,
licenses, users and FQDN. Instances never share data. Several instances can run on one
VPS; a host-level reverse proxy routes each FQDN to its instance.

- **FQDN whitelabel**: the customer chooses the URL (`rmm.customer.example`). The UI, API,
  agent gateway, enrollment commands and email links all use that FQDN. TLS certificates
  are issued automatically for it. Logo and product name in the UI stay Fleeto for now
  (see open decisions).
- Inside an instance the hierarchy is Client → Site → Endpoint (below). The customer's
  own clients are isolated from each other by the client scope; customers are isolated
  from each other by the instance boundary.

## Product model

The hierarchy inside an instance is **Client → Site → Endpoint**. Everything in the UI,
the API and the database follows it.

- **Client**: a customer of the IT team using Fleeto. Fields: **client code** (short, unique,
  uppercase, e.g. `ACME`) and **client name**. The client is the tenant boundary inside an
  instance: every query is scoped by client, and deleting a client removes all of its data.
- **Site**: a group of endpoints within a client (example names: "Monitoring", "Agent Only", "XDR Only"
  for endpoints that also run an XDR agent). Enrollment tokens are issued per site. A client
  has at least one site.
- **Links on three levels** (decided 2026-09-25, 0.6.0): a **policy**, a **patch policy** and **monitoring templates** are
  linked to a client, a site or one endpoint. For the policy and the patch policy the most specific link wins (endpoint over
  site, site over client); without any the default policy applies and no patch policy. Monitoring templates add up over the
  levels. One rule decides it, in C#, SQL and EF Core kept equal by a test (`EffectivePolicyRules`). Edited in Edit client,
  Edit site and Policies in the right-click menu of an endpoint.
- **Servers and workstations** (decided 2026-09-26, 0.6.0): a policy, patch policy and monitoring template says which
  endpoints it is for: all, servers or workstations (the class override counts). One for servers never applies to a
  workstation, wherever it is linked, and the other way round; the default policy is for every endpoint. A client or site
  holds one policy and one patch policy for every endpoint, or, with "Different for servers and workstations", one for
  servers and one for workstations; within a level the one for the class wins. An endpoint has one, for its own class.
- **Groups of users** (decided 2026-10-14, 0.6.0): a group gives access to every client, also the ones created later, except
  the clients, sites and endpoints it excludes, or to the clients, sites and endpoints it includes (with everything under them,
  also what is added later) minus what it excludes. A user that is not an admin sees what its groups give together and nothing
  without a group; an exclude counts only inside its own group. The role stays on the user; admins are outside groups and see
  everything. Part of a client lets a user manage those endpoints, never the client or a site as a whole, and a shared
  template, policy or patch policy only with access to everything it is used on. Enforced in the data layer and again by the
  signer; a change takes effect at once (pages reload, remote session connections to what was lost end). The update put every
  user in the default group "All clients", which a user leaves when added to another group.
- **Roles with permissions** (decided 2026-10-14, 0.6.0): a role is a set of permissions from one catalog in code
  (`Permissions`): per area what a user may view and what it may change, such as remote control, remote background, run
  scripts, edit scripts, approve scripts, each endpoint tab, the tier switch, the Action1 agent, clients, sites, tags and every
  administration page. Admin, technician and read-only are built in ("Default"): they cannot be changed, only copied into a
  custom role, and their permissions are defined in code (`BuiltInRoles`), where a new feature decides whether technician or
  read-only gets its permission. A custom role holds exactly the permissions stored for it, so a permission a later release
  adds appears in the role editor and is off in every custom role. A user may do what its roles give together; the groups
  still decide where. Admin keeps every permission and stays outside groups. Permissions of the administration of the instance
  count only for a user whose groups give every client, and nobody but an admin gives or changes roles or users with
  permissions it does not hold itself. Enforced by web on every page and service call from the database (never the cookie) and
  by fleeto-signer for jobs, remote session tokens, uninstalls and script approval; a change takes effect at once.
- **Endpoint**: a machine with a Fleeto agent. Each endpoint has a **class**: `workstation` or
  `server`, derived from the OS edition and overridable by hand, and a **license tier**
  (see Licensing). Hypervisor hosts and VMs discovered through Proxmox or vCenter appear as
  endpoints without an agent.
- **Moving an endpoint to another client** (decided 2026-12-12, 0.9.0): a user with the permission Move endpoints to another client (admins and
  technicians by default) and both clients as a whole moves an endpoint without enrolling it again. What the machine is and measured goes
  along, with its license tier; what was done for the old client (alerts, jobs, task runs, deployments, remote sessions, past maintenance,
  links to what belongs to that client alone) is deleted, and notes unless the user chooses to move them. Refused while something runs on the
  endpoint. It is the one exception to "`ClientId` never changes": one database function only web may call (`EndpointMoveSql`). **Every new
  table with a client and an endpoint decides there whether its rows go along** (a test enforces it). Audited under both clients.
- **Endpoint description** (decided 2026-11-04, 0.8.0): free text of at most 200 characters on one line that a user with the permission
  Edit endpoints gives an endpoint in Edit; shown in the endpoint list, searched by it and shown on the Summary tab. The agent never
  changes it. Audited with its length, never its text.
- **Column layout** (decided 2026-11-04, 0.8.0): which columns the endpoint list shows and in which order, from the catalog
  `EndpointColumns` (also IP address, public IP address, agent version, open alerts, patches, CPU, memory, disk free and uptime).
  An admin makes layouts in Settings, Column layouts (permission Column layouts) and links them to roles; a user sees the first in
  priority order linked to one of its roles, otherwise the default columns, like dashboards. Users never change their own columns, and
  a column never shows more than the user's permissions give.
- **End of life** (decided 2026-11-04, 0.8.0, `MD-Files/VULNERABILITIES.md` §12): the tab End of life under Vulnerabilities lists per
  client the managed endpoints (never agent-only) whose operating system no longer gets security updates or will not within a period an
  admin sets (default 6 months): Windows, Windows Server, Ubuntu, Debian, AlmaLinux, Proxmox VE and Synology DSM, recognised from what the
  agent reports. Dates from endoflife.date, fetched by the workers; Synology DSM from Synology's life-cycle policy, kept in code. A report
  runs on a schedule (Settings, Vulnerabilities) and on "Refresh now", goes after a scheduled run to the notification channels that chose
  it, and exports a PDF per client. A paid extension (ESU, Ubuntu Pro, Extended LTS) is shown apart; a user with Edit endpoints marks
  that the client bought it, Ubuntu Pro counts by itself. The tab Supported products shows per operating system what Fleeto offers
  (`SupportedProducts`). **Every operating system Fleeto supports later joins both** (a test enforces it).
- **Policy**: agent behaviour pushed to the endpoints it applies to (at most one per client, site and endpoint;
  without one on any level the instance default policy applies): check intervals, update ring, script permissions,
  remote control rules, maintenance windows.
- **Patch policy** (0.6.0): when and how updates are installed, by Action1 or (0.9.0) by the Fleeto agent itself: its engine.
  For Action1 only the options an Action1 automation offers, and Fleeto keeps one Action1 automation per client and patch policy,
  aimed at the endpoints it applies to; for Fleeto the rounds are jobs the agent carries out (see Patch management).
- **Maintenance mode** (0.2.0): a client, a site or one endpoint is put in maintenance by hand,
  with an optional end time and a required reason (0.6.0, decided 2026-10-16). While it lasts, its endpoints open and escalate
  no alerts (open alerts stay open and still resolve). Every period is kept, and the History tab of an endpoint lists those of
  the endpoint, its site and its client. The clients panel shows per client and site whether all
  or some endpoints are in maintenance.
- **Monitoring template**: a named set of checks with thresholds and alert rules. Linked to a
  client, site or endpoint, applied to all of their endpoints (class-specific checks apply to matching endpoints only, and a
  check limited to Windows or Linux (0.6.0) only to endpoints of that operating system). It says where it can be linked:
  clients, sites, endpoints or more of them (decided 2026-09-28, 0.6.0).
- **Task** (0.6.0, decided 2026-10-14): library scripts that run by themselves as steps, one after the other per endpoint (decided
  2026-10-15: a step starts only when the step before it ended; a step can also restart the endpoint, after which Fleeto waits for
  a newer boot time; a failed step stops the run unless it may fail or its script counts its exit code as success, info or warning;
  restart steps need the permission Restart endpoints; decided 2026-11-05, 0.9.0: a user can run one step of the last run on an
  endpoint again, on its own, and the run is judged on the newest attempt of every step; decided 2026-12-04: any step, also one that
  passed), linked to clients, sites and endpoints like a
  monitoring template (adding up), or to monitoring templates (decided 2026-10-15: it then runs on every endpoint that gets the
  template; linking needs Edit tasks, Edit monitoring templates and access to everywhere the template is used), on a schedule, when an alert of a chosen check opens, when an endpoint becomes managed, or
  by hand. Only library scripts, never a command of its own. A run Fleeto starts has a system initiator: the workers write it
  only for an enabled task (database trigger) and fleeto-signer signs it only while the task still asks for it, with the script
  approval of the policy. A failed run opens an alert of kind Task. Details in `MD-Files/ARCHITECTURE.md` and the 0.6.0 entry of `MD-Files/CHANGELOG.md`.
- **Storage analysis** (0.6.0, decided 2026-09-28): a managed endpoint, server or workstation, scans its drives at the lowest
  CPU and I/O priority, daily by default (set per policy, or only on request), on "Scan now" and when a Disk free check turns
  warning; on NTFS by reading the master file table, elsewhere by walking the folders. Only the 300 largest folders and 50
  largest files of a drive reach the server, kept daily for 30 days and weekly for 13 months; paths are personal data and
  never appear in logs or alert titles. The Storage tab shows them with their growth, and a "Folder growth" check, evaluated
  by the workers after every scan like "Missing updates", alerts on a drive that grows too fast and names the folder. The
  Storage tab copies a summary of a drive as an image and exports a PDF report for the customer (0.7.0, decided 2026-10-19):
  the 10 largest folders directly below the drive and files, and in the PDF every scanned folder and file; Fleeto writes the PDF
  itself, without a library; every export is audited without its paths.
- **Tag** (0.6.0, decided 2026-09-25): a colored label on a client, in the way of Proxmox. Typed on the client (also when it is
  created) by an admin or technician and created on first use with a color from its name; one name (case-insensitive) is one tag with one color
  across the instance, at most 10 per client. Shown in the clients panel, which filters on tags; admins rename, recolor and
  delete tags in Settings from a fixed palette. A user limited to clients only sees the tags of those clients.
- **Client template**: a blueprint used when creating a client. It holds the policy, patch policy and monitoring
  templates of the client itself (0.6.0) and the sites to create, each with its own or following the client. Selecting a
  template at client creation creates the sites and links in one step. A link it made can be replaced on the client or
  site, not removed. One template can be the default (decided 2026-11-28, 0.9.0): the New client dialog chooses it first,
  another one or none can still be chosen, and it changes no existing client. A client that follows none can follow one afterwards
  (decided 2026-11-28, 0.9.0): its sites are adopted by name or created, its own links that equal the template's follow it, and the
  ones that differ stay and win unless the user replaces them. Settings, Client templates lists the clients per template and those
  without one.
- **Templates are linked, not copied.** A change to a monitoring template, policy or client
  template (adding or removing a check, for example) applies immediately to every client, site
  and endpoint that uses it. A technician can make a copy of a template to give one client its
  own variant; the copy is independent from then on. Who a script is available for (one client or every client) never changes;
  a copy gives it to every client or another client (decided 2026-12-04, 0.9.0): a new script whose version 1 needs approval again.
- **Checks per endpoint**: on top of the templates of its client and site, a managed endpoint can have extra
  monitoring templates linked to it, checks that exist only on that endpoint, and adjustments of a
  template check (disabled, or its own interval, thresholds or failures before alert). Adjustments
  keep the template linked: every value that is not overridden follows the template.
- **Alert hold**: an unresolved alert can be put on hold until a time (at most 7 days): no emails
  and out of the open alert counts, while the alert itself stays real. Never called snooze or mute. An endpoint whose only
  unresolved alerts are on hold shows like maintenance (green icon, counted in the maintenance badge of its client and site;
  decided 2026-10-18).
- **A comment with every hand-made alert action** (decided 2026-10-16, 0.6.0): acknowledging, putting on hold and resolving an
  alert need a comment, ending a hold takes an optional one. It is kept with the alert and shown under it in the alert list and
  the History tab; the audit log holds its length, never its text.
- **Notifications during a flood** (0.6.0, decided 2026-09-24): per email address, and per Slack or Teams channel, the first
  5 alert notifications within 10 minutes go out on their own and the rest as one digest per 10 minutes, resolves included.
  Generic webhooks always get every notification on its own.

UI structure:

- **Dashboard**: summary tiles (endpoints online/offline, open alerts by severity, patch
  compliance, integration health, agents out of date, license usage, vulnerabilities on Linux endpoints (0.8.0), and for admins
  instance health), the open alert list, recent jobs. From 0.8.0 (decided 2026-10-27, `MD-Files/DASHBOARDS.md`) an admin designs
  dashboards in Settings (tiles, size, place, settings per tile) and links them to roles; a user sees the first dashboard in
  priority order linked to one of its roles, otherwise the built-in default dashboard. Tiles follow permissions and groups; a
  dashboard never grants anything.
- **Instance health** (0.6.0, decided 2026-09-28): the workers measure the VPS (disk, memory, CPU from /proc, shared by every
  instance on it), the database and the instance itself (stuck worker tasks, backups, notifications that do not go out)
  every 5 minutes. A problem states its cause and next step, shows on an admin-only dashboard tile and page in Settings,
  and goes to the notification channels an admin chose for instance health. Such a problem is not an alert: it belongs to
  no client or endpoint. The page copies or downloads a diagnostics report (sizes, counts and normalized statements from
  pg_stat_statements, never secrets or personal data) to give to a person or an AI; every export is audited.
- **Clients**: one workspace. Left, a clients panel with search: All clients, and every client
  expandable to its sites. Right, the endpoints of the selection (all clients, a client or a
  site) with tabs **Servers**, **Workstations** and **Mixed** (all endpoints together), search
  and filters. The columns of the list follow the column layout of the user's roles (0.8.0, below). Selecting an endpoint shows its
  detail below the list (resizable split); the
  same detail opens as a full page with its own URL. Detail tabs grow with the features that
  exist: Summary, Checks, Software, Notes, Jobs, Tasks (0.6.0), Patches, Vulnerabilities (0.8.0, Linux only), Storage (0.6.0) and
  History. The tier switch lives in the right-click menu of the endpoint list.
- **Navigation**: a persistent sidebar that collapses to icons; the choice is remembered per
  browser. It lists Dashboard, Clients, Alerts and Vulnerabilities (0.8.0); its footer holds the settings, profile and
  create buttons.
- **No placeholder UI**: a feature that is not built has no button, tab or menu item, not even
  a disabled or hidden one.
- **Settings**: opened from the settings button in the sidebar footer. One workspace like
  Clients: left, a settings panel; right, the selected page. Group **Templates** (client
  templates, monitoring templates, policies, patch policies, scripts, tasks) for every user, and the administration pages for
  admins: users and roles, groups, tags, licensing, API keys, integrations, notification channels, retention,
  audit log, instance health, performance (0.7.0), security (0.7.0), vulnerabilities (0.8.0), dashboards (0.8.0), column layouts (0.8.0).

## Licensing: per endpoint, two tiers

Licenses are counted **per endpoint** and belong to the instance.

| Tier | Cost | What the endpoint gets |
|---|---|---|
| **Agent only** | Free | The agent is installed and visible: online/offline state, inventory (OS, CPU, memory, disks, software, agent version). Nothing else: no policies, no monitoring templates, no checks or alerts, no jobs or scripts, no patching, no remote control. Look, do not touch. |
| **Managed** | Licensed | Everything Fleeto can do. |

- **Agent-only endpoints are unlimited.** No cap per instance, ever; the free tier is the
  way in.
- An endpoint is agent-only until a technician switches it to managed; switching consumes
  one license from the instance pool. Switching back frees it. The dashboard shows used and
  available licenses; the switch is refused when the pool is empty, with a clear message.
  Pool check and tier change are one serialized transaction (row lock on the license), so
  concurrent switches can never overspend the pool; bulk switches are all or nothing.
- The license is a signed document (ed25519, Steaan private key, public key baked into the
  build) stating customer, endpoint count, expiry and instance FQDN. Stored encrypted in the
  instance database, verified offline. After expiry a **14-day grace period** keeps everything
  working with a banner and daily admin email; after that every endpoint behaves as
  agent-only until a new license is loaded. Nothing is ever deleted.
- **License management is central, later.** Target: a Steaan management server that issues,
  renews and revokes licenses, and that instances talk to over an API. Until that exists
  (v1 ships without it) the license document is loaded in Settings by hand. Design the
  license format and the Settings page so the management server can replace the manual
  step without changing the instance side.
- Every feature checks the endpoint tier server-side, not only in the UI. Tests prove that an
  agent-only endpoint rejects jobs, policies and remote control at the API, signer, gateway
  and agent level.

## Remote control

Screen takeover is built into Fleeto: no external tool, no third-party account. Decisions of 2026-09-16 (0.3.0):

- Two kinds of session, each in its own popup window opened from the right-click menu of the endpoint list (the buttons
  on the endpoint detail were removed in 0.6.0): **Remote control** (the screen, served by the agent) and **Remote background** (terminal, files, services and
  processes without touching the screen, served by the watchdog so it also works when the agent is broken). Managed
  endpoints only; users whose roles give remote control or remote background (admins and technicians by default, 0.6.0). The reason is optional.
  Remote background opens a new window with its own session every time (0.7.0, decided 2026-10-26), on the same endpoint or
  others, up to 8 sessions per endpoint; remote control keeps one window per endpoint.
- **Transport**: a WebSocket relay through the gateway on port 443 (`wss://<fqdn>/relay/`), no WebRTC. Image: tiles with
  change detection first, then H.264 on Windows with automatic fallback to tiles.
- **Keyboard** never changes characters on the way, also on the Windows sign-in screen with another layout on the
  technician's PC: physical keys translated to the endpoint's layout, a Unicode fallback and "Type clipboard".
  Ctrl+Alt+Del works because the agent sets `SoftwareSASGeneration=1`; a customer GPO that overrides it wins.
- **Clipboard**: text in both directions; files from the technician's PC by pasting or dragging; files copied on the
  endpoint are offered for download.
- **Several technicians** can work in the same session at once and see each other's pointers; every join has its own token
  and audit entry. There is at most one remote control session per Windows session: opening one where a session runs joins it.
- **Windows session**: chosen when opening, default the console (sign-in screen and UAC included), or a signed-in RDP session.
- **Consent and banner**: servers never prompt and show no banner. Workstations follow the policy: consent prompt on/off
  (default off, access granted after a timeout of 30 seconds, an explicit refusal ends the session; only the first technician of a
  session is asked, and with nobody signed in access is granted at once) and a banner naming the technicians on/off (default on).
  Remote background never prompts. The title, message and button labels of the prompt are set per policy (decided 2026-11-04, 0.8.0;
  empty is the English default); the prompt itself, drawn by the agent in the style of Fleeto, always names the technician and shows
  the seconds left, and Deny stays the default button. The technician's window shows a card with who is asked and the time left.
- **Remote background**: terminal as SYSTEM or root (a library script can run in it, as SYSTEM, root or the signed-in user,
  interactively; it follows the approval of the policy, 0.6.0), file explorer (streamed, resumable, never stored on the server, at most
  10 GB per file by policy), services and processes. Audited per session, participant and action; never terminal content.
- A session without input closes after the policy's idle timeout (default 30 minutes, warned 2 minutes before); no maximum
  duration. **Recording** of sessions is not scheduled.
- Sessions are end-to-end encrypted between browser and endpoint, authorised per participant with a single-use token of
  60 seconds, and only possible on managed endpoints. The key exchange is anchored outside the relay: the signed token
  carries the browser's ephemeral public key, the endpoint signs its own with its certificate key, and the browser accepts
  that key only by the fingerprint the instance recorded, so a compromised gateway cannot sit in the middle. Details in
  `MD-Files/ARCHITECTURE.md` §4 and §5.
- Platforms: Windows 10 and Server 2016 or newer; Linux with X11 (Wayland shows that remote control is not supported, remote
  background works). macOS is not supported for now (decided 2026-09-15; possibly later when there is demand).
- **Proxmox web interface** (decided 2026-10-27, 0.8.0, `MD-Files/PROXMOX-WEB.md`): a third kind of session, opened from the right-click
  menu on a managed Proxmox VE host, that shows the real web interface of Proxmox in the technician's own browser. **Fleeto Connect** on the
  technician's PC (Windows: a per-user exe; Ubuntu desktop: a `.deb`, both served by the instance and listed in the signed release manifest)
  claims the session with its own key and carries the browser's connections as tunnel channels; the agent connects them to `127.0.0.1:8006`
  and nothing else, and the TLS of pveproxy runs end to end, so Fleeto never sees the pages or the Proxmox password. The window proposes to
  install Fleeto Connect when nothing claims its link. Permission "Proxmox web interface" (admins and technicians by default). Windows
  builds are not Authenticode-signed until Steaan has a code signing certificate (open item on the roadmap).
- **Synology web interface** (decided 2026-11-01, 0.8.0, `MD-Files/PROXMOX-WEB.md` §8): the same for the web interface of DSM on a managed
  Synology NAS, a fourth kind of session with its own permission "Synology web interface" (admins and technicians by default). The agent
  connects it to the default HTTPS port of DSM, `127.0.0.1:5001`, and nothing else; another port is not supported and says so.
- **Only where there is a desktop** (decided 2026-09-25, 0.6.0): the agent reports whether the endpoint has a graphical desktop.
  Without one (a Linux server without display manager, graphical session or X server; Windows Server Core and Nano Server)
  remote control is not offered and only remote background is. An agent older than 0.6.0 reports nothing and keeps remote
  control as before.

## Sign-in and two-factor authentication

Every user signs in with two factors. Local accounts use a password (Argon2id) and TOTP. Sign-in with **Microsoft Entra ID**
(OpenID Connect) comes in 0.5.0; decisions of 2026-09-23:

- An admin configures the tenant, client id and client secret (or certificate) in Settings. The secret is stored encrypted
  like every other secret and uses the expiring-credential warnings of 0.2.0; after expiry the warning states that sign-in
  with Entra ID stopped working.
- **The owner's own people, nobody else.** Entra ID sign-in is for the customer that owns the instance and its own
  Microsoft tenant. The people of the clients that customer manages, and any external identity, sign in with a local
  account. An instance holds one tenant id: a token from another tenant is refused, and so is a guest account in the
  owner's tenant.
- **A user is linked to a local user by an admin.** No account is created automatically: the local user holds the role and
  the client restriction, and unlinking or disabling it closes the door. A user limited to clients is never linked. With
  the application permission `User.Read.All` on the app registration of the sign-in, the admin picks the account from the
  tenant or adds a new user from it with its roles (decided 2026-09-24); members only, never guests. Without it, the admin
  enters the object id.
- **Matched on `oid` and `tid` from the token**, never on the email address: an address changes and can be given to
  somebody else, which would hand over the account with it.
- **The second factor of a linked user is the customer's choice** (decided 2026-09-24, after testing showed that the v2.0
  id_token of Entra ID carries no `amr`, also after MFA, and that Conditional Access is not available to tenants on Security
  Defaults). By default Fleeto asks its own TOTP after a sign-in with Entra ID. An admin can switch on "Microsoft handles the
  second factor of linked users": the customer's tenant is then responsible for MFA, and Fleeto asks no code. Switching it
  off ends the sessions of linked users. A token that does prove MFA through `amr` still skips the code either way. Local
  accounts always keep TOTP. The test in Settings reports whether the tenant has Security Defaults or Conditional Access on
  (with the optional `Policy.Read.All`), and fails when the switch is on while the tenant asks for no second factor.
- **A linked user has no local password**: one way in, one place to disable an account. Linking removes the password, and
  the password form answers a linked account as it answers a wrong password. At least one admin keeps a password and TOTP as
  the break-glass account for an Entra ID outage: Settings refuses to link, demote or delete the last one. An admin sets a
  password for a user in Settings, Users, which is also the reset for somebody who lost theirs.
- **Only the workers talk to Microsoft**, as for every external product: the browser is redirected to Microsoft by itself,
  and the authorization code that comes back is exchanged by the workers, which validate the id_token and write back the
  claims Fleeto needs, never a token. The request is typed rather than a proxy, so the client secret stays with the workers.
- Configuring the sign-in, linking or unlinking a user and the way each sign-in came in are all in the audit log.
- Settings tests the app registration of the sign-in and of Graph email through the workers and shows a set-up guide for
  each (2026-09-24).

## Security monitor (0.7.0)

Fleeto watches for attacks itself and refuses the addresses they come from, so admins hear about an attack while it runs instead
of finding it in the audit log afterwards. Decisions of 2026-10-22:

- **Inside Fleeto, per instance**: web and the gateway enforce, nothing on the host (no firewall rule, no fail2ban, the host
  Caddy unchanged), managed in Settings, Security and audited. No blocking by country.
- **Signals, never a write per request**: web and the gateway count per minute and address what they see (refused rate limits,
  failed sign-ins, invalid API keys, revoked and unknown agent certificates, failed TLS handshakes, scanner probes, exploit
  attempts, 404s of anonymous callers, refused blocked addresses) and write it once a minute. An IPv4 address counts on its own,
  an IPv6 address with its /64.
- **Scanner detection**: a path Fleeto never serves (`/.env`, `/wp-login.php`, `*.php`), an exploit in the path or query, or the
  User-Agent of a scanning tool gets a bare 404 and counts. A real route is never judged by its path.
- **Blocked and allowed addresses**: an allow always wins. Private and reserved ranges are never blocked, whatever lists them.
  An admin cannot block a network wider than /8 or /19, or one holding their own address. A manual block holds everywhere;
  an automatic block or a blocklist never refuses an agent that presents a valid certificate (an office address can have managed
  endpoints behind it; accepted risk in `MD-Files/ARCHITECTURE.md` §5). The list fails open while it was never loaded.
- **Detection (step 2)**: pure rules in the workers (`SecurityRules`) over the signals and the last hour of the audit log raise
  security incidents (not alerts: they belong to no client), acknowledged or resolved by an admin with a required comment, or
  resolved after a day without the finding. They go to the notification channels that choose security incidents, except a scan,
  enumeration or flood Fleeto blocked by itself (every server is scanned all day). Automatic blocks last 1 hour, 24 hours, then
  7 days (a scanner at once a day), never permanently, never an allowed address, a reserved range or a network a user signed in
  from or a managed endpoint connected from in the last 30 days; an admin can switch automatic blocking off.
  `install.sh --fqdn <name> --unblock` lifts every block for an admin who blocked themselves out, and with `--allow <address>`
  allows that address (0.9.0). A probe a browser marks as made for another web site (`Sec-Fetch-Site: cross-site`) is reported but
  never blocks on its own, so a page elsewhere cannot get its visitors blocked (decided 2026-11-10).
- **Blocklists (step 3)**: public lists fetched by the workers every 6 hours (Spamhaus DROP, abuse.ch Feodo Tracker, FireHOL
  level1 on by default, blocklist.de optional), cleaned of reserved ranges and refused when they look broken, and CrowdSec
  through a firewall integration of the Console (Basic Auth, only at `admin.api.crowdsec.net`), fetched once a day, also after a failure,
  because its community plan answers 429 to more (decided 2026-11-03). **No sharing with CrowdSec**
  (checked 2026-10-23): its community blocklist in exchange for signals is only for its own Security Engine with unmodified Hub
  scenarios, so signals of Fleeto would not count; the developer had asked for sharing. A blocklist never refuses a network a user signed in
  from in the last 30 days (decided 2026-11-10, 0.9.0).

## Public API

Every instance exposes a versioned REST API (`/api/v1`) so the customer can pull data out of
Fleeto into other tools.

- Authentication with **API keys** created in Settings by an admin: named, optionally limited to
  clients, optionally expiring, revocable, shown once at creation and stored hashed. Format
  `flt_<id>_<secret>` with a 256-bit random secret, so SHA-256 is a sufficient hash and secret
  scanners recognise leaked keys. Every call is rate limited and audited.
- **Read-only** (decided 2026-09-15): read access to clients, sites, endpoints (with inventory and
  status), alerts, jobs, checks and notes, with the same client scope and license checks as the UI;
  patch compliance follows with Action1. Write access only when there is demand.
- OpenAPI document served by the instance, kept in sync with the code by a test. Keyset
  pagination, ISO 8601 timestamps in UTC, stable field names once 1.0.0 ships.
- The API reuses the application services of the UI where their shape fits, so it cannot drift
  from what the UI shows.
- **API documentation is part of the API** (decided 2026-09-15, very important):
  `MD-Files/API.md` documents the whole public API (authentication, conventions, errors, rate
  limits, and every endpoint with its parameters, response fields, allowed values and an example)
  so completely that another developer or an AI can build an integration from that file alone,
  without reading the code. Every API change updates `MD-Files/API.md` in the same commit; a test
  fails when an endpoint in the OpenAPI document is missing from it, or documented but not built.
- **API waiting list** (decided 2026-09-15, very important): every feature that adds or changes
  data or actions in Fleeto and is not in the public API gets an entry in
  `MD-Files/API-WAITLIST.md` **in the same commit as the feature**, even when the API work comes
  much later. When the API part is built, the entry moves from the waiting list into
  `MD-Files/API.md`. A feature is not done until it is in the API or on the waiting list.

## Patch management: Action1 and Fleeto

Fleeto keeps no package catalog and no update files of its own. Where **Action1** is used, patch management is delegated to it
through its REST API, integrated like every other connector (see Integrations); elsewhere (0.9.0) the Fleeto agent patches with the
tools of the operating system itself: the Windows Update Agent, apt or dnf of the endpoint decide what exists. Fleeto shows patch
compliance per endpoint, site and client for both, lists missing updates, triggers and tracks deployments, and raises alerts on stale
patch state. The Action1 agent runs next to the Fleeto agent; Fleeto can push the Action1 installer as a signed job.

Decisions of 2026-11-04 (0.9.0, the design and build plan in `MD-Files/PATCHING.md`, which holds every detail):

- **The engine is a property of the patch policy** (`PatchPolicies.Engine`: Action1, the default and every policy made before 0.9.0,
  or Fleeto). The links on three levels and the class slots stay as they are.
- **One endpoint is never patched by both.** One rule (`PatchEngineRules`, in C#, SQL and EF Core kept equal by a test) gives every
  endpoint its engine: none without a Fleeto agent or on an agent-only endpoint; Action1 when the Action1 agent runs on it or Action1
  reports it; otherwise Fleeto on Windows, Windows Server, Ubuntu, Debian, AlmaLinux and Proxmox VE; none on Synology DSM (it updates
  itself). A Fleeto patch policy on an endpoint whose engine is Action1 installs nothing and says so; Fleeto never removes an Action1
  agent by itself, except as the next point says. Only a policy of engine Action1 becomes an Action1 automation.
- **One choice for the instance** (decided 2026-11-27, `MD-Files/PATCHING.md` §16): Settings, Instance says whether the instance patches
  with Fleeto or with Action1 (setting `patching.manager`; an instance with an Action1 integration got Action1, every other one Fleeto).
  Action1 is the behaviour above. With Fleeto every patch policy is of engine Fleeto (choosing it converts them, never widening an
  enabled one), nothing installs or offers the Action1 agent (web, workers and signer refuse), the Action1 agent check is not offered,
  Action1 stops following clients, and the Action1 agents of the managed endpoints (agent-only on request) are removed, through Action1
  or by a signed job, after a confirmation that lists every endpoint; admins only, with a fresh TOTP. Switching back converts nothing.
- **Scanning follows the endpoint**: every managed endpoint whose engine is Fleeto is scanned (every 6 hours, after an installation and
  on "Scan now"), also without a patch policy; installing needs a patch policy or a technician. A scan changes nothing on the endpoint
  (Microsoft Update is registered only when a Fleeto patch policy asks for it, through the signed configuration). A scan is stopped for
  good after 2 hours, on Windows it runs in a process of its own that the agent can end, and the Patches tab follows it (decided
  2026-12-14, `MD-Files/PATCHING.md` §19).
- **Installing is a signed job** that fleeto-signer composes from the deployment and the policy (identifiers, filters and switches,
  never a script); a round of a patch policy is written only by the workers, only for an enabled Fleeto policy that applies, and
  checked again by the signer. Linux installs everything (`dist-upgrade`) unless the policy says security updates only; drivers on
  Windows only by a policy option; no third-party applications in 0.9.0.
- **Searching again and feature updates** (decided 2026-12-14, `MD-Files/PATCHING.md` §18): on Windows an installation of everything missing
  searches again after installing and after its restart, at most 3 passes, never wider than the policy. A feature update (a new version of
  Windows) never counts as missing and "all updates" never holds it: it is installed alone, on a workstation, by hand or (§18.6) by a round whose
  policy names the highest version allowed, with its own wait after the release (default 30 days), after the other updates of the round and
  at most 3 attempts in 90 days; never from Windows 10 to 11, and never on a server, whatever its class override says. Scans that keep failing, or a first scan that never arrives, open the patch state alert after 2 days, and only a scan that read the updates resolves it.
  The Patches tab warns about an operating system without security updates, and the check **End of life** counts the days until then.
- **Restarts** only when the policy (`AutoReboot`) or the technician's deployment allows them, never with a consent prompt; on a
  workstation with a signed-in user the notice is always shown first. The user can postpone it within the limit of the patch policy, never
  past a day, and without an answer the endpoint restarts when the countdown ends (decided 2026-11-30, `MD-Files/PATCHING.md` §17). A
  round never restarts a Proxmox VE host (a cluster would lose its quorum): it installs and the tab says "Restart required".
- **The timeout never kills the package manager**: the job times out and frees its slot, a new patch job waits until the earlier
  process ended, and the next scan tells what was installed.

Decisions of 2026-09-20, from the Action1 documentation (0.4.0):

- **Windows first** (0.4.0), Linux later (planned as 0.4.1, moved to "Not yet scheduled" on 2026-09-23, 0.8.0 since 2026-10-26). Action1 patches
  Windows 8.1 and Server 2008 or newer, macOS and Linux x64;
  Windows 7 and Server 2003 are out and are the platforms that show "not covered by patch management". A Linux endpoint
  without an Action1 agent is scanned by the Fleeto agent itself from 0.9.0 (step 1, decided 2026-11-04, `MD-Files/PATCHING.md`);
  before that it showed no patch data at all and was left out of the compliance counts.
- **One enterprise credential per instance.** Action1 API credentials are OAuth2 client credentials created in the Action1
  console, scoped by role, and reach every organization of the enterprise; the instance stores one set (encrypted, like every
  integration credential) and maps organizations to clients. Use the EU region (`app.eu.action1.com`) so patch data stays in
  the EU. Credentials per client are not built until a customer needs them.
- **Endpoints are matched by the Action1 identity the Fleeto agent reads** on the endpoint itself (the installed Action1
  agent) and reports with its inventory. Hostnames are not unique across clients and change; a wrong match would show one
  machine's patch state on another. Verified on a test endpoint 2026-09-20: the `agent.guid` in the registry of the Action1
  agent is the same value as the endpoint id in the Action1 console and API, so the match is that id and nothing else.
- **Starting a deployment is an ordinary privileged action**: the permission Deploy updates (admins and technicians by default), on managed endpoints, recorded in the
  audit log like a job. No second-admin approval, because Action1 installs only what is in its own catalog.
- **A deployment installs what Fleeto showed, whatever its approval in Action1** (found testing 0.6.0 on 2026-09-25):
  "every missing update" is sent with `require_update_approval: "no"`, because Action1 defaults it to "yes" and then
  installs only updates approved in its own console ("No updates are applicable"). Chosen updates never passed Action1's
  approval either. Update approval in Action1 is therefore not a gate for deployments started from Fleeto.
- **Missing updates as a check** (decided 2026-09-27, 0.6.0): a monitoring template can hold a "Missing updates" check whose
  value is the number of days since the release of the oldest update Action1 reports as missing, with a warning and a
  critical threshold in days and optionally only updates of a minimum security severity. Updates declined in Action1 and
  updates without a release date do not count. The workers evaluate it after every patch sync from the stored patch state
  and write its result like an agent would, so it has the thresholds, alerts, acknowledge and hold of every check; it never
  reaches the agent, has no interval of its own and cannot be run now. An endpoint whose missing updates were not read in
  detail yet gets no result, one Action1 no longer reports loses its state and its alert resolves.
- **The history Action1 keeps per endpoint of a deployment** (its "Automation History") is shown in Fleeto (0.6.0): the
  workers read it when the state of the endpoint changes and every 5 minutes while it runs, at most 10 reads a pass.
- **Action1 can follow the clients and sites of Fleeto** (decided 2026-09-25, 0.6.0), switched on in Settings,
  Integrations: a new client gets an Action1 organization (or the unmapped one with its name) named `[CODE] Name`, every site of a mapped client
  an endpoint group whose members are the endpoints of that site, and renaming or deleting a client or site does the same in
  Action1, and an endpoint enrolled again under another client is moved to that client's organization when its old record is
  offline and was last seen before the new enrollment; otherwise, also while an endpoint of another client still reports the
  Action1 id, the move waits in Settings, Integrations with its cause (decided 2026-11-10, 0.9.0, security review: the
  Action1 id is only the word of an agent). Action1 removes an
  organization only once it holds no endpoints; that deletion waits with its reason until it
  succeeds or an admin dismisses it. The API credentials then need `manage_organizations` and `manage_endpoints`.
- **Patch policies become Action1 automations** (decided 2026-09-25, 0.6.0): per mapped client and per patch policy that
  applies to at least one of its managed endpoints, one scheduled automation (`deploy_update`) in the client's organization,
  aimed at those endpoints by Action1 id, kept in step by the workers and removed when nobody needs it. Only options the
  Action1 API offers exist in Fleeto (no daily schedule, no description), with one exception below. Fleeto only touches
  the automations it made, known by the id it stored; the others in an organization are shown as a warning on the client,
  because an endpoint they target can be patched twice. Without a patch policy Fleeto schedules nothing. The credentials
  then need `view_automations` and `manage_automations`.
- **The scheduled rounds of a patch policy are visible** (decided 2026-10-13, 0.6.0): every run of an automation of Fleeto
  becomes a scheduled deployment on the Patches tab, found through `last_instance` of the automation or, when Action1 names
  none (0.7.0), among the runs of the organization, which the workers read
  hourly and a few minutes after its `next_run`; the next run Action1 planned is shown with the patch policy. A round that
  fails or never runs is not an alert of its own but the "Scheduled patching" check of a monitoring template: days since a
  scheduled deployment last succeeded on the endpoint.
- **Automatic Windows Update off** (decided 2026-10-19, 0.7.0): a patch policy can turn automatic Windows Update off, so only
  its rounds install updates. Action1 offers this only in its console, not in its API, so the Fleeto agent does it itself
  through the signed configuration: only on managed Windows endpoints that Action1 reports and that have the Action1 agent, by
  setting `NoAutoUpdate` only when it is missing; a group policy that sets Windows Update wins and is shown as such, and the
  agent turns it back on when the policy no longer applies, Action1 no longer covers the endpoint or the agent is uninstalled.
  From 0.9.0 a patch policy of engine Fleeto does the same on the endpoints Fleeto patches, without an Action1 agent, and can also turn
  unattended-upgrades or dnf-automatic off on Linux the same way.
- **Sync and the Action1 agent from the Patches tab** (decided 2026-10-13, 0.6.0): Sync reads the endpoint from Action1 at
  once (Action1 offers no way to make an endpoint scan for missing updates), one per endpoint a minute. Installing refuses
  an endpoint that already reports an Action1 agent, and the job stops without changes when it finds one. Removing goes
  through the Action1 API (`DELETE /endpoints/managed`, which uninstalls the agent and drops the endpoint from the console)
  when Action1 reports the endpoint, and otherwise through a signed job composed by the signer. The credentials then need
  `manage_endpoints`.
- **A patch policy can install the Action1 agent by itself** (decided 2026-10-13, 0.6.0): with "Install the Action1 agent
  automatically" on, the workers start the signed install job on every managed Windows endpoint the policy applies to that
  has no Action1 agent, once it is online. Such a job has no user behind it (the developer chose a system initiator):
  only the workers may write it and only of this type, enforced in the database, and fleeto-signer signs it only while
  the patch policy of the endpoint still asks for it. A failure is shown with its reason and tried again after 1, 6 and
  24 hours, then Fleeto stops until a technician installs the agent by hand; it counts as installed only once Action1
  reports the endpoint; an agent removed through Fleeto is not installed again by itself. The "Action1 agent" check of a
  monitoring template turns a missing or failed agent into an alert.
- **An endpoint that leaves patch management can take its Action1 agent along** (decided 2026-10-13, 0.6.0): deleting an
  endpoint and switching it to agent-only offer "Also remove the Action1 agent", checked by default. Fleeto then asks
  Action1 to remove the endpoint from its organization, which uninstalls the agent; the request is written in the same
  transaction and outlives a deleted endpoint, and an endpoint that stays in Fleeto is not given the agent again by itself.
- **Only the workers talk to an external product.** Web runs on a network without outbound NAT (`deploy/compose/compose.yml`),
  so it can never reach Action1: what an admin starts in Settings (a connection test, later a deployment) is a request web
  writes to the database and notifies on `fleeto_integrations`; the workers make the call and write the result back, which the
  page shows. Found while testing 0.4.0-alpha.1, and the rule for every integration from here on.
- **Polling stays under Action1's budget.** Action1 recommends fewer than 30 requests a minute per enterprise, counted over
  every API endpoint, publishes no hard limit and offers no webhooks. The workers hold one token bucket for the instance at 20
  requests a minute for all clients together, honour `details.retry_after` from a 429, and fall back to the standard circuit
  breaker. Full patch sync per organization every 4 hours, missing-update detail only for endpoints that are not compliant, a
  rate-limited "refresh now" per client or endpoint, and a running deployment polled once a minute until it ends.
- **License state is monitored**: Action1 gives 200 endpoints free per enterprise and flips endpoints above the quota to
  `Inactive`, which stops patching them. Fleeto polls the subscription usage and opens an alert for an inactive endpoint, so
  an unpatched endpoint never looks compliant.
- **The REST API works on the free plan** (verified 2026-09-20 on the development account): `POST /api/3.0/oauth2/token`
  with `client_id` and `client_secret` returns a bearer token that lasts 3600 seconds, with a refresh token. The token is a
  Cognito ID token issued in `eu-central-1` for the EU region, so Fleeto sends it on and renews it on `expires_in` rather
  than validating it.
- Two shapes of the API to absorb in the connector: timestamps arrive as `YYYY-MM-DD_HH-mm-ss` without a timezone and are
  converted to ISO 8601 UTC for the Fleeto API, and paging is offset-based (`from`/`limit`, 50 by default) instead of keyset.
  There is no downloadable OpenAPI document to pin the contract against.

## Install and update

One script does both, on a fresh or an existing Ubuntu VPS: `install.sh`. It works per
instance; a VPS can hold several. Steaan runs every instance (SaaS, decided 2026-09-15):
customers never install Fleeto themselves.

- **Releases are GitHub Releases** of the repository; the images stay private packages on
  ghcr.io. `install.sh` asks once per VPS for two read-only tokens (fine-grained Contents
  read-only for the release files, which also lifts the anonymous API rate limit, and classic
  `read:packages` for the images) and stores them root-only. GitHub serves the release files;
  there is no separate release host.
- **Never `curl | sudo bash`.** `install.sh` is downloaded from the release with its signature
  and verified against the Steaan release public key before it runs. Every release carries a
  manifest with image digests, signed with the release key outside CI; `install.sh` verifies it
  and pulls images by digest only.
- First run on a VPS: installs Docker and the host-level reverse proxy.
- New instance: asks for the **FQDN** (or takes `--fqdn rmm.customer.example`), checks that
  the FQDN and `agents.<fqdn>` resolve to this VPS, generates the root key, signer key and
  database passwords, writes the Compose files under `/opt/fleeto/<instance>/`, pulls the
  images, runs migrations, starts the stack, registers the HTTPS route and the agent SNI
  passthrough route with the reverse proxy and prints the URL plus the one-time first-admin
  setup link.
- Every later run for an instance: verifies the release manifest, backs up its database,
  pulls the requested images (default: latest release), runs migrations, restarts the
  stack. Idempotent and safe to re-run; a failed update rolls back to the previous images.
- `install.sh --version 0.1.0` pins a version. `install.sh --check` reports the installed and
  the latest available version without changing anything. `install.sh --list` shows the
  instances on this VPS.
- Agents are installed with a one-line command generated in the UI (it carries the instance
  FQDN, the site enrollment token and the instance CA fingerprint) and self-update from the
  server, staged by update ring per policy (0.2.1). The server only distributes binaries; the agent
  installs one only if the release manifest signed with the Steaan release key lists its SHA-256, and
  never an older version.
- **Agent updates that failed are tried again** (decided 2026-11-30, 0.9.0): only a binary that reports another version than its
  manifest, or a new version that does not come up, counts as a defect of a release; a probe that cannot run is retried like a transient
  failure. A user with Agent updates can roll the current release out again to endpoints (Summary tab, right-click menu): their
  installers forget the earlier attempt and install it at once, also outside the update ring.
- **Recover agent** (decided 2026-11-30, 0.9.0): a user with Recover agents (admins and technicians by default) restarts the Fleeto agent
  or the Fleeto watchdog of a managed endpoint from the right-click menu, and the other service does it (stop, end a hung process, start,
  wait until connected), as a signed job of type `RecoverAgent` or `RecoverWatchdog`, at most 3 per endpoint a minute. The watchdog
  accepts that one job type and no other; the agent never recovers itself.

## Architecture in one paragraph

Ubuntu VPS, Docker Compose, one stack per instance behind one host-level **caddy** (reverse
proxy, automatic TLS, routes by FQDN; agent traffic to `agents.<fqdn>` is passed through by
SNI, never terminated, with a PROXY protocol header so the gateway sees agent addresses). Per instance: **fleeto-web** (Blazor Server UI + public REST API,
.NET, MudBlazor, Migrify conventions), **fleeto-gateway** (mTLS WebSocket endpoint for
agents, remote control relay), **fleeto-signer** (the only holder of the instance signing
key and internal CA, no listening port), **fleeto-workers** (checks, alerting, integration
pollers, patch orchestration, retention, backups) and **postgres** (PostgreSQL 17 +
TimescaleDB, the only durable store; its LISTEN/NOTIFY carries cross-container notifications, never
the only copy of anything). Agents are one Go codebase, one static binary per platform; from
0.2.1 a second service, the **watchdog**, with its own certificate, keeps the agent running, installs
agent updates and serves the remote terminal (0.3.0).
No Valkey: the signer may only talk to the database, so database notifications are needed anyway, and one
mechanism is simpler on a single VPS. Valkey can return behind `INotificationBus` if scale demands it.
Details, diagrams and data model: `MD-Files/ARCHITECTURE.md`.

## Security requirements (non-negotiable)

- **Enrollment**: one-time enrollment token (per site, expiring, revocable, stored hashed) exchanged for a unique per-agent certificate (90 days, auto-renewed, TPM-backed key where available). All agent traffic is mTLS. No shared API keys across agents.
- **Deployment tokens** (decided 2026-11-30, 0.9.0, `MD-Files/fleeto-deployment-tokens.md`): for Intune and Autopilot a site can have
  an enrollment token without a limit on uses that never expires (or after one year), created with Add endpoints and the whole site, no
  fresh TOTP. Every endpoint that enrolls with it **waits for approval**: agent-only (a check constraint), so it gets nothing that runs
  code, until a user with the permission Approve endpoints (admins and technicians by default) and the whole site approves it, optionally
  moving it within the client and switching it to managed, or rejects it (deleted with its certificates). At most `MaxPending` (default
  25, 1 to 500) wait per token; the workers reject after 14 days. Only fleeto-signer creates a waiting endpoint and only web approves one
  (trigger). The Intune package reads the token from `token.txt` (`fleeto-agent install --token-file`), never from the command line.
  **Fleeto never approves by itself and never checks a client's Microsoft tenant**: it is not connected to those tenants, and is not meant to be.
- **An installer built once keeps working** (decided 2026-11-30): an Intune package or a saved install command holds no agent, only the
  instance address, the token and the CA fingerprint, and downloads the agent of the instance's current release when it runs. So every
  later release keeps `fleeto-agent install --server --token --token-file --ca-fingerprint` with the same meaning, the download path
  `/agent/download/<platform>-<architecture>` and the enrollment endpoints of the gateway (`/v1/ca`, `/v1/enroll`) working; a change that
  breaks one of them is a breaking change and needs a decision recorded here. The package must be rebuilt only when the token is
  revoked or expires, the FQDN changes, or the instance CA is replaced (it lasts 10 years).
- **Revocation**: the gateway accepts a client certificate only when it is on the allow list in the database (issued, not revoked, not expired) and drops live connections the moment a certificate is revoked. Deleting an endpoint removes its certificates. A certificate connecting twice at once is refused and raises an alert (cloned VM).
- **Uninstall on deletion** (decided 2026-10-13, 0.6.0): deleting an endpoint or client offers "Also uninstall the Fleeto agent", checked by default. The endpoint leaves every list at once; for 30 days the gateway recognises its certificates for one purpose only, to deliver an uninstall command signed by fleeto-signer (only for an endpoint that no longer exists, deleted by a user who may delete endpoints or clients). The agent and watchdog verify it against the pinned instance key and remove themselves, also on an agent-only endpoint. Settings, Agent uninstalls lists them.
- **Two signing keys, never mixed** (ed25519):
  - the **Steaan release key** signs agent binaries, `install.sh` and the release manifest. It lives offline on a hardware token, never on a VPS or in CI secrets; its public keys are compiled into the agent and `install.sh`. A compromised instance cannot push an agent update.
  - the **instance signing key** signs jobs, policies, check definitions and remote control session tokens for one instance. It is held only by **fleeto-signer**, which re-checks the permission of the user (0.6.0), tier, script approval and validity before signing. Agents pin its public key at enrollment.
  The key ceremony is documented in `MD-Files/ARCHITECTURE.md`.
- **Jobs expire**: every signed job carries `InstanceId`, `EndpointId` and `ValidUntil` (default 24 hours, maximum 7 days). Signer, gateway and agent all refuse expired jobs.
- **Script approval**: per policy, scripts can require approval by a second person with the permission to approve scripts (fresh TOTP) before they run; each change needs new approval. Off by default, recommended for servers. Switching it off in a policy needs the same permission (0.6.0), and so does taking an endpoint out from under a policy that requires it: linking, unlinking, deleting, narrowing the endpoints a policy is for, moving an endpoint, overriding its class or changing a client template (decided 2026-11-10, 0.9.0). A script check runs a library script on every endpoint it reaches, so managing one, or linking a monitoring template that holds one, needs View scripts and Run scripts.
- **Accepted risk**: full control of fleeto-web still lets an attacker get jobs signed within the signer's rules. The signer keeps the key out of web, enforces the rules and rate limits, and is the single audited choke point. Documented in `MD-Files/ARCHITECTURE.md` §5.
- **Command authorization**: every job records who initiated it, when, on which endpoints, with what payload. Immutable audit log for all privileged actions (script run, script approval, patch, remote control session, credential change, API key change, license change, login, permission change, certificate revocation, client or site deletion).
- **Remote control** is the highest-risk feature: single-use tokens per participant, end-to-end encryption, visible on workstations by policy, policy-controlled consent on workstations, audited, managed endpoints only.
- **Remote terminal** (0.3.0): interactive terminal as SYSTEM or root in the remote background session, with the same session token and end-to-end encryption as remote control, audited per session and participant, managed endpoints only. Available to every user with the permission remote background, also where script approval is required: accepted risk, documented in `MD-Files/ARCHITECTURE.md` §5.
- **Web/API**: 2FA (TOTP) for all local users and MFA through Entra ID for linked users (see Sign-in and two-factor
  authentication), session hardening, per-endpoint rate limiting, strict input validation, parameterized queries only, CSP with a nonce and without unsafe-inline for scripts (styles need `'unsafe-inline'` because MudBlazor renders inline style attributes). API keys hashed at rest, scoped, revocable.
- **Least privilege**: containers run as non-root, read-only filesystems where possible, no Docker socket exposure to app containers, one database role per container. Instances on the same VPS share nothing but the host proxy: separate networks, volumes and secrets. The host proxy is not secret-free: it holds the TLS keys of every instance FQDN on the VPS, so it is pinned, minimally configured and its admin API is local only.
- **Multi-tenancy discipline**: every query is scoped by client; every client-owned table carries its own `ClientId` (denormalized on purpose, kept consistent by composite foreign keys to the parent); write tests that prove cross-client reads fail. Inside a client the same filters limit a user to the sites and endpoints its groups give (0.6.0). Instances are separate stacks, so cross-instance access is impossible by construction, not by a filter.
- Dependency policy: minimal, well-maintained packages; `dotnet list package --vulnerable` and `govulncheck` in CI; fail the build on known CVEs.

## Secrets, keys and personal data

- **All secrets live in the database, encrypted at rest**: integration credentials (Sophos,
  Veeam, vCenter, Proxmox, Action1), SMTP, Microsoft Entra ID and Microsoft Graph client secrets
  or certificates (with their expiry date, warned about before they expire), webhook secrets, backup destination credentials,
  the instance signing key and internal CA key (encrypted under the signer key, readable
  only by fleeto-signer), TOTP seeds, enrollment tokens and API keys (hashed), the license
  document. Nothing in `.env`, `appsettings` or any other file on the server, and nothing in
  the repository. The Steaan release and license signing keys never touch a server at all.
- **Envelope encryption**: one root key (KEK) wraps per-purpose data keys (DEKs) that are
  stored, wrapped, in the database. DEKs encrypt the data with AES-256-GCM. Rotating a DEK
  re-encrypts its data without touching the root key; rotating the root key only rewraps
  the DEKs.
- **The root key and the signer key are the only keys that cannot live in the database**
  (they would encrypt themselves). `install.sh` generates both per instance and stores them
  as Docker secrets: root-owned files readable only by the container user (`0440 root:10001` in a
  `0700` directory) outside the repository, never in
  `.env`, never in a Compose file, each mounted only in the containers that need it (root
  key: web and workers; signer key: signer). Database passwords are handled the same way.
  Offline backups of both keys are part of the key ceremony.
- User passwords: Argon2id. Secrets are never logged, never returned by the API after
  creation (write-only fields), never included in backups in plaintext.
- **Backups leave the VPS encrypted with a public key**: the VPS holds only the backup public
  key; the private key is created in the key ceremony and stays offline. Backup storage
  credentials are write-only, so a compromised VPS can neither read nor delete backups.
  **Backups made outside Fleeto** (decided 2026-10-13, 0.6.0): an admin can choose instead that the instance is backed
  up by other means, for example a Veeam image of the VPS, with a required description. Fleeto then makes no backups of
  its own (the backup `install.sh` makes before an update stays) and counts the backups as healthy. Accepted risk: such an
  image holds the database with the root key and signer key, so it is protected only by the repository it is kept in
  (`MD-Files/ARCHITECTURE.md` §5).
- **GDPR**: Fleeto processes personal data (user accounts, endpoint user names, IP addresses,
  log content, remote session history) on behalf of customers and their clients. Rules:
  data stays in the EU; retention limits apply to every data type and are enforced
  automatically; deleting a client or endpoint purges its data, with backups expiring on
  their own schedule; every access to personal data is covered by the audit log; a data
  processing agreement template and a breach procedure ship with 1.0.0. Collect only what a
  check or feature needs; log content is never used for anything but the customer's own
  search.
- `.gitignore` excludes `.env*`, `*.pem`, `*.key`, `secrets/` and local Compose overrides.
  CI runs a secret scanner and fails on a hit.

## Robustness requirements

- Idempotent job execution: re-delivered commands must not run twice (job IDs + agent-side dedupe).
- **Acknowledge only after a durable write**: the gateway writes agent batches (check results) and job output chunks to Postgres and only then acks; the agent deletes data from its disk buffer only after the ack. Job output travels as numbered chunks per stream, stored idempotently, completed by a message with counts and hashes, so a dropped connection never duplicates or loses output. PostgreSQL notifications only wake components up; every subscriber also catches up from the database, so a lost notification delays work and never loses it.
- Every external call (integrations, Action1, SMTP) has timeouts, retries with backoff, and a circuit breaker. An integration being down must never degrade core monitoring.
- Migrations are forward-only, tested against a copy of production data, and follow **expand/contract**: the previous release must still run on the new schema so an image rollback works; CI proves it. A release that cannot comply is marked in the release manifest, and `install.sh` then rolls back by restoring the pre-update backup. Details in `MD-Files/ARCHITECTURE.md` §7.
- Backups: nightly `pg_dump` to off-VPS object storage in the EU, per instance, encrypted before upload, or made outside Fleeto (0.6.0, see Secrets); the dashboard warns while neither is configured; restore procedure documented and tested (a backup that has never been restored does not exist). No WAL archiving for now (decided 2026-09-16): archived WAL cannot be restored without physical base backups, so up to 24 hours of data loss is accepted until point-in-time recovery is built.
- Health endpoints on every container; Compose restart policies; every instance self-recovers from a VPS reboot with no manual steps.
- Clock skew tolerance: never trust agent timestamps for ordering; stamp on ingest.
- A remote control session that drops reconnects on its own; a dropped session never leaves input stuck (keys released) on the endpoint.

## Performance requirements

- Log and event search must return first results in under 1 second at 10,000 endpoints. Use GIN/tsvector indexes, time-bucketed partitions, keyset pagination (no OFFSET on large sets).
- Retention is configurable per data type (e.g. raw check results 30 days, aggregates 13 months, logs 90 days) and enforced by TimescaleDB retention policies — the disk on a VPS is finite.
- Dashboard queries read continuous aggregates, never raw hypertables.
- Live endpoint status via database notifications pushed to the UI, not polling loops.
- Remote control: under 100 ms input latency on a LAN-quality link, adaptive quality on poor links.
- Load-test the gateway and ingest path at 10,000 simulated agents before calling anything done; keep the simulator (`Fleeto.LoadTest`) in the repo. Size one VPS for several instances; document the per-instance footprint.

## Integrations

Connector architecture: one interface (`IIntegration`) with typed implementations per
product. Targets: **Action1** (patch management), **Sophos Central** (endpoint health,
detections), **Veeam** (backup job status), **Proxmox VE** and
**VMware vCenter** (host/VM inventory and health). Later: SNMP for network devices,
SMTP/webhooks outbound for alerting (mail, Slack, Teams, and a Ticksy hook when that ships).

Rules: pollers run in workers on their own schedule, results land in the same
check/alert model as agent data (one alert pipeline, not two), credentials encrypted
(see Secrets), every integration is configured globally or per client with a mapping
(an Action1 organization or Sophos tenant maps to exactly one Fleeto client).

## Product scope (v1)

- One instance per customer with its own FQDN, installed and updated by `install.sh`
- Licensing per endpoint: agent-only (free) and managed
- Clients, sites, endpoints; client templates, monitoring templates, policies
- Dashboard with tiles, alerts and recent activity
- Endpoint inventory (hardware, OS, software, patch level) per site
- Checks with per-check intervals (seconds → monthly), thresholds, maintenance windows; checks
  adjustable per endpoint, run now and reset; check history with charts
- Alerting with acknowledgement, hold, deduplication and escalation via email/webhook
- Script library + remote execution with output capture
- Remote control with two-way clipboard and file transfer, built in; remote background with terminal as SYSTEM, files,
  services and processes
- Watchdog service that keeps the agent running and alerts when it cannot
- Patch compliance and deployment through Action1, or by the Fleeto agent itself where Action1 is not used (0.9.0)
- Log and event search
- **Notes**: markdown notes on managed endpoints, with author + timestamp, searchable, included in the audit trail (without the body); a Servicedesk ticket reference follows later (not yet scheduled, see `MD-Files/ROADMAP.md`)
- Users, roles (built-in admin / technician / read-only and custom roles with permissions, 0.6.0), groups, 2FA
- Public REST API with scoped API keys and OpenAPI document
- Integrations: Action1, Sophos, Veeam, Proxmox, vCenter

Explicitly out of scope for v1: mobile device management, network topology mapping, a
package catalog or update repository of Fleeto's own (0.9.0 patches with the tools of the operating system, see Patch management). Note them, do not build them. (File transfer inside remote sessions moved into 0.3.0 on 2026-09-16.)

## Conventions

- **Fleeto is the only name**: namespaces, images, env vars, service names, database objects and user-visible text (decided
  2026-09-15; the internal name Fleetify was renamed in 0.2.1). The old name appears only in the migration code listed in
  `deploy/ci/branding-check.sh`. Run that check (`MD-Files/branding-fleeto.md` §7) before every release.
- UI text in English, tone per `MD-Files/branding-fleeto.md` §8 (calm, no exclamation marks, errors state cause + next step). Use the fixed vocabulary from §6 (instance, client, site, endpoint, agent-only, managed, agent, check, alert, job, policy, patch policy, monitoring template, client template, integration, note, tag, task, remote control session, API key, role, permission, blocked address, allowed address, security incident, security advisory, vulnerability,
  Proxmox web interface, Synology web interface, Fleeto Connect, dashboard, tile, column layout, scan, round, deployment token).
- Follow the Migrify codebase conventions where they exist (project layout, EF Core patterns, MudBlazor usage, email templates).
- **Performance monitor** (0.7.0, `MD-Files/PERFORMANCE.md`): every workers loop derives from `WorkerLoop`, which measures
  each run; a loop that does not is a review finding. Metric keys never contain values: route templates, type names and fixed
  names only, never an id, client code, host name, user, address, path or payload. Never a database write per request: record
  into `PerfRecorder`, which writes once a minute.
- **Dashboard tiles** (0.8.0, `MD-Files/DASHBOARDS.md` §3): everything shown on the dashboard is a tile type in the catalog
  `DashboardTiles` with its permission, sizes, settings, data source and live events, never markup in a page. A feature that adds a
  tile decides whether `DefaultDashboard` shows it; dashboards of the instance get it only when somebody adds it. A tile reads only
  through its own `IDashboardTileSource`, from summaries, never raw tables.
- Tests: unit tests for domain logic, integration tests against real PostgreSQL in CI, the cross-client tests from Security, license-tier enforcement tests, signer rule tests (refused roles, tiers, unapproved scripts, expired jobs), certificate revocation tests, and the load-test scenario. New features without tests are not done, and neither are new features
  that are not in `MD-Files/API.md` or on `MD-Files/API-WAITLIST.md` (see Public API).
- CI on GitHub Actions: build, tests, vulnerability scan, secret scan, the Fleeto grep check. A release is a tagged commit that passes CI.

## Open decisions (revisit before building)

- **Entra ID sign-in and 2FA**: decided on 2026-09-23, see Sign-in and two-factor authentication. Nothing open.
- **Whitelabel depth**: FQDN only (v1) vs. customer logo and product name in the UI and emails.
- **Action1**: decided and verified on 2026-09-20, see Patch management. Nothing open.
- Final product name — "Fleeto" is a working title; a Google Play app "Fleeto" exists in vehicle fleet management. Do the BOIP/EUIPO and domain checks before public use.
- Pricing per managed endpoint is undecided.
- Apple platforms: not supported for now (decided 2026-09-15). When there is demand, decide the depth (monitoring only,
  or also patch/MDM-adjacent features) and get an Apple Developer account for signing and notarisation.
