# Changelog archive

Released versions older than the two kept in `CHANGELOG.md`, newest first. Entries are
moved here verbatim when `CHANGELOG.md` would otherwise hold three released versions, in
the same commit as the new release. Archived entries are never edited.

## [0.8.0] — 2026-11-04

Vulnerability reporting: security advisories of the CCB on the dashboard, the CVEs of the packages of managed Linux endpoints matched
inside the instance with actively exploited CVEs and EPSS, the Vulnerabilities overview, tab and tile, and the end-of-life report of
the operating systems Fleeto supports, with a PDF per client. The web interfaces of Proxmox VE and Synology DSM in the technician's own
browser through Fleeto Connect, and Synology DSM as a Linux endpoint with checks for a NAS. The dashboard designer, column layouts of
the endpoint list, an endpoint description, the consent prompt of remote control in the words of a policy, and the start and end of
every remote session in the audit log. Patch management on Linux, planned here, moved to 0.9.0. The pre-releases `0.8.0-alpha.1` to
`0.8.0-alpha.16` were test builds on the first test VPS; what they found is in Fixed. Like 0.7.0, no load test of the whole and no
separate security review.

### Added

- Security advisories on the dashboard (0.8.0 step 0): the warnings of the Centre for Cybersecurity Belgium (CCB) of the last 30
  days, newest first, with their date and a link to the warning. A warning published since you last opened the dashboard is
  marked new. Mark a warning as handled with a comment, for example which clients you informed; everybody sees who handled it,
  when and with what comment. The workers read the RSS feed of the CCB every hour; it gives a title, a date and a link, no
  summary and no CVE identifiers. A feed that cannot be fetched for 48 hours is an instance health problem.
- Permissions View security advisories (every default role) and Handle security advisories (admin and technician).
- Vulnerability matching on managed Linux endpoints (0.8.0 step 1, not visible yet: the Vulnerabilities tab, the overview and the
  dashboard tile follow in step 2). The agent reports the source package, epoch, architecture and origin of every package, and the
  distribution, Ubuntu Pro services, Livepatch, whether a restart is required, the age of the apt lists and the enabled module
  streams of AlmaLinux. A package of a module stream is matched only with the errata of its stream, and is not covered when its
  stream is unknown, rather than shown clean. The workers fetch the
  Ubuntu OVAL files of the releases in use, the Debian security tracker and the AlmaLinux errata, and match every managed Ubuntu,
  Debian, Proxmox VE and AlmaLinux endpoint inside the instance; nothing of an endpoint leaves it. A feed that cannot be fetched for
  48 hours is an instance health problem. Load-tested at 10,000 endpoints: 5 minutes for the first match, 80 seconds after a feed
  change.
