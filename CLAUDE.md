# CLAUDE.md — Fleeto

Fleeto is an RMM (remote monitoring and management) platform by Steaan, for IT teams managing 1 to 10,000 endpoints across many
clients. This file is the starting point for all development work: the rules, and where to read the details. Read
`MD-Files/branding-fleeto.md` before touching any user-visible text.

## Working agreements

- **Language**: conversation with the developer is always in Dutch. Documentation, code, comments, commit messages, log messages and UI
  text are always in English.
- **Current phase**: 0.9.0 (patch management by the Fleeto agent itself on Linux and Windows, servers and workstations, next to Action1; and
  the public status pages with their status host) was released on 2026-12-22, tested on the first test VPS through `v0.9.0-alpha.1` to
  `alpha.34`; the latest release is 0.9.1 (2026-12-30), the fixes of a security review of all of 0.9.0. What comes next is not decided yet: `MD-Files/ROADMAP.md`. The other integrations moved to "Not yet scheduled" on 2026-09-23.
  Local development runs without Docker (`README.md`); Docker is for the VPS and CI only.
- **Git**: always ask before committing, pushing or tagging. No intermediate commits while a version is being built. Tag a version only
  after its commits are on `main` and CI is green there.
- **Pushing** (2026-12-30): never push to `main` directly, also not for a small change in a document: GitHub refuses a commit without green
  CI, for admins too. Push a branch, open a pull request, wait until every check is green, then merge it with a merge commit. No force push
  to `main`; a tag `v*` or `status-host-v*` is never moved or reused. Never switch a ruleset off to get something through: say what blocks and
  ask. Approval counts per step: push, merge, tag and publish are asked separately. Everything pushed is public at once, also on a branch: a
  security fix is pushed only when its release and the update of the instances follow right away.
- **Source control**: git, default branch `main`, public GitHub repository `404-developer-AI/Fleeto` as `origin` (public since 2026-09-21,
  so CI runs on free GitHub Actions minutes; the release images on ghcr.io stay private). Source-available under the Business Source
  License 1.1 (`LICENSE`): non-production use is granted, production use only to Steaan; each published version turns into Apache-2.0 on
  2030-09-21. Vulnerabilities are reported privately through GitHub (`SECURITY.md`). Conventional commits. Secrets never enter the
  repository, not even in example files with real values; `.gitignore` blocks the usual suspects.
- **Documentation set**: this file in the repository root, everything else in `MD-Files/`. Keep each file to its purpose and update the
  relevant file in the same commit as the change it describes. A rule that prevents mistakes goes here, short; how it works goes in the
  file of its subject, with a "When working on" line here.

| File | Purpose |
|---|---|
| `CLAUDE.md` | Rules, priorities, conventions, product model. Start here. |
| `MD-Files/ARCHITECTURE.md` | Components, data model, data flows, security architecture, install and update flow, UI structure. Large: search it and read by section, not whole. |
| `MD-Files/ROADMAP.md` | Planned versions and what each one delivers, the v1 scope. |
| `MD-Files/CHANGELOG.md` | Unreleased changes plus the two most recent released versions. |
| `MD-Files/CHANGELOG-ARCHIVE.md` | Every released version older than those two. |
| `MD-Files/branding-fleeto.md` | Names, colors, typography, vocabulary, tone of voice. |
| `MD-Files/API.md` | The public REST API as a contract for integrators: authentication, conventions, errors and every endpoint. |
| `MD-Files/API-WAITLIST.md` | Features that are not in the public API yet, added in the same commit as the feature. |
| `MD-Files/performance-monitoring.md` | The generic spec of a built-in performance monitor, shared with other products; not edited for Fleeto. |
| `MD-Files/PERFORMANCE.md` | The performance monitor of Fleeto (0.7.0): how the spec maps onto Fleeto, data model, build plan. |
| `MD-Files/VULNERABILITIES.md` | Vulnerability reporting (0.8.0): security advisories, CVEs on Linux endpoints, end of life (§12). |
| `MD-Files/PROXMOX-WEB.md` | The Proxmox (and Synology, §8) web interface (0.8.0): tunnel through a remote session, Fleeto Connect, security. |
| `MD-Files/DASHBOARDS.md` | The dashboard designer (0.8.0): dashboards linked to roles, tile catalog, grid, designer. |
| `MD-Files/PATCHING.md` | Patch management by the Fleeto agent (0.9.0): scanning, installing, rounds, signer rules, decisions, build plan. |
| `MD-Files/STATUS-PAGES.md` | Public status pages and the separate status host (0.9.0): decisions, build plan. |
| `MD-Files/fleeto-deployment-tokens.md` | Deployment tokens with endpoint approval (0.9.0): rolling out with Intune and Autopilot. |

## Priorities (in this order)

1. **Security** — this product runs with high privileges on customer endpoints. A vulnerability here is a supply-chain attack on every
   client. Security beats features, always.
2. **Robustness** — the platform must degrade gracefully, never lie about endpoint state, and recover from crashes, network partitions and
   bad data without human intervention.
3. **Performance** — dashboards and log search must feel instant at 10,000 endpoints. Slow queries are bugs.

When these conflict, the higher one wins. When in doubt, ask before implementing.

## Versioning and changelog

Semantic versioning `MAJOR.MINOR.PATCH`, started at `0.0.0`.

| Bump | Example | When |
|---|---|---|
| Patch | `0.0.1` | Small release: fixes, small additions, no migration risk. |
| Minor | `0.1.0` | Large release: a milestone from `MD-Files/ROADMAP.md`. |
| Major | `1.0.0` | First production release. Afterwards only for breaking changes. |

- Git tags are `vX.Y.Z`. Server and agent are released together under one version number. Test builds of a version that is not finished use
  a pre-release tag `vX.Y.Z-alpha.N` (decided 2026-09-15, first one `v0.2.0-alpha.1`).
- `MD-Files/CHANGELOG.md` follows Keep a Changelog: an `Unreleased` section on top, then the two most recent released versions, newest
  first. Sections per version: Added, Changed, Fixed, Security, Removed (omit empty ones).
- When a third released version would appear there, move the oldest one to the top of `MD-Files/CHANGELOG-ARCHIVE.md` in the same commit.
  Never edit an archived entry.
- Every release commit updates the version number, `MD-Files/CHANGELOG.md` and, if needed, `MD-Files/ROADMAP.md`.

## Deployment model: one instance per customer

A **customer** is an IT team or MSP that buys Fleeto from Steaan as a service: Steaan runs the instances (SaaS). Every customer gets its own
**instance**: a separate Docker Compose stack with its own database, root key, secrets, licenses, users and FQDN. Instances never share
data. Several instances can run on one VPS; a host-level reverse proxy routes each FQDN to its instance.

