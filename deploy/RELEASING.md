# Releasing Fleeto

A release is a tagged commit `vX.Y.Z` that passes CI. A pre-release for testing (`vX.Y.Z-alpha.N`, for example
`v0.2.0-alpha.2`) goes through the same pipeline and signing; install.sh orders it below `X.Y.Z` (semantic versioning),
so the final release is an update, and only a VPS that already runs a pre-release (or has no release to choose from)
picks up pre-releases by itself.

Steaan runs every instance (SaaS, decided 2026-09-15), so releases are **GitHub Releases** of the repository
`404-developer-AI/Fleeto` (public since 2026-09-21; the images on ghcr.io stay private). Server images and the agent share the version number. CI builds and pushes the images and
creates a draft release with the unsigned files; a Steaan release manager signs them outside CI with the release key
and publishes the release. No private key is ever available to CI, a runner or a VPS.

## 1. Prepare the release commit

1. Update `<Version>` in `Directory.Build.props`, `MD-Files/CHANGELOG.md` and, if needed, `MD-Files/ROADMAP.md`.
2. Set `deploy/release-rollback`:
   - `images` when the previous release runs on the new schema (expand/contract followed; the default);
   - `restore` when it does not. install.sh then asks for confirmation and restores the pre-update dump on failure.
3. Set `deploy/release-minimum-version`: the lowest version that runs on the schema of this release. Raise it to the version of this
   release whenever step 2 says `restore`; otherwise leave it. An instance that skipped releases and is older gets the dump back on a
   failed update, whatever step 2 says.
4. Bring it to `main` through a pull request (below), wait until CI is green for the merge commit on `main` as well, then tag that commit:
   `git tag -a vX.Y.Z -m "Fleeto X.Y.Z" && git push origin vX.Y.Z`.

The release workflows refuse a tag on a commit that is not on `main` or has not passed CI there: the run of the pull request does not count.

### To `main` through a pull request

Every change goes this way, also one that is not a release:

```
git push -u origin <branch>
gh pr create --base main --head <branch> --title "<conventional commit title>" --body-file <file>
gh pr checks <number> --watch
gh pr merge <number> --merge --match-head-commit <full hash of the checked commit>
git switch main && git pull --ff-only
gh run list --workflow ci.yml --branch main --limit 1
```

- CI runs on a push to `main` and on a pull request to `main`, not on another branch: without a pull request the checks never come.
- Use a merge commit (`--merge`), not squash or rebase: those give the commits another hash.
- A failed check is fixed with a new commit on the same branch; the checks then run again.
- The repository is public, so a branch and its pull request can be read from the moment they are pushed. Push a security fix only when there is
  time to finish the release and update the instances right after it.

GitHub enforces this with two rulesets (Settings, Rules, Rulesets; since 2026-12-30):

| Ruleset | What it does |
|---|---|
| Protect main | `main`: no force push, no deletion, and the checks of `ci.yml` are required. Nobody can bypass it. |
| Protect release tags | `v*` and `status-host-v*`: only an admin of the repository creates, changes or deletes them. |

The required checks are listed by name. Whoever adds, renames or removes a job of `ci.yml`, or an entry of its matrix, changes the list in
"Protect main" too: a renamed check never arrives and blocks every pull request, and a new one is not required until it is listed.

### Public keys

`deploy/keys/` holds the public keys that are compiled into a release, so a change is a commit somebody reviews and not a setting on
GitHub:

| File | Holds |
|---|---|
| `release-public-keys.txt` | Release keys: the current one first, then standby keys. install.sh, the agent and the watchdog trust all of them. |
| `license-public-keys.txt` | License keys, in the same order. |
| `install-public-key.txt` | The install key (below), or no key. |

Test keys are made with `fleeto-tool release keygen` and `license keygen`; production keys live on a hardware token. With a standby key,
also write both release keys, one per line and the current one first, to `trusted-release-keys.txt` next to the public key on the signing
workstation: `sign-release.ps1` compares the release with that list, not only with the repository.

### The install key

The first `fleeto-agent` on an endpoint is downloaded from the instance and started by the install command, before any agent is there to
check a signature. The command can check it itself, with an RSA key: Windows PowerShell 5.1 and openssl on every Linux know RSA, not
ed25519. Until the key exists the command does not check the program and the page says so.

1. On the signing workstation: `openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -aes256 -out install-signing.key`, or a key
   of that kind on the hardware token. Keep it with the release key; it never goes to CI or a VPS.
2. `openssl pkey -in install-signing.key -pubout -outform DER | openssl base64 -A` prints the public half: the one line for
   `deploy/keys/install-public-key.txt`.
3. From the next release on `sign-release.ps1` asks for it (`-InstallKey <file>`), and the release holds `manifest.json.installsig`.
4. Build the Intune packages of the clients again: a package made before has no check in it, and keeps working without one.

## 2. What the release workflow produces

`.github/workflows/release.yml` builds the six images for linux/amd64 and pushes them to
`ghcr.io/404-developer-ai/fleeto-{web,gateway,signer,workers,tool,caddy}:X.Y.Z` with the public keys compiled in.
The packages stay private; VPSes pull them with a read-only token. Before the images it builds the agent stage on its own
(`build/agent-binaries`: `fleeto-agent.exe` and `fleeto-watchdog.exe`), and after pushing it copies the binaries out of
the web and gateway images and fails when they differ from that build. It captures the image digests and creates a **draft**
GitHub release `vX.Y.Z` (marked pre-release for `-alpha.N` versions) with:

```
install.sh        bundled: version, release public keys (PEM), embedded templates
manifest.json     fleeto-tool release manifest: version, image digests, install.sh SHA-256, rollback, lowest version, agent binaries
SHA256SUMS
```

The same files are kept as the workflow artifact `fleeto-X.Y.Z-unsigned` for 30 days; the signing script compares the draft with it. A draft is invisible to install.sh.

## 3. Sign and publish

On the workstation that holds the release private key (a hardware token for production keys), in a clean checkout of the tag:

```
git fetch --tags && git checkout vX.Y.Z
pwsh deploy/sign-release.ps1 -Version X.Y.Z -Key <path>/release-signing.key
pwsh deploy/sign-release.ps1 -Version X.Y.Z -Key "pkcs11:object=steaan-release" -PublicKey <path>/release-signing.pub
```

The second form uses a hardware token through the `pkcs11` provider of OpenSSL, which asks for the PIN. The script needs the GitHub CLI
and OpenSSL 3, and builds or runs nothing else from the repository while the key is in use. It:

1. finds the commit of the tag and checks that it is on `main`, that CI passed for it, and that the checkout is exactly that commit;
2. downloads the script and `manifest.json` from the draft and compares them with `SHA256SUMS` and with the artifact of the workflow run,
   so a draft that was changed afterwards is refused;
3. refuses a manifest with a field or value it does not know, and shows the rest with the SHA-256 of both files;
4. checks that install.sh and `deploy/keys/` trust exactly the expected release keys, the one used here first, and shows the license and
   install keys: compare them with the key ceremony record;
5. asks for confirmation, signs both files with openssl (the raw 64-byte ed25519 signature in `<file>.sig`), and the manifest with the
   install key when there is one, verifies the signatures, uploads them, writes the SHA-256 of the Fleeto Connect files in the release
   notes and, after a second confirmation, publishes.

A new manifest field is added to the script in the commit that adds it to `fleeto-tool release manifest`.

The rulesets on GitHub (§1, To `main` through a pull request) protect `main` and the release tags, so the checks above rest on more than the
script.

Then run `install.sh --check` on a test VPS, update a test instance, and only then update the customer instances.

## Status host (0.9.0)

The status host (`MD-Files/STATUS-PAGES.md` §5) has its own version and release. Make one only when `src/Fleeto.StatusHost` or
`src/Fleeto.StatusPages` changed in a way the status host needs, or for an update of its base images:

1. Raise `<Version>` in `src/Fleeto.StatusHost/Fleeto.StatusHost.csproj` and `StatusProtocol.HostVersion` together.
2. After CI is green on `main`: `git tag -a status-host-vX.Y.Z -m "Status host X.Y.Z" && git push origin status-host-vX.Y.Z`. The workflow
   `status-host-release.yml` creates a draft with `status-host.sh`, `status-host-image.tar.gz`, `manifest.json` and `SHA256SUMS`.
3. `pwsh deploy/sign-release.ps1 -Product status-host -Version X.Y.Z -Key <path>/release-signing.key`.

Publish it before the release of Fleeto that names it: Settings shows an install line for exactly that version.

## Fleeto Connect (0.8.0)

Fleeto Connect, the program that opens the Proxmox web interface on a technician's PC (`MD-Files/PROXMOX-WEB.md`), is built in the `connect`
stage of `src/Fleeto.Web/Dockerfile`: `windows-amd64/fleeto-connect.exe` (per-user install, no console) and
`linux-amd64/fleeto-connect_amd64.deb` (built by `agent/packaging/fleeto-connect/build-deb.sh`), reproducibly like the agent. The Release
workflow exports the stage, lists both files with SHA-256 and size under `connectFiles` in the signed manifest (agents and install.sh ignore
the field), and checks `/app/connect` of the web image against them. `sign-release.ps1` shows them with the other hashes. Web serves them at
`/connect/download/windows` and `/connect/download/ubuntu`, with the SHA-256 on the download page. That hash comes from the
same instance as the file, so it only finds a broken download; the release notes on GitHub list the hashes of the release, for who wants to
check a file against another source. The Windows exe is not Authenticode-signed (postponed 2026-12-28), so Windows does not name a publisher.

## Agent binaries

The Windows agent and watchdog are built with the release public keys and the version compiled in, reproducibly
(`-trimpath`, no VCS stamp, empty build id, pinned Go image), in the same Dockerfile stage of the web image (enrollment
downloads) and the gateway image (agent updates, 0.2.1). The signed manifest lists each binary with its SHA-256 and size
under `agentBinaries`; the binaries themselves carry no separate signature. Base images, GitHub Actions and BuildKit are pinned by digest,
and the Dockerfiles use the frontend built into BuildKit.

- install.sh copies the manifest and its signature it verified to `/opt/fleeto/<instance>/release/` (restored with the
  previous release on a rollback). The gateway reads them read-only and offers them to agents.
- An agent or watchdog installs a binary only when the manifest signature verifies against the release keys compiled
  into it, the version is newer than the installed one, and the downloaded file has the listed size and SHA-256. A
  compromised instance can therefore withhold an update but never push a binary of its own.
- Authenticode signing of the Windows binaries is planned separately (ROADMAP, Later); it does not replace this check.

For local development, `pwsh tools/dev/build-agent.ps1 -Sign [-Version 0.2.1-dev.2]` builds both binaries into
`agent/dist/windows-amd64/` and writes `agent/dist/manifest.json(.sig)` signed with the development release key; the
development gateway serves that directory. Add `-Platform all` to build every released platform (`windows-amd64`,
`windows-arm64`, `linux-amd64`, `linux-arm64`), which a manifest for a Linux test endpoint needs.
