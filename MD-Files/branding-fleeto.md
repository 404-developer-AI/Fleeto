# Fleeto — Branding Guide

> Single source of truth for names, colors, typography and tone for **Fleeto**,
> the RMM product by Steaan. Derived from the Steaan company branding guide
> (`branding.md`); where this document is silent, that document applies.
> Working name — pending domain and trademark checks (BOIP/EUIPO, `.app`/`.com`/`.be`/`.nl`).

## 1. Brand hierarchy

| Level | Name | Where | Notes |
|---|---|---|---|
| Company | **Steaan** | `steaan.com` | Umbrella brand, "Focused software for IT teams, built in Belgium." |
| Product | **Fleeto** | `fleeto.app` (to register) | Remote monitoring and management. Always "Fleeto · by Steaan" when the company is mentioned. |
| Internal code | **Fleeto** | repo, namespaces, Docker, services | The same name as the product (decided 2026-09-15; until then the internal name was Fleetify). See §7. |

Sibling products: Migravo (mailbox migration), Ticksy (servicedesk). Same design tokens across all three.

## 2. Name usage

- Write **Fleeto** with a capital first letter only, never all-caps, never with a suffix like "App", "RMM" or "Cloud".
- Product pages, page titles and email sender name use **Fleeto**. Company pages use **Steaan**.
- The eyebrow line on product pages is `Fleeto · by Steaan` (middle dot, spaces on both sides).
- Do not abbreviate. No "FLT", no "Fl.".
- "RMM" may be used in customer-facing text once the full term has been introduced ("remote monitoring and management (RMM)").

## 3. Taglines and messaging

| Context | Text |
|---|---|
| Fleeto tagline | Monitor and manage every endpoint with confidence. |
| Fleeto lede | Fleeto keeps an eye on your Windows and Linux endpoints, your Proxmox and VMware hosts, and the tools around them — with checks that run on your schedule, from every few seconds to once a month. |
| Primary call to action | Start for free with agent-only endpoints |
| Secondary call to action | See how it works |
| Reassurance line | No credit card required · Cancel anytime |

Messaging pillars, in priority order:

1. **Trust**: security first — signed agents, encrypted transport, full audit trail.
2. **Reliability**: the platform stays up and tells the truth; an alert means something.
3. **Speed**: dashboards and log search respond instantly, even at 10,000 endpoints.
4. **Any platform**: Windows, Linux, Proxmox, VMware, and API integrations for the rest.

Avoid: fear-based wording ("before disaster strikes"), exclamation marks, superlatives, "AI-powered" fluff.

## 4. Color

Identical to the Steaan design tokens (see company `branding.md` §4). Light mode only,
solid surfaces, no gradients, no purple. Primary teal `#0F766E`, stone neutrals,
radius 8/12px, text-tinted shadows.

Fleeto-specific status colors (endpoint and check states):

| State | Color | Use |
|---|---|---|
| Online / OK | `--mg-primary-tint` bg, `--mg-primary` text | Status chips |
| Job running | `--mg-primary-tint-strong` bg | Active operations |
| Warning | Amber (MudBlazor default) | Threshold breached, degraded |
| Offline / Error | `#DC2626` | Failed checks, unreachable endpoints |
| Unknown / Paused | Neutral gray chip | Maintenance mode, never seen |
| Info | `#DBEAFE` bg, `#1E40AF` text | A script that succeeded with an exit code its script lists as info (0.6.0) |

Icons of endpoints, sites and clients in the clients workspace carry their state in their color (0.6.0): gray
(`--fl-text-muted`) when nothing is open, amber `#D97706` for a warning, `#DC2626` for a critical alert, and for an
endpoint green `#16A34A` while it is in maintenance, which wins over its alerts, or while its only unresolved alerts are on
hold (decided 2026-10-18). A site or client takes the worst
alert of its endpoints outside maintenance and is never green.

Token prefix in the Fleeto codebase is `--fl-`, values identical to the `--mg-` tokens.
When Steaan tokens change, both codebases change in the same commit.

## 5. Typography, logo, icons

