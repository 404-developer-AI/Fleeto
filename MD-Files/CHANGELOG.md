# Changelog

All notable changes to Fleeto are documented here, newest first, following the
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) layout and semantic versioning.

This file holds the `Unreleased` section and the **two most recent released versions**.
When a third released version is added, the oldest entry moves to the top of
`CHANGELOG-ARCHIVE.md` in the same commit.

## [Unreleased]

## [0.9.1] — 2026-12-30

The fixes of a security review of all of Fleeto 0.9.0, with stricter limits, clearer patch states and safer updates and restores. The status
host moves to 0.1.4; update it together with Fleeto.

**What to do with this update** (the details are below):

- Everybody signs in once again.
- Copy the new key file `web.key` of every instance to the offline copies of `root.key` and `signer.key`.
- Install Fleeto Connect 0.9.1 on the PCs of the technicians.
- Within 30 days: create new deployment tokens, rebuild the Intune packages with them and revoke the old tokens.
- When Action1 is used: confirm the installer links of the clients in Settings, Integrations.
- Turn on versioning with Object Lock on the bucket of the backups, with a default retention period and a lifecycle rule.

### Added

- Resolved alerts are kept 13 months, or what you choose in Settings, Notification channels (1 to 60 months). Open alerts are never deleted.
  The first hours after the update remove what is older.
- Instance health reports emails and webhook messages that were given up in the last 24 hours, with the last error.
- Settings, Users: **Setup code** for a user that signs in with Microsoft and has no authenticator yet. While Fleeto asks its own code, that
  user enters it once to set up the authenticator. It works for 7 days.

### Changed

- The Windows install command and the Intune script download the agent to a new folder below Program Files and remove it afterwards. The
  command says so when it does not run as administrator. An existing Intune package gets this when it is rebuilt.
- Installing the agent on Windows always starts with a new data folder, so the logs of an earlier installation in it are gone. When a
  program uses the folder, the install stops and says so.
- Fleeto stores at most 512 MB of check results of one endpoint in a day. More is not stored; the audit log says so once a day. Normal use and
  the results an agent kept during an outage stay well below it.
- An endpoint moves to the Action1 organization of another client only after an admin confirms it in Settings, Integrations, where Fleeto
  shows what it knows about the move. An admin who moves the endpoint in Fleeto confirms it with that, unless another endpoint reports the
  same Action1 agent.
- A check keeps at most 100 targets (drives, disks, arrays, certificates) per endpoint, and a check of one thing keeps one. At 100, a
  target that was not reported for two days makes room for a new one; otherwise the results of new targets are left out and the audit log
  says so once a day. When a check of one thing is changed to another host, service or file, the alert of the old one is resolved.
- Plan on the Database tab of Settings, Performance and the plans in the ZIP export are there for statements of the web component only.
  After the update, Plan returns under Statement statistics with the next snapshot, within 15 minutes.
- An agent that was revoked while it was connected still stops all work, but asks the instance every hour whether it may connect. The
  instance keeps refusing a revoked agent, and Settings, Security shows a revoked certificate that is still in use until the agent is uninstalled.
- The agent and the watchdog each log at most 20 MB a day; the log says so when it is full.
- **Rebuild your Intune packages within 30 days after this update.** New enrollment tokens have another format. A deployment token made before
  the update stops working 30 days after it; Settings, Instance health and the token list say which day. Create a new deployment token, rebuild
  the package with it and revoke the old token. Endpoints that are already in Fleeto are not affected.
- An Enroll again command made before the update no longer works; choose Enroll again once more.
- Whether an endpoint is a server or a workstation is decided when its agent enrolls. When the agent later reports something else, the endpoint
  says so and a technician changes the class by hand.
- A certificate check of a folder with more than 2,000 certificate files, or more than 64 MB of them, reports an error; check a smaller folder.
- A storage scan of a drive with more than 2 million folders stops there and says it is incomplete.
- Where the policy asks for consent, remote control asks again when somebody else comes on the screen of the workstation, also after a sign-in
  on the sign-in screen. The technician sees and controls nothing until that person answers or the time is over; a refusal ends the session.
- The Proxmox and Synology web interfaces open only when the port belongs to the service itself. Otherwise the session ends and says which user
  id uses the port.
- An endpoint is matched against the security advisories at most once in 10 minutes, and keeps at most 10,000 ended vulnerability findings, the
  newest. The audit log says so once a day when older ones are removed.
- An endpoint can ask for at most 10 renewals and 10 watchdog certificates an hour. Normal use stays far below it.
- A digest during a flood shows the severest alerts first, spread over the endpoints, and counts every notification it stands for.
- When two endpoints of a client report the same Action1 agent, the one that has the patch state keeps it while it is online, and the other
  gets a warning. When it is offline, the other takes over, as after enrolling a machine again.
- On Linux every new version of a package starts the wait after release of a patch policy again, at most until twice the wait after the
  package was first seen missing. After the update the versions that wait now are counted from the first scan.
- Remote control does not show a screen of more than 134 million pixels in all; choose one monitor.
- Enrolling an endpoint again cancels its jobs that did not start yet. A planned restart that was cancelled that way stays marked with its reason.
- **Every instance gets a new key file, `web.key`, with this update. Copy it to the offline copies of `root.key` and `signer.key`.** It protects
  the authenticator keys and recovery codes of the users; existing ones keep working and move to it a day after the update.
- The update gives the database roles of an instance new passwords, once. The instance restarts one more time for it.
- **Turn on versioning with Object Lock on the bucket of the backups**, set the retention period as its default and add a lifecycle rule that
  deletes after it. The form and the documentation now ask for it.
- The installer link of the Action1 agent is always read from Action1 and can no longer be entered in Settings, Integrations. Links that were
  entered by hand are replaced by the one of Action1.
- Changing the backup settings needs an admin and a fresh authenticator code. During the first setup of an instance it does too.
- A new version of a script that a check or an enabled task uses, and a change of which endpoints a monitoring template with a script check or
  script task is for, needs View scripts and Run scripts. A task with a restart step needs Restart endpoints.
- An authenticator code works once in the whole of Fleeto, also when it was used to sign in. Wait for the next code when an action asks for one.
- A linked user who sets up an authenticator signs in with Microsoft again first.
- Entering another mail server, port or security mode asks for the password of the mail server again.
- The scripts of all script checks of one endpoint together are at most 768 KB. Checks above it report an error.
- **Everybody signs in once again after this update.**
- Sign out ends the whole session of the browser: every open tab and every copy of its cookie. Other browsers stay signed in.
- **Checks open no network paths any more.** A file or certificate check with a path such as `\\server\share` reports an error; choose a path
  on the endpoint itself, or watch the file on the machine that holds it. A service name cannot start with a dash or hold `*` or `?`.
- Saving, switching on or linking a task with a script needs View scripts and Run scripts, next to Edit tasks. So does everything else that
  makes script checks or tasks start on an endpoint: creating a client from a template that holds them, moving an endpoint and changing its class.
- Another Action1 account or organization, and leaving the second factor of linked users to Microsoft, needs an admin and a fresh code.
- Creating an API key needs every permission of the read-only role, because the key reads all of that.
- Without View alerts, clients, sites and endpoints show no number of open alerts. Recent activity on the dashboard shows entries about users,
  roles and settings only with the permission Audit log.
- A policy, patch policy, monitoring template or task that a client template uses is changed only by somebody who sees every client. The
  confirmation of a deletion names the client templates that use it.
- A client, site or endpoint that is the last exclusion of a group is deleted by an admin when a member would get administration permissions by it.
- A script cannot hold characters that a reader does not see. In versions from before the update they are shown by their code, and so is the
  one that colors an emoji.
- Run script runs the version the dialog shows, and following a client template applies what the preview showed; both ask again when it changed.
- One user has at most 1,000 jobs waiting for a signature and 5 endpoints syncing with Action1, and an endpoint at most 5 deployments through
  Action1 that still run.
- A deployment through Action1 that waited is checked again before it starts, and does not start more than a day after it was asked for.
- The dates of a task lie between 2000 and 2100.
- install.sh no longer moves a VPS from the layout of before 0.2.1, and the first installation names the version: see `deploy/README.md`.
- Web and the gateway of an instance publish no port on the VPS any more; the host proxy reaches them on a fixed address in the network of
  the instance. The first update changes this by itself.
- Every service has a memory limit and a limit on processes, adjustable in `instance.conf` and `caddy.conf` (`deploy/README.md`, Footprint).
- The public keys compiled into a release are files in `deploy/keys/` instead of variables on GitHub.
- The Windows install command is pasted into a PowerShell window opened as administrator and runs in that window. On Linux it needs
  `openssl` when the release has an install key.
- An agent from before 0.2.1 is no longer taken over: it is uninstalled and enrolled again.
- Pausing an agent release also holds back endpoints it was rolled out to again; they continue when the release is resumed.
- An agent update on Windows no longer stops the service when another program holds its files open; the endpoint shows which program it is.
- An endpoint whose installed agent version cannot be read reports that.
- **Install Fleeto Connect again**: this version needs Fleeto Connect 0.9.1, an older one is refused with the download. The first time it opens a
  session of an instance it shows the user, the endpoint and the signing key id of the instance, and remembers them.