- Vulnerabilities tab on managed Linux endpoints (0.8.0 step 2): the open vulnerabilities per source package with the installed
  version, the most severe one, how many have a fix and the version to update to, opening the CVEs with their severity (and the
  distribution's own word), state, fixed version, advisory and when Fleeto first saw them. The running kernel is a group of its own;
  vulnerabilities the distribution does not count as open and packages the security data does not cover are listed apart. The tab
  says when the endpoint needs a newer agent, runs a release that gets no fixes any more, misses its package lists or needs a
  restart. Links go to the pages of Ubuntu, Debian and AlmaLinux only.
- Vulnerabilities in the sidebar: per CVE the managed Linux endpoints it affects, for every client, one client or one site, filtered on
  severity, on having a fix to install and on CVE or package, opening the list of those endpoints. Windows endpoints are not in it.
- Dashboard tile Vulnerabilities: Linux endpoints missing a critical fix, and those on a release no longer supported.
- Settings, Vulnerabilities: the state of every feed in use, "Refresh now", and how many months ended findings are kept (default 13).
- Permissions View vulnerabilities (every default role) and Vulnerabilities (administration).
- Actively exploited vulnerabilities and exploit prediction (0.8.0 step 3): a CVE that CISA's catalog of known exploited
  vulnerabilities lists is marked "Actively exploited" (with ransomware use when CISA knows it), and every CVE shows its EPSS score, the
  probability of exploitation in the next 30 days. While CISA's catalog cannot be fetched, the exploited vulnerabilities of ENISA's EUVD
  stand in, and Settings, Vulnerabilities says so. The workers fetch both once a day; a feed that cannot be fetched for 48 hours is an
  instance health problem.
- The Vulnerabilities tab lists actively exploited vulnerabilities first after the ones with a fix, then by severity and EPSS, and shows
  the CVSS score where the distribution gives one. The overview lists actively exploited CVEs first, filters on them and counts the
  endpoints that have one; the dashboard tile counts Linux endpoints missing a critical fix or with an actively exploited vulnerability.
- History tab of Linux endpoints: the vulnerabilities as they were found, fixed, removed with their package or withdrawn, searchable on
  CVE or package.

- Proxmox web interface (0.8.0): on a managed Proxmox VE host, "Proxmox web interface" in the right-click menu of the endpoint list opens
  the real web interface of Proxmox in your own browser, with every console, upload and setting, without a VPN or an open port. Fleeto
  Connect on your PC carries it through an end-to-end encrypted remote session; the agent connects to the web interface on the host itself
  (`127.0.0.1:8006`) and nothing else, and the TLS of Proxmox runs from Fleeto Connect to the host, pinned to the certificate the agent read,
  so Fleeto never sees the pages or your Proxmox password. You sign in with your Proxmox account. The window proposes to install Fleeto
  Connect when it does not start: for Windows 10 and 11 a program that installs itself for your account (not signed with Authenticode yet,
  so SmartScreen warns on its first run), for Ubuntu desktop a `.deb`, both with their SHA-256 and listed in the signed release manifest.
  Fleeto Connect asks once per instance whether it may connect to it. Audited as a remote session, with the claim of Fleeto Connect.
- Permission Proxmox web interface (admin and technician).
- Dashboard designer (0.8.0, `DASHBOARDS.md`): design dashboards in Settings, Dashboards and link them to roles. A user sees the first
  published dashboard in the list that is linked to one of its roles, otherwise the built-in default dashboard, which looks as the
  dashboard did before. The designer has the tile types on the left, the grid in the middle and the settings of the selected tile
  on the right: drag a tile onto the grid or click it, move and resize it with the mouse or with the arrow keys (Shift to resize),
  remove it with Delete, undo and redo with Ctrl+Z and Ctrl+Y. The grid has 12 columns; tiles never overlap, the tiles below move
  down and, with "Pull tiles up", back up. On a narrower screen the tiles flow over 6 columns, on a phone they stand under each
  other. Changes are kept as a draft until you publish; the last 20 published versions can be made the draft again. "Preview as"
  shows the dashboard as a user of a role sees it. Copy a dashboard (also the default one), export it as a file and import it on
  another instance; clients, sites and tags the other instance does not have are left out.
- Tile settings: a title of its own, a scope (chosen clients, chosen sites, clients with a tag, servers or workstations, or the
  scope of the dashboard), an accent color, thresholds from which a counter turns warning or critical, filters per tile type
  (severity and kind of alert, alerts on hold, tier, failed only, period, grouping), hiding on small screens and hiding while there
  is nothing to show. A scope only narrows: a tile never shows more than the groups of the user give.
- New tiles: Endpoints (all, managed or agent-only), Endpoints in maintenance, Alerts on hold, Licenses free, Endpoints offline
  list, Agents out of date list, Task runs (running and failed), Client status (a cell per client, or per site when the scope holds
  one client, colored by its worst state), the charts Alerts opened per day, Endpoints by group and Top clients by open alerts, and
  the content tiles Heading, Text (markdown) and Link. The workers count the alerts opened per client and day every 10 minutes for
  the chart, kept 400 days.
- The dashboard reads only the tiles it shows, each on its own: a tile that fails says so and can be tried again, and a tile
  reloads only on its own live events. Each read is measured by the performance monitor.
- Permission Dashboards (administration, admin only), and the button "Design dashboards" on the dashboard for who holds it.
- A Synology NAS, which has no `/etc/os-release`, shows its operating system as DSM names itself, such as "Synology DSM
  7.1.1-42962 Update 8", read from `/etc.defaults/VERSION`, instead of "Linux".
- The Synology web interface (`PROXMOX-WEB.md` §8): the web interface of DSM on a managed Synology NAS, opened from the right-click menu
  of the endpoint list and shown in the technician's own browser through Fleeto Connect, like the Proxmox web interface. A remote
  session kind of its own (`SynologyWeb`) with its own permission "Synology web interface" (admin and technician); the agent connects it
  to the default HTTPS port of DSM, `127.0.0.1:5001`, and nothing else, and says so when nothing answers there. The claim of Fleeto
  Connect records which web interface it opens (migration `SynologyWebInterface`, expand only). Needs agent and Fleeto Connect
  0.8.0-alpha.9 or later; the download of Fleeto Connect needs either permission.
- The Linux install command creates `/opt` when it is missing (Synology DSM has none), and the install dialog explains how to run it as
  root in the Task Scheduler of DSM, so SSH can stay off on a NAS.
- Three checks for what a NAS is watched for, on Linux endpoints, read by the agent on the endpoint itself: **RAID state** (every software
  RAID array of `/proc/mdstat`: healthy, rebuilding as a warning, degraded or inactive as critical; data scrubbing is healthy; with `*`
  on Synology DSM not `md0` and `md1`, which have a slot for every bay), **Disk health** (SMART read by smartctl: failing as critical,
  reallocated, pending or uncorrectable sectors and NVMe media errors as a warning) and **Disk temperature** (°C from SMART, 50 and 60 by
  default). smartctl runs with `-n standby`, so a sleeping disk is never woken and keeps its last result; the serial number of a disk is
  never sent. In the public API as `raid_state`, `disk_health` and `disk_temperature`. An older agent reports that it does not know them.
- Endpoint description (decided 2026-11-04): give an endpoint a description of at most 200 characters in Edit in the right-click menu
  of the endpoint list, for example what it is for or where it stands. The list shows it in its own column after the host name, the
  search of the list finds it, and the Summary tab shows it. Changing it needs the permission Edit endpoints (formerly "Change the
  endpoint class"; admin and technician); the agent never changes it. Audited with its length, never its text. In the public API as
  `description` of an endpoint (migration `EndpointColumnLayouts`, expand only).
- Column layouts of the endpoint list (decided 2026-11-04): in Settings, Column layouts an admin chooses which columns the endpoint
  list shows and in which order, and links the layout to roles. A user sees the first layout in the list that is linked to one of its
  roles, otherwise the default columns (the list as before, with Description after Hostname). Users cannot change their own columns.
  Besides the columns of before and Description: IP address, Public IP address, Agent version, Open alerts, Patches, CPU, Memory,
  Disk free (the fullest drive) and Uptime. A column never shows more than the permissions of the viewer give (Open alerts needs View
  alerts, Patches needs View patches), and the inventory and patch data are read only for a layout that shows them. Creating,
  changing, reordering and deleting a layout are audited.
- Permission Column layouts (administration, admin only).
- The consent prompt of remote control in your own words (decided 2026-11-04): a policy sets the title, the message and the labels of the
  Allow and Deny buttons, for example in the language of the people at the endpoints; an empty field keeps the default. The prompt
  always names the technician and shows the seconds left itself, so a policy cannot hide who is asking, and Deny stays the default
  button. The signer puts the texts in the session token only when the workstation asks for consent (migration `PolicyConsentTexts`,
  expand only).
- A new consent prompt in the style of Fleeto, drawn by the agent on Windows and on Linux with X11: the title, the technician, the
  message, a teal bar that counts down and the buttons Deny and Allow. Needs agent 0.8.0; older agents keep the plain prompt.
- While the person at the endpoint is asked, the remote control window shows a card over the screen with who is asked and a bar with
  the seconds left, instead of only a line of text above the screen.
- End of life (0.8.0 step 4, decided 2026-11-04): Vulnerabilities has the tabs Linux packages, End of life and Supported products. End of
  life lists per client the managed endpoints whose operating system no longer gets security updates, or will not within a period you set
  (default 6 months), for Windows, Windows Server, Ubuntu, Debian, AlmaLinux, Proxmox VE and Synology DSM. The release is recognised from
  what the agent already reports, so no agent update is needed. The workers fetch the dates from endoflife.date once a day; those of
  Synology DSM come from Synology's Software Life Cycle Policy, kept in Fleeto. A paid extension (Windows ESU, Ubuntu Pro, Extended LTS) is
  shown with its end; mark per endpoint that the client bought it (permission Edit endpoints) and the endpoint counts as covered until the
  extension ends. Ubuntu Pro counts by itself where the agent reports it. Download the report of a client as a PDF.
- The end-of-life report runs on a schedule set in Settings, Vulnerabilities (daily, weekly or monthly at an hour, default monthly on the
  1st at 07:00) and with "Refresh now" on the tab. After every scheduled run it goes to the notification channels that chose "Also send
  end-of-life reports", with the clients each channel receives. Dates that cannot be fetched for 7 days are an instance health problem.
  Migration `EndOfLifeReport`, expand only.
- Supported products: per operating system whether Fleeto offers monitoring, patching, remote control, remote background, vulnerabilities
  and a web interface, with their limits.
- The audit log records the start and the end of every remote session (remote control, remote background and the web interfaces):
  `remote_session.started` when the first technician connects and `remote_session.ended` when the session ends, with its kind, the
  endpoint, the reason and how long it lasted. The end is by the technician who left last, or by the system when the gateway restarted
  or nobody was connected any more. Both also show on the History tab of the endpoint. The joins and leaves of each technician are
  recorded as before; the details of every remote session entry are now camelCase, like the other entries.

### Fixed

- The console of a VM, container or host in the Proxmox web interface did not connect in any browser ("Connection closed",
  code 1006): the noVNC page of Proxmox always opens a `wss://` connection, which cannot reach the plain HTTP address on loopback that
  Fleeto Connect serves. Fleeto Connect now opens that page with `encrypt=0`, so noVNC connects with `ws://` to Fleeto Connect, which
  carries it over its own TLS to the host as before. A Fleeto Connect older than 0.8.0-alpha.16 is now refused for the Proxmox web
  interface, and the window of the session offers the current one to install (the Synology web interface still accepts 0.8.0-alpha.9).
- On a screen wider than 1920 pixels the pages stood centred, far from the sidebar. They now start beside the sidebar, and the Clients
  and Settings workspaces use the whole width.
- Editing a task showed the id of the script of a step in its dropdown instead of the name of the script.
- An agent installed again on Windows after an uninstall, without a restart in between, lost its binary at the next restart: the uninstall
  had left the deletion of its own running binary to Windows for that restart, by path. Installing the agent and every start of the agent
  and the watchdog now cancel such deletions in the program folder, and a watchdog or agent that finds the binary of the other service
  missing puts its previous version back, after which the update ring installs the current one again.
- Vulnerability feeds were never fetched: the workers could not create the temporary tables their import uses, and the failure
  stopped every feed without showing a reason. The workers now get `TEMPORARY` on the instance database (also on existing
  instances, at the update), and a feed that cannot be stored shows as failing with its reason while the other feeds are still
  fetched.
- The diagnostics report of Instance health named statements by everything since pg_stat_statements was last reset, which can be
  weeks: a loop fixed long ago stayed on top with millions of calls. It now ranks them by what they did in the last 24 hours,
  counted from the statement snapshot the performance monitor took a day ago, states the period, when the statistics were last
  reset and the calls an hour of every statement. Without a snapshot of a day ago it says the totals reach back to the reset.
- One refused fetch of a blocklist (a 429 of the CrowdSec Console, fetched every 6 hours) opened an instance health problem: its
  one call of the hour failed 100%. A host is now critical, and an instance health problem, only when enough of its calls fail;
  a single 429 is a warning on Settings, Performance. The advice names what calls the host instead of always the Action1 budget.
- The diagnostics report said "last success never" for backups made outside Fleeto; it now says Fleeto makes none itself.
- Every update pulled a new set of images and install.sh never removed the old ones, so the disk of a VPS filled with a set per
  release. After a successful update install.sh removes the Fleeto images that no container uses and that no instance, no previous
  configuration of an instance (what a rollback returns to) and not the host proxy refers to.
- On Linux with a systemd older than 232 (219 on Synology DSM 7 and CentOS 7) the agent installed and enrolled, then exited at
  every start with "'run' is started by the service manager", so the watchdog was never installed: it recognised a start by
  systemd only by `INVOCATION_ID`, which those versions do not set. The agent and the watchdog now also recognise their unit in the
  control group of the process. An uninstall started from Fleeto on such a version, which refused `systemd-run --collect`, now
  tries again without the options an older systemd-run does not know.
- A right-click on an endpoint in a long list sometimes did nothing, for example on the next endpoint after one was moved to another
  site with Edit: MudBlazor places a menu only while its anchor is in view, also a menu that opens at the cursor, and the anchor of
  the endpoint menu sat below the list, scrolled out of view. The menu then opened invisibly and stayed open, so every later
  right-click changed nothing. Its anchor is now pinned to the window, and a right-click closes a menu left open before it opens it
  at the cursor. (The change of 0.8.0-alpha.10, closing the menu before its action, did not help and is undone.)
- The CrowdSec blocklist was hardly ever refreshed: its community plan allows one pull of an integration a day and answered 429 to
  50 of the 62 pulls in a week, because Fleeto fetched it every 6 hours and an hour after every failure. It is now fetched once a
  day, also after a failure; saving the integration in Settings, Security still fetches it at once.
- The counts per site and CVE of the vulnerability overview were rebuilt every 10 minutes whether or not anything had changed, with
  an ANALYZE of the findings each time: about 40% of all database time of the test instance. Without a match they are now rebuilt
  only when a managed Linux endpoint was deleted, moved to another site or client, or left managed, or a feed changed.
- A vulnerability feed whose file changed only outside the releases in use (most changes) was still replaced in full and raised its
  version, so every endpoint was matched again: 183 full replacements in a week, 23% of the database time. The workers now keep a
  hash of the records they made of a download and replace nothing when it is the same. Migration: `VulnerabilityFeeds.ContentHash`.
- The performance report counted about 39,000 exceptions a week in every component that were not failures: the database
  notification listener ends a quiet wait with a timeout Npgsql throws and catches itself. Those are no longer counted; a timeout
  anywhere else still is.
- The tasks loop of the workers ran without rest, about 45 passes a second, once a task had a schedule that ended (a task that runs
  once, after its run, or one past its end date) or for two minutes after an alert of one of its checks: every pass wrote the time
  into the state of the task, and the notification of that change woke the loop again at once. On the test instance that was 16 million
  database commands in six hours and 16% CPU of the workers on average. A pass now writes the state only when something in it
  changed.
- After a restart of the workers every loop ran its first pass in the same second: some 40 passes queued 150 work items on a thread
  pool that starts with one thread per core, so each first pass took 2 to 9 seconds. Each loop now waits a fixed share of the first
  20 seconds (never more than its own interval) before its first pass; a notification still runs it at once.
- The counts per site and CVE of the vulnerability overview were rebuilt after every match, also when the match changed no finding
  (most matches follow an inventory change that leaves the findings as they were), each time with an ANALYZE of the findings: a
  third of all database time of the test instance. They are now rebuilt only after a match that opened, changed or ended a finding,
  and the findings are analysed only when a tenth of them (at least 1,000) changed since their last analysis.

## [0.7.0] — 2026-10-26

The performance monitor: Settings, Performance shows where Fleeto itself is slow and why, with a report to hand to Claude Code,
built in three steps (the core, Diagnose, and the browser, edge check, benchmark, budgets, comparisons and instance health). The
security monitor: Fleeto counts what attacks it, raises security incidents, blocks addresses by hand, by itself and from public
blocklists and CrowdSec, also in three steps. Next to them: turning automatic Windows Update off from a patch policy, a storage
report for the customer, copying the output of the remote terminal and the process list of a CPU or memory result, several
remote background sessions at once and a search in Settings, Scripts. The pre-releases `0.7.0-alpha.1` to `0.7.0-alpha.13` were
test builds on the first test VPS; what they found is in Fixed. The overhead measurement at 1,000 agents was dropped by the
developer; like 0.6.0, no load test and no separate security review.

### Added

- Settings, Performance: where Fleeto itself is slow and why, for admins. It measures Fleeto, never the endpoints it manages.
  For a period of 15 minutes to 7 days it shows a score per category (hosting, backend code, database queries, database
  maintenance, background and realtime, agent channel), the top bottlenecks ranked by the extra waiting they caused, each with
  its evidence, likely cause, what to change and where to look in the code, a timeline of page interactions and requests, the
  busiest pages, routes, loops, agent messages, database sources and external hosts, the runtime of every component and the VPS.
  Network and frontend were added in step 3.
- The report for Claude Code: copy or download it as Markdown, at most 100 KB, with instructions for this repository first and
  what was not measured last. Everything in it is redacted: SQL without values, and no ids, addresses, tokens, host names or
  client codes. Every export is audited.
- Collection in every component, written once a minute in one batch: page loads and events per route template (the time a
  dialog stays open left out), API and sign-in requests, database commands per page, loop, message and signing request, every
  run of every worker loop, outbound calls per host, agent messages with their size and time to acknowledge, connections, job
  delivery and the remote session relay, signing requests, live updates and notifications, exceptions by type, the runtime
  (CPU, memory, garbage collection, thread pool, database pool) every 10 seconds, the VPS every minute (CPU with steal and
  iowait, load, memory, disk latency, throttling), and statement, database and table statistics from PostgreSQL. Level Basic
  is on by default and costs below 1%; the monitor shows its own cost.
- The Settings tab: the level (Off or Basic), each collector on or off, the slow event threshold, the snapshot intervals,
  retention and the thresholds of every finding, with their defaults. Changing them needs the new permission Manage
  performance monitoring and is audited with the old and new values; viewing needs Performance. Both are administration of
  the instance, held by admins only.
- A deploy marker on the timeline when Fleeto starts on a new version.
- Diagnose (step 2): started from the top of Settings, Performance for 15 minutes to 4 hours (60 by default, the longest a
  setting up to 24 hours), with a countdown, and ending by itself on server time; stopping it early and starting it are
  audited. While it runs every component traces every database statement through Npgsql: its fingerprint (literals replaced by
  `?`, never a value), the page, route, loop or message that sent it, and the method in the code that sent it, found under a
  budget of 50 stack walks a second. One statement sent more often than the threshold N+1 repeats (10) within one interaction,
  request, run or message is an N+1 suspect; a slow event keeps its three heaviest statements; an exception names the class
  that threw it; statement and table statistics are read every 5 and 15 minutes. Outside Diagnose none of this runs.
- New findings: N+1 suspects naming the page, the statement and the method; the statements that cost the components most,
  with who sent them; database sessions idle in a transaction or waiting for a lock (the workers now count the sessions in
  every database snapshot); duplicate indexes. The monitor may cost three times its threshold while Diagnose runs.
- New tabs on Settings, Performance: Pages and API (every page and route, opened to its latency over the period, its
  distribution, its slowest occurrences and the statements it sent), Database (time by source, the statements measured in
  Diagnose, N+1 suspects, PostgreSQL's statement statistics, tables, unused and duplicate indexes, sessions, and the settings
  and I/O of PostgreSQL read live), Server (the VPS and the runtime of each component over the period, exceptions by type),
  Background (when every loop ran, whether pages are slower while a loop runs, loops, external calls, live updates,
  notifications) and Agent channel (connected agents, connections, messages, job delivery, relay, signing).
- Plan and Analyze on the Database tab: the generic plan of a stored statement (EXPLAIN without running it, in a read-only
  transaction of 5 seconds at most, only for a statement that reads, looked up by its id on the server, never text from the
  browser), and ANALYZE of one table. Both need Manage performance monitoring and are audited. They go through two database
  functions granted to web only: one that can only analyze a table of Fleeto, one that only explains, with web's own rights.
- Manual markers on the timeline ("added an index on Jobs"), stored masked; the audit entry holds the length, never the text.
- The export as JSON (with a `schemaVersion`) for tooling, and as a ZIP with the Markdown, the JSON and the generic plans of the
  top statements. The Markdown says how much of the period ran in Diagnose and adds the statements measured in Diagnose with
  their callers, the N+1 suspects, the slowest events with their heaviest statements, the indexes and the sessions.
- The browser (step 3): for 10% of page loads (a setting; every page while Diagnose runs) the browser of a signed-in user measures
  the Web Vitals of each page (largest and first contentful paint, time to first byte, the slowest interaction of a view, layout
  shift, long tasks) and the round trip of the live connection and the connection setup, and sends them over the live
  connection every 30 seconds. Only the route template of the page and the figures are kept, checked against a whitelist with
  ranges and caps, on server time. A new tab Frontend shows them per page in the bands of Core Web Vitals, with the network.
  New findings under Frontend (largest contentful paint, interaction to next paint, layout shift, long tasks per view) and
  Network (round trip, connection setup). The collector Browser can be switched off.
- Edge check and benchmark on the Server tab (step 3), on click and audited (`performance.probe_requested`), run by the workers:
  the edge check times DNS, TCP and TLS to the instance URL and checks the TLS version, HTTP/2, the certificate, compression,
  caching of static files, keep-alive, HSTS and the Content Security Policy, with what to change for each problem; the benchmark
  measures hashing on one core, disk writes with fsync and round trips to the database. Their latest results are in the export.
- Budgets (step 3): lines such as `page /clients load = 800`, `api GET /api/v1/endpoints = 300`, `loop patch-sync = 5000` in the
  Settings tab, each read with a reason when it cannot be; the Overview shows every budget against the period, and a flow over
  its budget is a finding.
- Comparisons (step 3): every period against the one of equal length before it, and, when a new version started in the period,
  the version before against the current one. The Overview shows the largest changes; a flow 25% (a threshold) and 20 ms slower
  than before is a finding.
- Critical findings of the last hour become a problem of Instance health (step 3), as a warning, judged every 15 minutes, at
  most 5 at once, and quiet for 24 hours (a setting) after one resolved; an admin can switch it off. Instance health has a card
  Performance for them.
- "Copy output" above the terminal of a remote background session, on Windows and Linux (asked for by the developer on
  2026-10-19): copies everything the terminal shows as plain text, also what scrolled away (up to 10,000 lines), with lines the
  terminal wrapped joined again. It happens in the browser; the output never passes the server, as before.
- Check history of a CPU or memory usage check, "Copy" above the process list (asked for by the developer on 2026-10-20): copies
  the measurement, the chart of the period shown (hour, day, week, month or year, with thresholds and the dot of the copied list
  filled; added 2026-10-20 after testing `0.7.0-alpha.7`) and its processes (name, PID, user, CPU with a bar, memory) as an image
  in the branding of Fleeto, the same way as the storage summary, and downloads it where the browser does not allow an image on the clipboard. Audited
  (`check.process_list_exported`, the check and the time of the result, never a process or user). The image stays in the UI.
- Storage tab, "Copy summary" and "Export PDF" (asked for by the developer on 2026-10-19), to hand the storage of a drive to the
  customer. The summary is an image in the branding of Fleeto, the same in every mail or ticket it is pasted into: the drive with
  how full it is, its 10 largest folders directly below the drive and its 10 largest files. Where the browser does not allow an
  image on the clipboard, the image is downloaded. The PDF report adds every scanned folder as a tree with its growth over 7 and 30
  days and every scanned file, with the logo, header and page numbers on every page. Fleeto writes the PDF itself, without a new
  library. Both are audited (`storage.report_exported`, the drive and the format, never a path). On the API waiting list.
- "Turn off automatic Windows Update" on a patch policy (decided 2026-10-19), so only the rounds of the policy install updates.
  Action1 has this option only in its console, not in its API, so the Fleeto agent does it on the endpoint itself: on a managed
  Windows endpoint whose enabled patch policy asks for it and that Action1 reports, it sets the Windows Update group policy value
  `NoAutoUpdate` to 1, only when that value is missing, and records under `HKLM\SOFTWARE\Fleeto` that it did. A value a group
  policy sets wins and is never changed. The agent removes its own value again when the policy no longer applies, is switched off
  or no longer asks for it, when Action1 no longer reports the endpoint, when the Action1 agent is not installed (checked on the
  endpoint itself as well) and when the Fleeto agent is uninstalled. The switch travels in the signed agent configuration;
  fleeto-signer refuses an agent-only configuration that carries it. The Patches tab shows where it stands: turned off by Fleeto,
  set by a group policy, not turned off without the Action1 agent, or not reported by an agent older than 0.7.0. On the API
  waiting list.
- Settings, Security (the security monitor, step 1): block an address or network, for an hour up to 30 days or until lifted, with
  a reason, and allow one so that nothing ever blocks it. Web answers a blocked address with a 403 that names it before anything
  else runs; the gateway drops it before the TLS handshake on the agent port and refuses it on the relay. The change takes effect
  within seconds (a database trigger wakes web and the gateway, which keep the list in memory). An allow always wins. Private
  and reserved ranges, which the instance uses itself, can never be blocked or allowed, nor can a network wider than /8 (IPv4)
  or /19 (IPv6), nor the network that holds the admin's own address. Every change is audited. New permissions Security and
  Manage security, administration of the instance, held by admins only. On the API waiting list.
- Security incidents (the security monitor, step 2), on the new first tab of Settings, Security: what the workers found, with the
  cause and the next step, when it was first and last seen, and whether the address was blocked. An admin acknowledges an
  incident or resolves it, both with a required comment kept with it (the audit log holds its length, never its text); an
  incident also resolves by itself after a day without the finding (15 minutes for the set-up findings below). A switch on the
  tab turns automatic blocking off or on; off, incidents still open and notify. A dashboard tile for admins shows the open
  incidents nobody acknowledged and the blocked addresses. A notification channel can choose "Also send security incidents",
  never combined into a digest. On the API waiting list.
- Blocklists (the security monitor, step 3), a tab of Settings, Security: Spamhaus DROP, abuse.ch Feodo Tracker and FireHOL
  level 1, on by default, and blocklist.de, off by default, each switched on or off by an admin with its number of networks, when
  it was last fetched and why a fetch failed, and "Fetch now". CrowdSec as a fifth list: the blocklists a CrowdSec Console account
  subscribes to, through a firewall integration of the Console whose id, user name and password an admin enters (stored
  encrypted, the password never shown again or audited). On the API waiting list.
- Settings, Scripts has a search field: it filters the script library on name, description, language, platform and client,
  every word must match.

### Changed

- Remote background opens a new window with a session of its own every time it is chosen in the right-click menu, so a
  technician can work in several sessions at once on the same endpoint and on others, Windows and Linux alike, up to 8 sessions
  per endpoint. Before, choosing it again brought the open window of that endpoint to the front. Remote control is unchanged.
- An endpoint whose only unresolved alerts are on hold shows like one in maintenance: a green icon in the endpoint list, with
  when the hold ends in its tooltip, and counted in the maintenance badge of its client and site in the clients panel. How a
  hold works is unchanged.
- Migrations `AlertHoldIsMaintenance` and `AlertHoldIndexesRestored`: the first changed the indexes of held alerts for a change
  that was taken back before release; the second restores them as they were.
- `install.sh` grants `pg_monitor` to the workers instead of `pg_read_all_stats`: monitoring rights only, which also cover the
  table statistics and settings the performance monitor reads.
- Instance health reads its statement statistics through the same reader as the performance monitor, so both name the same
  statements.
- The nightly backup dumps the tables of the performance monitor without their rows, so a restore does not bring old
  measurements; its settings are kept. The statements of Diagnose (`PerfFingerprints`) are among them.
- A change of the patch policy linked to a client, site or endpoint, and Action1 starting or stopping to report an endpoint, now
  give its agents a new configuration (unchanged ones are skipped by the signer).
- Migration `TurnOffWindowsUpdate` (expand only): `PatchPolicies.TurnOffWindowsUpdate` and `InventorySnapshots.WindowsUpdate`.
- Migration `PerformanceDiagnose` (expand only): the table `PerfFingerprints`, the heaviest statements of a slow event, the
  sessions of a database snapshot, and the functions `fleeto_perf_analyze` and `fleeto_perf_explain`.
- Migration `PerformanceProbes` (expand only): the table `PerfProbes` for the edge checks and benchmarks, written by web and run
  by the workers, kept 30 days and dumped without rows like the other tables of the monitor.
- Instance health has a component Performance; its card says that critical findings of the performance monitor open a problem
  there.

### Fixed

- The connection ping of the navigation counted as an event of the page it happened on, every 5 seconds per open page, which made
  the events of every page look busier and faster than they were. The ping and the reports of the browser are no longer
  measured as interactions.
- The workers loop that follows patch deployments woke itself up for as long as a deployment was open: every pass announced
  every open deployment on the channel the loop itself listens on, also when nothing had changed, so it ran about 100 times a
  second instead of once a minute (found with the performance monitor on the test VPS on 2026-10-20: 2.2 million runs in 6
  hours, 79% of the database time, and a notification for web, signer and gateway on every run). A pass now announces only the
  deployments it changed, and a deployment Action1 could not take yet waits the poll interval before it is offered again.
- Settings, Performance failed to load for every period longer than the minute rows ("permission denied for table
  WorkerWatermarks", found on the test VPS on 2026-10-20): web reads how far the hourly rollup got, but its database role had
  no access to that table. Web now reads it, and a test reads every period with the privileges of web.
- The notification listener of every component sent the database a ping after every notification, a round trip per
  notification in each of the four components (7 million in 6 hours on the test VPS, with the loop above). A notification
  proves the connection alive, so the listener now pings only after 30 seconds without one.
- fleeto-signer threw and caught an exception on every new database connection (`TypeInitializationException` in
  `Interop.NetSecurityNative`, 77 in 6 hours): Npgsql tries GSS encryption by default and loads a native Kerberos library the
  images do not have. Fleeto signs in to its database with a password, so connections no longer try GSS encryption.
- Check evaluation read the new results of an endpoint by id alone, so TimescaleDB searched every chunk of `CheckResults`,
  the compressed ones too (61 ms per read, 178 ms at the 95th percentile, on the test VPS). The read is now also bounded by
  time, an hour before the cursor last moved, which skips the old chunks and leaves out no result.
- Instance health measured every table every 5 minutes, which takes TimescaleDB about 250 ms for the hypertables. Table sizes
  decide no finding, so it now measures them once an hour.
- The scheduled rounds of a patch policy never appeared under Deployments on the Patches tab, while a deployment started by
  hand did (found on the test VPS on 2026-10-19: the automations were read every hour, but not one scheduled deployment was ever
  made). Action1 gave no usable `last_instance` for the automation. When it names none, the workers now find the round among the
  runs of the organization (`automations/instances`), by its schedule link or by its id, which Action1 builds from the id of the
  automation and the start time; `last_instance` is also read when it comes as an object. When Action1 says the automation ran
  but no run is found, the workers log what Action1 sent, without secrets.
- A table wider than its box could only be scrolled sideways with the scrollbar under its last row, so on a long list the user
  first had to scroll all the way down. While that scrollbar is out of view, a copy of it now stays at the bottom of the visible
  part of the table (the window, a dialog or the box the list scrolls in) and moves the table with it, on every table.

### Security

- The security monitor, step 1: web and the gateway count what they see of attacks per address and minute, in memory, and
  write it once a minute in one batch (`SecuritySignals`, kept 90 days): refused rate limits, failed sign-ins and two-factor
  setups, unknown or used setup links, public API calls with an invalid, unknown, revoked or expired API key (only a wrong
  secret was audited before), agent sessions with a revoked or an unknown certificate (one log line before, which did not tell
  them apart), connections to the agent port that never complete their TLS handshake (Kestrel logged those only at debug
  level), and refused blocked addresses. An IPv4 address counts on its own, an IPv6 address with its /64.
- Scanner detection in web and the gateway: a request for a path Fleeto never serves but scanners always try (`/.env`,
  `/.git/`, `/wp-login.php`, `*.php`, `/actuator`, and more), an exploit attempt in the path or query (path traversal, also
  double encoded, a null byte, Log4Shell, SQL or script injection) or the User-Agent of a scanning tool (sqlmap, Nikto, Nuclei,
  zgrab, and more) gets a bare 404 without the not-found page and counts as a signal (a path that only exists to leak secrets,
  such as `/.env` or `/.git/`, as a sensitive path), and so does any other 404 of an anonymous caller on a path without a route. A real route is never judged by its path, so no page of Fleeto can look like a probe.
- The security monitor, step 2: a workers loop judges the signals and the last hour of the audit log every minute and opens a
  security incident for: a brute force from one address (10 failed sign-ins or codes in 10 minutes), password spraying (5
  accounts from one address in 30 minutes), an attack on one account from 5 or more addresses (20 attempts in an hour), a locked
  admin account, a sign-in from a new network by an admin or a user with remote control, API key guessing (20 in 10 minutes),
  a scan of the agent port (30 refused connections in 10 minutes), a revoked agent certificate that still connects, a
  vulnerability scanner (one sensitive path such as `/.env`, one exploit attempt or scanning tool, or 3 other probes), directory
  enumeration (50 404s in 10 minutes), a rate-limit flood (200 refusals in 10 minutes), a change of who can do what (roles,
  users, API keys, sign-in, credentials, allowed addresses), a script on 100 or more endpoints at once, 10 remote sessions of one
  user in an hour, 5 signing refusals in 10 minutes, and, checked hourly, API keys without an expiry date, keys or admins unused
  for 90 days.
- Automatic blocking: an attack from one address blocks it for an hour, the next time within 30 days for a day, then a week,
  and a scanner at once for a day; never permanently and at most 10,000 at once. Never an allowed address, a private or
  reserved range, a network a user signed in from or a managed endpoint connected from in the last 30 days: those incidents say
  why the address was not blocked. Every automatic block is audited as the security monitor. A scanner, enumeration, flood or
  agent-port scan that Fleeto blocked by itself is shown in Settings, Security but not sent to the notification channels:
  every server on the internet is scanned all day; one that could not be blocked is sent.
- The blocklists are fetched by the workers only, every 6 hours, an hour after a failure, and at once when switched on or asked
  for, with a timeout, a 64 MB ceiling and a circuit breaker per list. A list is cleaned of private and reserved ranges (FireHOL
  level 1 lists 10.0.0.0/8 and 172.16.0.0/12, where the containers of the instance live) and of networks wider than /8 or /19,
  refused when it holds more than 500,000 networks or shrinks to less than half, and otherwise replaces the previous list in one
  transaction; a failed or refused fetch keeps the previous list. Web and the gateway read the entries again only when a list
  changed. An address on a list gets a 403 from web and is refused for enrollment, recovery and the relay; an agent that presents
  a valid certificate always connects, and an allowed address is never blocked by a list. CrowdSec is only ever called at
  `admin.api.crowdsec.net` with the id the admin entered. Fleeto shares nothing with CrowdSec: its community blocklist in
  exchange for signals is only for its own Security Engine with unmodified scenarios of its Hub (checked 2026-10-23), so a
  Console integration is the way in.
- `install.sh --fqdn <name> --unblock` lifts every blocked address of an instance, the way back in for an admin whose own
  address was blocked; audited as `install.sh`.
- The attempt that locks an account is audited as its own action, `user.locked_out`, once. The audit entry of a sign-in holds
  the User-Agent, at most 256 characters. The networks users sign in from (an IPv4 /24 or an IPv6 /64) are remembered with
  the first and last time and forgotten after 400 days without a sign-in.
- The agent and watchdog are built with Go 1.27.3 instead of 1.27.1: nine vulnerabilities of the standard library that their
  code reaches are fixed, among them GO-2026-6809 (crypto/x509 now distrusts compromised intermediate certificates) and
  HTTP/2, HTTP/1 and TLS flaws of net/http and crypto/tls (GO-2026-6603 to GO-2026-6617). `go.mod` asks for Go 1.27.3, CI
  runs govulncheck with the Go of `go.mod`, and a CI step fails when a Dockerfile builds the agent with another Go: CI used to
  check the newest 1.27 while the images built with the pinned 1.27.1.
- The images run .NET 10.0.13 (the security update of 2026-10-13) instead of the runtime of September: the SDK, ASP.NET Core
  and runtime base images are pinned to the 10.0.13 digests, and the Microsoft packages of 10.0.12 moved to 10.0.13.

## [0.6.0] — 2026-10-18

Refactors, fixes and everything the developer wanted before the next round of testing, features included: policies, patch
policies and monitoring templates on three levels and per class, patch policies as Action1 automations with Action1 following
the clients and sites, storage analysis, instance health, user groups and roles with permissions, tasks that run library
scripts as steps, exit codes per script, uninstalling the agent of a deleted endpoint, and a comment with every alert action
and a history of maintenance. Started on 2026-09-24 as a release without new features and made a large release the same day;
tested and released as a whole. The pre-releases `0.6.0-alpha.1` to `0.6.0-alpha.26` were test builds on the first test VPS
with Windows and Linux endpoints; what they found is in Fixed. Like 0.4.0 and 0.5.0, no load test and no separate security
review: the release asked for neither.

### Added

- A comment with every alert action: acknowledging, putting on hold and resolving an alert ask why, and the comment is required
  (ending a hold takes an optional one). What was done, by whom, when and the comment are shown under the alert on the Alerts
  page and in the History tab of the endpoint. The audit log records the action with the length of the comment, never its text.
- Maintenance history: every period of maintenance mode on a client, site or endpoint is kept, also after it ends, and the
  History tab of an endpoint opens with a Maintenance section, above Alerts, with those of the endpoint, its site and its
  client: when it started and ended (and whether it ended before its planned end), who started it and why. Kept 13 months
  after a period ended; maintenance that runs when this version is installed is included from its start.

- Exit codes per script: Edit on a script in Settings, Scripts lists which exit codes mean success, info, warning or error (for
  example 0 success, 1 and 2 a warning, 3 an error, 4 info; ranges such as 5-8 work). Every job, task step and script check that
  runs the script reads them. A job with info or a warning succeeds and shows a blue Info or an amber Warning label with its exit
  code; a task goes on after such a step, and a run with a warning ends as "Succeeded with warnings" and opens an alert of
  severity warning (raised to the severity of the task when a later run fails); a script check is OK on info, a warning on a
  warning and critical on an error. A code the script does not list keeps what it meant before: for a job 0 succeeds and every
  other code fails, for a script check 0 is OK, 1 a warning and every other code critical. The exit codes are not part of a
  version and need no approval: they change how a result is read, never what runs. Jobs in the API have `exitStatus`.
- Tasks: Settings, Tasks. A task runs scripts from the library by itself on the clients, sites and endpoints it is linked to
  (the links add up), as steps one after the other: on each endpoint a step starts only when the step before it ended, so a long
  step never overlaps the next. A step can also restart the endpoint: Fleeto then waits until it is back with a newer boot time
  (at most the wait of the step) before the next step starts, which needs an agent of this release and the new permission
  Restart endpoints. A failed step stops the run there, unless the step may fail or its script counts its exit code as success,
  info or warning. A task starts on a schedule (once, every few days, weeks on chosen days or months on a day, optionally repeated during
  the day, between a start and an end date, in a time zone of your choice), when an alert of a chosen check opens on an
  endpoint, when an endpoint is switched to managed, or with Run now. Options: a random delay per endpoint, catching up a run an
  offline endpoint missed, skipping or waiting for an endpoint where the previous run still runs, and an alert on the endpoint
  when a run fails (naming the step), resolved by the next successful run. Every run shows per endpoint how far it got and every
  step with its state, exit code and output, and exports as CSV with a row per endpoint and step for collecting inventory. A task can also be linked to a monitoring template: it then runs on every endpoint
  that gets the template, wherever the template is linked; the page of a monitoring template lists, links and unlinks its tasks. The Tasks tab of an endpoint lists the tasks that apply to it, with
  where they are linked, their next run and the result of their last run, and the history of task runs on it; a run opens the
  output of each step. From the tab a task is linked to or unlinked from the endpoint, or created already linked to it. The jobs
  of a run have no user behind them, also for Run now (the run names the user); fleeto-signer signs each step only while the task
  still asks for it, and script approval of the policy applies as to every job. New permissions View tasks, Edit tasks and Run
  tasks now (technicians have them; read-only users can view).

- A check of a monitoring template can run on Windows only or Linux only: "Operating system" next to "Runs on" in the check,
  for check types that run on both, such as a service check for sshd on Linux servers. The template shows it under Runs on,
  for example "Linux servers". Existing checks keep running on both.

- Roles with permissions: Settings, Roles. A role is a set of permissions, such as remote control, remote background, run
  scripts, edit scripts, approve scripts, view or change each endpoint tab, switch the license tier, install or remove the
  Action1 agent, add or delete endpoints, create or delete clients and sites, tag clients, and each administration page.
  Admin, Technician and Read-only are the default roles: they cannot be changed, only copied into a custom role. A user may do
  what its roles give together; its groups still decide where. A permission a later update adds is off in every custom role
  until you give it. Pages, menus and buttons follow the permissions, and the server refuses what a role does not allow,
  fleeto-signer included. The update changes nothing for existing users.

- Groups of users: Settings, Groups. A group gives every client with exceptions, also the clients created later, or the
  clients, sites and endpoints it includes; a user who is not an admin sees what its groups give together, and nothing without
  a group. Settings, Users sets the groups of a user next to its roles and shows under Access what the user sees; Who has
  access on a client, site or endpoint lists who can reach it. A user that sees part of a client manages its endpoints, not
  the client or site as a whole, and changes a shared policy or template only with access to everything it is used on. The
  update puts every existing user in the group "All clients", so nobody gains or loses access; a user added to another group
  leaves it.

- Run a library script in remote background: "Run script" in the session window runs it in the terminal, as SYSTEM, root or the
  signed-in user, with its output live and its prompts answered there. Where the policy requires approval only approved versions
  are offered; every run is in the audit log by name, version and hash. Needs the watchdog of this version.
- Refresh on an endpoint: the round arrow in its header reloads the endpoint and, while it is online, asks the agent for a
  fresh inventory, at most once a minute. The page shows it when it arrives.
- Backups can be made outside Fleeto, for example by Veeam: Settings, Backups, "Made outside Fleeto" with a description of
  how. Fleeto then makes no backups of its own and the dashboard and instance health show the backups as healthy. The form
  warns that an image of the VPS holds every secret of the instance.
- A service check can leave out endpoints without the service: "No alert when the service does not exist". Without it, a
  service that does not exist is a problem like a stopped one, with its own alert title. Needs agents of this version.
- Instance health, for admins: a tile on the dashboard and a page in Settings show disk, memory and CPU of the VPS, the
  database, the workers, backups and notifications, with 7-day trends. A problem says why and what to do, and goes to the
  notification channels where "Also send instance health problems" is switched on. The page copies or downloads a
  diagnostics report to give to a person or an AI: sizes, counts and the costliest database statements, without secrets or
  personal data. install.sh switches on pg_stat_statements for it.

- A monitoring template says where it can be linked: to clients, sites, endpoints or more of them (all three for existing
  templates). Edit client, Edit site, the policies of an endpoint and client templates only offer it there, and a level it
  is still linked on cannot be switched off.
- Every check on the Checks tab of an endpoint shows where it comes from with an icon: a monitoring template of the client,
  of the site or of the endpoint, or a manual check. Hover over the icon for the explanation.

- A CPU or memory usage result at or above the lowest threshold of its check, and every Run now, lists the 10 processes using
  the most CPU or memory, with PID, user and memory. The check history marks those results with a dot; hovering over one
  shows the list below the chart. An alert names the top three processes (without users) in its detail and email.

- Action1 can follow your clients and sites. Switch on "Keep Action1 in step with clients and sites" in Settings,
  Integrations: a new client then gets its own Action1 organization, or the unmapped organization that already has its
  name, and is mapped to it. The organization of every mapped client is named after its client code and name, such as
  `[ACME] Acme Corporation`, also one that was mapped by hand. Every site of a mapped client becomes an endpoint group in Action1 with the endpoints of that
  site. Renaming a client or site renames the organization or group; deleting one deletes it. An endpoint enrolled again
  under another client is moved to the organization of that client, and shows its patch state there at once. Action1 deletes an
  organization only once it holds no endpoints, so until then the deletion waits under "Waiting for Action1" with the reason,
  and an admin can dismiss it there. The Action1 API credentials need permission to manage organizations and endpoints.
- Patch policies, in Settings, Patch policies: when and how Action1 installs updates. A patch policy runs weekly on
  chosen days or monthly on a day or a weekday such as the second Tuesday, at a time in the endpoint's own time zone or
  UTC; installs every missing update or only those matching sources, severities and types, leaving out names or
  vendors; installs only what is approved in Action1 or everything not declined, optionally some days after release;
  restarts or not, with a message and a delay; and keeps trying missed endpoints for a number of hours. Only options
  Action1 itself offers are there. Link a patch policy to a client, a site or one endpoint, and Fleeto keeps one
  automation per client and patch policy in Action1, aimed at exactly the endpoints it applies to, within a minute of
  every change. Endpoints without a patch policy get nothing from Fleeto. When Action1 also has automations Fleeto does not
  manage, editing the client says so. The Action1 API credentials need permission to view and manage automations.
- Policies, patch policies and monitoring templates can be linked to a client, a site and a single endpoint. For the
  policy and the patch policy the most specific one wins: the endpoint's over the site's, the site's over the client's.
  Monitoring templates add up. "Edit client" and "Edit site" hold the three choices, and so does "Policies" in the
  right-click menu of an endpoint; each choice shows what applies without it, such as "Inherit: Servers (from site)".
- Policies, patch policies and monitoring templates say whether they are for all endpoints, servers or workstations. One
  for servers never applies to a workstation, wherever it is linked, and the other way round. A client or site can hold a
  different policy and patch policy for servers and for workstations with "Different for servers and workstations", in
  its edit dialog and in client templates.
- Client templates set the policy, patch policy and monitoring templates of the client itself as well as of each site;
  a site follows the client unless it has its own. The sites fold open one at a time.
- The history Action1 keeps per endpoint of a deployment, its "Automation History", opens from the Patches tab of the
  endpoint: operation, time, status and details, newest first, refreshed while the deployment runs.
- Scheduled deployments: every run of a patch policy in Action1 appears in the deployments of the Patches tab, with the
  result per endpoint and the history Action1 keeps, so you see whether the Monday round with its restart happened. Fleeto
  finds a run within minutes after it was planned and at the latest within the hour, and follows it as long as the patch
  policy lets Action1 retry endpoints. The public API reports them with scope `patch_policy` and `patchPolicyId`.
- The Patches tab shows the patch schedule of the endpoint: its patch policy, the schedule in words, whether Action1
  restarts the endpoint, and when Action1 planned the next deployment. When no deployment is planned it says why: no patch
  policy, a policy that is switched off, an automation Action1 refused, or Fleeto still writing it.
- A Sync button on the Patches tab reads the endpoint from Action1 at once: its patch state, missing updates, the next
  deployment and a scheduled deployment that just ran. Its icon turns until the workers are done; a sync that fails says
  why. One sync per endpoint a minute.
- Remove the Action1 agent from the Patches tab. When Action1 reports the endpoint, Fleeto asks Action1 to remove it from
  its organization, which uninstalls the agent and frees its place in the subscription; otherwise a signed job uninstalls
  the agent. The Action1 API credentials need permission to manage endpoints. Both are in the audit log.
- A "Scheduled patching" check for monitoring templates: the days since a scheduled deployment of the endpoint's patch
  policy last succeeded on it, so a round that fails or never runs raises an alert. Until one succeeds, it counts from the
  day the policy started on the endpoint; an endpoint without a patch policy gets no result.
- A patch policy can install the Action1 agent by itself: switch on "Install the Action1 agent automatically" and Fleeto
  installs the agent of the client's Action1 organization on every managed Windows endpoint the policy applies to that has
  none, as soon as the endpoint is online. The Patches tab shows the installation with its reason when it fails, such as a
  download the endpoint could not make or another installation running at the same time, and turns green once Action1
  reports the endpoint. A failed installation is tried again after 1, 6 and 24 hours; then Fleeto stops until you install
  the agent again by hand. An agent you removed through Fleeto is not installed again by itself. The list of patch
  policies counts installed, pending and failed endpoints per policy, and the installation is in the audit log with the
  patch policy as its initiator.
- An "Action1 agent" check for monitoring templates: not OK when Action1 does not report the endpoint because its agent is
  missing or an installation failed, with the reason, so it can raise an alert.
- Deleting an endpoint or a client can uninstall the Fleeto agent too: "Also uninstall the Fleeto agent" is checked by
  default. The endpoint disappears from every list at once; when its agent or watchdog connects again within 30 days,
  it receives an uninstall command signed by the instance and removes both services, their keys and files, also on an
  agent-only endpoint. Settings, Agent uninstalls (admins) lists the endpoints Fleeto waits for and those that removed
  themselves, with "Stop waiting". An agent older than this version does not know the command and stays as before.
- Deleting an endpoint, or switching it to agent-only, can remove its Action1 agent too: "Also remove the Action1 agent"
  is checked by default when the endpoint has one. Fleeto asks Action1 to remove the endpoint, which uninstalls the agent
  the next time the endpoint is online and frees its place in the Action1 subscription. A removal Action1 refuses waits
  in Settings, Integrations under "Waiting for Action1" with the reason. An endpoint that stays in Fleeto as agent-only does
  not get the agent back by itself when it becomes managed again.
- Tags on clients, in the way of Proxmox. Type a tag when you create a client, or later under Client settings, Edit
  tags, or pick one that exists; a new tag gets a color from its name. Tags show below the client name in the clients panel (three, and
  the number of the others) and in the client header; the tag button next to the search filters on one or more tags, and
  the search finds tag names. Admins rename,
  recolor and delete tags in Settings, Tags, from a fixed palette of eleven colors. The public API returns the tags of a
  client and filters clients on a tag with `tag`.
- Alert notifications during a flood are combined. Per email address, and per Slack or Teams channel, the first five
  alert notifications within ten minutes go out on their own; after that, one email or message every ten minutes lists
  the rest, grouped by client and site, resolves included. Generic webhooks still get every notification on its own, and
  emails that are not about alerts are never combined.
- Backups larger than 128 MB go to S3 as a multipart upload, so a backup is no longer limited to 5 GB. The write-only
  credentials stay enough. Add a lifecycle rule that removes incomplete multipart uploads to the bucket: Settings, Backups
  now asks for it.
- Storage analysis: a managed endpoint scans its drives at the lowest priority (daily by default, set per policy) and on "Scan
  now", reading the NTFS master file table where it can and walking the folders elsewhere. The new Storage tab shows each
  drive with its largest folders as a tree (size on disk, share of the drive, change since the previous scan, 7 and 30
  days), its largest files, and the history of a folder. A Disk free check that turns warning asks for a scan, so the
  folder that fills the disk is known when somebody looks. Scans are kept daily for 30 days, then weekly for 13 months.
- A "Folder growth" check for monitoring templates: it alerts when a drive grew more than a number of GB within a period
  (7 days by default), and its detail names the folder that grew most. Fleeto evaluates it after every storage scan.
- A "Missing updates" check for monitoring templates: it alerts when an update Action1 reports as missing was released
  more than a number of days ago, with a warning and a critical threshold in days and optionally only updates of a minimum
  security severity. Updates declined in Action1 do not count. Fleeto evaluates it after every patch sync, so it has no
  interval and cannot be run now; its alerts are acknowledged and held like those of every other check.

### Changed

- Maintenance mode needs a reason: starting or changing maintenance on a client, site or endpoint refuses an empty one.
- The endpoint list of the Clients workspace fills the page down to its bottom edge and scrolls inside while no endpoint is open
  below it, instead of keeping the height of the list with an endpoint open (which could be only a few rows).
- The History tab of an endpoint: Alerts, Connections and Audit each grow with their rows up to a maximum height and then
  scroll with their headers in view, and each has a search that looks through everything the endpoint has had, not only the
  newest rows shown (the newest 200, where it was 50). Alerts match their title, detail and resolve reason; connections their event and detail; audit entries who,
  the action and the details.
- The exit codes a task step counted as success (alpha.23) moved to the script: the update lists them as success on the script
  of the step, and the step editor no longer has the field.
- Approving a script needs the permission "Approve scripts" instead of the admin role; the approver still has to be somebody
  other than the author, with a fresh code. Switching off "Require approval of scripts" in a policy needs the same permission.
- Settings shows only the pages the roles of the user allow, and the settings button opens the first of them.
- The tabs of an endpoint all fit in view: each is as wide as its label instead of at least 160 pixels, without capitals, and
  where the detail is narrow the icons give way to the labels instead of tabs hiding behind scroll arrows.
- "Rename client" is "Edit client", and "Policy and monitoring" of a site is part of "Edit site".
- The clients panel shows the full name of a client and site, with its tags and maintenance on a line below it. The icon of
  a client and site turns amber when one of its endpoints has an open warning and red when one has a critical alert;
  endpoints in maintenance do not count. In the endpoint list the icon of an endpoint shows the same: green in maintenance
  (whatever its alerts), red with a critical alert, amber with a warning, gray otherwise, with the details on hover; the
  Status column shows only online or offline. The maintenance icon in the badge of a client or site ("all", "1/2") is
  the same green.
- The badge next to a client or site in the clients panel only counts open alerts, with a bell icon, amber or red for the
  worst of them, and leaves out alerts of endpoints in maintenance. A site without alerts no longer shows its number of
  endpoints in the same place, which read as a number of alerts; the tabs of the selection show that number.
- The missing updates of an endpoint show the columns of Action1: name, installed version, latest version, release date,
  status (the approval in Action1: New, Approved or Declined), update type, vulnerabilities (the CVEs, listed on hover)
  and security severity. The Restart column is gone: Action1 says "possibly" for every update. The public API reports
  `installedVersion`, `releaseDate`, `updateType`, `approvalStatus` and `cves` per missing update, and no longer
  `rebootNeeded`.
- The public API reports `client_template` as the source of a check from a monitoring template linked to the client.
- The deployments on the Patches tab of an endpoint are listed above the deploy buttons, so a running deployment is
  seen before another one starts. More than five scroll in a box that can be dragged taller; it is back to five rows on
  the next visit.
- Remote control is offered only on endpoints with a desktop. The agent reports whether an endpoint has one; a Linux
  server without a display manager, graphical session or X server, and Windows Server Core and Nano Server, offer only
  remote background. Agents older than this version keep remote control until they update. The public API shows it as
  `desktop` on the inventory.
- Remote control and remote background open from the right-click menu of the endpoint list only; the two buttons on
  the endpoint detail are gone.
- Every date and time is chosen with the same fields: the browser's own calendar with a time (hold, maintenance), a date
  (audit log, end dates of secrets) and a time of day (patch policy, maintenance windows). They fit in every dialog; the
  clock of the time picker was larger than the dialog of a patch policy.
- An agent reports a service that does not exist as a value of its own instead of an error, so the check no longer reads
  "could not run" for it.
- An alert about two endpoints using the same agent identity resolves on its own once it has been open for 24 hours
  without a new second connection.
- Email through Microsoft Graph gets its token the same way as the tests in Settings, so a refusal from Microsoft reads
  the same in both places.
- The Linux install command works in a root shell without sudo, such as on Proxmox VE: it uses sudo only where it is
  installed, and tells a user who is not root to run it as root or with sudo.
- Saving Settings, Backups makes the workers measure instance health at once, so a changed backup setting no longer shows
  the old problem for up to 5 minutes.
- Settings, Agent uninstalls shows for a removed agent the day it leaves the list (a week after the removal) instead of
  the 30 days Fleeto would have waited.

### Fixed

- A search with `%`, `_` or `\` in it found nothing, for example `WS_01` in the endpoint list: the database read them as
  wildcards and escape characters despite Fleeto escaping them. This affected the endpoint list, the clients panel, the
  audit log, the access picker of groups and the public API (`search` on clients and endpoints).
- The check history drew loose dots and short strokes instead of a line for a check that runs less often than the chart's
  buckets are wide (for example every 5 minutes in the last hour, or every hour in the last day). The line now goes across
  empty buckets up to about one interval of the check; it still breaks where results are missing or the check could not run.
- Remote background on an endpoint switched to managed shortly after it enrolled said the watchdog was not connected until
  the watchdog restarted or up to 5 minutes passed: the gateway updated the tier of the agent's connection, not of the
  watchdog's. Both follow the switch at once now, also when only the watchdog is connected.
- A script that had run as a job could not be deleted: the database refused to clear the script on its jobs. The jobs now keep
  their snapshot (name, version and hash) and lose only the link to the deleted script, as the API already described.
- The processes with the most memory listed with a CPU or memory usage result could be out of order when one of them grew
  while the agent read the list: the list now shows the memory it was ranked by. Needs agents of this version.
- A script larger than 32 KB could not be saved: the connection of the browser refused a message of that size and closed.
  It now takes the largest script the library allows (256 KiB).
- An endpoint whose Action1 agent was removed could not get it back: Action1 leaves its id in the registry when it is
  uninstalled, so the endpoint still looked like it had the agent, showed only "Remove Action1 agent" and its sync failed with
  "Action1 answered 400 (The endpoint was not found)". The agent now reports the id only while the Action1 agent is installed,
  the install and remove jobs clear a left-over id, and that answer of Action1 counts as an endpoint it does not hold.
- An install that finds an agent from before the rename to Fleeto, of another instance, names the command that removes it
  with its full path (`& 'C:\Program Files\Fleetify\Agent\fleetify-agent.exe' uninstall`); the bare `fleetify-agent
  uninstall` it named was not on the PATH and was never found.
- The security severity of a missing update is read again: Action1 reports it with the version it would install, and
  Fleeto looked for it on the update, so every update showed as unspecified.
- A deployment with automatic restart waited 30 hours instead of 30 minutes before Action1 restarted the endpoint: Action1
  reads the time in minutes, and Fleeto sent seconds.
- "Deploy all missing updates" installs the updates again. Action1 installed only updates approved in its own console
  and answered "No updates are applicable"; Fleeto now asks for every missing update, as it already did for chosen ones.
- The check history dialog no longer keeps a handler after it closes, and the remote control and remote background
  windows always clean up after themselves.
- The gateway refuses a certificate from an unknown authority also when it runs on Windows, instead of failing on it.
- The build has no warnings left.
- Installing the Action1 agent is no longer offered, and the job stops without changes, when an Action1 agent is already
  on the endpoint. The Patches tab says when an agent runs there that Action1 does not report for this client.
- The public API listed no jobs at all once an endpoint had a job that installs the Action1 agent: it failed on the type
  of that job. It now reports it as `action1_agent_install`.
- Fleeto reads the Action1 agent installer link of an organization from Action1 again: it asked without the install type
  (`/endpoints/agent-installation/{orgId}/WindowsMSI`), so Action1 never gave one and the link had to be pasted by hand.
  An organization without a link is asked again every hour instead of every day, on its own rather than only with the
  organizations every four hours, and at once when an admin tests the connection. A refusal or an answer without a link
  is logged by the workers. It needs the permission to manage endpoints on the Action1 API credentials.
- Opening an endpoint on the Workstations or Mixed tab no longer jumps back to Servers. Since pages check their permission
  in the database, every navigation briefly replaced the page while it was checked, which reset its tab, search and
  filters. A navigation within the same page now keeps it while it is checked again; a refusal still replaces it.

### Security

- The steps of a task: fleeto-signer signs a step only after the job of the step before it ended and passed (or may fail),
  judged from the jobs the gateway completed, never a step twice in a run (also a unique index); for a run started by hand it
  checks the user's permissions and access again for every step. A restart is a job type of its own that only the workers write,
  only for a restart step of an enabled task, with nothing in it but the wait the signer takes from the step; the agent runs a
  fixed command and reports success only after the endpoint started again with a newer boot time.

- What a user reaches is enforced in the data layer, by fleeto-signer for every job and remote session token, and by the gateway:
  when a user loses an endpoint, its remote session connections to it end and its open pages reload. The license tile on the
  dashboard is for admins only.

- System.Security.Cryptography.Pkcs pinned to 10.0.13 in the workers against CVE-2026-84008 and CVE-2026-70162
  (.NET denial of service); MailKit through MimeKit still asks for 10.0.0.
- Backups made outside Fleeto are an accepted risk, documented in ARCHITECTURE §5: an image of the VPS holds the root key
  and the signer key next to the database, unlike a Fleeto backup, which is encrypted to an offline key.
- The uninstall command of a deleted endpoint is signed by fleeto-signer only for an endpoint that no longer exists and was
  deleted by an admin or technician, names that one endpoint and expires after 30 days; the agent and watchdog accept it
  only with the instance signature they pinned at enrollment. What web and the signer wrote on the request cannot change
  afterwards in the database.
- The workers may now write one kind of job: the automatic installation of the Action1 agent, which has no user behind it.
  The database lets them write no other job, and lets nobody else write a job without a user; fleeto-signer signs it only
  while the patch policy of the endpoint asks for it and the agent was not removed through Fleeto.
- The keys that protect sign-in cookies are stored encrypted with the root key of the instance. Keys stored before this
  version are withdrawn when Fleeto starts, so everybody signs in once more after the update.
- Request paths and the error Microsoft returns at sign-in are written to the log with line breaks and control characters
  made visible, so a crafted request cannot forge a log entry. The gateway logs agent downloads with the file name and
  version of the release it serves instead of the requested values (CodeQL code scanning).

## [0.5.0] — 2026-09-24

Sign-in with Microsoft Entra ID for the people of the organization that owns the instance, with users chosen from its own
tenant, a test and a set-up guide for the app registrations, and a clear choice of who asks the second factor. Planned with
the developer on 2026-09-23 and built in three steps between 2026-09-23 and 2026-09-24. The pre-releases `0.5.0-alpha.1` to
`0.5.0-alpha.6` were test builds on the first test VPS against a real Microsoft tenant; what they found was fixed before this
release: the "Sign in with Microsoft" button was blocked by the Content Security Policy, an admin without a password was held
back by the break-glass rule, and a session with a second factor from Microsoft could open no page. They also showed that
Microsoft puts no `amr` claim in the token, which led to the choice described below.

### Added

- Signing in with Microsoft Entra ID, for the people of your own organization. An admin configures the tenant, the
  app registration and its client secret in Settings, Sign-in, which also names the redirect URI to register, and links a
  Fleeto user to an Entra ID account in Settings, Users. The sign-in page offers "Sign in with Microsoft" only once that is
  configured and switched on. A token from another Microsoft tenant is refused, and so is a guest of your tenant: the people
  of the clients you manage sign in with a local account. Fleeto creates no users of its own from a sign-in, and matches on
  the object id of the account rather than on an email address. Configuring the sign-in, linking and unlinking, and the way
  every sign-in came in are in the audit log. Fleeto warns before the client secret expires; after it expires local accounts
  keep working.
- You decide who asks for the second factor of people who sign in with Microsoft. By default Fleeto asks its own
  authenticator code after a sign-in with Entra ID. When your tenant requires multi-factor authentication, switch on
  "Microsoft handles the second factor of linked users" in Settings, Sign-in, and Fleeto asks no code on top: your tenant is
  then responsible for it. Switching it off ends the sessions of linked users. The test on that page tells you whether your
  tenant has Security Defaults or Conditional Access on, and every sign-in with Entra ID records in the audit log how
  Microsoft says the person signed in. Local accounts always keep the Fleeto code.
- A linked user has no Fleeto password at all — linking removes it, and the password form answers a linked account
  exactly as it answers a wrong password, so it tells nobody which accounts sign in with Microsoft. One admin always keeps a
  password as the way in when Microsoft is unavailable: the last such admin cannot be linked, demoted or deleted, with a
  message that says why. Settings, Users shows "No password" for a user that has none.
- Choose people from your Microsoft tenant. With the User.Read.All application permission on the app registration of
  the sign-in, "Add from Microsoft" in Settings, Users adds a user from an account of your tenant with the roles you give
  it, and linking an existing user picks the account the same way. Only members with an enabled account are offered, never
  guests. Without the permission, you link a user by the object ID of its account, as before.
- "Test settings" on Settings, Sign-in and "Test Microsoft Graph settings" on Settings, Email check the saved app
  registration: that Fleeto can sign in to the tenant with it, which permissions it has, and which it holds beyond what
  Fleeto needs. Both pages have a set-up guide with every step and permission.
- An admin can set a password for a user in Settings, Users. Needed after removing an Entra ID link, and it is what
  the sign-in page has always pointed at for somebody who lost their password. Their open sessions end, and two-factor
  authentication is untouched: a password alone is never enough.

### Changed

- Where Fleeto says it cannot install the Action1 agent on a Linux endpoint, it now names what to do instead (install it
  from the Action1 console) rather than promising a Fleeto version. Patch management on Linux and the integrations other
  than Action1 moved to "Not yet scheduled" on 2026-09-23; 0.5.0 is sign-in with Microsoft Entra ID and 0.6.0 is a release
  of refactors and fixes.

## [0.4.0] — 2026-09-23

Patch management through Action1: Fleeto shows per endpoint, client and site what Action1 reports about updates, deploys the
missing ones and alerts when a patch state cannot be trusted. Fleeto keeps no catalog and no patch engine of its own. Built in
three steps between 2026-09-20 and 2026-09-22. The pre-releases `0.4.0-alpha.1` to `0.4.0-alpha.4` were test builds on the first
test VPS and on real Windows endpoints; what they found is in Fixed. Windows only: a Linux endpoint shows no patch state and stays
out of the compliance counts until 0.4.1, because calling it uncovered would be untrue.

### Added

- Settings, Integrations for admins: the Action1 enterprise of the instance with its client id, client secret and
  region, a connection test, and the mapping of Action1 organizations to clients. One organization belongs to one client
  and one client to one organization, so patch state can never land under another client. The client secret is write-only:
  stored encrypted and bound to its row, never shown again, never in the audit log. A blank secret when editing keeps the
  one that is stored. The workers make every call to Action1 and read its organizations again every four hours, so the
  names stay current. Fleeto stays well under the request budget Action1 recommends (20 a minute for the whole instance)
  and waits as long as Action1 asks after a "too many requests" answer.
- Patch state from Action1 per managed endpoint: the Patches tab on the endpoint detail shows whether it is up to
  date, how many updates it misses (critical and other), whether a restart is pending and which updates are missing with
  their severity. The dashboard has a patch compliance tile, and the clients workspace shows compliance of the selected
  client or site. The workers read it every four hours, matched on the Action1 agent id of the endpoint and only within
  the client the organization is mapped to; detail is read for endpoints that miss something. An endpoint Action1 no
  longer patches (above the licensed number of the subscription) or has not seen for a week opens an alert, because its
  state cannot be trusted; missing updates themselves are state, not an alert. Agent-only endpoints have no patch state,
  endpoints in maintenance open no alert, and `GET /api/v1/endpoints/{endpointId}/patches` gives the same data in the API.
- Deploying updates from Fleeto: on the Patches tab of an endpoint every missing update or the updates a technician
  ticks in the list, and from the endpoint list every missing update on a selection. The deployment runs in Action1; Fleeto
  shows per endpoint what Action1 reports, live, and keeps the run in the history of every endpoint it touched. Restarting
  is a choice per deployment and is off by default; with it on, the signed-in user gets a message and half an hour before
  Action1 restarts the endpoint. Managed endpoints only, admins and technicians, audited like a job. A deployment Action1
  refuses says why and installs nothing; one Action1 has not finished after a day is no longer followed and says so instead
  of claiming success. `GET /api/v1/endpoints/{endpointId}/patch-deployments` gives the same data in the API.
- Installing the Action1 agent from Fleeto on a Windows endpoint that patch management does not cover yet, from the
  Patches tab. It is a signed job whose script Fleeto writes itself: fleeto-signer composes it from the installer link of
  the client's Action1 organization and refuses when that link changed since the technician asked. The link is read from
  Action1 where Action1 hands it out and can otherwise be pasted per organization in Settings, Integrations. The
  installation is silent and never restarts the endpoint.
- The agent reports the id of the Action1 agent installed next to it on a Windows endpoint, read from the endpoint
  itself. It is shown on the endpoint's Summary tab and as `action1AgentId` on the inventory in the public API. Patch
  management matches an endpoint on it instead of on the host name, which is not unique across clients and changes.
  Linux follows in 0.4.1, together with patch management for Linux endpoints.

### Changed

- The Fleeto repository on GitHub is public from 2026-09-21, so CI runs on free GitHub Actions minutes; the release
  images on ghcr.io stay private. `install.sh` still asks for both read-only tokens: the release token now mainly
  lifts the rate limit of the GitHub API, the packages token reads the images. Two addresses of a test VPS were
  taken out of the git history in the same step, which changed the commit of every release from 0.2.1 on. The code is
  source-available under the Business Source License 1.1, not open source: production use stays with Steaan and every
  published version turns into Apache-2.0 on 2030-09-21. `SECURITY.md` states how to report a vulnerability privately,
  and GitHub secret scanning with push protection is on.

### Fixed

- Settings, Integrations releases the page when it is closed. Its own clean-up replaced the one it inherits instead of
  running next to it, so the page stayed subscribed to the time zone of the signed-in user after it was closed. Found while
  preparing the release.
- The workers may change the organization mapping of an integration again. They keep the name of an Action1
  organization current, but had read-only rights on that table, so a renamed organization made the four-hourly refresh
  fail on an instance. Found while building 0.4.0 step 3.
- The connection test of an integration no longer ends in "Action1 did not answer in time" on an instance. fleeto-web
  runs on a network without outbound access, so it can never reach an external product; it now records what an admin asked
  for and the workers, which do have outbound access, make the call and write the result back. The page shows "Testing"
  until the answer is there. Found while testing 0.4.0-alpha.1.

## [0.3.0] — 2026-09-20

Remote control and remote background: taking over the screen of a Windows or Linux endpoint, and a terminal, files, services and
processes without touching it, all end-to-end encrypted between the browser and the endpoint. Built in seven steps between
2026-09-16 and 2026-09-20. The pre-releases `0.3.0-alpha.1` to `0.3.0-alpha.17` were test builds on the first test VPS and on real
Windows and Linux endpoints; what they found is in Fixed. The last step load-tested the relay (200 sessions through one gateway in
CI, 800 on the development laptop) and reviewed every line of the new code; what that found is in Security.

### Added

- Remote control of a Windows endpoint: take over its screen from the right-click menu or the endpoint detail, in its own
  window. Choose the Windows session first — the console (with the sign-in screen and UAC) or a signed-in RDP session — and, once
  connected, the monitor. The screen is shown with change detection (sharp text), the mouse and keyboard work, and the keyboard
  keeps the right characters whatever the layout on either side, also on the sign-in screen. Buttons for Ctrl+Alt+Del and "Type
  clipboard", and the session reconnects on its own when the connection drops. Managed Windows endpoints with the Fleeto agent of
  0.3.0, admins and technicians. Everything in the window is encrypted between the browser and the endpoint; the gateway only
  passes it on. The session is recorded in the audit log.
- Remote control on Linux endpoints with X11: the screen of the console (the sign-in screen too when it runs on X11), mouse and
  keyboard with the endpoint's own layout, the clipboard with text and files, the banner and the consent prompt on workstations, and
  several technicians in one session. A Wayland session cannot be shown; the window says so, and remote background works. The agent's
  processes on the display run as nobody or as the user of the session, never as root. Needs the Fleeto agent of 0.3.0.
- Remote control on Windows sends the screen as H.264 where the endpoint can encode it (Media Foundation: the GPU's hardware
  encoder, else the Microsoft encoder in Windows) and every technician's browser decodes it (WebCodecs). The bit rate follows the link,
  and the tiles remain the automatic fallback: on an endpoint without Media Foundation, an encoder that fails, a browser without H.264
  or a browser whose decoder fails. The window shows the codec, frames a second, bit rate and an estimate of the latency.
- Remote control captures a whole monitor with DXGI desktop duplication, which is many times faster than GDI on a large screen;
  GDI stays for all monitors together, rotated monitors, RDP sessions and wherever duplication is not available.
- Remote control clipboard. Text copied on either side is available on the other: text copied on the endpoint is put on the
  technician's clipboard, and the technician's clipboard goes to the endpoint when they paste (Ctrl+V or Shift+Insert) in the window.
  Files pasted or dragged into the window are placed on the endpoint clipboard, like RDP, and pasted there with Ctrl+V; they wait in a
  folder only the signed-in user of the endpoint can read and are deleted when the session ends. Files copied on the endpoint are
  offered for download in the window (folders are not). Transfers follow the policy's file size cap and are audited as
  `clipboard.upload` and `clipboard.download`. The policy switch "Synchronise the clipboard in remote control" turns it off.
- The remote control window explains the two clipboard steps the first times a technician uses them: pasting files says they travel
  to the endpoint first and are pasted there with Ctrl+V once they arrive, and files copied on the endpoint say they cannot go on the
  technician's own clipboard and are saved with the download button. Each explanation has "Got it" and "Do not show this again"; the choice
  is remembered in that browser.
- Several technicians in one remote control session. Opening Remote control on a Windows session where a session already runs
  joins it: one screen, one monitor choice, input from each technician, every join with its own token, key exchange and audit entry.
  The window lists the technicians and shows where the others point. A technician whose connection cannot keep up is disconnected so
  the others keep their screen.
- Consent prompt and banner for remote control on workstations, per policy. With "Ask the signed-in user before remote control
  on workstations" on, the first technician of a session waits until the user signed in on the shown Windows session allows it; a
  refusal ends the session, no answer within the consent timeout (10 to 300 seconds, default 30) grants access, and with nobody signed
  in access is granted at once. Technicians who join later are not asked again. The banner at the top of the endpoint's screen names
  every technician in the session (on by default). Servers never ask and show no banner. The answer is audited (`consent.granted`,
  `consent.refused`, `consent.timeout`, `consent.not_asked`, `consent.failed`).
- Remote background with a terminal as SYSTEM or root. Opened from the right-click menu of a managed endpoint or the
  Remote background button on the endpoint detail, in its own window: PowerShell or Command Prompt on Windows (in a pseudo
  console; Windows Server 2016 gets line input), the login shell on Linux, served by the watchdog, so it also works when the
  agent is broken. The shell ends when the window closes or the session ends; a new terminal can be opened in the same session.
  An optional reason is stored with the session. Needs the watchdog of Fleeto 0.3.0.
- Remote background now has a file explorer, services and processes next to the terminal, in the same encrypted window.
  Files: browse the endpoint, download a file (streamed to disk, resumable), upload a file (up to the policy's cap), and create,
  rename, delete and copy within the endpoint. Services: list them and start, stop, restart or change the start type. Processes:
  list them with CPU, memory and user, and end one. Everything runs over the encrypted session; the gateway sees only ciphertext.
- Every file, service and process action a technician takes is recorded in the audit log, reported by the endpoint over
  its own control session (never a file's content). Stored in `RemoteSessionActions` (part of the `RemoteSessions` migration).
- Remote sessions are end-to-end encrypted between the browser and the endpoint. fleeto-signer signs a single-use token
  per technician's connection, valid 60 seconds, with the browser's ephemeral X25519 key; the endpoint signs its own key with
  its certificate key, and the browser accepts that key only by the fingerprint the instance recorded. Frames are AES-256-GCM
  with a counter nonce. The gateway relays them unread: browsers connect to `wss://<fqdn>/relay/` through the host proxy, the
  endpoint to `/v1/relay/` with its client certificate. Tier checks in web, signer, gateway and on the endpoint.
- A remote session without input closes after the policy's idle timeout (5 to 480 minutes, default 30), with a warning
  2 minutes before; in a session with several technicians each one's own connection closes.
- The policy dialog shows every remote session setting: idle timeout, file size cap, clipboard, banner, consent prompt and its
  timeout.
- Remote sessions, their participants and actions are stored (migration `RemoteSessions`, additive) and audited:
  `remote_session.requested`, `.signed`, `.joined`, `.left` and `.refused`. Sessions that never connect end after 5 minutes;
  the history is kept 13 months. The policy stores the remote session settings of later steps (consent, banner, clipboard,
  file size).
- install.sh gives every instance a loopback port for the relay (`RELAY_PORT`) and routes `/relay/*` to it.

### Fixed

- The clipboard of a remote control session is served by a process that runs as the user signed in on the Windows session, so text
  and files travel both ways again. The clipboard of a session belongs to that user: Windows Explorer hands its copied files out through
  OLE, and the agent, which runs as SYSTEM, could neither read what was copied there nor replace it — a file copied on the endpoint was
  never offered for download, and text from the technician never arrived. The screen, mouse and keyboard stay with the helper that runs as
  SYSTEM, because those need the sign-in screen and UAC. Without a signed-in user the window says the clipboard needs one.
- A file copied on the endpoint is offered for download when the program that copied it puts the files on the clipboard through
  OLE, which Windows Explorer does: the clipboard then holds a marker only and the files are made when they are asked for. The endpoint
  now asks the clipboard's data object, the way an ordinary application does, when the plain clipboard holds nothing.
- A file copied on the endpoint is offered for download even when Windows reports only the first step of the copy. A program
  copying files empties the clipboard first and puts the files on it in a second step; the endpoint now looks again after a change that
  held nothing. When the endpoint copies files that are not on disk (a compressed folder, a cloud folder), the window says so instead of
  staying empty, and points at Files in a remote background session.
- Files a technician pasted into a remote control session are no longer offered back to them as files copied on the endpoint.
  They stay on the endpoint clipboard, so after the helper of the session started again — its window no longer owning the clipboard —
  the last pasted file appeared as a download instead of what was copied on the endpoint.
- Files copied on the endpoint are offered to the technician even when Windows does not report the change: the endpoint now also
  checks its clipboard every second. The check ran only while the banner was shown, so on a server (which never shows a banner) a copy
  on the endpoint could go unnoticed.
- A remote control session whose Windows session ends (the user signs out) no longer starts the helper again in a session that is
  gone: the technician is told the session ended, and a console that moves to another session no longer counts as a helper that keeps
  failing.
- Pasting files into a remote control window a second time pasted them on the endpoint instead of sending them again. While the
  technician's own clipboard held the files, every Ctrl+V uploaded them once more and the shortcut never reached the endpoint, so
  nothing appeared in the folder there.
- A failure in the banner and clipboard window of the endpoint can no longer stop the helper that shows the screen, and the
  endpoint says so at once when it cannot start the banner and clipboard of its Windows session. The agent log now names why the
  helper stopped and what the endpoint clipboard holds (counts only, never its content).
- Remote sessions no longer stay "in a session" when the gateway claimed a participant and never paired it; the workers end those
  after five minutes, and every failure after the claim ends the participant.
- A remote session token is no longer accepted in the seconds after it expired (the check now uses the time the token arrived).
- Typing a long text on a Linux endpoint no longer stalls the helper, and input that a terminal does not read no longer blocks the
  session (with it, its idle timeout and its end).
- One session serves at most 16 requests and 16 transfers at a time, so a browser cannot fill the endpoint's memory or its handles.
- A folder can no longer be copied into one of its own folders without end, and a video frame or a screen size that cannot be real is
  refused instead of filling the browser's memory.
- The connection pools of the containers fit the database of an instance (gateway 40, web 30, workers 15, signer 5): under load they used to
  ask PostgreSQL for more connections than it accepts, and a remote session then failed with "too many clients".

### Security

- What the signer signs can no longer be changed after it was requested. Database triggers keep the binding columns of jobs, remote
  sessions and their participants as they were written, and web records what it asked for in the signing request, which the signer compares
  with the rows. A compromised gateway could otherwise have pointed a job or a session at another endpoint, or put its own key in a remote
  session token and taken over the session.
- A watchdog certificate is issued only when the agent signed the request with the key of its own certificate. A compromised gateway
  could otherwise have obtained a watchdog identity and played the endpoint in a remote session. Agents older than 0.3.0-alpha.17 get no new
  watchdog certificate; existing watchdog certificates keep working and renew as before.
- The gateway can no longer change the tier, client, site or class of an endpoint.
- An upload in a remote session no longer follows a link with the name of its temporary file, and refuses a folder that is a link, so
  a user of the endpoint cannot make the agent overwrite a file of their choice. An upload that did not arrive whole never replaces the file.
- Files pasted into a remote control session wait in folders that are created with their access list in one step, below a base folder
  owned by administrators (Windows) or in /run (Linux), so nobody can put a link in their place.
- A file copied on the endpoint is opened with the rights of the user who copied it, so the person at the endpoint cannot have a
  technician download a file they may not read themselves. The clipboard process of that user can only send clipboard frames.
- Text copied on the endpoint goes on the technician's own clipboard by itself only right after they copied in the remote control
  window; otherwise the window offers it with a button. Someone at the endpoint can no longer put text on a technician's clipboard unasked.
- Remote sessions that arrive at the same moment can no longer exceed the limit of sessions per endpoint.
- One technician can request at most 20 remote sessions a minute, so the instance's signing budget stays available to everyone.
- Linux: the agent accepts only an X server of root or of the user of the screen, and its children check that the display socket
  belongs to it. Files of a session (its cookie, a copied file) are read with the rights of that user, never as root. Consent is asked when
  the screen is locked, and a session state that cannot be read counts as somebody being there.
- The service actions of 0.2.1 are stricter: `systemctl` is called with `--` before the unit, and a service name may not start with a dash.

## [0.2.2] — 2026-09-16

Found while testing 0.2.1 on the first test VPS: why an agent or watchdog update waits, choosing the user a script runs as, and
a safe restore when an update fails. Pre-releases `0.2.2-alpha.1` and `0.2.2-alpha.2` (2026-09-16) were test builds on the
first test VPS.

### Added

- The agent and the watchdog log once per release why they do not install an offered newer release yet: waiting for the
  update ring, for the next attempt after a failure (with its time), until the agent runs the release itself, or a version
  that was rolled back before. Before, such a wait was silent in the log.
- The endpoint detail states what the agent and watchdog updates wait for: the update ring with the ring of the site and the
  day it reaches the release (or that the release is paused), the next attempt after a failure, the random delay, the agent's
  own update before the watchdog's, or a version rolled back before. The installer reports the wait to the gateway (update state
  `waiting` with a reason and the seconds until it ends); stored in `EndpointComponentStates` (migration
  `ComponentUpdateWait`, additive).

- Choose the user a script runs as. The agent reports the signed-in users with their sessions (heartbeat, when the list
  changes), and the run window for one endpoint lists them with the time of the report next to "whoever is signed in". The
  choice (SID on Windows, uid on Linux) is signed with the job; the signer signs it only for an agent from 0.2.2, and the agent
  runs the script only in a session of that user and fails the job when that user is not signed in. The job history names the
  chosen user; `runAsChosenAccount` on Job in the API. Stored on `Endpoints` and `Jobs` (migration `ChosenSignedInUser`,
  additive).
- Run a script for all signed-in users, on one endpoint or a selection: one job per user the agent last reported, each signed
  for that user, with its own result and output. Endpoints where nobody was signed in or whose agent is older than 0.2.2 get no
  job, with the reason; a run creates at most 500 jobs. The run window names the user of each job, and the admin notice
  threshold still counts endpoints.

### Changed

- An agent or watchdog update that fails for a transient reason (the gateway or the signer could not answer right now, or the
  connection dropped during the download) is retried after 1 minute, doubling up to an hour, instead of after an hour. A refusal,
  a download that does not match the signed manifest or a failing service change still waits an hour. The gateway marks a
  watchdog certificate error as `temporary` when the signer did not answer (additive protocol field).

### Fixed

- A failed update no longer loses the instance database when its rollback cannot restore the backup. install.sh checks the
  free disk space before an update (the backup, a second copy of the database and the new images) and changes nothing when
  it is short. A restore waits for a healthy PostgreSQL, checks that the backup can be read, restores into a separate
  database and replaces the instance database only when the restore is complete. When a restore still fails, the backup is
  moved out of the rotation to `backups/kept/`, and the next install.sh run starts the update again from the previous
  configuration.

### Removed

- WAL archiving. Without a physical base backup the archived WAL could not be restored, and without a backup destination
  the spooled WAL grew by about 4.6 GB a day until it filled the disk of the first test VPS during an update. The nightly
  `pg_dump` is the backup: a restore can lose up to 24 hours of changes. An update removes the `wal-spool/` directory and
  `archive_command`; WAL archiving returns together with base backups for point-in-time recovery.

## [0.2.1] — 2026-09-16

The first release since 0.1.0: it holds the 0.2.0 milestone, which was not released on its own
(entries marked "0.2.0:"), and 0.2.1. Pre-releases `0.2.0-alpha.1` to `0.2.0-alpha.5` and `0.2.1-alpha.1` to `0.2.1-alpha.6`
(2026-09-15 and 2026-09-16) were test builds on the first test VPS; testing them on real Windows and Linux endpoints found the
fixes listed below.

### Added

- Read-only public REST API at `/api/v1`: clients, sites, endpoints with status, inventory (hardware, disks, network,
  software, services), checks and notes, alerts and jobs with their output. Keyset pagination, camelCase JSON with snake_case
  values and UTC timestamps, problem details with a stable error code, an OpenAPI 3.1 document at `/api/v1/openapi.json`.
  Agent-only endpoints answer checks and notes with `endpoint_not_managed`; a key limited to clients sees nothing of other
  clients.
- API keys under Settings, API keys (admins): a name, all clients or chosen clients, an expiry of 30 days, 90 days, 1 year
  or none, shown once, revocable, with the last use.
- `MD-Files/API.md`, the complete API contract for integrators, and `MD-Files/API-WAITLIST.md`, the features that are not
  in the API yet. A test fails when the OpenAPI document and `API.md` list different endpoints.
- Agent self-update with update rings. Each policy chooses Preview (at once), Standard (7 days) or Delayed (14 days) after
  the instance installed the release. Settings, Agent updates (admins) shows the release, when each ring gets it, how many agents
  run it and which updates failed, and lets an admin pause the release or release it to all rings. The endpoint detail shows the
  installed version, service state and latest update of the agent and the watchdog.
- Watchdog service `fleeto-watchdog` on Windows: a second service with its own certificate that keeps the agent running
  and installs agent updates, rolling back a version that does not connect within 5 minutes. The agent installs a missing
  watchdog, keeps it running and updates it. New alerts "Agent service stopped" (the watchdog is online, the agent is not) and
  "Watchdog stopped" on managed endpoints; the offline alert now opens only when both are gone.
- The gateway image carries the agent and watchdog binaries and serves them to enrolled endpoints; `install.sh` hands the
  verified release manifest to the gateway. `tools/dev/build-agent.ps1` builds both binaries and, with `-Sign`, a signed
  development manifest.
- Linux agent and watchdog for Ubuntu LTS 22.04 and 24.04, Debian 12 and newer (including Proxmox VE hosts) and the RHEL
  family 8 and 9 (RHEL, Rocky Linux, AlmaLinux). `fleeto-agent install` enrolls the endpoint and writes the systemd units
  `fleeto-agent.service` and `fleeto-watchdog.service`, which run as root, start at boot and keep each other running; a unit an
  administrator disabled or masked is reported and left alone. The identity key is created inside the TPM 2.0 where the endpoint
  has one and is a root-only key file otherwise. Inventory reads the distribution, the kernel, the hardware (DMI), the packages
  (dpkg or rpm) and the systemd services, which the check dialog offers like Windows services. Checks, scripts (sh and bash) and
  jobs run as root; the disk check skips images, container layers and network shares.
- Run a script on a selection of endpoints: check the endpoints in the list and choose "Run script on N endpoints"
  in the right-click menu. The run window shows the state per endpoint while it happens, the endpoints that got no job with
  the reason, and the output of each job. Above a threshold in Settings, Scripts (default: more than 10 endpoints) every
  admin gets an email naming the technician, the script and where it ran, and the run writes one audit entry for the batch
  next to the entry per job.
- A script can run as the signed-in user instead of as SYSTEM or root. The account is chosen per run in the run window
  and signed with the job, so the agent runs what the signer decided. The agent picks the active session, a remote desktop
  session included, and fails the job at once when nobody is signed in. The script is staged where that user may read it but
  not change it, runs from their own profile or home directory with their environment, and on Windows in the interactive
  desktop, so it can show a window. Script checks keep running as the agent's own account. The agent reports the account it
  ran the script under with the start of the job; the job output window and `runAsAccount` on Job in the API show it.
- The cap on job output is a policy setting (1 MiB to 200 MiB, default 50 MiB) instead of a fixed 50 MiB. The signer
  reads it from the policy of the endpoint's site when it signs the job; agent and gateway keep 200 MiB as an absolute ceiling.
- Fleeto icon for the installed web app: a web app manifest with PNG icons (192, 512 and a maskable 512), an
  apple-touch-icon and the theme colour, so installing Fleeto from the browser no longer shows a generic icon.
- Agents for amd64 and arm64 on both platforms. The release manifest lists the agent and the watchdog for `windows-amd64`,
  `windows-arm64`, `linux-amd64` and `linux-arm64`, the instance serves them at `/agent/download/<platform>`, and the install
  command of a site is shown per operating system and picks the architecture of the endpoint itself.
- 0.2.0: Maintenance mode for a client, a site or a managed endpoint, started from the client and site settings menus and
  the right-click menu of the endpoint list, for 1, 4 or 24 hours, until a chosen time or until turned off, with an
  optional reason. No check or offline alert opens or escalates while it lasts; open alerts still resolve, duplicate
  identity alerts still open, and the first failing result afterwards opens the alert at once. The clients panel shows
  "all" or "2/14" per client and site, the endpoint list and detail show "In maintenance until 16:00", and the endpoint
  list has an "In maintenance" filter. Start, change, end and expiry are audit entries (without the reason).
- 0.2.0: Check catalog: ping, TCP port, HTTP(S) URL (status, response time, expected text and certificate expiry), process
  running, pending restart (Windows, Linux), file or folder (exists, must not exist, size, hours since the last change),
  certificate expiry (Windows certificate store or certificate files), event log (Windows) and antivirus and firewall
  (Windows), next to CPU, memory, disk, service and uptime. One description per type (`CheckCatalog`) drives validation,
  evaluation, alert titles and the check dialog; a check reaches only endpoints whose platform runs it.
- 0.2.0: Certificate recovery: an agent whose certificate expired while it was offline renews it with that certificate and the
  same key, up to a year after expiry, unless it was revoked or replaced. Enroll again on an endpoint creates a single-use
  install command that lets a reinstalled or long-offline agent take over the endpoint with its history; earlier certificates
  are revoked.
- 0.2.0: Maintenance windows in policies: recurring on chosen days at a local start time, for a duration, in a time zone, for all
  endpoints, servers or workstations. While a window runs, endpoints of the sites that use the policy are in maintenance; the
  endpoint list and detail name the policy.
- 0.2.0: Routing rules per notification channel: alerts of all clients or of chosen clients, with the minimum severity and
  resolves as before.
- 0.2.0: Webhook notification channels next to email: generic JSON signed with an `X-Fleeto-Signature` header (secret shown
  once, replaceable), Slack and Microsoft Teams. Retries with backoff, a circuit breaker per channel, a test message and the
  last delivery on the notification channels page. Webhooks only go to public https addresses.
- 0.2.0: Email through Microsoft Graph as an alternative to SMTP, with a client secret or a certificate created by Fleeto
  (downloaded and uploaded to the app registration, then switched to). SMTP, when configured, takes over while the Graph
  credential has expired.
- 0.2.0: Warnings for expiring credentials (the Microsoft Graph secret or certificate): a dashboard warning from 30 days
  before the end date and admin emails at 30, 14, 7 and 1 days and after expiry.
- 0.2.0: Check history per check of an endpoint for the last hour, day, week, month and year: a line chart with average,
  lowest to highest and thresholds for numeric checks, a status timeline for yes/no checks. Hourly and daily rollups kept 13
  months, maintained by the workers together with the evaluation.
- 0.2.0: Script library under Settings, Templates, Scripts: PowerShell and Batch scripts for Windows, sh and bash for Linux
  and macOS, global or for one client, with a description and a timeout. Saving a change creates a new version; older versions
  stay readable. A policy can require approval of scripts by a second admin, who confirms with an authenticator code; a
  change needs approval again.
- 0.2.0: Jobs: run a library script as SYSTEM or root on a managed endpoint from its Jobs tab or the right-click menu of the
  endpoint list, valid for 1 hour, 24 hours or 7 days. The signer checks role, tier, platform, client and approval again
  before it signs; the agent verifies the signature, the endpoint, the validity and the script hash, runs the script with
  its timeout and sends stdout and stderr in numbered chunks that it keeps on disk until the gateway stored them. The Jobs
  tab shows state, exit code and output (live while the job runs), the dashboard shows recent jobs, and a job waiting for
  delivery can be cancelled. Jobs that were not signed, expired, refused or lost stay in the history with the reason.
- 0.2.0: Script check: runs a library script on its interval; exit code 0 is OK, 1 a warning and any other code critical, and the
  first line of output is the detail. Available in monitoring templates and on one endpoint, only for scripts of the same scope and
  platform. Where the policy requires approval the check runs the newest approved version. A script that checks use cannot be
  deleted.
- 0.2.0: Services in the inventory (Windows): name, display name, start type and state. The check dialog suggests them for a
  service check, from the endpoint or, for a monitoring template, from the endpoints that run it; typing a name still works.

### Changed

- **Fleeto is the only name.** The internal name Fleetify is gone from code, images (`ghcr.io/404-developer-ai/fleeto-*`),
  Compose projects and volumes, `/opt/fleeto`, the database `fleeto` with roles `fleeto_*`, notification channels, signature
  contexts (`fleeto-job-v1`, `fleeto-agent-config-v1`, `fleeto-license-v1`), key file prefixes, certificates, the agent and
  watchdog services (`fleeto-agent`, `fleeto-watchdog`) and their folders, and the repository variables (`FLEETO_*`).
  Sign-in cookies have new names, so everyone signs in again once.
- Migration from the Fleetify names. install.sh moves a VPS with its next update: every instance and the host proxy
  are copied to the new names (database and roles renamed, certificates kept) and updated, with the old layout left
  untouched until each instance runs the release and used again for an instance whose update fails. The migration
  `RenameToFleeto` renames database functions and triggers, `fleeto-tool migrate` rewraps the data keys and the signer's key material, and every endpoint
  configuration is signed again. The install command takes a Fleetify agent over with its enrollment. setup-dev.ps1 moves a
  development setup. Certificates, licenses, backups and key files from before the rename stay valid.
- The branding check fails on the old name outside the migration files; `deploy/release-rollback` is `restore`.
- The release manifest lists every agent and watchdog binary with its SHA-256 and size (`agentBinaries`). The release
  workflow builds them reproducibly, checks that the web and gateway images contain the same binaries, and
  `deploy/sign-release.ps1` refuses a manifest without them.
- The watchdog is a separate program (`fleeto-watchdog.exe`) next to the agent; uninstalling the agent removes the
  watchdog service, its key and its state as well.
- The Servicedesk ticket reference on notes is no longer planned for 0.2.1 but listed as not yet scheduled on the roadmap
  (decided 2026-09-15): how Fleeto and the Servicedesk work together is aligned with the Servicedesk team first.
- 0.2.0: macOS is not supported for now (decided 2026-09-15): the UI names Windows and Linux as the platforms of checks
  and scripts.
- 0.2.0: The Docker networks of an instance use the MTU of the VPS uplink (detected by install.sh, 1280 to 1500), so containers
  work on a 1400 link without relying on "packet too big" messages or MSS clamping. An update recreates the networks when
  the MTU changed.
- 0.2.0: The web image contains the Blazor framework script again (`_framework/blazor.web.js`): the image restored the web project
  before its .razor files were copied, so the SDK left the script out and no page became interactive. The image build now
  fails when the script is missing. install.sh validates the proxy configuration with the capabilities of the running
  proxy (the first install stopped before setting the routes) and asks the NAT question on the terminal.
- 0.2.0: install.sh supports a VPS behind a firewall or NAT whose inbound public address differs from its outbound one: it asks
  once whether a firewall forwards TCP 80 and 443 on the address the DNS records use, stores a confirmed address and
  suggests it for missing records. deploy/README.md describes downloading install.sh from the release directly on the VPS,
  and deploy/sign-release.ps1 asks to confirm the image digests before signing.
- 0.2.0: Releases come from GitHub Releases of the private repository instead of a public release host, because Steaan runs
  every instance. install.sh asks once for a fine-grained token (release files) and a classic `read:packages` token
  (images), checks and stores them root-only, warns before they expire, and keeps the registry login only while it runs.
  It installs the newest published release, and pre-releases only on a VPS that runs one or while no release exists.
  The release workflow creates a draft release; `deploy/sign-release.ps1` checks, signs, verifies and publishes it.
  `fleeto-tool release verify` checks a signature. The signed `latest` pointer is gone.
- 0.2.0: Pre-release versions (`0.2.0-alpha.1`): the release workflow, the install.sh bundler and install.sh accept them, and
  install.sh orders them by semantic versioning, so `0.2.0-alpha.1` updates to `0.2.0`.
- 0.2.0: The signing request origin trigger refuses signing request kinds it does not know for every container role.
- 0.2.0: The type of an existing check can no longer be changed: its results and history belong to that type. Add a new check
  instead.

### Fixed

- A watchdog could not be installed on an instance moved from the Fleetify layout. The rename migration replaced the rule for
  who may request which signature with its version from before the watchdog, so the gateway's request for a watchdog certificate
  failed with "Unknown signing request kind WatchdogCertificate". Migration `RestoreSigningRequestOrigin` writes the rule again, and
  the rename now keeps a function that a later migration already wrote under the new name.
- The Linux inventory no longer lists an rpm header without a name as a package called "(none)".
- The Windows install command failed with "A positional parameter cannot be found that accepts argument 'amd64'": the
  download address and the architecture reached `Invoke-WebRequest` as two arguments. They are now joined into one `-Uri`.
- The endpoint Summary no longer calls a private address "Public IP". An agent that reaches the instance inside a private
  network (the same LAN with local DNS, a VPN) connects from a private address; the Summary then shows it as "Connection address"
  marked "private network", because the public IP is not known.
- 0.2.0: Running a script failed on every installed instance with "permission denied for table SigningRequests": the database role
  of web could read signing requests but not create the job signature request. Web now has INSERT on the table (the trigger still
  allows it only jobs), and a test checks with the production grants that every container can request its own signatures.

### Security

- Agents and watchdogs install a binary only when the release manifest that lists it verifies against the Steaan release
  keys compiled into them and the download matches the listed SHA-256, size and version. Older versions are never installed and a
  rolled back version is never retried, so a compromised instance can hold an update back but never install a binary of its own.
  Downloads need a valid agent or watchdog certificate and are limited to 20 at a time and 12 per endpoint per hour.
- Watchdog certificates carry the role *watchdog*, taken from the database: they open only a watchdog session, which receives
  no configurations or jobs, and cannot recover an expired certificate. The signer issues one only at the request of the gateway, for
  an endpoint with a valid agent certificate, for a key different from the agent's, at most 3 a day, and revokes the previous one.
- API keys are `flt_<id>_<secret>` with a 256-bit secret; only its SHA-256 is stored and compared in constant time, and the
  key is read on every call, so a revoked or expired key stops working at once. Only the `Authorization` header authenticates an
  API call, never a session cookie. Rate limits per address (before the key is checked) and per key (after), an audit entry for
  every call and for a wrong secret of an existing key, and no data is sent when the audit entry cannot be written. API
  responses are never cached.
- 0.2.0: Jobs are signed per endpoint with the context `fleeto-job-v1` and carry the script body; a job is never run twice
  on an agent, and a job interrupted by an agent stop is reported as lost instead of run again. Only the web role can request
  job signatures (database trigger). A script approval code is accepted once and a wrong code counts towards the lockout.

## [0.1.0] — 2026-09-15

Implementation of 0.0.x (foundation) and 0.1.0 (first usable release). Tagged `v0.1.0` on 2026-09-15 as a historical
marker on its last commit, without a release build.

### Added

- .NET 10 solution: `Fleeto.Core`, `Fleeto.Protocol` (agent protocol v1), `Fleeto.Infrastructure`,
  `Fleeto.Web`, `Fleeto.Gateway`, `Fleeto.Signer`, `Fleeto.Workers`, `Fleeto.Tools`
  (`fleeto-tool`), per-component test projects against a real PostgreSQL, and `Fleeto.LoadTest`.
- PostgreSQL 17 schema with migrations: client-scoped tables with composite foreign keys and
  consistency triggers, append-only audit log, notification triggers, TimescaleDB hypertable when
  installed, least-privilege grants per container role.
- Envelope encryption with a root key and per-purpose data keys; signer key for the instance
  signing key and internal CA; Argon2id passwords; encrypted TOTP keys and hashed recovery codes.
- Go agent for Windows (`fleeto-agent`): Windows service install, enrollment with CA fingerprint
  pinning, TPM-backed or software CNG key, mTLS WebSocket session, signed configuration, CPU,
  memory, disk, service and uptime checks with jitter, on-disk result buffer, inventory, renewal,
  revocation handling. Linux and macOS compile as stubs.
- Gateway: enrollment endpoint, public CA endpoint (`/v1/ca`), mTLS sessions with an allow list,
  duplicate identity detection, idempotent batch ingest acknowledged after commit, config
  delivery with tier enforcement, short-lived gateway certificate from the signer.
- Signer: key bootstrap, enrollment, renewal, gateway certificate and agent configuration
  signing, with every rule re-checked against the database and rate limits.
- Workers: configuration fan-out, check evaluation with per-endpoint cursors, alerts with
  deduplication and escalation, offline and duplicate identity alerts, email outbox (SMTP or
  pickup directory), license monitoring, encrypted backups (pg_dump and WAL shipping to
  S3-compatible storage or a directory), retention.
- Web UI (Blazor Server, MudBlazor): first-admin setup, mandatory 2FA, dashboard with live
  updates, clients, sites with Workstations/Servers/Mixed tabs and enrollment tokens, a
  right-click menu on the endpoint list (edit class and site, switch tier, revoke agent, delete
  endpoint), endpoint pages (Summary with status and hardware, Checks, Software, History),
  alerts, and a settings workspace (settings panel opened from the sidebar footer) with
  client and monitoring templates, policies, users, licensing, email, notification channels,
  backups, audit log and instance.
- Licensing: signed license documents, license page, serialized license allocation, 14-day
  grace period, protected clock.
- Deployment: Dockerfiles, per-instance Compose stack, host Caddy with layer4 SNI passthrough,
  `install.sh` with signed manifests, update and rollback, GitHub Actions CI and release
  workflows, `deploy/README.md` and `deploy/RELEASING.md`.
- Local development without Docker: `tools/dev/setup-dev.ps1`, `start-dev.ps1`,
  `build-agent.ps1`.
- Git repository with `.gitignore` (secrets, IDE, .NET, Go), `.gitattributes` (LF, shell
  scripts always LF), `.editorconfig` and `README.md`.
- `fleeto-signer` container in the design: sole holder of the instance signing key and
  internal CA, no listening port, enforces signing rules independently of web.
- Optional four-eyes script approval per policy.
- License grace period of 14 days after expiry.
- Job output protocol: numbered chunks per stream, idempotent storage, per-chunk ack,
  completion message with counts and hashes, output cap per job.
- Migration compatibility policy (expand/contract) with a restore-based rollback for
  releases that cannot comply.
- Checks per endpoint on top of the linked monitoring templates: disable a template check on one
  endpoint, override its interval, thresholds and failures before alert, add checks that exist
  only on that endpoint, and link extra monitoring templates to one endpoint. One shared rule
  (`EffectiveChecks` with its SQL twin) decides which checks run, for the signer, the workers and
  the web UI.
- Run now and Reset and run per check: a `RunChecksNow` protocol message, rate-limited on the agent;
  a reset resolves the open alerts of the check and shows "Re-run requested" until the new result
  arrives, and results ingested before the reset are ignored.
- Alert hold: put an unresolved alert on hold until a time (at most 7 days); no emails while it
  lasts, left out of the open alert counts, one email when the hold ends on a still unresolved
  alert. Alert actions (acknowledge, put on hold, end hold, resolve) on the Alerts page, the
  dashboard and the endpoint page, with an "On hold" filter.
- Notes tab on managed endpoints: markdown notes newest first with author, edited marker, write and
  preview; the author edits, an admin deletes.
- Public IP of the agent connection on the endpoint Summary, from a PROXY protocol v2 header sent by
  the host Caddy and parsed by the gateway before TLS.
- Roadmap: check history with charts, the watchdog service, service checks picked from the services
  on the endpoint, email through Microsoft Graph and warnings before stored credentials expire (0.2.0),
  note ticket reference through the API (0.2.0), remote terminal as SYSTEM through the watchdog
  (0.3.0), sign-in with Microsoft Entra ID (0.5.0).

### Changed

- Endpoint Summary in two columns: Status and Hardware on the left, Disks and Network on the right.
  Status shows connection, operating system, agent version and certificate only. The two columns
  follow the width of the detail itself (one column below 640 pixels), not the screen width.
- The clients panel of the clients workspace, and the settings panel that shares its style, is 250 pixels wide
  instead of 300.
- The tier switch moved from the endpoint header to the right-click menu of the endpoint list only.
- The Checks tab lists every check that applies at once ("Not run yet" before its first result) and
  hides states of checks that no longer apply; the workers remove such states hourly.
- Notes moved from 0.2.0 to 0.1.0, on endpoints only; site notes were dropped.
- Client-specific monitoring templates and policies are deleted with their client (foreign keys
  added; orphans of earlier deletions are removed by the migration).
- Agent gateway routing decided: SNI passthrough on port 443 for `agents.<fqdn>`.
- Gateway acknowledges agent data only after it is written to Postgres.
- No Valkey: cross-container notifications use PostgreSQL LISTEN/NOTIFY, because the signer may
  only talk to the database; every subscriber also catches up from the tables.
- PostgreSQL 17 instead of 16, locally and on the VPS.
- Certificates (internal CA, agents, gateway) use ECDSA P-256 because Windows SChannel does not
  support ed25519 in TLS; application signatures stay ed25519.
- Agent certificate checks use an allow list (issued, not revoked, not expired) instead of a deny
  list, so a deleted endpoint can never reconnect.
- Gateway implementation language decided: .NET.
- A site links at most one policy; the instance default policy applies otherwise.
- CheckResults has no foreign keys (hypertable ingest); the workers purge results of deleted
  endpoints.
- Off-VPS encrypted backups moved from 0.7.0 to 0.1.0 in the roadmap.
- Every client-owned table carries its own `ClientId`, kept consistent by composite foreign
  keys; tables that can be global or client-specific (policies, monitoring templates, check
  definitions, scripts, script versions) carry a nullable `ClientId` equal to their parent's,
  enforced by a constraint trigger.
- Job execution state and output state are separate (`State` and `OutputState`), with a
  `lost` state for jobs that never report completion.
- License allocation and tier change run in one serialized transaction.
- Enrollment response relies on the TLS connection validated against the pinned CA
  fingerprint instead of a separate signature.
- License clock-rollback protection documented with its precise threat model.

### Security

- Separate Steaan release signing key (offline, hardware token) for agent binaries,
  `install.sh` and the release manifest; instance signing key limited to jobs, policies,
  check definitions and session tokens.
- Only the gateway role can request certificate signatures and only workers or the signer can
  request configurations (database trigger), so a compromised web or workers container cannot
  obtain a gateway certificate.
- Enrollment fetches the instance CA from `/v1/ca`, matches it against the install fingerprint
  and sends the token only over a connection verified against that CA.
- Agent certificate revocation (allow list checked on every connection), 90-day certificates
  with renewal, TPM-backed keys where available, duplicate identity detection, CA
  fingerprint in the install command.
- Signed jobs carry `InstanceId`, `EndpointId` and `ValidUntil`.
- Remote control key exchange bound to the signed session token and the agent certificate.
- Backups encrypted per file with ephemeral X25519 key agreement against a backup public key
  whose private half stays offline, HKDF and chunked AES-256-GCM with a per-file counter
  nonce under a key that is never reused; write-only storage credentials.
- `install.sh` verified by signature instead of `curl | sudo bash`; images pulled by digest.
- API key format with 256-bit secret and `flt_` prefix; enrollment tokens stored hashed.
- Documented that the host Caddy holds the TLS keys of every instance FQDN on the VPS, and
  the accepted residual risk of a compromised web container.
- The gateway reads the PROXY protocol header only from trusted proxy networks; a malformed header
  closes the connection. The per-address enrollment rate limit now applies per agent address
  instead of to all agents behind Caddy together.
- Per-endpoint links, overrides and check run requests are checked against the client of the
  endpoint by constraint triggers; tier enforcement for checks per endpoint, run requests and notes
  in web, signer, gateway and agent.
- Notes render markdown with raw HTML disabled, images as text and only http, https and mailto
  links; audit entries of notes carry the note id and length, never the body.
- Accepted risk documented for 0.3.0: the remote terminal is available where script approval is
  required.

## [0.0.0] — 2026-09-14

### Added

- Documentation set: `CLAUDE.md` in the repository root; `ARCHITECTURE.md`, `ROADMAP.md`,
  `CHANGELOG.md`, `CHANGELOG-ARCHIVE.md` and `branding-fleeto.md` in `MD-Files/`.
- Deployment model: one instance per customer with its own FQDN, several instances per VPS.
- Product model: client → site → endpoint, policies, monitoring templates, client templates
  (linked, not copied).
- Licensing per endpoint with two tiers: agent-only (free) and managed.
- Remote control built in, with two-way clipboard.
- Public REST API with scoped API keys.
- Decision to delegate patch management to Action1 instead of a home-grown patch engine.
- Secrets policy: everything encrypted in the database, one root key per instance outside it.
- Install and update through a single `install.sh`, with the FQDN chosen at install time.
