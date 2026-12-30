# Fleeto — Public status pages (0.9.0)

> The design of the public status pages and of the status host that shows them. Asked 2026-12-16, worked out 2026-12-19 and
> taken into 0.9.0 on the same day (first build: `v0.9.0-alpha.32`). What is built and what is open is in §2.

## 1. Decisions

Public status pages are for the clients of a customer: a page without sign-in, like the status page of Microsoft or Telavox,
where a client follows the uptime of its servers, the virtual machines on them, its web sites and its internet line, with a
history of 90 days, incidents and planned maintenance.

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
- **Its own version and updates** (decided 2026-12-19): an update of Fleeto does not update the status host. It never reads the
  database of Fleeto, only snapshots in a format with a version number, so a change of that database does not touch it. New
  fields are ignored by an older status host; only a new format version needs an update. Either side can go first: the status
  host keeps accepting the previous format, and Fleeto keeps sending it until the status host says it knows the new one. A test
  in CI proves both directions. Releases are signed like those of Fleeto.
- **Installed and updated with one line** (decided 2026-12-19), on a clean Ubuntu VPS:
  - One script does both, like `install.sh`: it installs the packages it needs (Docker and the rest), asks for the FQDN, checks
    the DNS record and ports 80 and 443, arranges the TLS certificate and starts the status host. Safe to run again; a failed
    update rolls back; `--check` changes nothing.
  - The line downloads the script with its signature, verifies it against the Steaan release public key and only then runs it:
    one line to paste, but never `curl | sudo bash`.
  - No GitHub token on the status host: what it needs is downloadable without one, and verified by signature and digest.
  - Fleeto shows the line that links an instance, with its public key and domains.
- **Fleeto says when the status host needs an update** (decided 2026-12-19): the status host answers each snapshot with its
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
- **What the status host measures comes back in its answer** (decided 2026-12-19). The status host never opens a connection to
  Fleeto and holds no key to it; it answers each snapshot with the results of its own measurements since the last snapshot it
  answered.
  - The workers treat them as untrusted input: only for targets this instance asked for, limited in size, stamped on ingest.
  - A measurement less than 30 seconds after the one before it is skipped, and the answers of the status host start at most 100 periods per
    target in 24 hours (2026-12-23, 0.9.1). Above that the status host counts as not measuring that target until the day is over, and the
    workers decide.
  - They land in the same check and alert model as agent data (one alert pipeline), so a web site that is down opens an alert
    in Fleeto too.
  - The status host keeps unanswered results for 7 days, so an outage of the instance loses none.
  - Every instance has a measuring loop and places of its own (at least 10 at the same time), so targets of one that do not answer never
    delay the measurements of another (2026-12-23, 0.9.1).
  - A status host without an internet line finds everything down. When no target of any instance answered for a minute and no instance was
    heard for 3 minutes, it drops the round (2026-12-20), as the workers do with theirs. A firewall of a client must let both places through: a target
    only one of them can reach has nobody to contradict it when that one is cut off.
  - A web site and an internet line are measured from both places, the workers and the status host, and count as down only
    when both agree. While one of the two does not measure, the page shows what the other one sees, and the instance settles
    the uptime percentage afterwards.
- **The status host is no scanner** (decided 2026-12-19): a compromised instance must not be able to aim it at somebody else.
  - A target is one HTTP(S) URL, one TCP port or one ping address that a user named in Fleeto; adding or changing one is audited.
  - Private, reserved, loopback and link-local ranges, the metadata addresses of cloud providers and the status host itself are
    refused, judged on the address it really connects to after DNS, and again on every redirect (at most 3).
  - The certificate of a web site is judged with what the site sends: neither place fetches anything from an address in it. A site that does not
    send its intermediate certificate counts as down.
  - Per instance at most 200 targets, each measured at most once a minute; set when the instance is linked.
  - It returns only up or down, the status code, the response time and the expiry date of the certificate, never a header or a
    body.
  - It measures from one fixed address with one fixed user agent, both documented, so a client can allow it in its firewall.
  - Accepted risk: nobody proves that a target belongs to the client. One request a minute to a public address is what any
    monitoring service on the internet does.