- Typography: identical to company guide §5 (Inter 300–700, headings 600, body 16px site / 14px app).
- Logo: no wordmark. Name in Inter 600 next to a 32×32 rounded square (radius 7–8px) in teal, containing a white **activity/heartbeat line** icon (Material `MonitorHeart` outlined or equivalent). Favicon: same mark, `site/favicon-fleeto.svg`.
- The mark is always teal on white or white on teal. Minimum size 24px; below that, name only.
- App icons: Material Icons, Outlined variant only.

## 6. Vocabulary

Use these terms consistently in UI, docs and email; do not introduce synonyms.

| Term | Meaning |
|---|---|
| **instance** | One Fleeto installation with its own URL, database and licenses, belonging to one customer (an IT team or MSP). Customers never see other instances. |
| **client** | A customer of the IT team; identified by a client code and a client name. The top of the hierarchy inside an instance. |
| **site** | A group of endpoints within a client; where policies and monitoring templates are linked |
| **endpoint** | Anything with an agent or monitored via an integration (server, workstation, hypervisor). Never "device" or "machine" in UI text. |
| **workstation / server** | The two endpoint classes; the tabs in an endpoint list are Servers, Workstations and Mixed (all endpoints together) |
| **agent-only / managed** | The two license tiers of an endpoint. Agent-only is free: visible with inventory, nothing else. Managed uses one license and unlocks everything. Never "free tier" or "premium" in UI text. |
| **license** | One managed endpoint. "3 of 50 licenses in use." |
| **agent** | The Fleeto software installed on an endpoint |
| **remote control** | Taking over an endpoint screen from the browser. Never "remote desktop", "screen sharing" or a vendor name. |
| **API key** | A credential for the public API, created in Settings |
| **deployment token** | An enrollment token for a package that installs the agent by itself, such as Intune (0.9.0): every endpoint from it "waits for approval" until a user approves or rejects it. "New deployment token", "Waiting for approval", "Approve", "Reject". Never "provisioning key", "pending device" or "quarantine" in UI text. |
| **check** | A single monitoring rule with an interval (e.g. disk space, every 5 minutes) |
| **alert** | A check that crossed its threshold and needs attention |
| **maintenance mode** | A client, site or endpoint temporarily raising no alerts. "In maintenance until 16:00." Never "snooze", "mute" or "silenced" in UI text. Shown with the neutral gray chip and the outlined Construction icon; an endpoint icon turns green while it lasts. |
| **hold** | One alert set aside until a time: "Put on hold", "On hold until 16:00", "End hold". No emails while it lasts; the alert returns when the hold ends. Never "snooze", "mute" or "silenced". Shown with the neutral gray chip. |
| **reset** | A check's state set aside and the check run again: "Reset and run", state "Re-run requested" until the new result arrives. Never shown as OK before it is. |
| **not run yet** | A check that applies to an endpoint but has no result yet |
| **watchdog** | The second Fleeto service on an endpoint that keeps the agent running (0.2.0). Never "helper" or "guardian". |
| **blocked address** | An address or network Fleeto refuses (0.7.0): "Block an address", "Lift the block". Never "ban", "blacklist" or "deny list" in UI text. |
| **security incident** | Something the security monitor found (0.7.0): an attack, a sign-in from a new network, a change of who can do what. "Acknowledge", "Resolve". Not an alert: it belongs to no client. Never "threat", "breach" or "intrusion" in UI text. |
| **allowed address** | An address or network that is never blocked (0.7.0): "Allow an address". Never "whitelist" in UI text. |
| **Proxmox web interface** | The web interface of a Proxmox VE host, opened from Fleeto through Fleeto Connect (0.8.0). "Open web interface", "End session". Never "Proxmox console", "Proxmox GUI" or "PVE UI" in UI text. |
| **Synology web interface** | The web interface of DSM on a Synology NAS, opened from Fleeto through Fleeto Connect (0.8.0). "Open web interface", "End session". Never "DSM console", "Synology GUI" or "NAS UI" in UI text; DSM itself is "DSM". |
| **Fleeto Connect** | The program on the technician's PC that opens the Proxmox and the Synology web interface (0.8.0). Always the two words; never "helper", "client" or "launcher" in UI text. |
| **remote terminal** | A command line on an endpoint from the browser (0.3.0). Never "remote shell", "SSH" or "console" in UI text. |
| **job** | One execution of a script, patch run or task on an endpoint |
| **restart** | Starting an endpoint again: "Restart now", "Restart later", "Planned restart" (0.9.0). Never "reboot" in UI text. A planned restart shows as an orange mark behind the host name. |
| **task** | Library scripts that run by themselves as steps, linked to a client, site, endpoint or monitoring template (0.6.0): on a schedule, when an alert of a check opens, when an endpoint becomes managed, or with "Run now". One start is a "run", with a job per step on each endpoint. A step that restarts the endpoint is a "restart" ("Restart the endpoint"), never "reboot". Never "scheduled job", "automation" or "cron" in UI text. |
| **policy** | Agent behaviour settings linked to a client, site or endpoint; the most specific one applies |
| **patch policy** | When and how updates are installed, by Fleeto itself or by Action1, linked to a client, site or endpoint (0.6.0; Fleeto from 0.9.0). "Patch policy", never "update policy" or "patch schedule" in UI text. Who installs is "Patched by Fleeto" or "Patched by Action1". What it becomes in Action1 is an "automation". |
| **scan** | The agent reading which updates are missing on an endpoint (0.9.0): "Scan now", "Last scan". Never "check" for it: a check is a monitoring rule. |
| **round** | One scheduled run of a patch policy on its endpoints (0.9.0): "Next round", "Last round". In the API and the data a round is a deployment of scope `patch_policy`. Never "cycle" or "wave" in UI text. |
| **monitoring template** | A named set of checks with thresholds, linked to a client, site or endpoint; they add up |
| **client template** | A blueprint of a client and its sites, with their policies, patch policies and monitoring templates, used when creating a client |
| **integration** | A connected external product (Action1, Sophos, Veeam, ...) |
| **note** | Free-form text (markdown) attached to an endpoint |
| **tag** | A short colored label on a client, such as `contract-gold` (0.6.0). "Edit tags", "Filter clients by tag". Never "label" or "badge" in UI text. |
| **role** | What a user may do: a set of permissions (0.6.0). Admin, Technician and Read-only are the default roles; any other is a custom role. "Default" and "Custom" in Settings, Roles. Never "profile" or "access level" in UI text. |
| **permission** | One thing a role allows, such as "Remote control" or "Deploy updates" (0.6.0). Never "right" or "privilege" in UI text. |
| **security advisory** | A warning a national CSIRT or a vendor publishes, shown on the dashboard (0.8.0). "Security advisories", "Mark as handled". Never "bulletin", "notice" or "alert" in UI text: an alert belongs to an endpoint. |
| **dashboard** | The start page, laid out by an admin and linked to roles (0.8.0). "Design dashboards", "Publish", "Preview as". Never "home", "board" or "overview page" in UI text. |
| **column layout** | Which columns the endpoint list shows and in which order, made by an admin and linked to roles (0.8.0). "Column layouts", "Default columns". Never "view", "template" or "column set" in UI text: a template is linked to clients, sites and endpoints. |
| **tile** | One block of a dashboard, such as Open alerts or a Text tile (0.8.0). "Add a tile", "Remove". Never "widget", "card" or "panel" in UI text. |
| **vulnerability** | A known weakness (a CVE) in software. Used from 0.8.0; the findings on endpoints follow in a later step. Never "exploit" or "threat" for it in UI text. |
| **status page** | A public page on which a client follows its services (0.9.0). "Status pages", "Publish", "Take offline". Never "dashboard" or "portal" in UI text. |
| **component** | One line of a status page, such as Mail server, with what is measured behind it (0.9.0). Never "service" or "item" in UI text of Fleeto. |
| **section**, **bundle** | Parts of the layout of a status page (0.9.0): a section is a group of tiles under one title, a bundle one tile with several components, such as the nodes of a cluster. Never "group", which gives users access. |
| **incident** | A period a component was disrupted or not available, on a status page (0.9.0). Not an alert, which belongs to an endpoint, and not a security incident. |
| **status host** | The separate server the status pages are on (0.9.0). Never "status server" in UI text. |

