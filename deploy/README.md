# Fleeto deployment

Everything needed to run Fleeto on an Ubuntu VPS: the per-instance Compose stack, the host proxy, and `install.sh`,
which installs and updates instances. Design background: `MD-Files/ARCHITECTURE.md` sections 1, 5 and 7.

| Path | Purpose |
|---|---|
| `install.sh` | Installs and updates instances. The release build embeds the files below and the Steaan release public keys. |
| `compose/compose.yml` | Template of one instance stack (postgres, migrator, signer, gateway, workers, web). |
| `postgres/init/10-fleeto-roles.sh` | Creates the database roles at first start of an instance database. |
| `caddy/Dockerfile`, `caddy/compose.yml` | Host proxy image (Caddy + layer4 module) and its Compose file. |
| `caddy/caddy-l4.patch` | Our change to the layer4 module, with its tests; applied when the image is built. |
| `ci/bundle-install.sh` | Produces the release `install.sh` (version, public keys, embedded templates). |
| `ci/test-deploy.sh` | Self-test of the bundle, signature checks, Caddyfile generation and Compose rendering. |
| `ci/test-sign-release.ps1` | Self-test of `sign-release.ps1` with throwaway keys. |
| `ci/branding-check.sh` | Fails on the old internal name outside the migration files, and on "device" or "machine" in user-visible UI text. |
| `release-rollback` | Rollback mode (`images` or `restore`) of the next release. |
| `release-minimum-version` | The lowest version that runs on the database schema of the next release. |
| `keys/` | The public keys compiled into a release (`RELEASING.md`, Public keys). |
| `RELEASING.md` | How a release is built, signed offline and published. |

## VPS requirements

- Ubuntu 24.04 or 22.04, amd64, root access, a public IPv4 address (IPv6 optional).
- Inbound TCP 80 and 443 open (80 for certificate issuance and redirects; 443 for the web UI, the API and agents).
  Nothing else needs to be reachable from outside: web and the gateway of an instance publish no port on the VPS at all.
- Behind a firewall or NAT the DNS records point to the public address that forwards TCP 80 and 443 to the VPS, which
  may differ from the address the VPS uses outbound. Use a plain port forward that keeps the client address, so agents
  are shown with their own public address. install.sh asks once to confirm such an address and stores it in
  `/opt/fleeto/public-addresses`.
- Any uplink MTU from 1280 to 1500 works (a 1400 link, a tunnel): install.sh reads the MTU of the interface of the default
  route on every install and update, stores it as `NETWORK_MTU` in `instance.conf` and creates the instance networks with
  it, so containers never send larger packets than the uplink carries and nothing depends on "packet too big" messages
  or MSS clamping. When it changes, the next update recreates the networks (the instance restarts; volumes stay). The
  host proxy uses the host network and so the uplink MTU already.
- Outbound HTTPS to `api.github.com` and GitHub's download hosts (`*.githubusercontent.com`), `ghcr.io`, Docker Hub,
  `download.docker.com`, the Ubuntu mirrors, Let's Encrypt, and the backup storage and SMTP server of each instance.
- If `/etc/docker/daemon.json` already exists, install.sh leaves it alone. Add a `default-address-pools` entry
  yourself when you plan more than about 10 instances (each instance uses three Docker networks); keep it out of
  10.211.0.0/16.
- The edge network of every instance (the one the host proxy reaches web and the gateway through) gets a fixed /24 from
  10.211.0.0/16, stored as `EDGE_SUBNET` and `EDGE_GATEWAY` in `instance.conf`: the first one that no other instance holds
  and that overlaps no route or Docker network on the VPS. Web and the gateway trust forwarded client addresses
  (X-Forwarded-For, X-Forwarded-Proto, the PROXY protocol header of agent connections) only from `EDGE_GATEWAY`, the address
  the host proxy arrives from, so no other container can choose the address Fleeto sees. In that network web is always `.10` (port 8080)
  and the gateway `.11` (8443 for agents, 8082 for the relay of remote sessions); the host proxy connects there. There is no port on
  127.0.0.1 that another account on the VPS could take while an instance is stopped (0.9.1), and a route of last resort
  (`unreachable 10.211.0.0/16`) keeps requests for an instance whose network is gone from leaving the VPS. An
  instance from before 0.9.0 gets its subnet on its next update, which recreates its networks (the instance restarts;
  volumes stay); a rollback to such a release recreates them again.

### Footprint per instance (estimate until the 10,000-agent load test has run)