- Every session of the Proxmox or Synology web interface has its own address, so you sign in to Proxmox VE or DSM in each session.
- The download page of Fleeto Connect says where to compare its SHA-256 outside the instance: the release page on GitHub.
- Ending the window while Fleeto Connect was starting the session is no longer lost, and a paused download no longer holds up the rest of the
  web interface.
- A patch round or a task that was missed while its policy or task was switched off no longer starts when it is switched on: it counts from then.
- After a restore, run `fleeto-tool after-restore` before the instance starts (deploy/README.md): jobs, tasks, installations and planned
  restarts the backup still had open do not start any more.
- A restore is rehearsed with `install.sh --fqdn <name> --rehearsal` on a scratch VPS: that copy cannot connect to anything outside the VPS.
- When the clock of the server is suddenly days ahead, Fleeto removes no old data and rejects no waiting endpoint for a day, and Instance
  health says so.
- An endpoint whose checks open more than 250 alerts in a day keeps a repeating alert open instead of opening it again and again. New
  problems are still reported at once.
- A blocklist that covers an unlikely share of the internet is refused, and the previous list stays in use.
- While "Microsoft handles the second factor" is off, Fleeto always asks its own code, whatever Microsoft says about the sign-in.
- A sign-in at Microsoft counts as two factors in the audit log only when Microsoft says so or names a password with another method.
- Vulnerabilities: an endpoint that could not be checked says so (no security data for its release yet, an unreadable package list, a running
  kernel Fleeto does not recognise), keeps the findings last known and is counted apart. It no longer looks clean.
- Settings, Vulnerabilities shows the date a source gives its data and when the end-of-life dates last changed.
- Security data for a release or kernel that is new on the instance is fetched within about an hour.
- An endpoint counts as up to date only while its patch state is current. When Action1 leaves something out, has not seen the endpoint for a
  week, or the integration is switched off, Fleeto shows "Unknown" or "not current" with the reason, so the compliance percentage can drop
  after the update.
- The API tells with `current` and `notCurrentReason` whether a patch state can be relied on, and `compliant` is false when it cannot.
- Settings, Integrations shows per organization when its patch state was last read and why that failed. After two days this is also an
  instance health problem.
- Fleeto removes an Action1 agent only when no other endpoint has the same one, and not when the endpoint is managed again meanwhile. A
  removal it does not carry out stays in the list with the reason.
- Removing the Action1 integration asks for a confirmation and first deletes the automations of Fleeto in Action1. When Action1 cannot be
  reached, an admin can remove it anyway; the automations then go on in Action1.
- Settings, Integrations and the Patches tab say when Action1 goes on with the last schedule: with the integration switched off, or while a
  change has not reached it.
- Automations and deployments in Action1 carry an id of Fleeto in their name; existing automations get it the next time they are written.
- A web site on a status page that does not send its intermediate certificate counts as down, and a webhook receiver like that fails. Browsers
  often hide this; let the site send its whole certificate chain.
- An endpoint patched by Fleeto no longer counts as up to date while its scans fail or stay away.
- Security data that suddenly has less than half or more than twice its size is refused, and accepted once the source keeps giving that size
  for 3 days.
- A policy that asks for consent also asks for it on a Linux desktop where root is signed in. The prompt never runs as root, so that session ends.
- After a restore, a task that was under way starts no further step, open changes in Action1 wait for an admin, and Fleeto writes its
  automations in Action1 once more.
- An endpoint that waited for its security data is matched as soon as the data is there.
- The confirmation of a removal of the Action1 integration names only problems since the removal started.
- A status page that a user takes offline, deletes or gives a new address also leaves the status host while the license is not valid. The
  pages that stay keep saying that the monitoring is interrupted. Needs status host 0.1.4.
- The counts of attacks that the security monitor works with are kept 30 days instead of 90. Security incidents, blocked addresses and the
  audit log are kept as before.

### Fixed

- Ending a Proxmox or Synology web interface session in Fleeto no longer reloads the other open pages of that user, which lost a form that was
  not saved yet.
- Fleeto Connect works with an instance in local development again: the relay refused it (HTTP 403).
- An agent that was off for more than 30 days after its certificate expired can get a new one again, up to a year, as was meant.
- A background task of the workers that gets stuck is stopped and tried again, and the workers restart when that does not help.
- A clock that ran ahead for a while no longer holds back backups, patch rounds or tasks afterwards, and no longer ends the license.
- A task whose steps change place during a run no longer runs a step twice, and no longer holds up the other tasks.
- An upload of a large backup to S3 that gets no answer at its start or end fails after the time limit instead of waiting for ever.
- A mail server that refuses the sender, or whose account is full, no longer makes Fleeto drop the emails: they are tried again, and the
  message names the sender address.
- A webhook whose name resolves to a private address for a while is tried again instead of dropped.
- A digest or approval message in Slack or Teams never loses lines without counting them, and shows the severest alerts first.
- The network of an endpoint that stays online for more than 30 days is no longer blocked automatically, and neither is the rest of its /24.
- One blocklist or advisory source that cannot be read no longer holds up the others, also after the clock of the server was wrong.
- An announced update that fails to reach the status host no longer stops the status pages for two hours.
- A sign-in with Microsoft right after Microsoft changed its signing keys no longer fails.
- One sign-in with unexpected data from Microsoft no longer holds up the sign-ins of others.
- Packages on hold on Ubuntu and Debian are part of the inventory and checked for vulnerabilities (needs the new agent).
- A package list the agent could not read no longer ends the findings of an endpoint.
- A finding counts as fixed only when the installed version has the fix; one the distribution withdrew is shown as withdrawn.
- The running kernel of Debian with a signed kernel image, and of AlmaLinux with a real-time or 64k kernel, is matched.
- End-of-life dates or releases that disappear at their source are kept, so an end-of-life alert no longer resolves because of it, and one
  unreadable answer no longer stops the checks and the report.
- Security data and end-of-life dates fetched while the clock of the server was ahead are fetched again at once.
- Alerts about the patch state now reach email, Slack, Teams and webhooks.
- An incomplete or broken answer of Action1 is no longer taken for an empty organization or a good patch state.
- The patch state of an organization that is no longer mapped to the client, or of a removed integration, is removed with its alert.
- A problem with one organization, endpoint or request no longer holds up the others.
- The missing updates of small clients are read also when another client has many endpoints that miss updates.
- A missing updates check only gets a result from updates that were just read.
- An endpoint patched by Fleeto is no longer shown as having the Action1 agent, and an agent removed through Fleeto is not installed again by itself.
- A deployment or automation is no longer made twice in Action1 when its answer is lost.
- An automation that Action1 refused to change is tried again after 30 minutes.
- An automation Action1 does not delete, a client, site or group it fails on, or an unusual name in one organization no longer holds up the
  other clients.
- Failing reads of the deployment history no longer use up the requests to Action1.
- Backups to an S3 bucket with a default Object Lock retention work: every upload carries its checksum.
- An agent whose new certificate got lost on the way after a long time offline gets the same one again instead of being refused.
- A change of a patch policy that Action1 refused is still tried again after an attempt to remove the automation failed.
- After an update of an instance that was interrupted, updating another instance on the same VPS keeps its address in the host proxy.
- Removals that wait while the Action1 integration is off no longer keep the workers busy.
- After a clock that ran ahead is put right, offline alerts, checks, signing, connections of agents, and the patch state and deployments of
  Action1 go on at once.
- No check results are removed while the clock of the server cannot be trusted.
- A size or age check of a folder with very many files no longer uses the memory of the endpoint.

### Security

Found by a security review of 0.9.0 and each reproduced with a test before it was fixed.

- An installation on Windows uses nothing that another account put in the data folder of Fleeto before it, and that account keeps no access
  to it.
- The recovery of an interrupted agent update changes only the program of the agent or the watchdog.
- A file from before the installation, or with a time in the future, no longer holds back the watchdog, agent updates or an uninstall.
- The agent and the watchdog report an uninstall as accepted only once it was started, so Settings, Agent uninstalls no longer shows
  "Removed" for an agent that could not start it.
- Text an endpoint sends (host names, folder paths, package versions, names of updates, the output of jobs) can no longer stop the work of
  the workers for other endpoints and clients: it is always cut to a form the database accepts, and a result that still cannot be stored is
  left out for that endpoint alone and written to the log. An installation or task run it belongs to ends and says so.
- One endpoint can no longer use up what all endpoints share: its connections, its downloads of agent updates and what is stored of it in a
  day have a limit of their own.
- A revoked or expired agent certificate counts as no certificate for the limits on connections, and revoking one also ends a download that
  is still running.
- One endpoint can no longer hold up the evaluation of the checks of other endpoints: many results of one endpoint are evaluated in turns
  with the others, and cleaning up old alerts happens in small steps that never stop the evaluation.
- A Windows version Fleeto cannot read shows as not recognised in the End of life list and no longer stops the list for other endpoints.
- A script that runs as the signed-in user on Windows gets only its own input and output from the agent and the watchdog, and nothing of
  other scripts, checks or terminals that run at the same moment.