**On a status page** the words are for people who are not in IT, in the language of the page, and the name Fleeto is not on it
(`STATUS-PAGES.md` §1). The fixed texts are in `src/Fleeto.StatusPages`; the statuses are:

| English | Dutch | French |
|---|---|---|
| Working | Werkt | Fonctionne |
| Disrupted | Verstoord | Perturbé |
| Not available | Niet beschikbaar | Indisponible |
| Maintenance | Onderhoud | Maintenance |

Intervals are written in plain language: "every 30 seconds", "every 5 minutes", "once a month".

## 7. Internal naming

**Fleeto** is the only name, in user-visible text and internally (decided 2026-09-15). Until then the code used the internal
name Fleetify, following the Migravo/Migrify convention; it was renamed everywhere in 0.2.1:

- .NET namespaces and projects (`Fleeto.Web`, `Fleeto.Core`, `Fleeto.Infrastructure`, ...) and the solution `Fleeto.slnx`
- Docker images (`ghcr.io/404-developer-ai/fleeto-*`), Compose projects, containers and volumes, `/opt/fleeto`
- Database `fleeto`, login roles `fleeto_*`, database functions and notification channels
- Environment variables, configuration sections and secret names (`FLEETO_ROOT`, `Fleeto__Database__Name`, ...)
- Log file names `fleeto-{Date}.log`, signature contexts (`fleeto-job-v1`, ...), key file prefixes, certificate names
- Agent service names on endpoints (`fleeto-agent`, `fleeto-watchdog`) and their folders (`C:\Program Files\Fleeto`,
  `C:\ProgramData\Fleeto`)