- **Signing and replay** (decided 2026-12-19):
  - A key of its own per instance (ed25519, the status key), never the instance signing key, which signs what runs on endpoints.
    The private key is in the database, encrypted under a data key of its own, and used by the workers, which make the call. A
    compromised workers container can publish a false status, and nothing on an endpoint.
  - Every message (snapshot, announcement of an update, removal) carries the instance id, the format version and its send time,
    and is signed as a whole. The status host refuses one that is not newer than the last one it accepted from that instance,
    or more than 5 minutes off its own clock. History that is sent afterwards travels inside a new message. The time is used,
    not a counter, so an instance restored from a backup keeps working.
  - Sent over TLS with the certificate of the status host verified as usual.
  - A new status key is announced in a message signed with the old one. A lost or leaked key is replaced at the status host with
    the line that links an instance. A refused message is an instance health notice.
- **Snapshots are untrusted on the status host** (decided 2026-12-19): each one is checked against the format and refused as a
  whole when it does not fit. Limits per instance on the size of a snapshot, the number of pages and components and the
  storage, so one instance never crowds out another. An instance can only write pages under its own domains.
  - **Every linked instance has an equal share of the room** (2026-12-23, 0.9.1): 192 MB of memory for the pages of all instances together
    (content, HTML and logo) and 1,000,000 waiting measurements. A snapshot that would exceed the share is refused with 413 and nothing of
    it is kept, which shows as an instance health notice; of the measurements the oldest leave first. Linking another instance makes every
    share smaller. A page of five components with a logo takes about 135 KB.
  - The stored data of an instance that cannot be read, or is larger than its share, never keeps the status host from starting: that
    instance starts empty (or with the pages that fit), the log says so, and it sends its pages again by itself.