- On AlmaLinux an installation with a filter or a wait after the release installs exactly the updates that were selected, as on Ubuntu and
  Debian. It could install the updates that were held back too.
- Certificate requests of agents that are too large are refused before they are stored, and old ones that wait for their turn no longer hold
  up the signing of other requests.
- The agent gateway can write only the audit entries of what it does itself, with the time of the database, and only for a technician who
  takes part in the remote session. An audit entry the security monitor cannot read no longer stops it.
- The name of the technician in a job or a remote session cannot change after it was requested.
- The agent gateway can change nothing of a request to run a check but its delivery.
- A message of the agent gateway can no longer stop an agent or the watchdog for good, and an agent whose certificate expires while it is
  connected renews it instead of stopping.
- The agent no longer sends its enrollment token: it signs its own request with it, so the agent gateway cannot use a token for anything else.
- The agent gateway can no longer change whether an endpoint counts as a server or a workstation.
- An agent accepts only jobs and configurations signed after it enrolled, and never restarts a Proxmox VE host for a scheduled round.
- Consent for remote control holds only for the person who gave it.
- Files pasted in a remote control session are readable only by the user they were pasted for, also when the screen moves to another user.
- A program of the user on an endpoint can no longer hold up a remote control session or the restart after updates.
- A script as the signed-in user on Windows always ends at its timeout.
- Every action in a remote session reaches the audit log, whatever the name of the file or process.
- The limits on what the workers may change in settings and endpoints cannot be avoided any more.
- Two deletions at the same moment can no longer take away the last exclusions of a group.
- A sign-in with Microsoft that was under way when "Microsoft handles the second factor" was switched off ends as well.
- Fleeto Connect refuses a link that names an instance with a port.
- One endpoint with a very long package list can no longer hold up the vulnerabilities of the others.
- The status host keeps room for the instances that already send to it when others send unsigned messages.
- Remote control refuses an image tile whose size it cannot read for certain.
- The list of exploited CVEs of the EUVD has a limit over all its pages.
- A folder copied in remote background on Linux is never readable by more users than the original.
- The name of a file, certificate or process on an endpoint can no longer keep the results of its checks from arriving. A result that cannot
  be sent shows as an error of that check.
- A certificate check reads only ordinary files, with a limit on their number, size and time, and never delays the stop of the agent.
- A storage scan uses a limited amount of memory, whatever the users of the endpoint put on its drives.
- An unreadable or very long message of the agent gateway no longer holds up the results of other jobs, and cannot fill the disk of an
  endpoint with refusals or log lines.
- What one endpoint or client sends can no longer hold up the patch state, folder growth checks, vulnerabilities, tasks, status pages,
  notifications or certificates of others, however much it is.
- A task that starts for an alert or when an endpoint becomes managed starts for all of them, also when there are many at one moment.
- A webhook receiver that answers slowly holds up only its own channel.
- The current status on the status pages is stored first, whatever happens to the calculation of the history.
- An endpoint can no longer take over the patch state of another endpoint of its client that is online.
- A round with a wait after release installs on Linux only the version of a package that waited, never a newer one.
- The names in a Slack notification are plain text everywhere in the message.
- Open pages reload once at a time, however many changes arrive.
- Paging through the endpoints in the public API works with a host name of any length.
- Remote control decodes an image of the screen only when its size is what the endpoint announced.
- A session that ended can no longer open a remote session, and the clipboard is shared only with the consent of the person on the screen.
- An Enroll again command stops working when the user who made it may no longer enroll endpoints.
- Script approval stays in force when several changes to policies happen at the same moment.
- Each part of the server can change only its own data: a revoked certificate stays revoked, what a user chose to install cannot change
  before it is signed, and an entry of the audit log in the name of a user is written only by the part the user works with.
- Fleeto remembers what it signed for tasks, rounds and planned restarts where only the signer can write, so one is never signed twice.
- One request that cannot be read, or many of one user, no longer hold up the signing of jobs and remote sessions.
- Script checks that a new configuration brings to an endpoint are recorded in the audit log.
- An earlier request for a certificate cannot bring back a key that was replaced or removed.
- An endpoint always gets its newest configuration, also after a restore of the database or a change that was missed.
- No database password appears in the statement statistics of the performance monitor.
- An open page reads with the permissions and groups the user has at that moment, not with those it had when the page opened.
- What a user sees and changes keeps to its groups in more places: the history of an endpoint that moved to another client, who has access,
  service suggestions, waiting endpoints, and shared tasks that ran at other clients.
- Moving an endpoint to another client leaves a maintenance period that ran out behind, and each client sees only its own part of the audit entry.
- One task, patch policy, deployment, Action1 name or alert text no longer holds up the work or the email of the other clients. The alerts of a
  digest the mail server refuses are sent one by one.
- A note that is nested too deeply is shown as plain text.
- A role is judged by the name the user gets it under, also when two names look the same.
- install.sh and the status host never go back to an older release because the list on GitHub names one, and refuse a release older than the
  host proxy.
- An update that was interrupted rolls back to the backup from before it. An instance that skipped releases is rolled back with its backup
  when its version cannot run on the new database.
- A host proxy that does not start after an update gives way to the one before it, and its routes follow an update or rollback at once.
- An FQDN that clashes with the agent address of another instance is refused.
- A release is signed only when it is exactly what the build of a tested commit on main made, and trusts exactly the expected keys. The
  signing key is used by openssl alone, also on a hardware token.
- A repository key file of Docker or PostgreSQL with more than one key is refused, and the build tools of a release are pinned.
- The install command and the Intune package check the agent before they start it: only the agent of a release signed by Fleeto runs. In a
  build without an install key, Add endpoints says that the first program is not checked. An existing Intune package gets the check when it
  is rebuilt.
- Install commands no longer put the enrollment token on a command line that other users of the endpoint can read.
- A missing watchdog is never installed from a release older than the agent.
- Uninstalling an agent only removes the key that belongs to it.
- Fleeto Connect takes the keys of the endpoint from the token fleeto-signer signs and refuses an instance whose signing key changed.
- Fleeto Connect asks before it opens a link of another user of the instance.
- After a session Fleeto Connect removes the sign-in from the browser. Its local address is stricter about which user, page and port it serves.
- Decrypting a backup leaves no incomplete file behind and writes one that only its owner can read.
- The unencrypted dump of a backup that was interrupted is removed when the workers start again.
- Names from endpoints always take one line in emails and chat messages.
- One caller can no longer use up the room of the security monitor, and Fleeto reports it when it could not count every signal.
- The advisory feed and the blocklists have stricter limits on size and structure.
- The workers can write only their own settings; how people sign in and who patches is written by web alone.
- The agent checks the updates of a patch round against the patch policy itself, and a new version of Windows by its title. Agents get this
  with their update.
- The second-factor secrets are sealed with the key of web on time, also when the stored start time is wrong.
- Vulnerability feeds that are incomplete, older than what is stored, in an unknown format or far too large are refused, per release, and the
  records before stay.
- A feed whose data no longer changes is an instance health problem.
- What one endpoint reports as its kernel no longer makes the workers fetch and match for every client again and again.
- The Action1 agent is installed only with an installer link an admin confirmed in Settings, Integrations. **After this update confirm the
  links of your clients once**; until then Fleeto installs no Action1 agent, and Instance health says so.
- A new client no longer takes over an Action1 organization that only has its name: an admin maps it or lets Fleeto create a new one.
- An installer link read while a client is mapped to another organization is not stored for the new one.
- The live connection of the web interface opens only from the web address of the instance itself and only for a signed-in user. A page whose session ended
  while it was disconnected goes to the sign-in page.
- Every sign-in that leads to the two-factor setup gets an authenticator key of its own, and a new password set by an admin removes a key
  that was not enrolled yet.
- A sign-in that waits for its second factor ends when the account changes in between, and always after five minutes.
- Web accepts at most 64 KB per request; the live connection of a page keeps its own limit per message.
- One address on a status page that cannot be measured no longer stops the measurements of the others.
- The status host limits how many messages it holds at the same time and for how long, before their signature is verified.
- The status host no longer writes the requested address of a page to its log, and the logs of its containers have a maximum size.
- One slow or abandoned sign-in with Microsoft no longer delays or fails the sign-in of somebody else.
- A new password, a reset of two-factor authentication, deleting a user and linking or unlinking it also end a link to a Proxmox or Synology
  web interface that was not opened yet.
- A sign-in with Microsoft that finishes without an authenticator code protects the network of the user against automatic blocks, as every
  other sign-in does.
- Only managed endpoints keep their network free of automatic blocks. An agent-only endpoint did so too.
- Sign-in attempts that arrive together are handled one at a time for every address, also one without an account.
- An incident of a component that is no longer on a status page leaves the page too, and ends.
- Every status host an instance left takes its pages off, not only the last one, also after the status key was renewed.
- A message to a status host names that status host, and another one refuses it. Needs status host 0.1.4.
- The status host accepts only the name of a time zone as the time zone of a page.
- Text from an endpoint can no longer appear as a link in a Teams notification.
- The menu is not built for a visitor who is not signed in.
- A page on another web site can no longer get the address of its visitor blocked with a WebSocket, with connections to the agent gateway or
  with a wrong setup link, nor use up the sign-in attempts of that address.