| Size | Endpoints | RAM | vCPU | Disk |
|---|---|---|---|---|
| Small | up to 250 | 2 GB | 1 | 20 GB |
| Medium | up to 2,000 | 4 GB | 2 | 60 GB |
| Large | up to 10,000 | 8 to 12 GB | 4 | 200 GB+ |

Rough split for a small instance: postgres 600 MB to 1 GB, web 300 to 500 MB, gateway 150 MB plus about 30 KB per
connected agent, workers 200 MB, signer 100 MB. Disk grows with check results, logs and retention settings. Add 100 MB
of RAM for the shared host proxy. PostgreSQL memory settings follow `POSTGRES_MEMORY` and `POSTGRES_CPUS` in
`instance.conf` (default 1GB and 2, applied when the database is created). Treat these figures as a starting point:
they are not measured yet.

Every service has a memory limit and a limit on processes (0.9.1), so one instance never takes the VPS from the others: 2 GB for web, the
gateway, the workers and the migrator, 512 MB for the signer, and 4 GB or three times `POSTGRES_MEMORY` for PostgreSQL. A large instance
may need more: change `WEB_MEMORY_LIMIT`, `GATEWAY_MEMORY_LIMIT`, `WORKERS_MEMORY_LIMIT`, `SIGNER_MEMORY_LIMIT` or `POSTGRES_MEMORY_LIMIT`
in `instance.conf` and run install.sh again; the host proxy has `CADDY_MEMORY_LIMIT` (2 GB) in `/opt/fleeto/caddy/caddy.conf`.

## DNS records

For an instance on `rmm.customer.example`, both names must point to the VPS before installing:

```
rmm.customer.example          A     <public IPv4 of the VPS>
agents.rmm.customer.example   A     <public IPv4 of the VPS>
(and matching AAAA records if the VPS has IPv6; remove AAAA records that point elsewhere)
```

install.sh checks both names and prints the exact records to create when they are missing or wrong.

## GitHub tokens

Steaan runs every instance, and releases are GitHub Releases of the repository (`RELEASING.md`); the images on ghcr.io are private. install.sh asks
once per VPS for two read-only tokens and stores them in `/opt/fleeto/credentials/` (0700 root, files 0600):

| Token | Create at | Settings | Used for |
|---|---|---|---|
| Release token | GitHub, Settings, Developer settings, Fine-grained tokens | Repository access: only `404-developer-AI/Fleeto`; Permissions: Contents read-only (Metadata read-only is added automatically) | The list of releases, `manifest.json`, `install.sh` and their signatures; it also lifts the anonymous API rate limit of GitHub |
| Packages token | GitHub, Settings, Developer settings, Tokens (classic) | Only the `read:packages` scope | Pulling the images from ghcr.io (GitHub Packages accepts no fine-grained tokens) |

- install.sh checks both when they are entered: the release token must read the releases, the packages token must have
  `read:packages` (it warns about any extra scope). It warns 30 days before a token expires; replace tokens with
  `sudo /opt/fleeto/bin/install.sh --github-tokens`.
- The registry login exists only while install.sh runs (a Docker config in its temporary directory); no registry
  credential stays on disk.
- Residual risk: the release token can read the repository contents, so whoever controls the VPS as root can read the
  source code. Use tokens that expire, one pair per VPS, and revoke them when a VPS is retired.
- Signatures still decide: a release file or image that is not covered by a manifest signed with the Steaan release key
  is never used, whatever GitHub serves.

## First install

Download install.sh from the release directly on the VPS, as root, with the release token (it goes to curl in a
root-only header file, never on a command line or in the shell history):

```bash
mkdir -p /root/fleeto && cd /root/fleeto
apt-get update && apt-get install -y curl jq openssl
read -rsp 'Release token: ' GH_TOKEN; echo
(umask 077; printf 'Authorization: Bearer %s\n' "$GH_TOKEN" > .auth); unset GH_TOKEN
api=https://api.github.com/repos/404-developer-AI/Fleeto
curl -fsSL -H @.auth -H 'Accept: application/vnd.github+json' "$api/releases/tags/v<version>" > release.json
for name in install.sh install.sh.sig; do
  url=$(jq -r --arg n "$name" '.assets[] | select(.name == $n) | .url' release.json)
  curl -fsSL -H @.auth -H 'Accept: application/octet-stream' -o "$name" "$url"
done
rm -f .auth release.json
```

Build the Steaan release public key from its base64 form, taken from the key ceremony record and never from GitHub
(whoever could change the release could change a key published next to it), and verify the script:

```bash
{ printf '\x30\x2a\x30\x05\x06\x03\x2b\x65\x70\x03\x21\x00'; printf '%s' '<base64 release public key>' | base64 -d; } \
  | openssl pkey -pubin -inform DER -out steaan-release.pub
openssl pkeyutl -verify -rawin -pubin -inkey steaan-release.pub -in install.sh -sigfile install.sh.sig \
  && bash install.sh --version <version>
```

The two commands are one line on purpose: a script that does not verify never starts. `--version` is the version you chose above; without
it install.sh takes the newest release GitHub lists, which may never be older than the script itself.

The prefix bytes are the fixed DER header of an ed25519 public key. From a workstation with the GitHub CLI,
`gh release download v<version> --repo 404-developer-AI/Fleeto --pattern 'install.sh*'` and `scp` work as well.

install.sh asks for the FQDN of the instance and for the two GitHub tokens. The first run on a VPS installs the required
packages, Docker Engine (from Docker's apt repository, key fingerprint checked) and the host proxy. For the instance it
then:

1. checks DNS, verifies the release manifest and pulls every image by digest;
2. creates `/opt/fleeto/<instance>/` and generates `root.key`, `signer.key`, `web.key` and one database password per role;
3. starts PostgreSQL, runs the migrator, starts the stack and waits until every service is healthy;
4. adds the HTTPS route and the SNI passthrough route to the host proxy (the passthrough sends a PROXY protocol v2
   header, so the gateway sees the agent's address; the gateway trusts that header only from `EDGE_GATEWAY`, the
   address the host proxy arrives from);
5. prints the URL, the one-time first-admin setup link (valid 24 hours) and the key ceremony reminder.

Running it again is safe: an interrupted install continues, existing secrets are never overwritten.

### Layout on the VPS

```
/opt/fleeto/                         0700 root
  bin/install.sh                       the verified install.sh of the latest applied release
  caddy/                               host proxy: compose.yml, caddy.conf (image digest), config/Caddyfile (generated)
  <instance>/                          0700 root; <instance> is the FQDN with dots replaced by dashes
    compose.yml, instance.conf         no secrets (instance.conf: FQDN, version, state, addresses of web and gateway, memory limits, image digests)
    secrets/                           0700 root; files 0440 root:10001
      root.key, signer.key, web.key    32 random bytes, base64
      db-<role>.password               postgres, migrator, web, gateway, signer, workers, backup
    postgres/                          init script
    work/                              0700 10001, scratch space of the nightly backup
    backups/                           0700 root, pre-update database dumps (the last 3)
    state/                             history.log, configuration snapshot of the last update, record of an unfinished one
```

Why the secret files are `0440 root:10001` and not `0600 root`: Compose mounts file secrets as bind mounts that keep
the host owner and mode, and the containers run as uid 10001 (postgres joins group 10001). The `secrets/` directory
itself is `0700 root`, so no other account on the VPS can reach the files; inside the stack each file is mounted only
into the containers listed in `compose/compose.yml`.

## Update

```
sudo /opt/fleeto/bin/install.sh --fqdn rmm.customer.example              # to the latest release
sudo /opt/fleeto/bin/install.sh --fqdn rmm.customer.example --version 0.1.1
sudo /opt/fleeto/bin/install.sh --all                                    # every instance on the VPS
sudo /opt/fleeto/bin/install.sh --check                                  # installed versus latest, no changes
sudo /opt/fleeto/bin/install.sh --list
```

An update verifies the new manifest (and switches to the install.sh listed in it), pulls the images, dumps the
database to `backups/`, runs the migrator, restarts the stack and runs the health check (container health, web
`/health`, a TLS handshake with the gateway). When anything fails it rolls back to the previous images; for a release
marked `rollback: restore`, or when the installed version is older than the lowest one that runs on the new schema, it first restores the pre-update dump, and it asks for confirmation (or `--yes`) before
such an update starts. install.sh never downgrades an instance, the host proxy or itself: a list of releases that names an
older one than the script is refused, unless you choose that version with `--version`. After a successful update it removes the Fleeto images that no
container uses and that no instance, no previous configuration of an instance (what a rollback returns to) and not the host proxy
refers to, so a VPS keeps at most the current and the previous release of each instance.

Before anything changes, an update checks free disk space: the pre-update dump, a second copy of the database for a
rollback and the new images, plus 2 GB. A rollback restores the dump into a separate database and replaces the
instance database only when the restore is complete. If a restore still fails, the instance stays stopped with state
`rollback-failed` (`--list`), the dump moves to `backups/kept/`, and running the same install.sh command again, after
solving the cause, updates from the previous configuration. The same holds for an update that was interrupted (a VPS that restarted):
the next run goes back, if it has to, to the dump from before the first migrations. It makes a new dump as well, which holds what was
entered since then. A new host proxy that does not become healthy gives way to the one before it.

When the instance has published status pages, the update asks whether to announce it on them (0.9.0); `--announce` and `--no-announce`
answer that for an update without a terminal. The end is announced by itself, also after a rollback.

## Locked out by the security monitor

```
sudo /opt/fleeto/bin/install.sh --fqdn rmm.customer.example --unblock                       # lift every block
sudo /opt/fleeto/bin/install.sh --fqdn rmm.customer.example --unblock --allow 203.0.113.7   # and allow this address
```

`--unblock` lifts every blocked address of the instance, manual and automatic (Settings, Security), and writes it to the
audit log. A blocklist (Spamhaus DROP, FireHOL and the others) is not a block and stays on. A network a user signed in from
in the last 30 days is never refused by a blocklist, so a blocklist only locks out an address nobody signed in from
recently; then add `--allow <address>`: it also adds that one address to the allowed addresses, which no block and no
blocklist overrides, with an audit entry. Remove it in Settings, Security once it is no longer needed.

## Status host (0.9.0)

The public status pages are on a small VPS of their own, at another provider (`MD-Files/STATUS-PAGES.md` §5): Ubuntu 22.04 or 24.04,
amd64, ports 80 and 443 open, and a DNS record for its name and for the domain of every instance. Install it with the line in Fleeto,
Settings, Status host, then run the link line shown there. Afterwards:

```
sudo status-host update     # to the latest release; the linked instances stay
sudo status-host check      # installed versus latest, no changes
sudo status-host list       # linked instances and their domains
```

It needs no backup: the instances send everything again.

### Behind a proxy or WAF of your own

The installation asks how visitors reach the status host. With "through a proxy, web server or WAF of your own" that proxy holds the
certificates, and the DNS records of every name point to it. The same choice without a question, or later:

```
sudo status-host update --proxy 192.0.2.1   # the address the requests of the proxy come from, as the status host sees it
sudo status-host update --proxy none        # back to certificates on the status host itself
```

The proxy has to:

- send the name of the status host **and** the domain of every instance to this VPS, over HTTPS on port 443. The certificate there is
  self-signed (Caddy makes and renews it), so the proxy must not verify it. Port 80 is not used;
- keep the original host name, and add the address of the visitor to `X-Forwarded-For`: the limit per visitor depends on it;
- let `POST /v1/messages` under the name of the status host through unchanged, with a body of up to 16 MB, also from the country the instance
  runs in. Every other request is a `GET` or `HEAD` of a page.

Everybody but the proxy gets a 403 from the status host.

Sophos Firewall (SFOS 22):

1. Certificates: request a Let's Encrypt certificate for the name of the status host and one for the domain of the pages.
2. Web server, Web servers: add the VPS, type Encrypted (HTTPS), port 443.
3. Rules and policies: one WAF rule per name, listening on 443 with HTTPS, its certificate and Redirect HTTP, with **Pass host header** on.
   WebSocket passthrough is not needed. Rewrite HTML stays off.
4. Blocked countries: the rule for the pages decides who can read them; the rule for the status host must allow the instance.
5. A protection policy can be used on the rule for the pages. On the rule for the status host leave it off: it would judge signed messages.

## Backups

- The nightly `pg_dump` is done by fleeto-workers, encrypted with the instance's backup public key before upload to
  S3-compatible storage in the EU. Configure the destination and the backup public key in Settings, Backups; until then
  the dashboard warns. The credentials may only write (`s3:PutObject`), and **the bucket needs versioning with Object Lock** for the
  retention period: who may write a file may also overwrite it, so without versions a compromised VPS could replace every backup. Set the retention period as the default
  retention of the bucket, and a lifecycle rule that deletes the files and their earlier versions after it. A restore returns the instance to the last nightly backup: up to 24 hours of changes can be lost.
- There is no WAL archiving (removed in 0.2.2): archived WAL cannot be restored without physical base backups. An update
  to 0.2.2 or later removes the `wal-spool/` directory of earlier releases.
- The pre-update dumps in `backups/` are a rollback aid only. They are not encrypted and never leave the VPS.
- Instance secrets (`secrets/`) are never part of a backup.

## Key ceremony

Do this on the day an instance is installed. The full procedure is part of the key ceremony document planned in
`MD-Files/ARCHITECTURE.md` section 5; the minimum:

1. Copy `secrets/root.key`, `secrets/signer.key` and `secrets/web.key` to two offline locations (for example two encrypted USB drives
   kept in different places). Record who holds them.
2. On an offline machine, create the backup key pair: `fleeto-tool backup keygen --out <folder>`. Keep
   `backup.key` offline next to the instance keys; paste the public key into Settings, Backups.
3. Store read credentials for the backup destination with the offline keys.
4. Rehearse a restore (below, Rehearsing a restore) onto a scratch VPS before relying on the backups.

An instance from before 0.9.1 gets `web.key` with its update: add it to the offline copies then. Keys are never replaced in place. What to
do after one leaked is in `MD-Files/ARCHITECTURE.md` section 5 (After a leaked instance key).

## Restore (outline)

A restore needs the offline backup private key, the original `root.key`, `signer.key` and `web.key`, and read access to the
backup destination.

1. Prepare a VPS with DNS for the same FQDN and run `install.sh --fqdn <fqdn>` once so the stack and secrets exist.
2. Stop the application services: `docker compose -p fleeto-<instance> --env-file instance.conf -f compose.yml stop web gateway workers signer migrator`.
3. Choose the backup by the upload time and version the backup storage shows, not by its name. Decrypting proves that a file is
   complete and was made for this key, not who made it: the public key is on the VPS. After a compromise use a version from before it.
4. Replace `secrets/root.key`, `secrets/signer.key` and `secrets/web.key` with the offline originals (mode 0440, root:10001). Without
   `web.key` the restore works, and every user needs a reset of two-factor authentication.
5. Download that dump and decrypt it offline: `fleeto-tool backup decrypt --key backup.key --in <file> --out fleeto.dump`.
6. Recreate the database and restore, as the postgres superuser inside the postgres container:
   `DROP DATABASE fleeto WITH (FORCE); CREATE DATABASE fleeto OWNER fleeto_migrator; REVOKE ALL ON DATABASE fleeto FROM PUBLIC;`,
   grant CONNECT to the fleeto roles, `CREATE EXTENSION timescaledb; SELECT timescaledb_pre_restore();`, then
   `pg_restore --dbname=fleeto fleeto.dump` and `SELECT timescaledb_post_restore();`
   (`restore_database` in install.sh does the same for pre-update dumps, into `fleeto_restore` first).
7. End what the backup still had open, before any container starts:
   `docker compose -p fleeto-<instance> --env-file instance.conf -f compose.yml run --rm migrator`, which brings the restored database to
   the installed release, and then the same command with `migrator after-restore`. Without it jobs that already ran may be handed out
   again, and tasks and patch rounds of the time since the backup start at once. What Fleeto still had to remove or move in Action1 is
   not done either: Settings, Integrations lists it as "Not carried out", for an admin to try again or dismiss. A removal of the
   integration that was under way is stopped, with the integration switched off.
8. Start the stack with `install.sh --fqdn <fqdn>`, which runs the migrator and the health check.
9. With Action1: Fleeto writes its automations once more. An automation it made after the backup is unknown to it now and shows on the
   client as one Fleeto does not manage; delete it in the Action1 console, or its endpoints are patched twice.

The log of web can name a key of the sign-in cookies it cannot read after a restore. That is harmless: web makes a new one, and whoever
signed in after the backup signs in again.

A VPS that already runs a newer release needs the `install.sh` of that release, also to add an instance; an older one refuses.

### Rehearsing a restore

A restored instance holds everything of the real one: the agents' certificates, open emails and webhooks, the credentials of Action1,
Microsoft and the backup storage. A rehearsal must reach none of them:

- Use a scratch VPS and **another FQDN** than the real instance, so no agent connects to it.
- Install it with `install.sh --fqdn <rehearsal fqdn> --rehearsal`: its containers cannot connect to anything outside the VPS. Then follow
  the steps above with that FQDN. An update keeps it a rehearsal; it never becomes a real instance.
- Block outbound traffic of the VPS in the firewall in front of it as well once the images are there.
- Delete the VPS, with its disk and snapshots, when the rehearsal is done: it holds the keys and data of the instance.

## Development and CI

- Validate locally without Docker: `bash deploy/ci/test-deploy.sh`, `bash deploy/ci/branding-check.sh`,
  `shellcheck deploy/install.sh deploy/status-host/status-host.sh deploy/ci/*.sh`, `bash deploy/ci/test-status-host.sh`, `pwsh deploy/ci/test-sign-release.ps1` and `shellcheck --shell=sh deploy/postgres/*.sh deploy/postgres/init/*.sh`.
- `deploy/install.sh` in a checkout contains a placeholder instead of the release public keys and refuses to install
  anything. Test on a scratch VPS with a pre-release built and signed with test keys (`RELEASING.md`);
  `FLEETO_RELEASE_REPOSITORY=<owner>/<repo>` points install.sh at the releases of another repository, such as a fork.
