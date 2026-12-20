#!/usr/bin/env bash
# Self-test of the status host installer, run in CI and locally:
#   1. bundles status-host.sh with a throwaway key and the functions it shares with install.sh,
#   2. verifies a signed release, and refuses tampering and a release of Fleeto itself signed with the same key,
#   3. installs, links, updates and rolls back with Docker, DNS and GitHub replaced by stand-ins,
#   4. with --image: runs the container the way compose.yml does and asks it for a page.
#
# Usage: deploy/ci/test-status-host.sh [--image <status-host image>]
set -Eeuo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
image=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        --image) image="$2"; shift 2 ;;
        *) echo "unknown argument $1" >&2; exit 2 ;;
    esac
done

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
pass() { echo "PASS: $*"; }
fail() { echo "FAIL: $*" >&2; exit 1; }
# jq for Windows writes CRLF; this keeps the test usable on a workstation.
if [[ "$OSTYPE" != linux* ]]; then jq() { command jq --binary "$@"; }; fi

# --- 1. Bundle -------------------------------------------------------------------------------------------------------
openssl genpkey -algorithm ed25519 -out "$work/release.key" 2>/dev/null
public_key="$(openssl pkey -in "$work/release.key" -pubout -outform DER | tail -c 32 | base64 | tr -d '\n')"
sign() { openssl pkeyutl -sign -rawin -inkey "$work/release.key" -in "$1" -out "$1.sig"; }

# make_release <version> [jq filter on the manifest]
make_release() {
    local dir="$work/releases/$1"
    mkdir -p "$dir"
    bash "$repo_root/deploy/ci/bundle-install.sh" --product status-host --version "$1" --release-public-keys "$public_key" --out "$dir/status-host.sh" >/dev/null
    printf 'image %s' "$1" >"$dir/status-host-image.tar.gz"
    jq -n --arg version "$1" --arg script "$(sha256sum "$dir/status-host.sh" | cut -c1-64)" --arg image "$(sha256sum "$dir/status-host-image.tar.gz" | cut -c1-64)" \
        '{formatVersion: 1, product: "status-host", version: $version, scriptSha256: $script, imageSha256: $image}' | jq "${2:-.}" >"$dir/manifest.json"
    sign "$dir/manifest.json"
}
make_release 1.0.0
make_release 1.1.0
make_release 1.2.0-alpha.1
# A draft: the tag exists, its files do not.
tags='["1.0.0", "1.1.0", "1.2.0-alpha.1", "2.0.0"]'
if bash "$repo_root/deploy/status-host/status-host.sh" help >/dev/null 2>&1; then fail "an unbundled status-host.sh runs"; fi
bash "$work/releases/1.0.0/status-host.sh" help | grep -q '^status-host 1.0.0' || fail "the bundle does not know its version"
pass "status-host.sh is bundled with the shared functions, and refuses to run without them"