- When many IPv6 networks of one /48 attack, Fleeto blocks the whole /48, so one attacker cannot use up all automatic blocks. A /48 with an
  allowed address, a recent sign-in or a managed endpoint is never blocked as a whole.
- The security monitor keeps up when attacks come from very many addresses. It announces at most 10 security incidents of one kind an hour one
  by one; one incident, "Many addresses at once", stands for the others.
- Fleeto limits how many changes it takes from the measurements of a status host, so one that is not honest cannot fill the database.
- Instances that share a status host each have their own share of its memory and storage, and stored data of one that cannot be used no
  longer keeps the pages of the others away. Needs status host 0.1.4, whose container may now use 1 GB of memory instead of 512 MB.
- Addresses of one instance that do not answer no longer delay the measurements of the other instances on the same status host.
- The access log of the status host has a maximum size per day, and old files are removed also when the disk is full.
- The number of password checks that run at the same time is limited, whatever the number of addresses they come from, so sign-in attempts
  cannot take all memory and processors of the server.
- Many failed sign-ins in a short time are counted together in one entry of the audit log, with a limit per account of its own.
- A sign-in with Microsoft whose answer does not match counts as a failed sign-in for the security monitor.
- The counts of the security monitor have a maximum number.
- One enrollment token enrolls at most 120 endpoints a minute, and a deployment token with too many waiting endpoints is refused before
  anything is stored. Enrollments that wait no longer delay other signed requests.
- Limits per address on enrollment and remote sessions count an IPv6 address with its /64, and the number of remote session connections that
  have not shown their token yet is limited.
- The host proxy and the status host no longer offer HTTP/3.
- Connections have limits everywhere: the number and duration of connections to the agent port without a certificate, and at the host proxy
  and the status host how long a visitor may take to send a request or read an answer. Agents with a certificate, the UI and remote sessions
  are not affected.
- The host proxy keeps accepting connections after a moment without free resources, may hold more of them, and its health check covers
  port 443.
- The host proxy and the status host run Caddy 2.11.9 (was 2.11.4), and the host proxy version 0.1.3 of its layer4 module.

## [0.9.0] — 2026-12-22

Patch management by the Fleeto agent itself, next to Action1: scanning and installing updates on Windows, Windows Server, Ubuntu, Debian,
AlmaLinux and Proxmox VE, by hand and in rounds of a patch policy, with feature updates of Windows, a restart the user can postpone and one
choice of patch management for the whole instance. Public status pages with a status host of their own. Next to them: deployment tokens for
Intune and Autopilot with endpoint approval, moving an endpoint to another client, recovering an agent, restarting an endpoint now or later,
and the fixes of two security audits. The pre-releases `0.9.0-alpha.1` to `alpha.34` ran on the first test VPS.

### Added

- Public status pages: a page without sign-in where a client follows its servers, web sites and internet line, with the uptime of 90 days,
  incidents and planned maintenance, in Dutch, French or English. A user names the components and chooses the managed endpoints, checks, web
  sites, ports and addresses behind them; host names and alert texts never reach the page. Time in which Fleeto itself could not measure
  never counts as downtime. New permissions: View and Manage status pages, Correct status history, and Status host.
- The status host, a separate small server that shows the pages, so they stay readable while the instance is down. It measures web sites and
  lines from a second place, and only when both agree does one count as down. Installed, updated and linked with one line from Settings,
  Status host, where an admin also sets the name, logo and color of the pages. Instance health says when it is not reached or outdated.
- The layout of a status page: sections with a title and 1 to 4 columns, tiles in three sizes, and bundles that show components that belong
  together, such as the nodes of a cluster, in one tile with a status of their own each. Arranged with drag and drop and a live preview for
  computer and phone; visitors see it after Save. What does not work is listed on top. Existing pages stay one list until they are arranged.
  It needs status host 0.1.3; an older one keeps showing one list.
- Several endpoints can be put on a status page at once, with a pattern for their public names.
- The status host can be installed behind a proxy, web server or WAF of your own that holds the certificates. The installation asks for it,
  and `status-host update --proxy` changes it later. A status host that lost its own internet line no longer reports web sites and lines
  as down.
- `install.sh` asks whether to announce an update on the status pages, and announces its end by itself, also after a rollback.
- A check "Virtual machine" for Hyper-V and Proxmox VE hosts: whether a virtual machine, or on Proxmox VE a container, runs. It needs an agent
  of this version.
- "Restart now" and "Restart later" in the right-click menu of a managed endpoint. Restart now asks for a confirmation that names the
  signed-in user and a running installation of updates, and then restarts the endpoint at once; an agent older than 0.9.0-alpha.28 still
  gives its one minute of notice. Restart later plans a restart at a date and time, at most 90 days ahead and one per endpoint. An orange
  mark behind the host name, in the endpoint list and on the endpoint, shows when and by whom, and a click on it cancels the restart. It
  starts within 30 minutes after its time or not at all, so an endpoint that was offline never restarts in the middle of the next day; it
  waits for a running installation of updates. The mark stays, with the reason, when the restart did not happen. With the existing
  permission "Restart endpoints" (admins and technicians by default), which fleeto-signer checks again when a planned restart starts.
- Edit for this endpoint, on a check that comes from a monitoring template, asks for a reason: a ticket number and an explanation,
  with an example in grey in the field. Save stays off until it is filled in, also for Revert all to template. The reason is kept with
  the adjustment, shown on the Checks tab when the pointer rests on "adjusted for this endpoint", shown under the field the next time
  the dialog opens, and written into the audit log.
- Disable on this endpoint, on a check that comes from a monitoring template, asks for a reason in the same way: a ticket number and an
  explanation. It is shown when the pointer rests on "Disabled on this endpoint" and written into the audit log. Enabling the check again
  needs no reason. The comment field of acknowledging, holding and resolving an alert now also shows a ticket number in its example.
- The agent and the watchdog keep a fatal error with its stack trace in `fleeto-agent-crash.txt` or `fleeto-watchdog-crash.txt` in
  their log folder, and the next start writes it into the log. Until now a crash of the Windows service left no trace of its cause.
- A check says how many OK results in a row it needs before its alert resolves ("OK results before the alert resolves", 1 to 100), so a
  value that hovers around a threshold keeps one alert open instead of opening a new one, with a new notification, each time it crosses.
  New checks of CPU usage, memory usage and disk space get 3, every other type 1, so a script that runs once a day does not keep its
  alert open for days. Existing CPU, memory and disk space checks are set to 3 by the update; every other check keeps resolving at the
  first OK result. Reset and run still resolves the alert at once.
- Slack and Teams messages about an open alert have a second link, Acknowledge, that opens the alert in Fleeto with the acknowledge
  dialog; following the link changes nothing by itself. When somebody acknowledges an alert, the Slack and Teams channels that received
  it get "Acknowledged by" with the name, without the comment, so technicians who share a chat see who picked it up. When somebody else was
  first, the alerts page says who. Not while the alert is on hold, not by email and not to a generic webhook.
- The Patches tab follows a patch scan of the Fleeto agent, also a scheduled one: a moving bar with the time since the start and how long
  the last scan took, and a note when it takes unusually long or the endpoint goes offline. Windows Update gives no percentage for a
  search. A scan interrupted by a shutdown is repeated once by itself, within 15 minutes after the agent started again, and an
  installation of updates stops a running scan instead of waiting for it.
- A round of a patch policy that a restart or shutdown of the endpoint interrupts says so, instead of counting every update as failed, and is
  tried once more by itself after the next patch scan, within the retry window of the policy. The history shows both attempts. A deployment
  by hand names the cause and is not started again by itself. Needs the agent of this version.
- The check "End of life" for monitoring templates: the days until the operating system of an endpoint no longer gets security updates,
  with a warning (90 days by default) and a critical threshold (30 days), evaluated by Fleeto every 4 hours from the dates of the End of
  life tab; a paid extension counts. In the public API as `end_of_life`. The Patches tab warns about it too.
- A feature update, a new version of Windows, is shown apart on the Patches tab of an endpoint patched by Fleeto and can be installed by
  hand on a workstation, on its own and after a confirmation. On a server Fleeto never installs one.
- A patch policy for patching by Fleeto can install feature updates of Windows on workstations: off by default, up to the version you
  enter (such as 26H2) and a number of days after its release. A round installs it on its own after the other updates, never moves an
  endpoint from Windows 10 to 11, and stops after 3 attempts within 90 days. The Patches tab says what the rounds do with it, and when.
- Move an endpoint to another client without enrolling it again: "Move to another client" in the right-click menu of an endpoint. The
  agent reconnects by itself under the new client. The license tier, description, inventory, checks of its own, check history,
  storage scans, missing updates and vulnerabilities go along; alerts, jobs, task runs, installations, remote session history, past
  maintenance and links to policies, templates, tasks and scripts of the old client alone are deleted, and notes too unless the user
  chooses to move them. The dialog says so before anything happens, and the audit log keeps everything, with the move under both
  clients. It needs the new permission "Move endpoints to another client" (admins and technicians by default, off in custom roles) and
  access to both clients as a whole, and is refused while a job, an installation, a task or a remote session runs on the endpoint.
  Where Action1 follows the clients, the Action1 agent moves to the organization of the new client.