- **FQDN whitelabel**: the customer chooses the URL (`rmm.customer.example`). The UI, API, agent gateway, enrollment commands and email links
  all use that FQDN, with TLS certificates issued automatically. Logo and product name in the UI stay Fleeto for now (see Open decisions).
- The customer's own clients are isolated from each other by the client scope; customers by the instance boundary.

## Product model

The hierarchy inside an instance is **Client → Site → Endpoint**. Everything in the UI, the API and the database follows it. The client is
the tenant boundary inside an instance: every query is scoped by client, and deleting a client removes all of its data.

- **Client**: a client code (short, unique, uppercase, e.g. `ACME`) and a name; it has at least one **site**.
- **Endpoint**: a machine with a Fleeto agent, with a **class** `workstation` or `server` (from the OS edition, fixed by fleeto-signer
  when the agent enrolls; what the agent reports later is only shown, and a technician overrides it by hand, 2026-12-26) and a **license tier**
  (see Licensing).
- **Links on three levels** (0.6.0): a **policy**, **patch policy** and **monitoring templates** are linked to a client, a site or one
  endpoint. For the policy and patch policy the most specific link wins (endpoint over site over client); without any, the default policy
  applies and no patch policy. Monitoring templates add up; each says where it can be linked. One rule decides it, in C#, SQL and EF Core kept equal by a test
  (`EffectivePolicyRules`).
- **Servers and workstations** (0.6.0): each of these says whether it is for all endpoints, servers or workstations (the class override
  counts). One for servers never applies to a workstation, wherever it is linked, and the other way round. The default policy is for every
  endpoint. A client or site holds one policy and one patch policy, or one of each for servers and one for workstations.
- **Groups** (0.6.0): a group gives access to every client, also later ones, except the clients, sites and endpoints it excludes, or to the
  ones it includes (also what is added under them later) minus what it excludes. A user that is not an admin sees what its groups give
  together and nothing without a group; an exclude counts only inside its own group. Admins are outside groups and see everything. Part of a
  client never lets a user manage the client or a site as a whole, and a shared template, policy or patch policy is changed only with access
  to everything it is used on. Enforced in the data layer and again by the signer; a change takes effect at once (pages reload, remote
  session connections to what was lost end).
- **Roles with permissions** (0.6.0): a role is a set of permissions from one catalog in code (`Permissions`): per area what a user may view
  and what it may change. Admin, technician and read-only are built in and defined in code (`BuiltInRoles`): never changed, only copied; **a
  new feature decides there whether technician or read-only gets its permission**. A custom role holds exactly what is stored for it, so a
  permission a later release adds is off in it. A user may do what its roles give together; the groups decide where. Admin keeps every
  permission. Permissions of the administration of the instance count only for a user whose groups give every client, and nobody but an admin
  gives or changes roles or users with permissions it does not hold itself. Enforced by web on every page and service call from the database
  (never the cookie) and by fleeto-signer for jobs, remote session tokens, uninstalls and script approval; a change takes effect at once.
- **Moving an endpoint to another client** (0.9.0) is the one exception to "`ClientId` never changes": one database function only web may
  call (`EndpointMoveSql`), refused while something runs on the endpoint, audited under both clients. **Every new table with a client and an
  endpoint decides there whether its rows go along** (a test enforces it).
- **The endpoint description and the comments on alerts** are audited with their length, never their text; notes without their body. The agent
  never changes the description.
- **End of life** (0.8.0): managed endpoints only, never agent-only. **Every operating system Fleeto supports later joins the End of life
  list and `SupportedProducts`** (a test enforces it).
- **Policy**: agent behaviour: check intervals, update ring, script permissions, remote control rules, maintenance windows. **Patch policy**:
  when and how updates are installed, by Action1 or by the Fleeto agent: its engine. For Action1 it holds only options an Action1 automation
  offers (one exception, see Patch management). **Monitoring template**: a named set of checks with thresholds and alert rules.
- **Task** (0.6.0): library scripts that run by themselves as steps. Only library scripts, never a command of its own. The workers write a
  run without a user only for an enabled task (database trigger); fleeto-signer signs it only while the task still asks for it, with the
  script approval of the policy.
- **Restart now and Restart later** (2026-12-18, 0.9.0): permission Restart endpoints, managed only. A planned restart is one open row per
  endpoint that only web plans and cancels; the workers start it within 30 minutes after its time or never, and the signer checks the user
  who planned it again at that moment. One that did not happen stays marked behind the host name with its reason.
- **Storage analysis** (0.6.0): paths are personal data and never appear in logs, alert titles or the audit log.
- **Templates are linked, not copied**: a change applies at once to every client, site and endpoint that uses it; a copy is independent.
  Adjusting a check on one endpoint keeps the template linked. Who a script is available for never changes; a copy gives it to every client
  or another client (2026-12-04): a new script whose version 1 needs approval again. A link a client template made can be replaced on the client
  or site, not removed; the default client template changes no existing client.
- **Maintenance** needs a reason. Its endpoints open and escalate no alerts; open alerts stay open and still resolve.
- **Alerts**: "on hold" (at most 7 days) is never called snooze or mute, and the alert itself stays real. Acknowledging, putting on hold and
  resolving an alert by hand need a comment. During a flood only email, Slack and Teams get digests: a generic webhook always gets every
  notification on its own. Resolved alerts are kept 13 months by default (0.9.1); one that is not resolved is never deleted.
- **Tags**: at most 10 per client; one name is one tag with one color across the instance. Admins rename, recolor
  and delete them.
- **Instance health** (0.6.0): a problem of the instance is not an alert: it belongs to no client or endpoint. The diagnostics report never
  holds secrets or personal data.
- **Dashboards and column layouts** (0.8.0) follow the permissions and groups of the viewer; they never grant anything. Users never change their own columns.