# --- Stand-ins -------------------------------------------------------------------------------------------------------
cat >"$work/stand-ins.sh" <<'EOF'
source "$WORK/releases/${SCRIPT_VERSION:-1.0.0}/status-host.sh"
# jq for Windows writes CRLF; this keeps the test usable on a workstation.
if [[ "$OSTYPE" != linux* ]]; then jq() { command jq --binary "$@"; }; fi
set +e
trap - ERR
make_work_dir
require_host() { :; }
ensure_packages() { :; }
ensure_docker() { :; }
ss() { :; }
detected_host_addresses() { printf '203.0.113.5\n'; }
resolve_addresses() { [[ "$1" == elsewhere.* ]] && printf '198.51.100.9\n' || printf '203.0.113.5\n'; }
mkdir -p "$HOST_ROOT"
# Without owner and mode: the test is not root.
install() {
    local args=() skip=false directory=false a
    for a in "$@"; do
        if $skip; then skip=false; continue; fi
        case "$a" in -o | -g | -m) skip=true ;; -d) directory=true ;; *) args+=("$a") ;; esac
    done
    if $directory; then mkdir -p "${args[@]}"; else cp "${args[@]}"; fi
}
docker() {
    printf '%s\n' "$*" >>"$CALLS"
    # A version that does not start.
    [[ -n "${BROKEN:-}" && "$*" == *" up -d"* ]] && grep -qx "VERSION=$BROKEN" "$CONF" && return 1
    return 0
}
wait_for_container_health() { return 0; }
download() {
    if [[ "$1" == https://api.github.com/*/git/matching-refs/tags/status-host-v ]]; then
        jq '[.[] | {ref: ("refs/tags/status-host-v" + .)}]' <<<"$TAGS" >"$2"
        return
    fi
    [[ "$1" =~ ^https://github\.com/404-developer-AI/Fleeto/releases/download/status-host-v([^/]+)/([^/]+)$ ]] || return 1
    cp "$WORK/releases/${BASH_REMATCH[1]}/${BASH_REMATCH[2]}" "$2" 2>/dev/null
}
published() { [[ -f "$WORK/releases/$1/manifest.json.sig" ]]; }
EOF
run() {
    WORK="$work" TAGS="$tags" CALLS="$work/calls" STATUS_HOST_ROOT="$work/opt" STATUS_HOST_CONFIG="$work/etc" STATUS_HOST_DATA="$work/var" \
        STATUS_HOST_COMMAND="$work/status-host" bash -c 'source "$WORK/stand-ins.sh"; '"$1" </dev/null
}

# --- 2. Verification -------------------------------------------------------------------------------------------------
[[ "$(run 'latest_version')" == "1.1.0" ]] || fail "the newest published release was not chosen"
run 'load_manifest 1.0.0' >/dev/null 2>&1 || fail "a signed release was refused"
cp -r "$work/releases/1.0.0" "$work/releases/1.0.1"
if run 'load_manifest 1.0.1' >/dev/null 2>&1; then fail "a manifest of another version was accepted"; fi
jq '.version = "1.0.1"' "$work/releases/1.0.0/manifest.json" >"$work/releases/1.0.1/manifest.json"
if run 'load_manifest 1.0.1' >/dev/null 2>&1; then fail "a manifest that was changed after signing was accepted"; fi
make_release 1.0.1 'del(.product)'
if run 'load_manifest 1.0.1' >/dev/null 2>&1; then fail "a signed manifest of another product was accepted"; fi
make_release 1.0.1
printf 'other' >"$work/releases/1.0.1/status-host-image.tar.gz"
if run 'load_manifest 1.0.1 && load_image 1.0.1' >/dev/null 2>&1; then fail "an image that is not in the manifest was loaded"; fi
pass "only a signed release of the status host itself is accepted"

# --- 3. Commands -----------------------------------------------------------------------------------------------------
run 'ARG_VERSION=1.0.0; ARG_FQDN=Status.Example.net; command_install' >/dev/null || fail "the installation failed"
grep -qx 'FQDN=status.example.net' "$work/opt/status-host.conf" || fail "the name was not stored"
grep -qx 'StatusHost__OwnAddresses__0=203.0.113.5' "$work/opt/app.env" || fail "the status host does not know its own address"
cmp -s "$repo_root/deploy/status-host/compose.yml" "$work/opt/compose.yml" || fail "compose.yml differs from the source"
[[ -f "$work/status-host" ]] || fail "the status-host command was not installed"

a="11111111-1111-1111-1111-111111111111"
b="22222222-2222-2222-2222-222222222222"
key="$public_key"
link() { run "ARG_YES=${4:-false}; ARG_INSTANCE=$1; ARG_KEY='$2'; ARG_DOMAIN='$3'; command_link" >/dev/null 2>&1; }
link "$a" "$key" "uptime.a.example" || fail "linking an instance failed"
[[ "$(jq -r '.domains[0]' "$work/etc/instances/$a.json")" == "uptime.a.example" ]] || fail "the domain was not stored"
grep -q '^uptime.a.example {$' "$work/opt/caddy/Caddyfile" || fail "the proxy does not serve the domain"
if link "$b" "$key" "uptime.a.example"; then fail "two instances share a domain"; fi
if link "$b" "$key" "status.example.net"; then fail "an instance took the name of the status host"; fi
if link "$b" "$key" "elsewhere.example"; then fail "a domain that points elsewhere was linked"; fi
if link "$b" "not-a-key" "uptime.b.example"; then fail "something that is not a key was linked"; fi
if link "../../etc/x" "$key" "uptime.b.example"; then fail "an id that is a path was linked"; fi
if link "$b" "$key" 'uptime.b.example { }'; then fail "a domain with a directive was linked"; fi
[[ ! -f "$work/etc/instances/$b.json" ]] || fail "a refused instance was stored"
other_key="$(head -c 32 /dev/urandom | base64 | tr -d '\n')"
if link "$a" "$other_key" "uptime.a.example"; then fail "a key was replaced without a confirmation"; fi
[[ "$(jq -r '.publicKey' "$work/etc/instances/$a.json")" == "$key" ]] || fail "a refused key was stored"
link "$a" "$other_key" "uptime.a.example" true || fail "a confirmed new key was refused"
pass "install and link store what they should, and refuse a shared domain, a wrong name and an unconfirmed key"

if SCRIPT_VERSION=1.1.0 BROKEN=1.1.0 run 'ARG_VERSION=1.1.0; command_update' >/dev/null 2>&1; then fail "a failed update reported success"; fi
grep -qx 'VERSION=1.0.0' "$work/opt/status-host.conf" || fail "a failed update did not go back to the version before it"
SCRIPT_VERSION=1.1.0 run 'command_update' >/dev/null || fail "the update failed"
grep -qx 'VERSION=1.1.0' "$work/opt/status-host.conf" || fail "the new version was not stored"
[[ -f "$work/etc/instances/$a.json" ]] || fail "the update lost a linked instance"
if run 'ARG_VERSION=1.0.0; command_update' >/dev/null 2>&1; then fail "the status host was downgraded"; fi
mkdir -p "$work/var/${a//-/}"
run "ARG_YES=true; ARG_INSTANCE=$a; command_unlink" >/dev/null || fail "unlinking failed"
[[ ! -e "$work/etc/instances/$a.json" && ! -e "$work/var/${a//-/}" ]] || fail "unlinking left something behind"
if grep -q 'uptime.a.example' "$work/opt/caddy/Caddyfile"; then fail "the proxy still serves an unlinked domain"; fi
pass "an update keeps the instances, a failed one goes back, and unlinking leaves nothing"

# --- 4. The container ------------------------------------------------------------------------------------------------
if [[ -z "$image" ]]; then
    echo "SKIP: container checks (no --image)"
    exit 0
fi
printf 'VERSION=ci\nCADDY_IMAGE=caddy\n' >"$work/ci.conf"
: >"$work/app.env"
cp "$repo_root/deploy/status-host/compose.yml" "$work/compose.yml"
docker compose --env-file "$work/ci.conf" -f "$work/compose.yml" config >/dev/null || fail "docker compose rejected compose.yml"
chmod 0755 "$work"
mkdir -p "$work/ci-instances" && chmod 0755 "$work/ci-instances"
jq -n --arg id "$a" --arg key "$key" '{instanceId: $id, publicKey: $key, domains: ["uptime.a.example"]}' >"$work/ci-instances/$a.json"
chmod 0644 "$work/ci-instances/$a.json"
container="$(docker run --detach --read-only --cap-drop ALL --security-opt no-new-privileges:true --sysctl "net.ipv4.ping_group_range=10001 10001" \
    --tmpfs /tmp --tmpfs /var/lib/status-host:uid=10001,gid=10001,mode=0700 --volume "$work/ci-instances:/etc/status-host/instances:ro" \
    --env StatusHost__Fqdn=status.example.net --publish 127.0.0.1:18080:8080 "$image")"
trap 'docker rm --force "$container" >/dev/null 2>&1; rm -rf "$work"' EXIT
state=""
for _ in $(seq 60); do
    state="$(docker inspect -f '{{.State.Status}}/{{.State.Health.Status}}' "$container")"
    [[ "$state" == "running/healthy" || "$state" == exited/* ]] && break
    sleep 1
done
[[ "$state" == "running/healthy" ]] || { docker logs "$container" >&2; fail "the container is $state"; }
for path in / /health /v1/messages /something; do
    answer="$(curl --silent --header 'Host: uptime.a.example' --write-out '%{http_code} %{size_download}' --output /dev/null "http://127.0.0.1:18080$path")"
    [[ "$answer" == "404 0" ]] || fail "$path answered $answer instead of a bare 404"
done
[[ "$(curl --silent --request POST --header 'Host: status.example.net' --data '{}' --write-out '%{http_code}' --output /dev/null http://127.0.0.1:18080/v1/messages)" == 4* ]] \
    || fail "a message without a signature was accepted"
pass "the container runs without privileges and answers nothing but pages and signed messages"