- Patch management by Fleeto itself (0.9.0 step 0): a patch policy now says who installs its updates, Action1 or Fleeto. Every
  existing patch policy stays with Action1, and nothing can choose Fleeto yet: the choice appears in the patch policy dialog once the
  Fleeto agent can scan and install. One rule decides which engine an endpoint has, so one endpoint is never patched by both: none on
  an agent-only endpoint, Action1 wherever its agent runs or Action1 reports the endpoint, otherwise Fleeto on Windows, Windows Server,
  Ubuntu, Debian, AlmaLinux and Proxmox VE. The design and the decisions are in `PATCHING.md`.

- Missing updates on Linux, read by the Fleeto agent itself (0.9.0 step 1). On a managed Ubuntu, Debian, AlmaLinux or Proxmox VE
  endpoint without an Action1 agent, the agent reads which updates are missing every 6 hours, with apt or dnf of the endpoint and at
  the lowest priority; it installs and configures nothing. The Patches tab shows them per package: the installed and the new version,
  where it comes from, security or regular, the CVEs it fixes and their severity from the vulnerabilities Fleeto already knows of the
  endpoint, the advisory, and packages that are held back or that the upgrade would remove. "Scan now" asks the agent to scan at
  once, once per 15 minutes. A scan that could not read everything says why (a held package lock, a repository that answered with an
  error such as the Proxmox enterprise repository without a subscription, an interrupted dpkg) instead of showing an empty list, and an
  endpoint whose scans never read the updates is not counted as up to date. These endpoints now count in patch compliance on the
  dashboard and in the endpoint list, and the "Missing updates" check works on Linux; an update without an advisory date counts from
  the day Fleeto first saw it missing. An endpoint whose scans are older than 7 days while it is online opens a patch state alert.
  Installing follows in a later step.
- Missing updates on Windows, read by the Fleeto agent itself (0.9.0 step 2). On a managed Windows endpoint without an Action1 agent
  (Windows 10 and 11, Windows Server 2016 or newer, Server Core included) the agent asks the Windows Update Agent which updates are
  missing, every 6 hours and on "Scan now". It searches where the endpoint already looks: the WSUS server of a group policy, Microsoft
  Update when it is registered (Office, SQL Server, .NET), otherwise Windows Update; a scan downloads, installs and registers nothing.
  The Patches tab shows per update the title and KB, the release date, the update type, the CVEs, the MSRC severity, the size and
  whether it is downloaded already, with where the scan searched. A search that fails says why (Windows Update not reachable, the
  service disabled, a WSUS server that refuses) with the code. Drivers and feature updates are not searched. A client that uses Action1
  still offers "Install Action1 agent" on such an endpoint; once the agent runs there, Action1 patches it instead.
- Installing updates by the Fleeto agent itself (0.9.0 step 3). "Deploy all missing updates", "Deploy chosen updates" and "Deploy updates"
  on a selection of endpoints now also work on endpoints Action1 does not patch: every endpoint gets a signed job that the Fleeto agent
  carries out with the Windows Update Agent, apt or dnf of the endpoint. fleeto-signer composes what the job installs from the
  deployment itself (identifiers and switches, never a command) and checks again that Fleeto patches the endpoint, that the agent is
  new enough and which of the chosen updates are still missing. On Linux the deployment can install security updates only. With the
  restart switched on, a signed-in user gets the message and 30 minutes before the endpoint restarts; without it the job says that a
  restart is required. The package manager is never killed: an installation that takes longer than 4 hours times out while apt, dnf
  or Windows Update finishes, and the next scan shows what was installed. The history of the deployment shows per update whether it
  was installed, failed, already installed or held, and the job output what the package manager did. A selection with endpoints of
  both engines becomes a deployment in Action1 for its endpoints and one by Fleeto for the others.
- The agent reports the time zone of the endpoint with its inventory; rounds of a patch policy in endpoint time use it.
- Patch policies for patching by Fleeto (0.9.0 step 4). The patch policy dialog asks first who installs the updates, "Patched by Fleeto"
  or "Patched by Action1", and offers only the options of that engine. A patch policy for Fleeto installs in rounds on its schedule,
  in UTC or in each endpoint's own time (with daylight saving): the workers write one round per client and occurrence with an
  installation per endpoint, spread over a random delay (30 minutes by default) and valid for the retry window of the policy, so an
  endpoint that is off at the start gets its round when it connects within that window. fleeto-signer checks every installation of a
  round again (the policy is enabled, patches by Fleeto and is still the endpoint's patch policy, the moment is an occurrence of its
  schedule) and composes it from the policy. Its options: update types, severities and names to leave out (with `*`), security updates
  only on Linux, drivers and Microsoft Update on Windows, the wait after release, the restart with its message and notice, the time an
  installation may take (4 hours by default; the package manager is never stopped), turning automatic Windows Update off and turning
  unattended-upgrades or dnf-automatic off. A round never restarts a Proxmox VE host, so a cluster keeps its quorum; its tab says a
  restart is required. An endpoint whose last scan found nothing the policy installs, whose agent is too old or whose earlier
  installation has not ended is answered at once with the reason. The Patches tab shows the patch policy, the next round in the
  endpoint's time and the last round; the list of patch policies shows who patches and, for Fleeto, the next and the last round. The
  "Scheduled patching" check counts the rounds by Fleeto as it counts those of Action1.
- Drivers, security updates only and the wait after release (0.9.0 step 5): with drivers on, the scans of a Windows endpoint also search
  drivers; a wait after release counts from the release date of a Windows update, the published date of a Linux advisory or, without
  either, the day Fleeto first saw the update missing, and an installation by a round installs only the updates the signer lists as old
  enough. The patches column of the endpoint list names in its tooltip whether Action1 or a scan of the Fleeto agent reported the state.
- The Fleeto agent registers Microsoft Update on a Windows endpoint only while a patch policy for Fleeto asks for it and no WSUS serves
  the endpoint, and removes only its own registration again. It turns unattended-upgrades (with a file of its own in
  `/etc/apt/apt.conf.d`) or the dnf-automatic timers off the same way, never touching what somebody else configured, and reports
  where they stand.

- A step of a task can be run again on one endpoint, from its Tasks tab (decided 2026-11-05): any step of the last run there, one
  that failed, one that did not run because an earlier step stopped the run, or one that succeeded (decided 2026-12-04), runs on its
  own in the same run, as the user who asked, without the steps after it. The run is judged on the newest attempt of every step, so it
  succeeds once every step passed, and the alert of the task resolves; a step that fails when run again turns the run into a failure
  and opens the alert again.
  The Tasks tab also starts a new run of a task on that endpoint only (Run now), and shows every attempt of a step with its output.

- The whole output of a script check (0.9.0). Clicking the status of a script check on the Checks tab shows the output of its
  latest run, stdout and errors apart, with the exit code and when it ran. In the history of a script check a block of the status
  timeline lists its runs, each with its status, exit code, first line and output size, and a run opens its output. Every script
  check has a new setting Output limit (KB), 8 by default and at most 256: a run whose script wrote more says how much it wrote, that
  only the first part is kept and where to raise the limit. The agent sends output that did not change since the last run only once a
  day, so a script that prints the same every run costs almost nothing. Runs of an agent before 0.9.0 still show only their first
  line. Script output can hold personal data: it is shown only to users who see the checks of the endpoint, never put in an alert or
  log, and every time it is shown is in the audit log, without the output.

- The results of tasks in the public API (0.9.0): `GET /api/v1/task-results` lists one item per endpoint per run of a task, newest
  first, with why it started, where it stands or how it ended, and per step its job, state, exit code and attempt. It filters on
  client, site, endpoint, task, run, status and a period, pages with a cursor and follows the client scope of the API key like every
  other list; the output of a step is read through its job. `API.md` documents it with a quick start for integrators.
- One choice of patch management for the whole instance (0.9.0): Settings, Instance says whether the instance patches with Fleeto
  itself or with Action1, and an admin changes it there with a code of the Fleeto authenticator. An instance with an Action1
  integration keeps Action1, every other instance (a new one included) patches with Fleeto. Choosing Fleeto first lists what it
  changes and every endpoint it reaches: every patch policy for Action1 becomes one for Fleeto (what only Action1 has goes: update
  sources, vendors, approval in the Action1 console, installing the Action1 agent, the update type Feature Updates; a policy that
  would install more than before is switched off), its Action1 automations are removed, Action1 stops following clients and sites,
  and the Action1 agent is removed from every managed endpoint, through Action1 where it reports the endpoint and otherwise by a
  signed job on Windows; agent-only endpoints only when asked. A Linux endpoint Action1 does not report is listed to be done by hand.
  The removals go through the workers within the Action1 request budget and are retried by themselves while Action1 is unreachable;
  Settings, Instance shows per endpoint where its removal stands and removes the ones that appeared later or failed. While the
  instance patches with Fleeto, nothing installs or offers the Action1 agent (the patch policy dialog, the Patches tab, the workers
  and fleeto-signer all refuse), the patch policy dialog no longer asks who installs the updates, and the Action1 agent check is not
  offered and gets no result. An endpoint keeps being patched by Action1 until its agent is gone, then Fleeto takes over. Choosing
  Action1 again converts nothing back and installs nothing by itself.