- **Public texts are plain text** (decided 2026-12-19): no HTML, no markdown, no links, a title of at most 120 characters and a
  text of at most 2,000, escaped when the page is made. The text of an incident Fleeto opens is fixed and generic ("Mail server
  is not reachable"): never the output of a check, an alert title or an error.
- **The address of a client page is a secret** (decided 2026-12-19):
  - The random part holds at least 128 bits. A renewed address answers 404 at once, never a redirect, and every unknown
    address gets the same bare 404, limited per visitor address.
  - Pages carry `noindex` (also as `X-Robots-Tag`) and `Referrer-Policy: no-referrer`, set no cookies and load nothing from
    another host: no fonts, no analytics. A strict CSP without inline scripts.
  - The general page never links to a client page. The address appears in no log and not in the audit log (which records that
    it was renewed); the access log of the status host holds the id of the page, not its path. The request log of the framework is off
    there for the same reason, and the log of each container has a maximum size.
- **Permissions and audit** (decided 2026-12-19): three permissions in the catalog.
  - *View status pages*: admin, technician and read-only.
  - *Manage status pages* (pages, components, targets, planned maintenance, public texts, incidents, renewing an address): admin
    and technician. A client page needs access to the whole client; the general page belongs to the administration of the
    instance, so it needs groups that give every client.
  - *Correct status history* (below): admin only.
  - Every change is audited, public texts with their text: they are public anyway, and who published what must be clear.
  - Tier and scope are checked server-side: a component only takes managed endpoints the user may see.
- **What happens to a component when its source changes** (decided 2026-12-19):
  - An endpoint that moves to another client, is switched to agent-only or is deleted leaves its components; the confirmation
    names them. The link does not go along with a move (`EndpointMoveSql`).
  - A component without a source left is taken off the public page and marked in Fleeto; its history stays in the instance.
    Its incidents leave the page with it, and one that lasts ends (0.9.1).
  - An expired license (after the grace period): the pages show the notice "temporarily interrupted"; nothing is removed, and
    they return with a valid license. What a user withdraws is still taken away: a page taken offline or deleted, and the old
    address of a renewed one (message `withdrawn`, §3).
  - Every snapshot lists the pages of the instance, and the status host removes every page that is not on the list. So a
    deleted client disappears from the status host with the next snapshot, also when the status host was unreachable at that
    moment.
  - An instance that sent nothing valid for 30 days gets its pages closed and its data removed from the status host; a customer
    that leaves is removed at once with the script. Nothing is lost: the instance can send everything again.
- **The instance is the source of truth** (decided 2026-12-19): it keeps the measurements, incidents and the history, and
  calculates the uptime percentage itself, per component and day, from summaries and never from raw check results. The
  status host only shows. A status host that is installed again starts empty and gets the 90 days it shows sent again, so it
  needs no backup.
- **The history is kept for good** (decided 2026-12-19), so an overview of a year or longer can be made later:
  - One row per component and day (the time it was working, disrupted, not available, under maintenance and not measured) and
    the incidents and planned maintenance with their public texts. No retention limit; the check results underneath keep their
    own.
  - It holds no personal data, stays in the instance, and is removed with the client. The history of a component that was
    taken off a page or deleted stays.
  - The public page keeps showing 90 days and the status host holds no more than that. The overview over a longer period is a
    page in Fleeto, built when it is asked for.
- **Statuses** (decided 2026-12-19): working, degraded, down and under maintenance (the wording on the page is decided with the
  usability questions).
  - A component follows the checks and the offline state as the alert pipeline already judges them, with its delays and its
    rules against flapping: no second evaluation next to it. Down is a critical alert or an offline endpoint, degraded a
    warning.
  - A component with several sources is down when one of them is down (default), or only when all are down for sources that
    stand in for each other; then one of them down is degraded.
  - **The status always follows the measurement.** A technician adds text to an incident and can never hide or delay it; no
    setting publishes "after confirmation".
- **Correcting afterwards** (decided 2026-12-19): a closed incident that was a measurement error is marked as such with the
  permission Correct status history, with a required comment, audited, and can be undone. Its time then counts neither as up
  nor as down, like time that was not measured, and it leaves the public history.
- **Maintenance that runs over** (decided 2026-12-19): a component that is still down when the planned period ends is down from
  that moment, and an incident opens. The period can be extended before it ends, audited, never afterwards.
- **Small messages** (decided 2026-12-19): once a minute the workers send one signed message with the time and, per page, a hash
  of its content; the content goes along only when it changed or when the status host answers that it misses it. The loop
  derives from `WorkerLoop`, with a timeout, backoff and a circuit breaker: a status host that is gone never slows monitoring.
- **Availability of the status host** (decided 2026-12-19): a page is made into static files when a snapshot arrives, so a
  visitor never causes a query or a calculation; requests are limited per visitor address. One status host for now. Accepted
  risk: when it is gone, the pages are gone and Fleeto goes on. Static pages can be put behind a CDN later without another
  design.
- **Personal data on the status host** (decided 2026-12-19): only the addresses of visitors, in the access log, kept 7 days to
  stop abuse and at most 64 MB a day; the file says when it is full. With a provider from the United States in an EU region, that and the published status are what such a provider
  could be made to hand over; accepted, and named in the data processing agreement of 1.0.0.
- **Accepted risk: a public page helps an attacker look around** (2026-12-19): it shows what a client runs, when something is
  down and when maintenance is planned. That follows from "no sign-in". What limits it: names chosen by the user, never a host
  name or address, generic incident texts, and nothing is published by itself.
- **Tests**: cross-client tests for the new tables, tier and permission tests, the refused targets of the status host, replayed
  and malformed snapshots, and a load test of the status host with a rush of visitors.
- **Following a page is not built** (decided 2026-12-19): no feed, no `status.json`, no email and no subscribing, until somebody
  asks for it. A visitor opens the page.
- **Language and time zone per page** (decided 2026-12-19):
  - One language per page, chosen in Fleeto: Dutch, French or English. The visitor chooses nothing and the browser is not
    asked. Fleeto delivers the fixed texts (statuses, notices, the text of an incident it opens) in those three languages;
    what a user writes is shown as written and never translated.
  - One time zone per page, Europe/Brussels by default, shown with every time. The days of the history and the uptime
    percentage per day follow it. Times are never converted to the time zone of the visitor: two people who talk about the
    same outage read the same hour.
  - The pages in Fleeto that manage this stay English. The fixed Dutch and French texts get their own part in
    `MD-Files/branding-fleeto.md`.
- **Draft, published and preview** (decided 2026-12-19):
  - A page is a draft or published. A new page starts as a draft and reaches the status host only when a user publishes it,
    after a confirmation that lists what becomes public: the names of the components and the address. Back to draft takes the
    page off the status host (404) and keeps its address. Both are audited.
  - The preview in Fleeto is made by the same code that makes the static page, in the language and time zone of the page and
    with the current status, so it shows exactly what a visitor sees. It works without the status host.
  - A change to a published page is public within a minute, without a draft per change: during an outage nothing stands
    between the technician and the page. Adding a component to a published page asks the same confirmation as publishing.
  - A new component starts without history: its 90 days begin on the day it was added, and the days before stay empty and do
    not count. A page never shows uptime from before somebody decided to publish it.
- **The page carries the name and logo of the customer** (decided 2026-12-19), apart from the open decision "Whitelabel depth"
  in `CLAUDE.md`, which stays open for the UI and the emails of Fleeto.
  - One look per instance, set by an admin in Settings: a name, a logo and one accent color, used by every page of the
    instance. A client page never shows a logo of the client.
  - The name Fleeto is not on the page, not as "Powered by" either, until the checks of the name are done (`CLAUDE.md`, Open
    decisions): a status page is public use.
  - The colors of the statuses are fixed, so every page reads the same way.
  - Every page has a title the user writes; the name of a client never appears by itself.
  - The logo is a PNG or JPEG, never an SVG (it can hold script). The instance encodes the image again before it is sent,
    with a limit on its size and dimensions, and the status host serves it itself, never from another address.
- **The words on the page** (decided 2026-12-19), for people who are not in IT:

  | Status | English | Dutch | French |
  |---|---|---|---|
  | working | Working | Werkt | Fonctionne |
  | degraded | Disrupted | Verstoord | Perturbé |
  | down | Not available | Niet beschikbaar | Indisponible |
  | under maintenance | Maintenance | Onderhoud | Maintenance |

  - One sentence on top sums the page up: "All services are working", or "1 service is not available".
  - The uptime percentage per component has two decimals, over 90 days; a component with less history says over how many
    days.
- **A page without JavaScript** (decided 2026-12-19): HTML and CSS only, refreshed by itself every minute, so the CSP forbids
  every script.
  - A status is never shown by color alone: always an icon and the word, with contrast to WCAG AA.
  - One column on a phone; on a wider screen the columns of the layout (§6). The bar of 90 days shows the last 30 days on a narrow screen; the percentage stays over 90.
  - Under the components a list of incidents and maintenance per day, with start, end and duration. The bar is the overview:
    a day in it links to that day in the list. No tooltip.
  - Dark mode follows the device.
- **Part of managed, no license of its own** (decided 2026-12-19): a component takes managed endpoints only, so the license per
  endpoint covers it.
  - What the status host measures itself (web sites, internet lines) belongs to no endpoint and takes no license; the limit
    on targets per instance bounds it.
  - An instance without managed endpoints publishes no page, not with web sites alone either: status pages are part of
    managed, not a free uptime monitor.
  - Charging for it later is an option in the license document and changes nothing else.
- No open questions left.
- When built: into the public API or onto `API-WAITLIST.md` in the same commit.

## 2. Build plan

1. This document, and the mapping of the design onto the code.
2. Data model, permissions, audit, and the rules for status and uptime.
3. Measurements: web sites, TCP and ping from the workers, virtual machines through the agent on Hyper-V and Proxmox VE, and the
   rule for results that arrive later.
4. The status host: signed snapshots, static pages, its own measurements.
5. The pages in Fleeto: status pages, components, incidents, planned maintenance, preview, look.
6. The installer of the status host, the question in `install.sh`, CI and release.
7. Tests, including the load test, and the documentation with the API waiting list.

Released in 0.9.0 (2026-12-22, first built in `v0.9.0-alpha.32`), with these parts open:

- [open] **An alert in Fleeto for a web site or line that is down.** It shows on the page and opens an incident there, but `Alert.EndpointId`
  is required and a row without one would break the previous release after a rollback (§4).
- [done 2026-12-20] **A load test of the status host** with a rush of visitors (`Fleeto.LoadTest status-host`): on a development PC 308,658
  pages in 30 seconds over 200 connections (10,288 a second, 113 KB each), median 16 ms, 99th percentile 53 ms, none failed, 265 MB of memory.
- [open] **The test that an older and a newer status host and Fleeto understand each other** starts with format 2: there is one format now.

## 3. The message between Fleeto and the status host (format 1)

One library, `src/Fleeto.StatusPages`, holds the format, its validation, the signature and the code that makes a page. It has no
dependency on the rest of Fleeto. The workers, web (for the preview) and the status host all use it, so the preview is the page
and both sides judge a message by the same rules.

- **Request**: `POST /v1/messages` over TLS, body JSON in UTF-8. The headers carry the instance id and the ed25519 signature. The
  signature covers a fixed context string (`fleeto-status-message-v1`) followed by a zero byte and the exact bytes of the body, and is
  verified before the body is parsed. The context string keeps a signature from being valid for anything else.
- **Every message**: `format`, `instanceId` (equal to the header), `recipient` (0.9.1: the name of the status host it is for; every status
  host of an instance knows the same key, so another one refuses it), `sentAt` and `kind`:
  - `snapshot`: the pages with their id and content hash, the content of the pages that changed, and the targets to measure.
  - `updateStarted` and `updateEnded`: the announcement of an update of Fleeto.
  - `keyChanged`: the next public key, signed with the current one.
  - `removed`: the instance takes everything off.
  - `withdrawn`: sent once when a user withdraws a page while the license is not valid: the ids and addresses of the pages that stay
    and the targets that are still measured. It only takes away, and the notice that the monitoring is interrupted stays. A status
    host older than 0.1.4 refuses it; instance health then says that it needs an update.
- **Order of the checks at the status host**: size, known instance, signature, format, recipient (when there is one), time (newer than the last one accepted, at most
  5 minutes off), then the content. The time of a message is stored durably before the message takes effect, so a replay is
  refused after a restart too.
- **Bodies held at the same time**: the body is read before the signature can be judged, so the status host holds one per instance
  from the network (an IPv4 address, or a /64) of its last accepted message, 3 of those in total, and besides them one per instance from
  any other network, 2 in total. So somebody who only knows ids cannot keep out an instance that sends already; an instance that is new or
  moved, and all of them right after a restart of the status host, can have to wait then. It answers 503 above that, and ends a body that did not arrive within a minute with 408. The workers
  send the next snapshot a minute later.
- **Refused as a whole**: a message with a wrong value, a limit exceeded or a page under a domain the instance may not use. Unknown
  fields are ignored, so an older status host accepts a newer Fleeto.
- **Answer**: the version of the status host, the formats it knows, the ids of the pages whose content it misses, and its
  measurements since the last message it answered, each with an id. The next snapshot names the last id Fleeto has stored; only then
  the status host drops them. An answer that gets lost therefore loses no measurement.
- **The answer is untrusted input** for the workers: limited in size, parsed strictly, and measurements only for targets this instance
  asked for.

## 4. How the design fits the code (2026-12-19)

Choices made while mapping the design onto the code:

- **Uptime is not calculated from alerts.** An alert holds when the workers noticed something, not when it happened, and a switch to
  agent-only or a reset resolves one without a recovery. The status of a component follows the open alerts; its time per day is kept as
  periods of its own, settled again for up to 7 days when buffered results arrive (the limit of `CheckHistoryRules.EffectiveTime`).
  Settling comes after the current status is stored and in a transaction of its own, so it never holds up the pages. The results are read per
  endpoint with a time limit; an endpoint that takes longer is left out of that pass and written to the log.
- **Offline**: an open offline alert shows the component as down. When the agent is back and its buffered results show that the endpoint
  ran, that period is corrected to working. Time inside a central outage (`GatewayOutages`) is not measured. When every endpoint of a
  site is offline at once, the servers of that site are not measured and only the component "Internet line" is down.
- **A check that could not run** opens a warning alert in Fleeto, but says nothing about the service: not measured, never degraded.
- **Uptime percentage**: working and degraded time divided by working, degraded and down time. Maintenance and time that was not
  measured are in neither.
- **Maintenance windows of a policy** are not kept by Fleeto once they are over, so the periods of a component record maintenance while
  it lasts.
- **Targets outside an endpoint** (web sites, internet lines) need alerts without an endpoint, which the alert model does not have yet.
- **The private status key** has a table of its own of which web can read only the public columns: web also holds the root key, so a
  data key alone would not keep the private key away from it.
- **The general page** has no client. The global filter shows rows without a client to everybody, so the service checks itself that the
  groups of the user give every client.
- **The logo** is made into a PNG in the browser, and the server decodes and encodes that PNG again with only the chunks that hold
  the image. No image package is needed.
- **The image of the status host** is a file of its signed release, not a package on ghcr.io, whose packages are private.
- **Known limit**: a server that really is down during a central outage cannot be told from one whose agent could not deliver. That time
  is not measured, unless buffered results arrive afterwards.
- **Virtual machines** are a check of their host, "Virtual machine" (`CheckType.VirtualMachine`): Hyper-V through WMI
  (`Msvm_ComputerSystem`), Proxmox VE through `pvesh`, which lists the whole cluster, so one that moved to another node is still found. A
  virtual machine that is not on the host is a check that could not run, never one that is down. An agent older than 0.9.0-alpha.32 says
  that it does not support the check.
- **Ping** uses an ICMP datagram socket on Linux, which needs no privileges inside a container (`net.ipv4.ping_group_range`). A host that may
  not ping measures nothing, instead of calling the line down.
- **Renewing the status key** (Settings, Status host): the workers make the new key at once and retire the old one. When the status host
  refuses the new key, they announce it in a message signed with the old one. So it does not matter whether the status host can be
  reached at that moment, or whether its answer got lost.
- **Leaving a status host**: with another name, or none, in Settings, the workers send `removed` to every one that was left, all at the
  same time, and try again until it answers, for at most 30 days: by then it removed the pages by itself. One that still knows the key from
  before a renewal first gets the new one. A status host that is chosen again keeps its pages.
- **Announcing an update**: `install.sh` runs `fleeto-workers announce-update check|start|end` in the workers container that is there
  (exit code 0 done, 1 failed, 3 nothing to announce). It never fails an update, and is not used on an instance older than
  0.9.0-alpha.32, whose workers do not know the command. `--announce` and `--no-announce` answer the question; without a terminal and
  without an option nothing is announced. A start that fails, also because its 45 seconds are up, is taken back, so the pages keep getting
  snapshots (0.9.1).

## 5. The status host on its VPS

- **Files**: `deploy/status-host/status-host.sh` (installed as `/usr/local/sbin/status-host`) and `deploy/status-host/compose.yml`. The
  functions that verify a release and install Docker are those of `install.sh`: `deploy/ci/bundle-install.sh --product status-host` copies them
  into the script, so they exist once.
- **Commands**: `install`, `update`, `check`, `link`, `unlink`, `list`. An update that does not start goes back to the version before it.
- **Time limits at the proxy** (0.9.1): a visitor has 15 seconds for the headers and a minute to send a request or read an answer.
- **Two containers**: the service, without privileges, reachable from the VPS only; and the official Caddy image, pinned by digest, on the
  network of the host, so the address of a visitor survives and the limit per address works.
- **A proxy of the owner in front** (asked 2026-12-20): at the installation, or later with `update --proxy <address>`, the status host can be
  placed behind a proxy, web server or WAF that holds the certificates (`deploy/README.md`). Caddy stays, with another configuration: HTTPS
  with a certificate of its own, so messages and the addresses of pages are never readable on the way; only the given addresses may connect;
  and the visitor is taken from their `X-Forwarded-For`, so the limit per address keeps working. A DNS record then only has to exist: where
  the proxy is, only the owner knows.
  - A proxy that shares its line or power with the instances takes the pages down together with them, which is what the status host
    exists to prevent.
- **Layout**: `/opt/status-host` (configuration), `/etc/status-host/instances/<id>.json` (per instance its public key and domains) and
  `/var/lib/status-host` (what instances sent; may be lost, they send it again).
- **Link** refuses a domain of another instance, the name of the status host itself and a domain whose DNS record points elsewhere, and
  asks before it replaces a key.
- **Releases** have their own version (`src/Fleeto.StatusHost/Fleeto.StatusHost.csproj`, the same as `StatusProtocol.HostVersion`; a test
  compares them) and tag `status-host-vX.Y.Z` (`deploy/RELEASING.md`). The manifest names its product, so a signed file of Fleeto never
  passes for one of the status host.

## 6. The layout of a page (asked and approved 2026-12-20)

A user with Manage status pages arranges a page in Fleeto, on `/status-pages/<id>/layout`. A page without a layout is one list, as before,
and stays so until somebody arranges it.

- **Section**: an optional public title and explanation, 1 to 4 columns, the size of its tiles (small, normal, large), and whether the bar
  and the percentage are shown. At most 20 per page. An empty section is not shown. No free grid: it would not fit a phone.
- **Bundle**: one tile with several components, such as the nodes of a cluster. Every member keeps its own status, bar and percentage; the
  bundle has a status and no percentage, because that would be a number nobody measured.
  - The user chooses what one member that is down means: the bundle is disrupted (default), or not available because it needs all of them.
    All members down is always not available.
  - The page never says that another member takes over: Fleeto does not measure that.
  - Inside a bundle a member is shown without the name of the bundle ("NODE A"); everywhere else it keeps its full name.
- **Counting**: the sentence on top counts a bundle as one service, and so does the count of a section ("2 of 3 working"). What does not work
  is listed on top by its own full name.
- **Editor**: drag and drop, with buttons for the same moves; undo and redo; a preview for computer and phone made by the code of the
  public page. Visitors see a change only after Save, which refuses when somebody else changed the layout in the meantime. Saving and
  going back to one list are audited (`status_page.layout_changed`). The history of a component is never touched.
- **Adding several endpoints** at once: one component per managed endpoint, named by a pattern in which `{number}` is the last number in the
  host name. All of them or none, with every name shown before it becomes public.
- **Storage and message**: one nullable `jsonb` column `StatusPages.Layout`, so the previous release still runs on the schema. The message
  has it as an optional field of format 1 (`PageLayout`, limits in `PageLayoutRules`); a status host older than 0.1.3 ignores it and shows
  one list. A component the layout does not name is shown last in the last section, so nothing published disappears silently.