- CSS bundle and token prefix `--fl-` (unchanged: it fits both names)

The old name survives only where data from before the rename is read: agent certificates, wrapped data keys, license
documents, backup files and key files, an existing database, VPS layout and endpoint installation. Those places are listed in
`deploy/ci/branding-check.sh` (`LEGACY_FILES`) and described in `MD-Files/ARCHITECTURE.md` §7, Rename to Fleeto. They are
removed once no installation from before 0.2.1 exists.

Check: `bash deploy/ci/branding-check.sh` fails on the old name anywhere else, and on "device" or "machine" in UI text.

## 8. Tone of voice

Company guide §8 applies in full: English UI, direct and calm, second person,
honest about limits, no emoji, no exclamation marks. Fleeto additions:

- Alerts state the cause and the next step. "SRV-DC01 has less than 10% free disk space on C:" beats "Disk problem detected".
- Never cry wolf in copy: reserve red for genuine failure states.
- Timestamps in the user's own time zone; relative times ("2 min ago") switch to absolute dates after 24 hours.

## 9. Email and screenshots

Company guide §9 and §10 apply unchanged: sender name **Fleeto**, no subject prefixes,
same email card layout and hard-coded color constants, plain-text alternative always,
anonymised screenshots only (no real endpoint names, sites or tenants), no stock photos.

## 10. States in tables

A table that shows states (runs, jobs, checks, alerts) follows these rules, so every row reads the same way and the columns
line up (decided 2026-12-04, first on the Tasks tab of an endpoint in 0.9.0):

1. **One kind of information per column.** The result of a run, its steps and its alert are three things: the alert gets a
   column of its own. Whatever a user looks for is always in the same place.
2. **One chip per row, first in its cell.** The chip is the main state of the row. Details (exit code, time, an Output link)
   follow it on the same line in small secondary text, never below it.
3. **The main chip has one width** (`StatusChip Fixed`, at least 88px, text centred), so Succeeded, Failed and Running line up.
4. **Two levels.** Below the main state, a state (a step, the alert of a run) is a colored dot with text and no background
   (`StatusChip Plain`), so a row never asks for attention more than once.
5. **Lists inside a cell are a grid**: position, name (cut with "…" and the full name as tooltip), state, actions. Every
   state of the list then sits at the same place, however long the name.
6. **Cells start at the top** (`state-table`): the first lines of a row line up, also in a tall row.
7. **An empty value is "—"** in secondary text, with what it means as tooltip ("Not scheduled", "No alert"), never a
   sentence that wraps in a narrow column.
8. **State columns have a fixed width**; only the name column grows. Text that does not fit is cut with "…", not wrapped.
9. **Colors keep one meaning** (§4): green good or handled, red failed or an open problem, amber a warning, blue busy or
   info, gray not applicable. Never color as decoration.
10. **Actions are not chips.** Output is a link, run and unlink are icon buttons at the right of the row.