- A default client template (0.9.0): in Settings, Client templates the star of a template makes it the default for new clients, which
  the New client dialog then chooses first; another template or none can still be chosen. At most one template is the default, and
  making another one the default takes it from the first. The default changes no existing client. Who may edit client templates may
  change it, and every change is in the audit log.

- A client that follows no client template can follow one afterwards (0.9.0): "Follow client template" in the menu of the client, or
  in Settings, Client templates under the clients that follow none. It works as if the client had been created from the template: a
  site with the name of a template site follows that site, a missing site is created, and the other sites stay as they are. A link of
  the client's own (policy, patch policy or monitoring template) that is the same as the template's follows the template from then on;
  one that differs stays and wins, unless "Replace them with those of the template" is ticked. The dialog shows all of this before
  anything changes. It needs Edit clients, Edit links and View client templates, Create sites when the template adds one, View
  scripts and Run scripts when it links a monitoring template with a script check, and Approve scripts when endpoints would leave a
  policy that requires approval of scripts, as linking by hand does; it is audited as `client.followed_template`.
- Settings, Client templates shows which clients follow a template: the number of clients of a template opens the list, and a line
  below the templates counts and lists the clients that follow none. The header of a client says when it follows no client template.
- Postponing the restart after updates by Fleeto (0.9.0, `PATCHING.md` §17). The restart notice is now a window of Fleeto, in the style of
  the consent prompt of remote control, on every signed-in session: a countdown bar, "Postpone for" with 1, 5, 15 or 30 minutes or 1 hour,
  Postpone and Restart now. Without an answer the endpoint restarts when the bar ends, after a final minute that cannot be postponed;
  Restart now restarts at once, as from the Start menu, so an application with unsaved work can still ask the user. A
  patch policy for patching by Fleeto sets how long the countdown runs ("Restart without an answer after") and how long the user can
  postpone in total, at most a day together, and the title and button labels of the notice; a new policy starts with 15 minutes and 2
  hours, an existing one keeps today's notice without postponing. A deployment by hand follows the patch policy of the endpoint, or 15
  minutes and 2 hours without one, and has a switch "Let the user postpone the restart" for a fix that cannot wait. On a server Restart now
  is offered only while one user is signed in. The Patches tab shows "Waiting for an answer" or "Restart postponed" with the time the
  endpoint restarts, and the history of the deployment lists every postpone and how the restart came, never who clicked. The agent keeps
  the time itself: a start of the agent keeps every postpone, the wait holds no job slot, and no other installation starts meanwhile. Where
  no window can be shown (nobody signed in, no X11) the notice of the operating system follows the countdown, without postponing.
- Recover agent: "Recover agent" in the right-click menu of a managed endpoint restarts the Fleeto agent or the Fleeto watchdog, and the
  other service does it: the watchdog restarts the agent, the agent the watchdog. It stops the service, ends its process when it does not
  stop within 30 seconds (a hung service, which the automatic supervision leaves alone because it still runs), starts it and waits up to 2
  minutes until it connected again. The steps and the outcome are the output of a job on the Jobs tab. A choice whose other service is
  offline or older than 0.9.0-alpha.14 is shown with the reason and cannot be chosen; a service that an update is replacing, or that an
  administrator disabled, is left alone. New permission "Recover agents" (admins and technicians by default); at most 3 recoveries per
  endpoint a minute. In the public API as the job types `recover_agent` and `recover_watchdog`.
- Roll out an agent update again: a user with "Agent updates" offers the current release again to one endpoint, from a button next to an
  update that failed or was rolled back on the Summary tab, or to a selection from the right-click menu, managed or agent-only. The agent and
  the watchdog forget the earlier attempt of that version and install it at once, also where the update ring would wait. The binary is still
  installed only from a release manifest signed with the Steaan release key, and never an older version. Refused for a paused release;
  audited per endpoint.
- Deployment tokens, for rolling the agent out with Intune and Autopilot: "New enrollment token" on a site offers the kind "Deployment
  (Intune, Autopilot)", a token without a limit on uses that never expires, or after one year, so the Intune package is built once per
  site. The dialog shows the token once with `install.ps1` and the settings of the Win32 app; the token goes in `token.txt` next to the
  script and is read with the new `fleeto-agent install --token-file`, so it never appears on a command line, which Intune writes to its
  log on the device. Every endpoint that enrolls with a deployment token waits for approval: it reports its inventory and stays
  agent-only, and nothing can switch it to managed, run a job or open a session on it. At most 25 (1 to 500, set per token) wait at
  once per token, so a leaked token can only fill the list that far. The page Waiting for approval lists them with serial number, model,
  signed-in user, public address and token; a user with the new permission "Approve endpoints" (admins and technicians by default) and
  the whole site approves them, optionally moving them to another site of the client and switching them to managed in the same step,
  or rejects them, which deletes them with their certificates. Revoking a deployment token rejects what waits from it. Nobody approves
  within 14 days: the endpoint is rejected. The endpoint list, the Summary tab and a new dashboard tile (on the default dashboard while
  something waits) show it, and a notification channel can choose to hear about new ones. Fleeto never approves by itself.
- Copy script: a script can be copied for every client or for another client, from its page in Settings, Scripts. Who a script is
  available for never changes, so this is how a script written for one client becomes available to all of them. The copy gets the
  name, description, language, exit codes and current version of the original as its version 1, written by the user who copied it
  and not approved; the original keeps its tasks and checks.

### Changed

- With nobody signed in, an endpoint that updates of the Fleeto agent have to restart does so after one minute, instead of after the time a
  user would get to answer or the warning of a server. It holds for rounds and deployments by hand. A disconnected remote desktop
  session counts as signed in, because work can still be open in it. Needs agent 0.9.0-alpha.29.
- A server patched by Fleeto is never postponed. With "Warn signed-in users before the restart" on in the patch policy, and on a deployment
  by hand, the signed-in users see a warning of Fleeto 15 minutes before the restart (5 to 240 minutes, set per patch policy) with only an OK
  button, which hides it so they can go on working; it comes back 15, 10 and 5 minutes before the restart, and the operating system shows
  its own message in the final minute. With the switch off the server restarts after that final minute alone, whether somebody is signed
  in or not. The Patches tab says "Restart announced" with the time instead of "Waiting for an answer". Workstations keep their restart
  notice with postponing. Needs the agent of this version; an older agent shows its notice without postponing.
- An installation of every missing update on Windows by the Fleeto agent, by a round or by hand, searches again after it installed
  something and after its restart, at most 3 times in all, because some updates only apply once others are installed. The later searches
  follow the filters of the patch policy, and an update is tried once per installation.
- Feature updates of Windows no longer count as missing updates, also not for the "Missing updates" check, so a fully patched endpoint
  shows as up to date.
- Scans for missing updates that keep failing open the patch state alert after 2 days instead of 7, with the cause.
- An endpoint that Fleeto patches and whose first scan never arrives opens the patch state alert too, 2 days after Fleeto started to
  patch it and once it has been online for 2 hours. Until now it stayed on "Not scanned yet" without an alert.
- Only a patch policy patched by Action1 becomes an Action1 automation.
- The Patches tab of an endpoint without patch management says why: agent-only, DSM updates itself, or an operating system Fleeto
  does not patch.
- The public API: `GET /api/v1/endpoints/{endpointId}/patches` also answers for an endpoint the Fleeto agent scans, with `engine`,
  `scanTool`, `scanProblem`, `scanSource` and `scanSourceServer`, and every missing update with `advisory`, `origin`, `held`, `removal`,
  `firstSeenAt`, `sizeBytes`, `downloaded` and `isFeatureUpdate`.
- Supported products: Ubuntu, Debian, AlmaLinux and Proxmox VE show their missing updates by Fleeto, and Windows and Windows Server
  by Fleeto as well as through Action1.
- A patch policy for patching by Fleeto on an endpoint Action1 patches says on the Patches tab that it installs nothing there.
- The public API: a deployment has `engine` and `securityOnly`, and each of its endpoints `jobId` and `restart`, which is `postponed`
  while the user at the endpoint has postponed the restart.
- A deployment by hand by Fleeto with the restart on counts down 15 minutes before it restarts, or the time of the endpoint's patch policy,
  instead of 30 minutes; Fleeto follows a deployment and a round that may restart a day longer, so a postponed restart is not abandoned.
- On Linux the agent runs apt and dnf of an installation in a systemd scope of their own, so stopping or updating the agent never stops
  the package manager in the middle of a transaction; its output goes through a file, so it does not depend on the agent either.
- Automatic Windows Update off now also works on endpoints Fleeto patches itself, where no Action1 agent is needed.
- The Deployments table on the Patches tab shows only how a deployment went on that endpoint. A round of a patch policy covers every
  endpoint of the client and stays open until the last one ends, which made an endpoint that had finished look as if it still ran.