When working on:
- the data model, links, groups, roles or moving an endpoint: read `MD-Files/ARCHITECTURE.md` §2 first.
- maintenance, alerts, hold, notifications, checks, tasks, storage analysis, instance health or client templates ("Client creation from
  template"): read that flow in `MD-Files/ARCHITECTURE.md` §4 first (search its name in bold).
- end of life: read `MD-Files/VULNERABILITIES.md` §12 and `MD-Files/ARCHITECTURE.md` §5 (End of life) first.
- dashboards: read `MD-Files/DASHBOARDS.md` first; column layouts: `MD-Files/ARCHITECTURE.md` §5 (Column layouts of the endpoint list).
- status pages or the status host: read `MD-Files/STATUS-PAGES.md` first.
- pages, tabs, navigation or Settings: read `MD-Files/ARCHITECTURE.md` §10 (UI structure) first.

## Licensing: per endpoint, two tiers

Licenses are counted **per endpoint** and belong to the instance.

| Tier | Cost | What the endpoint gets |
|---|---|---|
| **Agent only** | Free | The agent is installed and visible: online/offline state, inventory (OS, CPU, memory, disks, software, agent version). Nothing else: no policies, no monitoring templates, no checks or alerts, no jobs or scripts, no patching, no remote control. Look, do not touch. |
| **Managed** | Licensed | Everything Fleeto can do. |

- **Agent-only endpoints are unlimited.** No cap per instance, ever; the free tier is the way in.
- An endpoint is agent-only until a technician switches it to managed, which takes one license from the pool. Pool check and tier change are
  one serialized transaction (advisory lock), so concurrent switches can never overspend the pool; bulk switches are all or nothing,
  and a switch is refused when the pool is too small.
- The license is a signed document (ed25519, Steaan private key, public key baked into the build), verified offline. After expiry 14 days of
  grace, then every endpoint behaves as agent-only. Nothing is ever deleted.
- A Steaan management server for licenses comes later: design the license format and the Settings page so it can replace the manual step
  without changing the instance side.
- Every feature checks the endpoint tier server-side, not only in the UI. Tests prove that an agent-only endpoint rejects jobs, policies and
  remote control at the API, signer, gateway and agent level.

When working on licensing: read `MD-Files/ARCHITECTURE.md` §5 (Licensing) and §4 (Switching an endpoint to managed) first.

## Remote control

Screen takeover is built into Fleeto: no external tool, no third-party account. Kinds of session: **Remote control** (the screen, served by
the agent), **Remote background** (terminal, files, services and processes, served by the watchdog so it also works when the agent is
broken), **Proxmox web interface** and **Synology web interface** (0.8.0, through **Fleeto Connect** on the technician's PC). Managed
endpoints only, and only for users whose roles give that kind (admins and technicians by default). Rules:

- End-to-end encrypted between browser and endpoint over a WebSocket relay on port 443, no WebRTC; authorised per participant with a
  single-use token of 60 seconds. The browser accepts the endpoint's key only by the fingerprint the instance recorded, so a compromised
  gateway cannot sit in the middle.
- The keyboard never changes characters on the way, also on the Windows sign-in screen with another layout.
- Servers never prompt and show no banner. Workstations follow the policy (consent default off, banner default on): an explicit refusal ends
  the session, and the prompt always names the technician. Remote background never prompts.
- Audited per session, participant and action; never terminal content. Files are never stored on the server.
- The agent connects the Proxmox web interface to `127.0.0.1:8006` and the Synology one to `127.0.0.1:5001`, and to nothing else (another
  port is not supported and says so). Fleeto never sees the pages or the password. Fleeto Connect takes the keys of the endpoint only from the
  signed token, verified with the instance signing key it pinned at the first session (0.9.1): that key never changes without a new question on
  every technician's PC.
- Windows 10 and Server 2016 or newer, and Linux with X11. On Wayland, or without a graphical desktop, remote control is not offered or says
  so; remote background works. macOS is not supported for now (2026-09-15).
- At most one remote control session per Windows session: opening another joins it. Remote background: up to 8 sessions per endpoint.
- Of several technicians only the first is asked for consent. Consent belongs to the person who gave it: when somebody else comes on the
  screen, they are asked again and nothing is shown until they answer (2026-12-26). No answer grants access after the timeout, and so does nobody being signed in;
  Deny stays the default button.
- A session without input closes after the policy's idle timeout (default 30 minutes); there is no maximum duration. A file is at most 10 GB,
  by policy.

When working on remote sessions: read `MD-Files/ARCHITECTURE.md` §4 (Remote session and the parts after it), §3 (Remote background) and §5
(Remote control) first; on the Proxmox or Synology web interface or Fleeto Connect: `MD-Files/PROXMOX-WEB.md`.

## Sign-in and two-factor authentication

Every user signs in with two factors: local accounts with a password (Argon2id) and TOTP, linked users through **Microsoft Entra ID**
(OpenID Connect, 0.5.0). Rules (decided 2026-09-23 and 2026-09-24):

- **The owner's own people, nobody else**: an instance holds one tenant id; a token from another tenant is refused, and so is a guest account.
  The people of the clients and any external identity sign in with a local account.
- **A user is linked to a local user by an admin**, members of the tenant only, never guests. No account is created automatically: the local
  user holds the roles and groups, and unlinking or disabling it closes the door. A user whose groups give only part of the clients may be
  linked too (2026-12-18).
- **Matched on `oid` and `tid` from the token**, never on the email address: an address changes and can be given to somebody else, which would
  hand over the account with it.
- The second factor of a linked user is the customer's choice (Fleeto's own TOTP by default); switching "Microsoft handles the second factor" off
  ends the sessions of linked users. Switching it on needs an admin with a fresh code. Local accounts always keep TOTP.
  Only that switch skips the code of Fleeto, never what the token says; while it is off, a linked user without an authenticator sets one up with
  a one-time setup code of an admin (0.9.1).
- **Sign out ends the session**: every tab of that browser and every copy of its cookie; a page resolves its caller again for every read (`FleetoPageBase`).
- **A linked user has no local password**: one way in, one place to disable an account, and the password form answers a
  linked account as it answers a wrong password. At least one admin keeps a password and TOTP as the
  break-glass account for an Entra ID outage: Settings refuses to link, demote or delete the last one.
- **Only the workers talk to Microsoft**, as for every external product; they write back the claims Fleeto needs, never a token.
  Web's request is typed, never a proxy, so the client secret stays with the workers.

When working on sign-in or Entra ID: read `MD-Files/ARCHITECTURE.md` §5 (Sign-in with Microsoft Entra ID) first.

## Security monitor (0.7.0)

Fleeto watches for attacks itself and refuses the addresses they come from. Rules (decided 2026-10-22):

- **Inside Fleeto, per instance**: web and the gateway enforce, nothing on the host (no firewall rule, no fail2ban, the host Caddy
  unchanged), managed in Settings, Security and audited. No blocking by country.
- **Signals, never a write per request**: counted per minute and address (an IPv6 address with its /64), written once a minute, kept 30 days
  (2026-12-23).
- **What a caller without a session or certificate can make Fleeto do or store has a limit over all addresses together**, never only one per
  address: an IPv6 caller has as many as it wants (2026-12-23). Failed sign-ins above a number share one audit entry.
- A path Fleeto never serves gets a bare 404 and counts. A real route is never judged by its path.
- **An allow always wins. Private and reserved ranges are never blocked**, whatever lists them. An admin cannot block a network wider than /8
  or /19, or one holding their own address. A manual block holds everywhere; an automatic block or a blocklist never refuses an agent that
  presents a valid certificate. The list fails open while it was never loaded.
- Automatic blocks are never permanent, and never hit an allowed address, a reserved range or a network a user signed in from or a managed
  endpoint connected from in the last 30 days; an admin can switch automatic blocking off. What a page
  elsewhere can make the browser of a visitor send (`Sec-Fetch-Site: cross-site`, a foreign `Origin`, a broken off TLS connection to the
  agent port) is reported but never blocks on its own (2026-11-10, 2026-12-23), and never uses up the sign-in attempts of that visitor.
- 16 blocked /64 networks of one IPv6 /48 become one automatic block of the /48, never when it holds a network to keep free (2026-12-23).
- A blocklist never refuses a network a user signed in from in the last 30 days (2026-11-10). CrowdSec is fetched once a day, also after a
  failure: its plan answers 429 to more, and only at `admin.api.crowdsec.net`. A list that looks broken is refused. **No sharing with CrowdSec.**
- Security incidents are not alerts: they belong to no client. Handling one needs a comment; a scan Fleeto blocked by itself sends no
  notification, and of incidents about an address at most 10 of a kind an hour are announced one by one.

When working on the security monitor: read `MD-Files/ARCHITECTURE.md` §5 (Security monitor) first.

## Public API

Every instance exposes a versioned REST API (`/api/v1`) so the customer can pull data out of Fleeto into other tools.

- **API keys** created in Settings by an admin, or by a user that holds every permission of read-only itself: named, optionally limited to clients, optionally expiring, revocable, shown once and stored
  hashed. Format `flt_<id>_<secret>` with a 256-bit random secret, so SHA-256 is a sufficient hash and secret scanners recognise leaked keys.
  Every call is rate limited and audited.
- Keyset pagination, ISO 8601 timestamps in UTC, stable field names once 1.0.0 ships.
- **Read-only** (decided 2026-09-15): `GET` only, with the same client scope and license checks as the UI. Write access only when there is
  demand.
- The API reuses the application services of the UI where their shape fits, so it cannot drift from what the UI shows.
- **API documentation is part of the API** (decided 2026-09-15, very important): `MD-Files/API.md` documents the whole public API
  (authentication, conventions, errors, rate limits, and every endpoint with its parameters, response fields, allowed values and an example)
  so completely that another developer or an AI can build an integration from that file alone, without reading the code. Every API change
  updates it in the same commit; a test fails when an endpoint in the OpenAPI document is missing from it, or documented but not built.
- **API waiting list** (decided 2026-09-15, very important): every feature that adds or changes data or actions in Fleeto and is not in the
  public API gets an entry in `MD-Files/API-WAITLIST.md` **in the same commit as the feature**, even when the API work comes much later. When
  the API part is built, the entry moves into `MD-Files/API.md`. A feature is not done until it is in the API or on the waiting list.

When working on the API: read `MD-Files/ARCHITECTURE.md` §6 and the conventions in `MD-Files/API.md` first.

## Patch management: Action1 and Fleeto

Fleeto keeps no package catalog and no update files of its own. Where **Action1** is used, patch management is delegated to it through its
REST API; elsewhere (0.9.0) the Fleeto agent patches with the tools of the operating system: the Windows Update Agent, apt or dnf of the
endpoint decide what exists.

The engine (0.9.0, decided 2026-11-04):

- **The engine is a property of the patch policy** (`PatchPolicies.Engine`: Action1, the default and every policy made before 0.9.0, or
  Fleeto).
- **One endpoint is never patched by both.** One rule (`PatchEngineRules`, in C#, SQL and EF Core kept equal by a test): none without a
  Fleeto agent or on an agent-only endpoint; Action1 when the Action1 agent runs on it or Action1 reports it; otherwise Fleeto on Windows,
  Windows Server, Ubuntu, Debian, AlmaLinux and Proxmox VE; none on Synology DSM (it updates itself). A Fleeto policy on an endpoint of
  Action1 installs nothing and says so; only a policy of engine Action1 becomes an Action1 automation. Fleeto never removes an Action1 agent
  by itself, except after the confirmed choice below.
- **One choice for the instance** (2026-11-27): Settings, Instance, setting `patching.manager`; an instance with an Action1 integration got
  Action1, every other one Fleeto. With Fleeto every patch policy is of engine Fleeto (choosing it converts them, never widening an enabled
  one), nothing installs or offers the Action1 agent (web, workers and signer refuse), the Action1 agent check is not offered, Action1 stops
  following clients, and the Action1 agents of the managed endpoints (agent-only on request) are removed, through Action1 or by a signed job,
  after a confirmation that lists every endpoint; admins only, with a fresh TOTP. Switching back converts nothing.

Patching by Fleeto:

- Every managed endpoint whose engine is Fleeto is scanned, also without a patch policy; installing needs a patch policy or a technician.
- A scan changes nothing on the endpoint (Microsoft Update is registered only when a Fleeto patch policy asks for it, through the signed
  configuration). Every scan is stopped for good after 2 hours; on Windows it runs in a process of its own that the agent can end.
- **Installing is a signed job** that fleeto-signer composes from the deployment and the policy (identifiers, filters and switches, never a
  script); a round of a patch policy is written only by the workers, only for an enabled Fleeto policy that applies, and checked again by the
  signer. Linux installs everything (`dist-upgrade`) unless the policy says security updates only; drivers on Windows only by a policy
  option; no third-party applications in 0.9.0.
- On Windows an installation of everything missing searches again after installing and after its restart: at most 3 passes, never wider than the
  policy.
- **A round that a restart of the endpoint interrupts** (2026-12-14) gets one second attempt: a new signed job after a later scan, within the
  retry window; never for a feature update or a deployment by hand.
- **A feature update** (a new version of Windows) never counts as missing and "all updates" never holds it: it is installed alone, on a
  workstation, by hand or by a round whose policy names the highest version allowed, with its own wait after the release (default 30 days),
  after the other updates of the round and at most 3 attempts in 90 days. A round never moves Windows 10 to 11 (by hand it can). Never on a
  server, whatever its class override says.
- Scans that keep failing, or a first scan that never arrives, open the patch state alert after 2 days; only a scan that read the updates
  resolves it.
- **Restarts** only when the policy (`AutoReboot`) or the technician's deployment allows them, never with a consent prompt; on a workstation
  with a signed-in user the notice is always shown first. The user can postpone it within the limit of the patch policy, never past a day,
  and without an answer the endpoint restarts when the countdown ends. A server is never postponed (2026-12-16): its signed-in users get a
  warning with OK only, or with the warning off the final minute alone. With nobody signed in, a disconnected session counting as signed
  in, every endpoint restarts after the final minute (2026-12-16). A round never restarts a Proxmox VE host (a
  cluster would lose its quorum): it installs and the tab says "Restart required".
- **The timeout never kills the package manager**: the job times out and frees its slot, a new patch job waits until the earlier process
  ended, and the next scan tells what was installed.

Action1 (0.4.0 and later):

- **Endpoints are matched only by the Action1 id the Fleeto agent reads** on the endpoint (`agent.guid`), never by host name: a wrong match
  would show one machine's patch state on another. That id is only the word of an agent, so every move to
  the organization of another client waits for an admin's confirmation, for the endpoint that was shown (2026-12-25, `Action1Claims`).
- One enterprise credential per instance, not per client; another account or mapping needs an admin with a fresh code. Use the EU region, so patch data stays in the EU.
- **Starting a deployment is an ordinary privileged action**: the permission Deploy updates (admins and technicians by default), on managed
  endpoints, recorded in the audit log like a job. No second-admin approval, because Action1 installs only what is in its own catalog. A deployment installs what Fleeto showed: "every missing update"
  is sent with `require_update_approval: "no"`, so update approval in Action1 is not a gate.
- Fleeto only touches the automations it made, known by the id it stored; the others in an organization are shown as a warning on the client,
  because an endpoint they target can be patched twice. Without a patch policy Fleeto schedules nothing. Only options the Action1 API offers
  exist in an Action1 policy (no daily schedule, and Action1 takes no description), except turning automatic Windows Update off, which the Fleeto agent does: it sets
  `NoAutoUpdate` only when it is missing, a group policy wins, and it undoes only its own change.
- A check Fleeto evaluates itself, such as "Missing updates", never reaches the agent and cannot be run now; an endpoint whose missing updates
  were not read in detail gets no result, and declined updates and updates without a release date do not count. A failed round is not an alert of its own but the "Scheduled patching" check.
- The job of the automatic installation of the Action1 agent has no user behind it: only the workers may write it and only of this type,
  enforced in the database, and fleeto-signer signs it only while the patch policy of the endpoint still asks for it. A failure is tried again
  after 1, 6 and 24 hours, then Fleeto stops; it counts as installed only once Action1 reports the endpoint. An agent removed through Fleeto is
  not installed again by itself, and installing refuses an endpoint that already reports an Action1 agent.
- Action1 removes an organization only once it holds no endpoints. The credentials need `manage_organizations` and `manage_endpoints` (following
  clients, the agent) and `view_automations` and `manage_automations` (patch policies).
- **Only the workers talk to an external product.** Web runs on a network without outbound NAT (`deploy/compose/compose.yml`), so what an admin
  starts in Settings is a request web writes to the database and notifies on `fleeto_integrations`; the workers make the call and write the
  result back. The rule for every integration.
- **Polling stays under Action1's budget**: Action1 recommends fewer than 30 requests a minute per enterprise; the workers hold one token bucket
  at 20 a minute for all clients together, honour `details.retry_after` from a 429, and fall back to the circuit breaker.
- **An installer link counts only after an admin confirmed it** (0.9.1, fresh code): web stores a hash of client, organization and link that only
  web may write, and web, the workers and fleeto-signer install nothing without it. An organization is taken over without a question only when
  it carries `[CODE] Name`.
- **Never repeat a request to make something in Action1 whose outcome is unknown**: save that it was sent, put the id of Fleeto's row in the name
  and look it up; a listing that is `Partial` never proves that something is gone. Removing the integration deletes the automations of Fleeto
  first; switched off, Action1 goes on with them, and the UI says so.
- **What Action1 leaves out or cannot be read is unknown and never good** (`PatchStateRules`, 0.9.1): it keeps an open alert open and counts nowhere
  as compliant. An Action1 agent is removed only while no other endpoint of any client has the same Action1 id.
- An endpoint Action1 no longer patches (above its license quota) opens an alert, so an unpatched endpoint never looks compliant.

When working on:
- patching by Fleeto, the engine or the choice of the instance: read `MD-Files/PATCHING.md` first (§2 engine, §4 and §19 scanning, §5
  installing, §16 choice of the instance, §17 restart, §18 searching again and feature updates, §20 interrupted rounds).
- Action1: read `MD-Files/ARCHITECTURE.md` §9 first.

## Install and update

One script does both, on a fresh or an existing Ubuntu VPS: `install.sh`, per instance; a VPS can hold several. Steaan runs every instance
(SaaS, decided 2026-09-15): customers never install Fleeto themselves.

- **Never `curl | sudo bash`.** `install.sh` is downloaded from the release with its signature and verified against the Steaan release public
  key before it runs. Every release carries a manifest with image digests, signed with the release key outside CI; `install.sh` verifies it
  and pulls images by digest only. A signature never says a release is the newest: install.sh and the status host refuse an older one before
  anything of it runs (0.9.1).
- **The public keys of a release are files in `deploy/keys/`** (0.9.1), never settings on GitHub. `deploy/sign-release.ps1` signs only what the
  workflow run of a tested commit on `main` made; a new manifest field is added there in the same commit.
- `install.sh` is idempotent and safe to re-run; a failed update rolls back to the previous images. `--check` changes nothing on the instances.
  Web and the gateway publish no port on the VPS: the host Caddy reaches them on a fixed address in the edge network (0.9.1).
  It asks once per VPS for two read-only GitHub tokens and stores them root-only.
- Agents are installed with a one-line command generated in the UI (it carries the instance FQDN, the site enrollment token and the instance
  CA fingerprint) and self-update from the server, staged by update ring per policy. The server only distributes binaries; the agent installs
  one only if the release manifest signed with the Steaan release key lists its SHA-256, and never an older version.
- Only a binary that reports another version than its manifest, or a new version that does not come up, counts as a defect of a release; a
  probe that cannot run is retried like a transient failure.
- **Recover agent** (2026-11-30, 0.9.0): a user with Recover agents (admins and technicians by default) restarts the Fleeto agent or watchdog
  of a managed endpoint, and the other service does it (stop, end a hung process, start, wait until connected), as a signed job of type
  `RecoverAgent` or `RecoverWatchdog`, at most 3 per endpoint a minute. The watchdog accepts that one job type and no other; the agent never
  recovers itself.

When working on:
- pushing, pull requests or the rulesets on GitHub: read `deploy/RELEASING.md` (To `main` through a pull request) first.
- `install.sh`, releases or the host proxy: read `MD-Files/ARCHITECTURE.md` §7, `deploy/README.md` and `deploy/RELEASING.md` first.
- agent updates or recovery: read "Agent update", "Roll an agent update out again" and "Recover agent" in `MD-Files/ARCHITECTURE.md` §4 first.

## Architecture in one paragraph

Ubuntu VPS, Docker Compose, one stack per instance behind one host-level **caddy** (reverse proxy, automatic TLS, routes by FQDN; agent traffic
to `agents.<fqdn>` is passed through by SNI, never terminated, with a PROXY protocol header so the gateway sees agent addresses). Per
instance: **fleeto-web** (Blazor Server UI + public REST API, .NET, MudBlazor, Migrify conventions), **fleeto-gateway** (mTLS WebSocket
endpoint for agents, remote control relay), **fleeto-signer** (the only holder of the instance signing key and internal CA, no listening
port), **fleeto-workers** (checks, alerting, integration pollers, patch orchestration, retention, backups) and **postgres** (PostgreSQL 17 +
TimescaleDB, the only durable store; its LISTEN/NOTIFY carries cross-container notifications, never the only copy of anything). Agents are
one Go codebase, one static binary per platform; a second service, the **watchdog**, with its own certificate, keeps the agent running,
installs agent updates and serves the remote background. No Valkey: the signer may only talk to the database, so database notifications are
needed anyway, and one mechanism is simpler on a single VPS. Details, diagrams and data model: `MD-Files/ARCHITECTURE.md`.

## Security requirements (non-negotiable)

- **Enrollment**: one-time enrollment token (per site, expiring, revocable, stored hashed) exchanged for a unique per-agent certificate (90
  days, auto-renewed, TPM-backed key where available). All agent traffic is mTLS. No shared API keys across agents. The agent never sends the
  token: it signs its request with a key derived from it, for its own certificate key alone, so the gateway never holds a token
  (2026-12-26), and no install command puts it on a command line (`--token-file`). An agent accepts no job or configuration signed before its own enrollment, the moment of which the instance CA signs.
- **Deployment tokens** (2026-11-30, 0.9.0, `MD-Files/fleeto-deployment-tokens.md`): for Intune and Autopilot a site can have an enrollment
  token without a limit on uses that never expires (or after one year), created with Add endpoints and the whole site, no fresh TOTP. Every
  endpoint that enrolls with it **waits for approval**: agent-only (a check constraint), so it gets nothing that runs code, until a user with
  Approve endpoints (admins and technicians by default) and the whole site approves it, optionally moving it within the client and switching
  it to managed, or rejects it (deleted with its certificates). Only fleeto-signer creates a waiting endpoint and only web approves one
  (trigger). At most `MaxPending` (default 25, 1 to 500) wait per token; the workers reject after 14 days. The Intune package reads the token from `token.txt` (`--token-file`), never from the command line. **Fleeto never approves by
  itself and never checks a client's Microsoft tenant**: it is not connected to those tenants, and is not meant to be.
- **An installer built once keeps working** (2026-11-30): an Intune package or a saved install command holds no agent, only the instance
  address, the token and the CA fingerprint, and downloads the agent of the current release when it runs. So every later release keeps
  `fleeto-agent install --server --token --token-file --ca-fingerprint` with the same meaning, the download path
  `/agent/download/<platform>-<architecture>`, `/agent/download/manifest.json` with its `.installsig` and the enrollment endpoints of the gateway (`/v1/ca`, `/v1/enroll`) working; a change that
  breaks one of them is a breaking change and needs a decision recorded here. The package is rebuilt only when the token is revoked or
  expires, the FQDN changes, the instance CA is replaced (it lasts 10 years) or, for a package
  that checks the first program, Steaan replaces the install key. **One exception** (decided 2026-12-26): a deployment token
  of the first format (`fet_`) has to be sent as it is, so it works for 30 days after the update that brought the second (`fet2_`), at most
  until its own expiry; Instance health and the token list say so, and its package is rebuilt once. Every other token of the first format
  keeps its own, short lifetime, except for Enroll again, which refuses it.
- **Revocation**: the gateway accepts a client certificate only when it is on the allow list in the database (issued, not revoked, not
  expired) and drops live connections the moment a certificate is revoked. Deleting an endpoint removes its certificates. A certificate
  connecting twice at once is refused and raises an alert (cloned VM).
- **Uninstall on deletion** (0.6.0): for 30 days the gateway recognises the certificates of a deleted endpoint for one purpose only: to deliver
  an uninstall command signed by fleeto-signer, only for an endpoint that no longer exists, deleted by a user who may delete endpoints or
  clients. Agent and watchdog verify it against the pinned instance key, also on an agent-only endpoint. Settings, Agent
  uninstalls lists them.
- **Signing keys, never mixed** (ed25519, the install key RSA 3072):
  - the **Steaan release key** signs agent binaries, `install.sh` and the release manifest. It lives offline on a hardware token, never on a
    VPS or in CI secrets; its public keys are compiled into the agent and `install.sh`. A compromised instance cannot push an agent update.
  - the **Steaan install key**, offline like the release key, signs the release manifest once more, only so that install commands and Intune
    packages can check the first agent before they start it (0.9.1). A build without its public key says that it does not check; a build with
    it never falls back.
  - the **instance signing key** signs jobs, policies, check definitions and remote control session tokens for one instance. It is held only by
    **fleeto-signer**, which re-checks the permission of the user, tier, script approval and validity before signing. Agents pin its public key
    at enrollment.
  The key ceremony is documented in `MD-Files/ARCHITECTURE.md`.
- **Jobs expire**: every signed job carries `InstanceId`, `EndpointId` and `ValidUntil` (default 24 hours, maximum 7 days). Signer, gateway and
  agent all refuse expired jobs.
- **Script approval**: per policy, scripts can require approval by a second person with the permission to approve scripts (fresh TOTP) before
  they run; each change needs new approval. Off by default, recommended for servers. Switching it off needs the same permission, and so does
  taking an endpoint out from under a policy that requires it: linking, unlinking, deleting, narrowing the endpoints a policy is for, moving an
  endpoint, overriding its class or changing a client template (2026-11-10, 0.9.0). A script check runs a library script on every endpoint it
  reaches, so managing one, saving a new version of a script one uses, or linking a monitoring template that holds one, needs View scripts and Run scripts.
  The same holds for a task with a script and for every change that brings either to an endpoint (a new client from a template, a move, a class; `ScriptPlacementGuard`).
- **Accepted risk**: full control of fleeto-web still lets an attacker get jobs signed within the signer's rules, and write a script approval. The signer keeps the key out
  of web, enforces the rules and rate limits, and is the single audited choke point (`MD-Files/ARCHITECTURE.md` §5).
- **What a container may write is limited in the database** (`RoleWriteLimitSql`, 0.9.1): a new column of an endpoint, job, certificate or
  signing request, or a new audit action, decides there which role writes it. What the signer must be able to trust is in a table only the
  signer writes. A setting the workers write is added to `RoleWriteLimitSql.Settings`, or the database refuses it. Only web writes audit entries in the name of a user, except those of the gateway about a remote session.
- **Command authorization**: every job records who initiated it, when, on which endpoints, with what payload. Immutable audit log for all
  privileged actions (script run, script approval, patch, remote control session, credential change, API key change, license change, login,
  permission change, certificate revocation, client or site deletion).
- **Remote control** is the highest-risk feature: see the rules under Remote control.
- **Remote terminal** (0.3.0): interactive terminal as SYSTEM or root in the remote background session, with the same token, encryption and
  audit as remote control, managed endpoints only. Available to every user with the permission remote background, also where script approval is
  required: accepted risk (`MD-Files/ARCHITECTURE.md` §5).
- **Web/API**: 2FA (TOTP) for all local users and MFA through Entra ID for linked users, session hardening, per-endpoint rate limiting, strict
  input validation, parameterized queries only, CSP with a nonce and without unsafe-inline for scripts (styles need `'unsafe-inline'` because
  MudBlazor renders inline style attributes).
- **Least privilege**: containers run as non-root, read-only filesystems where possible, no Docker socket exposure to app containers, one
  database role per container. Instances on the same VPS share nothing but the host proxy: separate networks, volumes and secrets. The host
  proxy is not secret-free: it holds the TLS keys of every instance FQDN on the VPS, so it is pinned, minimally configured and its admin API is
  local only.
- **Multi-tenancy discipline**: every query is scoped by client; every client-owned table carries its own `ClientId` (denormalized on purpose,
  kept consistent by composite foreign keys to the parent); write tests that prove cross-client reads fail. Inside a client the same filters
  limit a user to the sites and endpoints its groups give. Instances are separate stacks, so cross-instance access is impossible by
  construction, not by a filter.
- Dependency policy: minimal, well-maintained packages; `dotnet list package --vulnerable` and `govulncheck` in CI; fail the build on known CVEs.

When working on keys, signing, revocation or enrollment: read `MD-Files/ARCHITECTURE.md` §5 first, and its flow in §4.

## Secrets, keys and personal data

- **All secrets live in the database, encrypted at rest**: integration credentials (Sophos, Veeam, vCenter, Proxmox, Action1), SMTP, Microsoft
  Entra ID and Microsoft Graph client secrets or certificates (with their expiry date, warned about before they expire), webhook secrets,
  backup destination credentials, the instance signing key and internal CA key (encrypted under the signer key, readable only by
  fleeto-signer), TOTP seeds and recovery codes (under the web key, which the workers never get, 0.9.1), enrollment tokens and API keys (hashed), the license document. Nothing in `.env`, `appsettings` or any other
  file on the server, and nothing in the repository. The Steaan release and license signing keys never touch a server at all.
- **Envelope encryption**: one root key (KEK) wraps per-purpose data keys (DEKs) that are stored, wrapped, in the database. DEKs encrypt the
  data with AES-256-GCM. Rotation of keys is not built yet (`MD-Files/ROADMAP.md`).
- **The root key, the signer key and the web key are the only keys that cannot live in the database** (they would encrypt themselves). `install.sh`
  generates them per instance and stores them as Docker secrets: root-owned files readable only by the container user (`0440 root:10001` in a
  `0700` directory) outside the repository, never in `.env`, never in a Compose file, each mounted only in the containers that need it (root
  key: web and workers; signer key: signer; web key: web). Database passwords are handled the same way. Offline backups of the three keys are part of the key
  ceremony.
- User passwords: Argon2id. A lockout stops new sign-ins only, never a session or a signed job, and the sign-in form never tells which
  accounts exist (0.9.0). Secrets are never logged, never returned by the API after creation (write-only fields), never included in backups
  in plaintext.
- **Backups leave the VPS encrypted with a public key**: the VPS holds only the backup public key; the private key is created in the key
  ceremony and stays offline. Backup storage credentials are write-only, so a compromised VPS can neither read nor delete backups; the bucket
  needs versioning with Object Lock, or it could overwrite them (0.9.1). An admin can
  choose **backups made outside Fleeto** (2026-10-13, 0.6.0, for example a Veeam image of the VPS), with a required description;
  Fleeto then makes none of its own (except before an update) and counts the backups as healthy. Accepted risk:
  such an image holds the database with the root key, signer key and web key, protected only by the repository it is kept in
  (`MD-Files/ARCHITECTURE.md` §5).
- **GDPR**: Fleeto processes personal data (user accounts, endpoint user names, IP addresses, log content, remote session history) on behalf of
  customers and their clients. Data stays in the EU; retention limits apply to every data type and are enforced automatically; deleting a client
  or endpoint purges its data, with backups expiring on their own schedule; every access to personal data is covered by the audit log; a data
  processing agreement template and a breach procedure ship with 1.0.0. Collect only what a check or feature needs; log content is never used
  for anything but the customer's own search.
- `.gitignore` excludes `.env*`, `*.pem`, `*.key`, `secrets/` and local Compose overrides. CI runs a secret scanner and fails on a hit.

## Robustness requirements

- **Text that is stored is cut only with `SafeText.Cut`**, never `value[..max]` (a test enforces it), and a workers loop that saves rows of
  many endpoints together does it through `IsolatedBatch`: one endpoint never holds back the others (`MD-Files/ARCHITECTURE.md` §5).
- **What one endpoint can make Fleeto store, or hold of something the endpoints share, has a limit per endpoint** in the gateway and in
  check evaluation (a new check type decides in `CheckTargets` whether it has one target), also with a valid certificate; reaching it is recorded once a day, never silent (`MD-Files/ARCHITECTURE.md` §5, Limits for one endpoint).
- Idempotent job execution: re-delivered commands must not run twice (job IDs + agent-side dedupe).
- **Acknowledge only after a durable write**: the gateway writes agent batches (check results) and job output chunks to Postgres and only then
  acks; the agent deletes data from its disk buffer only after the ack. Job output travels as numbered chunks per stream, stored idempotently,
  completed by a message with counts and hashes, so a dropped connection never duplicates or loses output. PostgreSQL notifications only wake
  components up; every subscriber also catches up from the database, so a lost notification delays work and never loses it.
- Every external call (integrations, Action1, SMTP) has timeouts, retries with backoff, and a circuit breaker. An integration being down must
  never degrade core monitoring.
- Migrations are forward-only, tested against a copy of production data, and follow **expand/contract**: the previous release must still run on
  the new schema so an image rollback works; CI proves it. A release that cannot comply is marked in the release manifest, and `install.sh` then
  rolls back by restoring the pre-update backup (`MD-Files/ARCHITECTURE.md` §7).
- Backups: nightly `pg_dump` to off-VPS object storage in the EU, per instance, encrypted before upload, or made outside Fleeto (see Secrets);
  the dashboard warns while neither is configured; restore procedure documented and tested (a backup that has never been restored does not
  exist). No WAL archiving for now (2026-09-16): archived WAL cannot be restored without physical base backups, so up to 24 hours of data loss is
  accepted until point-in-time recovery is built.
- Health endpoints on every container; Compose restart policies; every instance self-recovers from a VPS reboot with no manual steps.
- Clock skew tolerance: never trust agent timestamps for ordering; stamp on ingest.
- **A stored time in the future is never believed** (`StoredTimes`), and work that deletes for good asks `ClockGuard` first (0.9.1): the clock of
  the VPS can be wrong for a while. A workers loop that can take longer than 5 minutes sets its own `MaxRunDuration`; past it the run is cancelled.
- A remote control session that drops reconnects on its own; a dropped session never leaves input stuck (keys released) on the endpoint.

## Performance requirements

- Log and event search must return first results in under 1 second at 10,000 endpoints. Use GIN/tsvector indexes, time-bucketed partitions,
  keyset pagination (no OFFSET on large sets).
- Retention is configurable per data type (e.g. raw check results 30 days, aggregates 13 months, logs 90 days) and enforced by the workers, which
  drop whole days only while the clock can be trusted (never a TimescaleDB retention policy) — the disk on a VPS is finite.
- Dashboard queries read continuous aggregates, never raw hypertables.
- Live endpoint status via database notifications pushed to the UI, not polling loops.
- Remote control: under 100 ms input latency on a LAN-quality link, adaptive quality on poor links.
- Load-test the gateway and ingest path at 10,000 simulated agents before calling anything done; keep the simulator (`Fleeto.LoadTest`) in the
  repo. Size one VPS for several instances; document the per-instance footprint.

## Integrations

Connector architecture: one interface (`IIntegration`) with typed implementations per product. Targets: **Action1** (patch management, built),
**Sophos Central** (endpoint health, detections), **Veeam** (backup job status), **Proxmox VE** and **VMware vCenter** (host/VM inventory and
health). Later: SNMP for network devices and a Ticksy hook.

Rules: pollers run in workers on their own schedule, results land in the same check/alert model as agent data (one alert pipeline, not two),
credentials encrypted (see Secrets), every integration is configured globally or per client with a mapping (an Action1 organization or Sophos
tenant maps to exactly one Fleeto client). When working on an integration: read `MD-Files/ARCHITECTURE.md` §9 first; Action1 is the example.

## Product scope (v1)

The features that belong to v1 are listed in `MD-Files/ROADMAP.md` (1.0.0, Product scope). Explicitly out of scope for v1: mobile device
management, network topology mapping, a package catalog or update repository of Fleeto's own (0.9.0 patches with the tools of the operating
system). Note them, do not build them.

## Conventions

- **No placeholder UI**: a feature that is not built has no button, tab or menu item, not even a disabled or hidden one.
- **Fleeto is the only name**: namespaces, images, env vars, service names, database objects and user-visible text (decided 2026-09-15; the
  internal name Fleetify was renamed in 0.2.1). The old name appears only in the migration code listed in `deploy/ci/branding-check.sh`. Run that
  check (`MD-Files/branding-fleeto.md` §7) before every release.
- UI text in English, tone per `MD-Files/branding-fleeto.md` §8 (calm, no exclamation marks, errors state cause + next step). Use the fixed
  vocabulary from §6 (instance, client, site, endpoint, agent-only, managed, agent, check, alert, job, policy, patch policy, monitoring template,
  client template, integration, note, tag, task, remote control session, API key, role, permission, blocked address, allowed address, security
  incident, security advisory, vulnerability, Proxmox web interface, Synology web interface, Fleeto Connect, dashboard, tile, column layout, scan,
  round, deployment token).
- Follow the Migrify codebase conventions where they exist (project layout, EF Core patterns, MudBlazor usage, email templates).
- **Performance monitor** (0.7.0, `MD-Files/PERFORMANCE.md`): every workers loop derives from `WorkerLoop`, which measures each run; a loop that
  does not is a review finding. Metric keys never contain values: route templates, type names and fixed names only, never an id, client code, host
  name, user, address, path or payload. Never a database write per request: record into `PerfRecorder`, which writes once a minute.
- **Dashboard tiles** (0.8.0, `MD-Files/DASHBOARDS.md` §3): everything shown on the dashboard is a tile type in the catalog `DashboardTiles` with
  its permission, sizes, settings, data source and live events, never markup in a page. A feature that adds a tile decides whether
  `DefaultDashboard` shows it; dashboards of the instance get it only when somebody adds it. A tile reads only through its own
  `IDashboardTileSource`, from summaries, never raw tables.
- Tests: unit tests for domain logic, integration tests against real PostgreSQL in CI, the cross-client tests from Security, license-tier
  enforcement tests, signer rule tests (refused roles, tiers, unapproved scripts, expired jobs), certificate revocation tests, and the load-test
  scenario. New features without tests are not done, and neither are new features that are not in `MD-Files/API.md` or on
  `MD-Files/API-WAITLIST.md` (see Public API).
- CI on GitHub Actions: build, tests, vulnerability scan, secret scan, the Fleeto grep check. A release is a tagged commit that passes CI.

## Open decisions (revisit before building)

- **Whitelabel depth**: FQDN only (v1) vs. customer logo and product name in the UI and emails.
- Final product name — "Fleeto" is a working title; a Google Play app "Fleeto" exists in vehicle fleet management. Do the BOIP/EUIPO and domain
  checks before public use.
- Pricing per managed endpoint is undecided.
- Apple platforms: not supported for now (decided 2026-09-15). When there is demand, decide the depth (monitoring only, or also
  patch/MDM-adjacent features) and get an Apple Developer account for signing and notarisation.