- An installation by Fleeto that failed on an endpoint but installed some of its updates shows as "Partly installed", a warning instead of
  an error, and an endpoint whose installation failed says how many of its updates could not be installed.
- The file explorer of remote background no longer merges a copied folder into a folder of the same name in the destination; it
  says that the folder exists, so the technician renames or deletes it first.
- The Tasks tab of an endpoint has a column Alert, in the list of tasks and in the history: the alert of the task while it is open, and
  for a failed run whose alert was resolved "Alert resolved" with when, who and their comment, so the next technician sees at a
  glance that the failure was handled. Before, the alert disappeared from the tab once resolved and only "Failed" remained.
- The Tasks tab follows new rules for states in tables (`MD-Files/branding-fleeto.md` §10): one chip per row with one width, the exit
  code and an Output link on the same line, the steps of a run in an aligned grid with a dot per state, cells that start at the top and
  "—" for an empty value.
- The gateway no longer writes the last seen of every endpoint every 10 seconds (a quarter of the database time of the instance in the
  performance export of the first VPS, 2026-12-04). It writes an endpoint only when it connects or disconnects, with the exact time
  of its last message, and once every 10 seconds a heartbeat of its own that vouches for every connection it holds. The workers watch
  that heartbeat instead of every endpoint: when it stops for 45 seconds, every agent and watchdog is shown offline with the last
  moment the gateway vouched for it as last seen. A disconnect that could not be written is tried again, and once a minute the gateway
  makes the online state in the database agree with its connections. The endpoint list, the detail, the dashboard and the public API
  show the heartbeat of the gateway as last seen of an online endpoint.
- A gateway that stopped or restarted, or a mass disconnect (at least 50 endpoints of at least 3 clients, 30% of what was connected,
  within a minute: the host proxy or the network of the VPS), is one problem in instance health with its cause, how many agents are
  back and when the alerts open, instead of an offline alert for every endpoint. The Offline, Agent service stopped and Watchdog
  stopped alerts of the endpoints it disconnected wait while it lasts and 5 minutes after it, then open with their real offline time
  for the endpoints that did not come back. An endpoint that drops on its own gets its alert as before.

### Fixed

- The watchdog of an endpoint was sometimes away for about 10 minutes without a cause on the endpoint, and opened an alert. The agent gave
  it a new certificate, which revokes the one before, and the watchdog could take that revocation for one of the new certificate and wait
  for yet another. A revocation now counts only for the certificate it is about. The agent also replaced the certificate when it could not
  read the identity of the watchdog for a moment; it now does so only after three checks in a row, 10 minutes apart, and writes the reason
  into its log. Needs agent 0.9.0-alpha.31.
- A Windows endpoint keeps the result of an installation of updates when the agent used to end right after it ("The agent stopped while it
  installed", result unknown). The Windows Update Agent now installs in a process of its own: when that process ends unexpectedly the agent
  keeps running, and writes what the process said last into its log. Needs agent 0.9.0-alpha.29.
- When Windows cancels an update because the endpoint waits for a restart, as SQL Server updates do, the Patches tab says "Restart the
  endpoint first" instead of only a code. Needs agent 0.9.0-alpha.29.
- An installation of updates on Windows says why an update failed. After the download the agent checks that Windows really has the files; an
  update without them is left out, so Windows still installs the others instead of not starting them. The output and the Patches tab name
  the cause and the next step for the common codes (files in use by a virus scanner, a full disk, a damaged component store, files that
  are missing after a download that "succeeded"); a code Fleeto does not know is shown as it is. Needs agent 0.9.0-alpha.28.
- The dashboard tiles "Agents out of date list" and "Endpoints offline" stopped without a word at the number of rows that fit the height of
  the tile (5 at the default height), so the list showed fewer endpoints than the counter. They now scroll through all of them, up to 50,
  and say so when they stop there.
- A deployment of every missing update by hand left out the drivers on Windows, also when the endpoint's patch policy includes
  drivers and the Patches tab listed them as missing; only a round of the policy tried them. A deployment by hand now includes them
  whenever the endpoint's Fleeto patch policy does, so it installs what the Patches tab lists.
- An error while the agent read its inventory ended the agent instead of being logged: the protection against it was written so that
  it never took effect. The agent now logs it and goes on.
- "Scan now" stayed on "Scanning", with the button off for up to a day, when the agent did not scan: because it had scanned less than 15
  minutes before, updates were being installed, or the endpoint was shut down. The agent now always answers, and the Patches tab says
  what happens and why.
- A search of Windows Update that hung blocked every later scan and installation until the agent restarted. It now runs in a process
  of its own that the agent ends after 2 hours. After two scans in a row that had to be stopped, the tab says that Windows Update does not
  answer and the agent tries once a day.
- A patch scan that needs more than 15 minutes, for example on a slow connection, never succeeded. A scan may now take 2 hours.
- The search process of a patch scan on Windows now writes its report before it closes its session of the Windows Update Agent, so a
  close that hangs can no longer cost a scan, and the agent log names every step of the search, also the last one of a search it had
  to end. Before, a scan that ran to its limit of 2 hours left no trace of where it stopped.
- The Patches tab of an endpoint patched by Fleeto showed the version of the Fleeto agent that sent the last scan, so after an update
  it looked outdated until the next scan. It shows the version that runs now.
- A Windows endpoint whose Action1 agent was removed could stay without patch scans by Fleeto (found on the test VPS with
  0.9.0-alpha.19): the Patches tab kept saying "Not scanned yet" and its rounds were refused. The workers had the configuration of an
  endpoint that Fleeto started to patch signed again only on Linux; they now do it on Windows too, and also when an Action1 agent came
  and went before the first scan.
- The Patches tab named Action1 in its line about automatic Windows Update on an endpoint that Fleeto patches itself. It now says what
  Fleeto does, or which group policy to change.
- The patch state alert of an endpoint patched by Fleeto resolved when the endpoint went offline, as if it had been scanned again, and
  opened again when it came back. Only a scan that read the missing updates resolves it now.
- Retention removed nothing on an instance with TimescaleDB once check results were compressed (found in the performance export of
  the first VPS, 2026-12-04: 2,049 of 2,049 runs failed with "tuple decompression limit exceeded"). Its delete of the check results of
  deleted endpoints reached the compressed chunks of every endpoint, and every data type after it waited. That delete now stays
  within the endpoint and a day at a time (also in a compressed chunk), the search for results without an endpoint stays within the
  last two days, and every data type is a step of its own: one that fails is logged by name and the others still run.
- Vulnerability reporting used far more database time than it needed (performance export of the first VPS, 2026-12-04). The workers
  looked every minute for findings of endpoints that are no longer managed Linux endpoints by reading every finding (a tenth of all
  database time, deleting nothing); they now start from the summaries, one per Linux endpoint. Every patch scan read the whole table of
  feed records (174 MB) for the publication date of its advisories; an index on the advisory answers it. A new download of a feed
  deleted and copied all of its records (130,000 for Debian, several times a day); now only the records that changed are written.
- An agent update could leave a Windows endpoint without a running agent or watchdog (found on a test endpoint with 0.9.0-alpha.7).
  The watchdog installs the new agent and waits until it connects; the new agent then updated the watchdog at once, which stopped
  the watchdog during that wait. The watchdog read the stop as a failed update and rolled the agent back halfway, and both services
  stayed stopped. Now neither replaces the other while the other's own update is running, and a service that is stopped while it
  waits checks once more whether the new version connected and otherwise leaves it running instead of undoing it. An endpoint that
  rolled back 0.9.0-alpha.7 this way takes 0.9.0-alpha.8 as usual.
- A new version of the script of a script check now runs from the next run. Until now the agent kept running the version it had,
  until it restarted or something else of the check changed, because it compared the parameters of the check and not its script.
- The status timeline in the history of a script check judges every block by what the exit codes of the script mean, as the status
  of the check does: an exit code the script counts as success or info is no longer red, and an exit code 0 that it counts as a
  warning or an error no longer looks fine. Blocks of before this version, in the week, month and year, keep the old rule: fine only
  with exit code 0.
- An endpoint whose public address changed while it was connected, such as a VM moved to another Proxmox node by live migration
  behind another NAT, stayed offline for about 15 minutes on Linux, until the operating system gave up the dead connection. The
  agent, the watchdog and remote sessions now give up a connection whose data stays unacknowledged for 2 minutes, the time the
  gateway waits for them, and connect again at once.
- The alert of a task that failed could not be acknowledged, put on hold or resolved from the Tasks tab of the endpoint; it can now,
  with its comment, and the tab shows whether the alert is open, acknowledged or on hold. The Alerts page names failed tasks too.
- The public API answered the patch engine of `GET /api/v1/endpoints/{endpointId}/patches` as a number instead of `action1` or `fleeto`
  (found before release).
- The patch sync of an Action1 organization stopped when two endpoints of one client reported the same Action1 agent id, a cloned VM
  for example. The endpoint that reported the id most recently now gets the patch state, and the sync goes on.
- Test databases can get a suffix (`FLEETO_TEST_DB_SUFFIX`), so test runs from two worktrees no longer drop each other's database.
- Vulnerability reporting showed CVEs on AlmaLinux endpoints as open that an update of their own minor release had already fixed
  (found on the production instance: libxml2 `2.9.13-14.el9_8.5` was reported for CVE-2026-11979, fixed in `2.9.13-14.el9_8.4`).
  AlmaLinux names a CVE again in the errata of the next minor release (`2.9.13-18.el9_9.1`), and every version of 9.8 sorts below it.
  Now only the fixes of the minor release of the installed version and of later ones count, and the lowest of those decides; a
  version of 9.5 is still not fixed by the fix of 9.4. The fixed version shown stays the newest, the one an update installs.
- A security advisory took a new publication date every time the CCB edited it, so advisories handled days before came back on top
  of the list with a date after their handling (found on the production instance). The earliest date now stays, and the update moves
  a stored date that is later than when Fleeto first fetched the advisory back to that moment.
- Times showed in UTC instead of the browser's time zone after a full reload, until the user went to another page (one hour off in
  Belgium, on the dashboard and the Summary tab of an endpoint among others). Blazor does not render a component again when its
  parameters did not change, so the times below a page kept the zone of the first render; components that show times now render
  again by themselves once the browser's zone is known.
- The column Endpoints of the vulnerability overview counted too few endpoints with "Only with a fix to install" or a minimum
  severity on (found on the test VPS with 0.9.0-alpha.9: 3 for a CVE whose list showed 10). The filters were applied to the counts per
  site, so a site without a fixable endpoint dropped out, and a user with part of a site counted only the fixable ones. The filters now
  choose which CVEs are listed, and every row counts all endpoints of the scope with the CVE open, the same as the list it opens.
- The Patches tab of an endpoint moving from Action1 to Fleeto no longer gives advice meant for Action1 (found while moving the
  workstations of a client on 2026-11-27). With a patch policy of Fleeto, the restart line said that Action1 restarts the endpoint.
  Automatic Windows Update said that Fleeto turns it off once Action1 reports the endpoint. Both now say that Fleeto does it once it
  patches the endpoint. In the day after Action1 removed the endpoint on request, the tab said that Action1 does not report its
  agent and advised to install the agent again. It now says that the endpoint is leaving Action1 and that the Fleeto agent reports the
  Action1 agent until the uninstall and the next inventory.
- An agent update that could not be probed was never tried again (found on a Windows 11 endpoint that stayed on 0.9.0-alpha.11 while every
  other endpoint updated). The installer runs the new binary with `version --short` before it replaces the installed one, within 20
  seconds; on that slow endpoint the first run of the new file took longer, Go ended the process and reported "exit status 1", and the
  version was recorded as rolled back for good. Only a binary that reports another version, or no valid version, now counts as a defect of
  the release; a probe that cannot run or ends with an exit code is a failure for now and is tried again with the backoff of a transient
  failure, with its cause on the Summary tab. The probe waits 2 minutes and says so when it ran out of time.
- `GET /api/v1/jobs` and `GET /api/v1/jobs/{jobId}` failed with an error when a job installed updates by Fleeto. Such a job now has the
  type `patch_install`, and a test checks that every job type has a value in the API.

### Security

- .NET 10.0.16 against CVE-2026-136581, CVE-2026-133289 and CVE-2026-128145 (denial of service): the SDK, ASP.NET Core and runtime base
  images and the Microsoft packages moved from 10.0.13, and Microsoft.Bcl.Cryptography is pinned to 10.0.16.
- The agent, the watchdog and Fleeto Connect are built with Go 1.27.5 instead of 1.27.4 and golang.org/x/net 0.64.0, which fix
  GO-2026-7052 (excessive CPU use in HTTP/2 and the reverse proxy of the standard library). The Go image of the Dockerfiles follows.
- The agent and watchdog are built with Go 1.27.4 instead of 1.27.3, which fixes GO-2026-6859 in net/http of the standard
  library, reachable from the agent's HTTP client and server. `go.mod` and the Go image of the Dockerfiles follow.

Found by a security review of 0.9.0 and each reproduced with a test before it was fixed.

- A standard user on a Windows endpoint could take control of the agent before it was installed: a folder created beforehand under
  `C:\ProgramData\Fleeto` stayed theirs after the installation protected it, so they could write the state of the agent and with it
  the key it trusts, and run scripts as SYSTEM. `C:\ProgramData\Fleeto` and the state folders of the agent and watchdog now belong to
  Administrators with access for the system only; a folder that exists already is taken over or refused, and a link is refused.
- The agent starts only from a state whose certificate its pinned CA issued for that endpoint, so a forged state file cannot load.
- An agent update ran the staged binary to ask its version without checking it again, so a swapped file could run as SYSTEM; the
  binary is now checked through a handle that is held while it runs. The watchdog binary is checked against the manifest before it
  is installed.
- The install took over a state folder of the old agent (`C:\ProgramData\Fleetify\Agent`) that a user could have planted. It now
  does so only while the old service exists and the folders belong to the system.
- A compromised gateway could make agents that enroll pin a signing key of its own. The instance CA now signs the signing key in the
  enrollment response, and the agent checks that signature against its pinned CA.
- A user who may edit monitoring templates or checks could create a script check without the permission to run scripts. Adding,
  editing, switching on, adjusting or copying a script check now needs View scripts and Run scripts.
- Script approval could be switched off for endpoints without the permission to approve scripts: by linking a policy without approval
  on a more specific level, unlinking or deleting the policy, narrowing the endpoints it is for, moving an endpoint, overriding its
  class or changing a client template. Each of these is now refused for such a user when an endpoint would lose approval.
- Remote session connections of a user stayed open after the user was deleted, its two-factor authentication was reset, an admin set
  its password, it was unlinked from Entra ID, or "Microsoft handles the second factor" was switched off. They now end at once, and
  so do those of a user that loses an endpoint because it moved to another site, whose pages reload.
- An agent could report the Action1 agent id of an endpoint of another client, after which Fleeto moved that endpoint into its own
  client's Action1 organization, or forgot its patch state when a removal was answered "not found". A move now goes ahead by itself
  only when the old record was left behind by the same machine, otherwise it waits in Settings, Integrations with its cause; a
  removal touches only the organization it was for. The gateway keeps an Action1 agent id only in the form of a GUID.
- Web and the gateway took forwarded client addresses from every peer in whole private ranges, so a peer that could reach the
  containers could choose the address it appeared to come from, make itself unblockable or get somebody else blocked. They now
  trust only the host proxy: `install.sh` gives the edge network of every instance a fixed subnet (from `10.211.0.0/16`) and
  trusts its gateway address alone. An existing instance gets its subnet on its next update, which recreates its networks. The
  forwarded host is no longer taken from the proxy.
- A blocklist could lock admins out, and `install.sh --unblock` did not help. A blocklist no longer refuses a network a user signed
  in from in the last 30 days, switching a list on is refused when it holds your own address, and `--unblock --allow <address>`
  adds an allowed address.
- An image on any web site pointing at a path such as `/.env` got the visitor's address blocked automatically for a day. Such
  probes, which a browser marks as made for another site, are still reported but never block on their own.
- A session from before a two-factor reset could enrol an authenticator of its own and get a new session. Enrolling now needs a
  session with the current security stamp. Sessions also end at once after a two-factor reset, a password set by an admin, an
  Entra ID unlink, a role change or "Microsoft handles the second factor" switched off, instead of within 5 minutes.
- The group editor could change the reach of a user holding permissions the editor lacks. It now needs the authority to manage every
  member it affects, like changing the groups of one user.
- Taking Approve scripts from a role or unlinking an approver from Entra ID left configurations signed with script checks that user
  had approved. They are now signed again, so those checks follow the approval that still holds.
- Linking a monitoring template that holds a script check now needs View scripts and Run scripts, as adding one does.
- A certificate renewed at the moment an endpoint was revoked or deleted could survive it. Revoking and deleting now wait for an
  issuance in flight and take its certificate along.
- The gateway could write when an endpoint became managed and so start its tasks again. It may now change only the online state and
  what the agent reports; every other column of an endpoint is refused.
- Wrong passwords or codes sent at the same moment were checked together and mostly not counted, so an account was not locked after 5
  attempts. The attempts on one account now go one at a time, also for a fresh code from the authenticator app.
- Anybody who knew an email address could end the open session of that user with 5 wrong passwords and keep fleeto-signer from signing for
  it. A lockout now stops new sign-ins only, and a new password or a reset of two-factor authentication by an admin ends it.
- The sign-in page told by its answer and by its response time which email addresses have an account with a password. Every refused
  password now gets the same answer after the same work, and the message names the lockout to everybody.
- An image on any web site pointing at the relay or the public API could still get the address of a visitor blocked. Those requests are
  now marked as made for another site as well, and no rule blocks on them alone.
- The performance monitor kept the HTTP method as the caller sent it, so anybody could fill its keys with text of their own. Methods it
  does not know now count together.
- The file explorer of remote background followed links a local user planted, so a copy as SYSTEM or root could write behind a
  junction into a protected folder. Copying, deleting, renaming, creating folders and uploading now refuse any link on the way,
  and the listing shows links with where they point.
