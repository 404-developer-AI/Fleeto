#!/usr/bin/env bash
# Deployment self-test, run in CI (and locally where possible):
#   1. bundles install.sh with a throwaway release key and checks the embedded templates,
#   2. serves a signed manifest as a fake GitHub release and checks that install.sh picks the right release, accepts a
#      correctly signed manifest and rejects tampering,
#   3. checks that an unbundled install.sh refuses to verify anything,
#   4. generates the host Caddyfile for two fake instances (and for none), and runs updates, rollbacks and a change of the
#      proxy against stand-ins,
#   5. with Docker: validates both Caddyfiles with the fleeto-caddy image and renders the instance Compose file.
#
# Usage: deploy/ci/test-deploy.sh [--caddy-image <image>]   (without --caddy-image the Docker steps are skipped)
set -Eeuo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
caddy_image=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        --caddy-image) caddy_image="$2"; shift 2 ;;
        *) echo "unknown argument $1" >&2; exit 2 ;;
    esac
done

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
pass() { echo "PASS: $*"; }
fail() { echo "FAIL: $*" >&2; exit 1; }

# --- 1. Bundle with a throwaway key ----------------------------------------------------------------------------------
openssl genpkey -algorithm ed25519 -out "$work/release.key" 2>/dev/null
public_key="$(openssl pkey -in "$work/release.key" -pubout -outform DER | tail -c 32 | base64 | tr -d '\n')"
bash "$repo_root/deploy/ci/bundle-install.sh" --version 9.9.9 --release-public-keys "$public_key" --out "$work/site/install.sh" >/dev/null
grep -qx 'readonly INSTALLER_VERSION="9.9.9"' "$work/site/install.sh" || fail "version not set in bundle"
pass "bundle-install.sh produced a bundle with embedded key and templates"

# --- 2. Fake GitHub release with a signed manifest ------------------------------------------------------------------
sign() { openssl pkeyutl -sign -rawin -inkey "$work/release.key" -in "$1" -out "$1.sig"; }
mkdir -p "$work/site/assets" "$work/site/api" "$work/no-instances" "$work/pre-instance/test-example"
digest="sha256:$(printf '%064d' 7)"
jq -n --arg d "$digest" --arg h "$(sha256sum "$work/site/install.sh" | cut -c1-64)" \
    '{formatVersion: 1, version: "9.9.9", images: {caddy: $d, gateway: $d, signer: $d, tool: $d, web: $d, workers: $d}, installShSha256: $h, rollback: "images"}' \
    >"$work/site/assets/manifest.json"
sign "$work/site/assets/manifest.json"
asset() { jq -n --arg name "$1" '{name: $name, url: ("https://api.github.com/repos/404-developer-AI/Fleeto/releases/assets/" + $name)}'; }
jq -n --argjson a "$(asset manifest.json)" --argjson b "$(asset manifest.json.sig)" '{tag_name: "v9.9.9", assets: [$a, $b]}' \
    >"$work/site/api/release-9.9.9.json"
# Drafts, tags that are not versions and older releases never win; a pre-release only counts on a VPS that runs one.
jq -n '[{tag_name: "v9.9.8", prerelease: false, draft: false}, {tag_name: "v9.9.9", prerelease: false, draft: false},
        {tag_name: "v9.10.0-alpha.1", prerelease: true, draft: false}, {tag_name: "v10.0.0", prerelease: false, draft: true},
        {tag_name: "nightly", prerelease: false, draft: false}]' >"$work/site/api/releases.json"
jq -n '[{tag_name: "v9.9.9-alpha.2", prerelease: true, draft: false}, {tag_name: "v9.9.9-alpha.10", prerelease: true, draft: false}]' \
    >"$work/site/api/pre-releases.json"
printf 'FLEETO_FQDN=test.example\nFLEETO_VERSION=9.9.9-alpha.1\n' >"$work/pre-instance/test-example/instance.conf"

cat >"$work/github.sh" <<'EOF'
source "$SITE/install.sh"
set +e
trap - ERR
# GitHub stand-in: API paths map to files in $SITE; the token is never needed.
ensure_github_credentials() { :; }
github_request() {
    local url="$2" output="$3"
    : >"$output.headers"
    case "$url" in
        *"/releases?per_page=100") cp "$SITE/api/${RELEASE_LIST:-releases.json}" "$output" ;;
        *"/releases/tags/v9.9.9") cp "$SITE/api/release-9.9.9.json" "$output" ;;
        *"/releases/assets/"*) cp "$SITE/assets/${url##*/}" "$output" ;;
        *) printf 404; return 0 ;;
    esac
    printf 200
}
EOF

cat >"$work/verify.sh" <<'EOF'
source "$WORK/github.sh"
resolve_latest_version || exit 10
[[ "$LATEST_VERSION" == "9.9.9" && "$NEWER_PRE_RELEASE" == "9.10.0-alpha.1" ]] || exit 11
( load_manifest 9.9.9 >/dev/null ) || exit 12
load_manifest 9.9.9 >/dev/null
[[ "${MANIFEST_IMAGES[web]}" == "ghcr.io/404-developer-ai/fleeto-web@$DIGEST" ]] || exit 13
[[ "$(sha256_of "$SITE/install.sh")" == "$MANIFEST_INSTALL_SH_SHA256" ]] || exit 14
( load_manifest 9.9.8 >/dev/null 2>&1 ) && exit 15
exit 0
EOF
FLEETO_ROOT="$work/no-instances" WORK="$work" SITE="$work/site" DIGEST="$digest" bash "$work/verify.sh" >/dev/null 2>&1 \
    || fail "install.sh did not accept a correctly signed release (exit $?)"
pass "install.sh picks the newest release from GitHub and accepts its signed manifest"

cat >"$work/pre-release.sh" <<'EOF'
source "$WORK/github.sh"
resolve_latest_version || exit 10
[[ "$LATEST_VERSION" == "$EXPECTED" ]] || { echo "latest $LATEST_VERSION, expected $EXPECTED" >&2; exit 11; }
exit 0
EOF
FLEETO_ROOT="$work/pre-instance" WORK="$work" SITE="$work/site" EXPECTED=9.10.0-alpha.1 bash "$work/pre-release.sh" \
    || fail "a VPS that runs a pre-release does not follow newer pre-releases"
FLEETO_ROOT="$work/no-instances" WORK="$work" SITE="$work/site" RELEASE_LIST=pre-releases.json EXPECTED=9.9.9-alpha.10 bash "$work/pre-release.sh" \
    || fail "without any release install.sh does not offer the newest pre-release"
pass "pre-releases count only on a VPS that runs one or while no release exists"

cat >"$work/versions.sh" <<'EOF'
source "$SITE/install.sh"
set +e
trap - ERR
expect() { if version_lt "$1" "$2"; then r=lower; else r=not-lower; fi; [[ "$r" == "$3" ]] || { echo "$1 vs $2: $r" >&2; exit 1; }; }
expect 0.1.0 0.2.0-alpha.1 lower
expect 0.2.0-alpha.1 0.2.0 lower
expect 0.2.0 0.2.0-alpha.1 not-lower
expect 0.2.0-alpha.1 0.2.0-alpha.2 lower
expect 0.2.0-alpha.2 0.2.0-alpha.10 lower
expect 0.2.0-alpha.9 0.2.0-beta.1 lower
expect 0.2.0-alpha 0.2.0-alpha.1 lower
expect 0.2.0-1 0.2.0-alpha lower
expect 0.2.0-alpha.1 0.2.0-alpha.1 not-lower
expect 0.10.0 0.9.0 not-lower
is_version 0.2.0-alpha.1 || exit 2
! is_version 0.2.0- || exit 3
! is_version '0.2.0-alpha;rm' || exit 4
! is_version 01.2.0 || exit 5
exit 0
EOF
SITE="$work/site" bash "$work/versions.sh" || fail "install.sh compares or validates versions wrongly (exit $?)"
pass "install.sh orders releases and pre-releases by semantic versioning"

cp "$work/site/assets/manifest.json" "$work/manifest.orig"
sed -i 's/"images"/"rollback": "restore", "images"/' "$work/site/assets/manifest.json"
if FLEETO_ROOT="$work/no-instances" WORK="$work" SITE="$work/site" DIGEST="$digest" bash "$work/verify.sh" >/dev/null 2>&1; then
    fail "install.sh accepted a tampered manifest"
fi
cp "$work/manifest.orig" "$work/site/assets/manifest.json"
pass "install.sh rejects a tampered manifest"

# --- 3. Unbundled script refuses ------------------------------------------------------------------------------------
if bash -c "source '$repo_root/deploy/install.sh'; set +e; trap - ERR; (load_release_keys) >/dev/null 2>&1"; then
    fail "the unbundled install.sh (placeholder key) did not refuse"
fi
pass "the unbundled install.sh refuses to verify releases"

# --- 3b. DNS check behind a firewall or NAT -------------------------------------------------------------------------
cat >"$work/dns.sh" <<'EOF'
source "$REPO/deploy/install.sh"
set +e
trap - ERR
detected_host_addresses() { printf '172.16.10.81\n172.32.0.178\n'; }
resolve_addresses() {
    case "$1" in
        rmm.nat.example | agents.rmm.nat.example) printf '172.32.0.189\n' ;;
        rmm.half.example) printf '172.32.0.189\n' ;;
        rmm.own.example | agents.rmm.own.example) printf '172.32.0.178\n' ;;
    esac
}
case "$CASE" in
    own) ( check_dns rmm.own.example ) >/dev/null 2>&1 || exit 20 ;;
    unconfirmed) ( check_dns rmm.nat.example </dev/null ) >/dev/null 2>&1 && exit 21 ;;
    answered)
        # The operator answers the question on stdin: once for the address both names use, then it is stored.
        is_interactive() { true; }
        ensure_fleeto_root() { :; }
        ( check_dns rmm.nat.example <<<"y" ) >/dev/null 2>&1 || exit 26
        grep -qx '172.32.0.189' "$FLEETO_ROOT/public-addresses" || exit 27
        ( check_dns rmm.nat.example </dev/null ) >/dev/null 2>&1 || exit 28
        ;;
    stored)
        printf '172.32.0.189\n' >"$FLEETO_ROOT/public-addresses"
        ( check_dns rmm.nat.example ) >/dev/null 2>&1 || exit 22
        output="$( ( check_dns rmm.half.example ) 2>&1 )" && exit 23
        grep -q 'agents.rmm.half.example has no A or AAAA record' <<<"$output" || exit 24
        grep -qE 'agents.rmm.half.example +A +172.32.0.189' <<<"$output" || exit 25
        ;;
esac
exit 0
EOF
for case in own unconfirmed answered stored; do
    mkdir -p "$work/dns-$case"
    FLEETO_ROOT="$work/dns-$case" REPO="$repo_root" CASE="$case" bash "$work/dns.sh" </dev/null \
        || fail "DNS check behind NAT, case $case (exit $?)"
done
pass "the DNS check accepts a forwarded public address only once it is confirmed, and suggests it for missing records"

# --- 3c. Network MTU ------------------------------------------------------------------------------------------------
cat >"$work/mtu.sh" <<'EOF'
source "$REPO/deploy/install.sh"
set +e
trap - ERR
mkdir -p "$FLEETO_ROOT/mtu-example"
printf 'NETWORK_MTU=1400\n' >"$FLEETO_ROOT/mtu-example/instance.conf"
# Docker stand-in: the networks report the MTU in $NETWORK_OPTION ("" when a network has no MTU option).
docker() {
    [[ "$1 $2" == "network inspect" ]] || return 1
    [[ "${!#}" == *_egress && -n "$NO_EGRESS" ]] && return 1
    printf '%s\n' "$NETWORK_OPTION"
}
case "$CASE" in
    same) NETWORK_OPTION=1400 instance_networks_diverge mtu-example && exit 30 ;;
    default) NETWORK_OPTION="<no value>" instance_networks_diverge mtu-example || exit 31 ;;
    missing) NETWORK_OPTION=1400 NO_EGRESS=1 instance_networks_diverge mtu-example && exit 32 ;;
    unset)
        printf 'FLEETO_FQDN=mtu.example\n' >"$FLEETO_ROOT/mtu-example/instance.conf"
        NETWORK_OPTION="" instance_networks_diverge mtu-example && exit 33
        ;;
esac
mtu="$(host_network_mtu)"
[[ "$mtu" =~ ^[0-9]+$ ]] && ((mtu >= 1280 && mtu <= 1500)) || exit 34
exit 0
EOF
for case in same default missing unset; do
    mkdir -p "$work/mtu-$case"
    FLEETO_ROOT="$work/mtu-$case" REPO="$repo_root" CASE="$case" bash "$work/mtu.sh" || fail "network MTU check, case $case (exit $?)"
done
pass "install.sh detects the uplink MTU and recreates instance networks only when their MTU differs"

# --- 3c2. Edge subnet -----------------------------------------------------------------------------------------------
# Docker stand-in: the edge network reports $EDGE_ACTUAL as its subnet; other inspections report MTU 1500; `network ls` lists
# one network whose subnet is $DOCKER_SUBNET. ip is a stand-in that reports $HOST_ROUTE.
cat >"$work/edge.sh" <<'EOF'
source "$REPO/deploy/install.sh"
set +e
trap - ERR
docker() {
    case "$*" in
        "network ls -q") printf 'n1\n' ;;
        *IPAM*"fleeto-edge-example_edge") [[ -n "$EDGE_ACTUAL" ]] || return 1; printf '%s\n' "$EDGE_ACTUAL" ;;
        *IPAM*" n1") printf '%s\n' "$DOCKER_SUBNET" ;;
        *Internal*"_egress") printf '%s\n' "$EGRESS_INTERNAL" ;;
        "network inspect"*) printf '1500\n' ;;
        *) return 1 ;;
    esac
}
# The unreachable route is the one install.sh adds itself.
ip() { printf 'default via 203.0.113.1 dev eth0\nunreachable 10.211.0.0/16 metric 4294967295\n%s dev eth0 proto kernel scope link\n' "$HOST_ROUTE"; }
mkdir -p "$FLEETO_ROOT/edge-example" "$FLEETO_ROOT/other-example"
printf 'EDGE_SUBNET=10.211.0.0/24\n' >"$FLEETO_ROOT/other-example/instance.conf"
case "$CASE" in
    allocate)
        # 10.211.0 is held by another instance, 10.211.1 is a Docker network, 10.211.2 and 10.211.3 lie in a host route: the first free is 10.211.4.
        subnet="$(DOCKER_SUBNET=10.211.1.0/24 HOST_ROUTE=10.211.2.0/23 allocate_edge_subnet edge-example)"
        [[ "$subnet" == 10.211.4.0/24 ]] || { echo "allocated $subnet" >&2; exit 40; }
        ;;
    keep)
        [[ "$(DOCKER_SUBNET=10.211.9.0/24 HOST_ROUTE=10.0.0.0/8 allocate_edge_subnet edge-example 10.211.9.0/24)" == 10.211.9.0/24 ]] || exit 41
        ;;
    invalid)
        [[ "$(DOCKER_SUBNET=172.17.0.0/16 HOST_ROUTE=192.0.2.0/24 allocate_edge_subnet edge-example 10.211.999.0/24)" == 10.211.1.0/24 ]] || exit 42
        ;;
    same)
        printf 'EDGE_SUBNET=10.211.5.0/24\n' >"$FLEETO_ROOT/edge-example/instance.conf"
        EDGE_ACTUAL=10.211.5.0/24 instance_networks_diverge edge-example && exit 43
        ;;
    older)
        # An instance from before 0.9.0: its edge network has a subnet from Docker's pool.
        printf 'EDGE_SUBNET=10.211.5.0/24\n' >"$FLEETO_ROOT/edge-example/instance.conf"
        EDGE_ACTUAL=10.210.3.0/24 instance_networks_diverge edge-example || exit 44
        ;;
    rollback)
        # Rolled back to a configuration without EDGE_SUBNET while the network still has the fixed subnet.
        printf 'FLEETO_FQDN=edge.example\n' >"$FLEETO_ROOT/edge-example/instance.conf"
        EDGE_ACTUAL=10.211.5.0/24 instance_networks_diverge edge-example || exit 45
        EDGE_ACTUAL=10.210.3.0/24 instance_networks_diverge edge-example && exit 46
        ;;
    absent)
        printf 'EDGE_SUBNET=10.211.5.0/24\n' >"$FLEETO_ROOT/edge-example/instance.conf"
        EDGE_ACTUAL="" instance_networks_diverge edge-example && exit 47
        ;;
    rehearsal)
        # A rehearsal of a restore whose workers could still reach the outside gets its networks anew; a real instance never changes.
        printf 'EDGE_SUBNET=10.211.5.0/24\nREHEARSAL=true\n' >"$FLEETO_ROOT/edge-example/instance.conf"
        EDGE_ACTUAL=10.211.5.0/24 EGRESS_INTERNAL=false instance_networks_diverge edge-example || exit 58
        EDGE_ACTUAL=10.211.5.0/24 EGRESS_INTERNAL=true instance_networks_diverge edge-example && exit 59
        printf 'EDGE_SUBNET=10.211.5.0/24\nREHEARSAL=false\n' >"$FLEETO_ROOT/edge-example/instance.conf"
        EDGE_ACTUAL=10.211.5.0/24 EGRESS_INTERNAL=false instance_networks_diverge edge-example && exit 60
        ( parse_args --rehearsal ) >/dev/null 2>&1 && exit 61
        ( parse_args --rehearsal --all ) >/dev/null 2>&1 && exit 62
        ( parse_args --fqdn rmm.b.example --rehearsal && $ARG_REHEARSAL ) >/dev/null 2>&1 || exit 63
        ;;
    overlap)
        ipv4_networks_overlap 10.211.2.0/24 10.211.0.0/22 || exit 48
        ipv4_networks_overlap 10.211.4.0/24 10.211.0.0/22 && exit 49
        ipv4_networks_overlap 10.211.4.0/24 0.0.0.0/0 || exit 50
        ipv4_networks_overlap 10.211.4.7 10.211.4.0/24 || exit 51
        ipv4_networks_overlap 10.211.4.0/24 fe80::/64 && exit 52
        ;;
    allow)
        is_ip_address 203.0.113.7 || exit 53
        is_ip_address 2001:db8::7 || exit 54
        is_ip_address 203.0.113.256 && exit 55
        is_ip_address "203.0.113.7'; DROP TABLE x; --" && exit 56
        is_ip_address 203.0.113.0/24 && exit 57
        ;;
esac
exit 0
EOF
for case in allocate keep invalid same older rollback absent rehearsal overlap allow; do
    mkdir -p "$work/edge-$case"
    FLEETO_ROOT="$work/edge-$case" REPO="$repo_root" CASE="$case" bash "$work/edge.sh" || fail "edge subnet, case $case (exit $?)"
done
pass "install.sh gives every instance a fixed edge subnet that clashes with nothing, and recreates networks when it differs"

# --- 3d. Which release may be installed ------------------------------------------------------------------------------
cat >"$work/older.sh" <<'EOF'
source "$SITE/install.sh"
set +e
trap - ERR
mkdir -p "$FLEETO_ROOT/rmm-a-example" "$FLEETO_ROOT/caddy"
printf 'FLEETO_FQDN=rmm.a.example\nFLEETO_VERSION=9.9.9\n' >"$FLEETO_ROOT/rmm-a-example/instance.conf"
refused() { ( refuse_older_release "$1" ) >/dev/null 2>&1 && exit "$2"; return 0; }
allowed() { ( refuse_older_release "$1" ) >/dev/null 2>&1 || exit "$2"; }
# The list of releases names an older one than this script; only a version typed by hand may be older.
refused 9.9.8 1
allowed 9.9.9 2
ARG_VERSION=9.9.8
allowed 9.9.8 3
ARG_FQDN=rmm.a.example
refused 9.9.8 4
ARG_FQDN=""
printf 'CADDY_RELEASE=9.9.9\n' >"$FLEETO_ROOT/caddy/caddy.conf"
refused 9.9.8 5
# The lowest version that runs on the schema of the release.
MANIFEST_ROLLBACK=images; MANIFEST_MINIMUM_VERSION=9.9.5
[[ "$(rollback_mode_for 9.9.4)" == restore && "$(rollback_mode_for 9.9.5)" == images ]] || exit 6
MANIFEST_MINIMUM_VERSION=""
[[ "$(rollback_mode_for 9.9.4)" == images ]] || exit 7
# Two names with one instance name, and a name that is the agent address of another instance.
for fqdn in rmm-a.example agents.rmm.a.example; do ( refuse_conflicting_fqdn "$fqdn" ) >/dev/null 2>&1 && exit 8; done
( refuse_conflicting_fqdn rmm.a.example && refuse_conflicting_fqdn rmm.b.example ) >/dev/null 2>&1 || exit 9
( require_instance rmm-a.example ) >/dev/null 2>&1 && exit 10
( require_instance rmm.a.example ) >/dev/null 2>&1 || exit 11
# The answer of a web service is only used as far as it is an address.
detected_host_addresses() { printf '203.0.113.5\n<html>10.0.0.1</html>\n* A 1\n2001:DB8::5\n999.1.1.1\n203.0.113.5 A=1\n:::::\nfe80::12345\n'; }
[[ "$(host_addresses | tr '\n' ' ')" == "2001:db8::5 203.0.113.5 " ]] || exit 12
exit 0
EOF
mkdir -p "$work/older"
FLEETO_ROOT="$work/older" SITE="$work/site" bash "$work/older.sh" </dev/null || fail "which release may be installed (exit $?)"
pass "an older release, a clashing name and an answer that is no address are refused"

# A key file with a second key: apt would trust both.
cat >"$work/docker-key.sh" <<'EOF'
source "$REPO/deploy/install.sh"
set +e
trap - ERR
docker() { return 1; }
systemctl() { :; }
download() { printf 'keys' >"$2"; }
install() { [[ "${*: -1}" == /etc/* ]] && exit 90; command install -d "${*: -1}"; }
gpg() {
    [[ "$*" == *--show-keys* ]] || exit 91
    printf 'pub:x\nfpr:::::::::%s:\n' "$DOCKER_APT_KEY_FINGERPRINT"
    [[ -z "$SECOND" ]] || printf 'pub:x\nfpr:::::::::OTHER:\n'
}
( ensure_docker ) >/dev/null 2>&1
exit $?
EOF
status=0; SECOND="" REPO="$repo_root" FLEETO_ROOT="$work/older" bash "$work/docker-key.sh" || status=$?
[[ "$status" == 90 ]] || fail "the right repository key of Docker was refused ($status)"
status=0; SECOND=yes REPO="$repo_root" FLEETO_ROOT="$work/older" bash "$work/docker-key.sh" || status=$?
[[ "$status" == 1 ]] || fail "a repository key file with two keys was trusted ($status)"
pass "a repository key file with a second key is refused"

# --- 3d2. Updates that stop halfway ----------------------------------------------------------------------------------
# Everything that needs a server is a stand-in; what counts is which backup a rollback uses and what is written when.
cat >"$work/update.sh" <<'EOF'
source "$REPO/deploy/install.sh"
set +e
trap - ERR
install() { local args=() skip=false a; for a in "$@"; do if $skip; then skip=false; elif [[ "$a" == -o || "$a" == -g ]]; then skip=true; else args+=("$a"); fi; done; command install "${args[@]}"; }
chown() { :; }
ip() { :; }
log() { printf '%s\n' "$*" >>"$CALLS"; }
for f in ask_to_announce wait_for_postgres require_space_for_update pull_release_images create_instance_directories generate_instance_secrets \
    announce_update_start announce_update_end write_instance_templates ensure_query_statistics renew_role_passwords remove_wal_archiving \
    remove_unused_release_images show_unhealthy_logs recreate_networks_if_diverged confirm ensure_caddy; do eval "$f() { :; }"; done
instance_networks_diverge() { return 1; }
allocate_edge_subnet() { printf '10.211.5.0/24'; }
backup_database() { LAST_BACKUP_FILE="$dir/backups/pre-update-fresh.dump"; printf 'fresh' >"$LAST_BACKUP_FILE"; }
run_migrator() { [[ -f "$dir/state/update.conf" ]] || exit 80; [[ "${INTERRUPT:-}" != yes ]] || exit 81; [[ "${FAIL:-}" != migrate ]]; }
dc_instance() { log "compose ${*:2:2}"; }
update_caddy_routes() { log "routes $(service_address "$dir/instance.conf" web)"; }
wait_for_instance_health() { log health; [[ "${FAIL:-}" != health || "$(conf_get "$dir/instance.conf" FLEETO_STATE)" == rolled-back ]]; }
restore_database() { log "restore $(basename "$2")"; [[ "${FAIL_RESTORE:-}" != yes ]]; }
dir="$FLEETO_ROOT/rmm-a-example"
mkdir -p "$dir/postgres" "$dir/state" "$dir/backups" "$dir/release"
touch "$dir/state/role-passwords-renewed"
printf 'FLEETO_FQDN=rmm.a.example\nFLEETO_VERSION=9.9.8\nFLEETO_STATE=ok\nWEB_PORT=20000\nAGENT_PORT=20001\nWEB_MEMORY_LIMIT=5g\n' >"$dir/instance.conf"
printf 'services: {}\n' >"$dir/compose.yml"
make_work_dir
MANIFEST_VERSION=9.9.9 MANIFEST_ROLLBACK=restore
for i in caddy gateway signer tool web workers; do MANIFEST_IMAGES[$i]="image/$i"; done
printf '{}' >"$WORK_DIR/manifest-9.9.9.json"; printf 's' >"$WORK_DIR/manifest-9.9.9.json.sig"; printf 'i' >"$WORK_DIR/manifest-9.9.9.json.installsig"
update() { ( update_instance rmm-a-example "${1:-9.9.9}" ) >/dev/null 2>&1; }
calls() { tr '\n' ',' <"$CALLS"; : >"$CALLS"; }
: >"$CALLS"
case "$CASE" in
    finished)
        update || exit 1
        # The proxy learns the new address before the health check, and nothing is left for a later run.
        [[ "$(calls)" == *"compose up -d,routes 10.211.5.10:8080,health,"* ]] || exit 2
        [[ ! -e "$dir/state/update.conf" ]] || exit 3
        grep -qx 'GATEWAY_ADDRESS=10.211.5.11' "$dir/instance.conf" && ! grep -q '_PORT=' "$dir/instance.conf" || exit 4
        grep -qx 'WEB_MEMORY_LIMIT=5g' "$dir/instance.conf" && grep -qx 'SIGNER_MEMORY_LIMIT=512m' "$dir/instance.conf" || exit 5
        grep -qx 'REHEARSAL=false' "$dir/instance.conf" || exit 142
        [[ "$(cat "$dir/release/manifest.json.installsig")" == i ]] || exit 6
        rm "$WORK_DIR/manifest-9.9.9.json.installsig"
        write_release_manifest "$dir" && [[ ! -e "$dir/release/manifest.json.installsig" ]] || exit 7
        ;;
    interrupted)
        printf 'original' >"$dir/backups/pre-update-first.dump"
        backup_first() { LAST_BACKUP_FILE="$dir/backups/pre-update-first.dump"; }
        ( backup_database() { backup_first; }; INTERRUPT=yes update ) && exit 10
        [[ "$(conf_get "$dir/instance.conf" FLEETO_STATE)" == updating && "$(update_record rmm-a-example BACKUP)" == *first.dump ]] || exit 11
        # An older release than the one whose migrations may have run is refused.
        update 9.9.8 && exit 12
        : >"$CALLS"
        FAIL=health update && exit 13
        [[ "$(calls)" == *"restore pre-update-first.dump,"* ]] || exit 14
        [[ -f "$dir/backups/pre-update-fresh.dump" && ! -e "$dir/state/update.conf" ]] || exit 15
        ;;
    restore-failed)
        FAIL=migrate FAIL_RESTORE=yes update && exit 20
        [[ "$(update_record rmm-a-example BACKUP)" == "$dir/backups/kept/pre-update-fresh.dump" ]] || exit 21
        ;;
    images)
        MANIFEST_ROLLBACK=images
        FAIL=health update && exit 30
        [[ "$(calls)" == *",routes 127.0.0.1:20000,health," ]] || exit 31
        # The schema stays, the backup is no longer the way back.
        [[ "$(update_record rmm-a-example SCHEMA_VERSION)" == 9.9.9 && -z "$(update_record rmm-a-example BACKUP)" ]] || exit 32
        update 9.9.8 && exit 33
        update || exit 34
        ;;
    rotation)
        unset -f backup_database
        source <(sed -n '/^backup_database() {/,/^}/p' "$REPO/deploy/install.sh")
        dc_instance() { printf 'PGDMP'; }
        for n in 1 2 3 4 5 6 7 8; do printf 'x' >"$dir/backups/pre-update-$n.dump"; touch -d "2026-01-0$n" "$dir/backups/pre-update-$n.dump"; done
        write_update_record rmm-a-example 9.9.9 "$dir/backups/pre-update-1.dump"
        backup_database rmm-a-example pre-update-new >/dev/null 2>&1
        [[ -f "$dir/backups/pre-update-1.dump" && ! -f "$dir/backups/pre-update-2.dump" && -f "$LAST_BACKUP_FILE" ]] || exit 40
        [[ "$(find "$dir/backups" -name '*.dump' | wc -l)" -eq $((PRE_UPDATE_BACKUPS_KEPT + 1)) ]] || exit 41
        ;;
esac
exit 0
EOF
for case in finished interrupted restore-failed images rotation; do
    mkdir -p "$work/update-$case"
    FLEETO_ROOT="$work/update-$case" CALLS="$work/update-$case.calls" REPO="$repo_root" CASE="$case" bash "$work/update.sh" </dev/null \
        || fail "an update that stops halfway, case $case (exit $?)"
done
pass "an interrupted update goes back to the backup from before its migrations, and the proxy follows the addresses at once"

# --- 3d3. The host proxy ----------------------------------------------------------------------------------------------
cat >"$work/proxy.sh" <<'EOF'
source "$REPO/deploy/install.sh"
set +e
trap - ERR
install() { local args=() skip=false a; for a in "$@"; do if $skip; then skip=false; elif [[ "$a" == -o || "$a" == -g ]]; then skip=true; else args+=("$a"); fi; done; command install "${args[@]}"; }
chown() { :; }
pull_image() { :; }
caddy_adapt() { return "${ADAPT_STATUS:-0}"; }
# The proxy runs the image of caddy.conf after `up`; $BROKEN never becomes healthy.
docker() {
    case "$*" in
        *" up -d"*) conf_get "$CADDY_DIR/caddy.conf" CADDY_IMAGE >"$FLEETO_ROOT/running" ;;
        "inspect -f {{.Config.Image}}"*) printf '%s running/%s\n' "$(cat "$FLEETO_ROOT/running" 2>/dev/null)" "$(healthy && echo healthy || echo unhealthy)" ;;
    esac
}
healthy() { [[ "$(cat "$FLEETO_ROOT/running" 2>/dev/null)" != "${BROKEN:-none}" ]]; }
wait_for_container_health() { healthy; }
MANIFEST_IMAGES[caddy]=image/one
( ensure_caddy 9.9.8 ) >/dev/null 2>&1 || exit 1
[[ "$(cat "$FLEETO_ROOT/running")" == image/one ]] || exit 2
MANIFEST_IMAGES[caddy]=image/two
printf 'old compose' >"$CADDY_DIR/compose.yml"; printf 'old routes' >"$CADDY_DIR/config/Caddyfile"
( ADAPT_STATUS=1; ensure_caddy 9.9.9 ) >/dev/null 2>&1 && exit 3
[[ "$(conf_get "$CADDY_DIR/caddy.conf" CADDY_RELEASE)" == 9.9.8 ]] || exit 4
# A new proxy that does not start: image, compose.yml and Caddyfile go back together.
( BROKEN=image/two; ensure_caddy 9.9.9 ) >/dev/null 2>&1 && exit 5
[[ "$(conf_get "$CADDY_DIR/caddy.conf" CADDY_RELEASE)" == 9.9.8 && "$(cat "$FLEETO_ROOT/running")" == image/one ]] || exit 6
[[ "$(cat "$CADDY_DIR/compose.yml")" == "old compose" && "$(cat "$CADDY_DIR/config/Caddyfile")" == "old routes" ]] || exit 7
( ensure_caddy 9.9.9 ) >/dev/null 2>&1 || exit 8
grep -q '127.0.0.1:1020 {' "$CADDY_DIR/config/Caddyfile" || exit 9
# caddy.conf names the release, but an earlier run stopped before the container was replaced.
printf 'image/one' >"$FLEETO_ROOT/running"
( ensure_caddy 9.9.9 ) >/dev/null 2>&1 || exit 10
[[ "$(cat "$FLEETO_ROOT/running")" == image/two ]] || exit 11
exit 0
EOF
mkdir -p "$work/proxy"
FLEETO_ROOT="$work/proxy" REPO="$repo_root" bash "$work/proxy.sh" </dev/null || fail "changing the host proxy (exit $?)"
pass "a new host proxy that does not start gives way to the one before it, and a half finished change is finished"

# --- 3e. Restore and disk space before an update --------------------------------------------------------------------
# Docker is a stand-in: psql input goes to $SQL, every call to $CALLS. A failed restore must never touch the instance database.
cat >"$work/restore.sh" <<'EOF'
source "$REPO/deploy/install.sh"
set +e
trap - ERR
install() { local args=() skip=false a; for a in "$@"; do if $skip; then skip=false; elif [[ "$a" == -o || "$a" == -g ]]; then skip=true; else args+=("$a"); fi; done; command install "${args[@]}"; }
docker() {
    printf '%s\n' "$*" >>"$CALLS"
    case "$*" in
        info*) printf '%s\n' "$FLEETO_ROOT" ;;
        *"ps -q postgres"*) printf 'postgres-container\n' ;;
        *"pg_restore --list"*) cat >/dev/null; return "${LIST_STATUS:-0}" ;;
        *"pg_restore --username"*) cat >/dev/null; return "${RESTORE_STATUS:-0}" ;;
        *"pg_database_size"*) printf '%s\n' "${DB_BYTES-1048576}" ;;
        *"exec -T postgres psql"*" -c "*) ;;
        *"exec -T postgres psql"*) cat >>"$SQL" ;;
    esac
    return 0
}
wait_for_container_health() { return "${HEALTH_STATUS:-0}"; }
df() { printf 'Filesystem 1024-blocks Used Available Capacity Mounted\n/dev/test 100000000 1 %s 1%% /\n' "${FREE_KB:-100000000}"; }
instance=rmm-a-example
dir="$FLEETO_ROOT/$instance"
mkdir -p "$dir/backups" "$dir/state/previous/postgres"
printf 'FLEETO_INSTANCE=rmm-a-example\nFLEETO_FQDN=rmm.a.example\nFLEETO_VERSION=9.9.8\nFLEETO_STATE=updating\nWEB_PORT=20000\nAGENT_PORT=20001\n' >"$dir/instance.conf"
cp "$dir/instance.conf" "$dir/state/previous/instance.conf"
printf 'services: {}\n' >"$dir/compose.yml"
cp "$dir/compose.yml" "$dir/state/previous/compose.yml"
backup="$dir/backups/pre-update-9.9.8-to-9.9.9-20260916T000000Z.dump"
printf 'PGDMP' >"$backup"
: >"$SQL"

case "$CASE" in
    restored)
        restore_database "$instance" "$backup" >/dev/null 2>&1 || exit 90
        grep -q 'CREATE DATABASE fleeto_restore' "$SQL" || exit 91
        grep -q 'ALTER DATABASE fleeto_restore RENAME TO fleeto;' "$SQL" || exit 92
        # The restore goes into the new database, and the swap comes after it.
        grep -q 'pg_restore --username=postgres --dbname=fleeto_restore' "$CALLS" || exit 93
        grep -q 'DROP DATABASE IF EXISTS fleeto_replaced WITH (FORCE);' "$CALLS" || exit 94
        grep -Eq '^DROP DATABASE (IF EXISTS )?fleeto( |;)' "$SQL" && exit 95
        ;;
    failed)
        RESTORE_STATUS=1 restore_database "$instance" "$backup" >/dev/null 2>&1 && exit 100
        grep -q 'RENAME TO' "$SQL" && exit 101
        grep -q 'DROP DATABASE IF EXISTS fleeto_restore WITH (FORCE);' "$CALLS" || exit 102
        ;;
    unreadable)
        LIST_STATUS=1 restore_database "$instance" "$backup" >/dev/null 2>&1 && exit 110
        [[ -s "$SQL" ]] && exit 111
        ;;
    unhealthy)
        HEALTH_STATUS=1 restore_database "$instance" "$backup" >/dev/null 2>&1 && exit 120
        grep -q 'psql\|pg_restore' "$CALLS" && exit 121
        ;;
    space)
        # 1 GiB database: two copies plus the 2 GiB margin plus the backup is 5 GiB.
        ( DB_BYTES=$((1024 * 1024 * 1024)) FREE_KB=$((4 * 1024 * 1024)) require_space_for_update "$instance" ) >/dev/null 2>&1 && exit 130
        ( DB_BYTES=$((1024 * 1024 * 1024)) FREE_KB=$((6 * 1024 * 1024)) require_space_for_update "$instance" ) >/dev/null 2>&1 || exit 131
        ( DB_BYTES="" require_space_for_update "$instance" ) >/dev/null 2>&1 && exit 132
        # Leftovers of an earlier restore are dropped, the replaced database only while the instance database is valid.
        grep -q "datname = 'fleeto' AND datconnlimit <> -2" "$SQL" || exit 133
        ;;
    rollback)
        ( RESTORE_STATUS=1 rollback_instance "$instance" 9.9.8 9.9.9 restore "$backup" "the migrations failed" ) >/dev/null 2>&1 && exit 140
        grep -qx 'FLEETO_STATE=rollback-failed' "$dir/instance.conf" || exit 141
        [[ -f "$dir/backups/kept/$(basename "$backup")" && ! -e "$backup" ]] || exit 142
        grep -q 'restoring the pre-update backup failed' "$dir/state/history.log" || exit 143
        ;;
esac
exit 0
EOF
for case in restored failed unreadable unhealthy space rollback; do
    mkdir -p "$work/restore-$case/fleeto"
    FLEETO_ROOT="$work/restore-$case/fleeto" CALLS="$work/restore-$case/calls" SQL="$work/restore-$case/sql" \
        REPO="$repo_root" CASE="$case" bash "$work/restore.sh" </dev/null || fail "restore and disk space, case $case (exit $?)"
done
pass "install.sh checks disk space before an update and replaces the database only after a complete restore"

# --- 3e2. Announcing an update on the status pages -------------------------------------------------------------------
cat >"$work/announce.sh" <<'EOF'
source "$REPO/deploy/install.sh"
set +e
trap - ERR
dc_instance() { printf 'workers-container\n'; }
timeout() { shift; "$@"; }
docker() {
    printf '%s\n' "${*: -1}" >>"$CALLS"
    case "${*: -1}" in
        check) printf 'Status pages are published.\nThe status host needs an update.\n'; return "${CHECK_STATUS:-0}" ;;
        start) return "${START_STATUS:-0}" ;;
    esac
}
announce() { ask_to_announce a a.example "$1" && announce_update_start a; }
calls() { tr '\n' ' ' <"$CALLS"; : >"$CALLS"; }
mkdir -p "$FLEETO_ROOT/a"
printf 'FLEETO_VERSION=0.9.0\n' >"$FLEETO_ROOT/a/instance.conf"
: >"$CALLS"
# An older fleeto-workers would start its loops on a command it does not know: it is never called.
ARG_ANNOUNCE=true announce 0.9.0-alpha.31 >/dev/null 2>&1
[[ -z "$(calls)" ]] || exit 1
ARG_ANNOUNCE=false announce 0.9.0 >/dev/null 2>&1
[[ -z "$(calls)" ]] || exit 2
# Without a terminal and without an option nothing is announced.
announce 0.9.0 >/dev/null 2>&1
[[ "$(calls)" == "check " && "$UPDATE_ANNOUNCED" == false ]] || exit 3
CHECK_STATUS=3; ARG_ANNOUNCE=true
announce 0.9.0 >/dev/null 2>&1
[[ "$(calls)" == "check " ]] || exit 4
CHECK_STATUS=0; START_STATUS=1
announce 0.9.0 >/dev/null 2>&1 || exit 5
[[ "$(calls)" == "check start " && "$UPDATE_ANNOUNCED" == false ]] || exit 6
START_STATUS=0
announce 0.9.0 >/dev/null 2>&1
[[ "$UPDATE_ANNOUNCED" == true ]] || exit 7
calls >/dev/null
text="$(announce_update_end a 2>&1)"
[[ "$(calls)" == "end check " && "$text" == *"The status host needs an update."* ]] || exit 8
exit 0
EOF
mkdir -p "$work/announce-root"
FLEETO_ROOT="$work/announce-root" CALLS="$work/announce-calls" REPO="$repo_root" bash "$work/announce.sh" </dev/null || fail "announcing an update (exit $?)"
pass "an update is announced only when asked for, never fails on it, and always ends the announcement"

# --- 3f. Images of earlier releases ---------------------------------------------------------------------------------
# Docker is a script on PATH (xargs calls the binary, not a function); every removal goes to $CALLS. Only a Fleeto image that no
# instance, previous configuration, host proxy or container refers to is removed, once.
mkdir -p "$work/prune/bin" "$work/prune/fleeto/rmm-a-example/state/previous" "$work/prune/fleeto/caddy"
cat >"$work/prune/bin/docker" <<'EOF'
#!/usr/bin/env bash
registry="ghcr.io/404-developer-ai"
case "$*" in
    "image inspect --format {{.Id}} $registry/fleeto-web@sha256:new") echo sha256:web-new ;;
    "image inspect --format {{.Id}} $registry/fleeto-web@sha256:old") echo sha256:web-old ;;
    "image inspect --format {{.Id}} $registry/fleeto-caddy@sha256:one") echo sha256:caddy-one ;;
    "image inspect "*) exit 1 ;;
    "ps --all --quiet --no-trunc") echo container-1 ;;
    "inspect --format {{.Image}} container-1") echo sha256:workers-running ;;
    "image ls --no-trunc --format "*)
        printf '%s\n' "$registry/fleeto-web sha256:web-new" "$registry/fleeto-web sha256:web-old" "$registry/fleeto-web sha256:web-older" \
            "$registry/fleeto-web sha256:web-older" "$registry/fleeto-workers sha256:workers-running" "$registry/fleeto-caddy sha256:caddy-one" \
            "timescale/timescaledb sha256:postgres" "example/other sha256:other" ;;
    "image rm "*) echo "$*" >>"$CALLS" ;;
esac
exit 0
EOF
chmod +x "$work/prune/bin/docker"
printf 'WEB_IMAGE=ghcr.io/404-developer-ai/fleeto-web@sha256:new\nPOSTGRES_IMAGE=timescale/timescaledb:2.30.0-pg17@sha256:pg\n' \
    >"$work/prune/fleeto/rmm-a-example/instance.conf"
printf 'WEB_IMAGE=ghcr.io/404-developer-ai/fleeto-web@sha256:old\n' >"$work/prune/fleeto/rmm-a-example/state/previous/instance.conf"
printf 'CADDY_RELEASE=9.9.9\nCADDY_IMAGE=ghcr.io/404-developer-ai/fleeto-caddy@sha256:one\n' >"$work/prune/fleeto/caddy/caddy.conf"
: >"$work/prune/calls"
PATH="$work/prune/bin:$PATH" FLEETO_ROOT="$work/prune/fleeto" CALLS="$work/prune/calls" \
    REPO="$repo_root" bash -c 'source "$REPO/deploy/install.sh"; remove_unused_release_images' </dev/null >/dev/null \
    || fail "removing images of earlier releases failed (exit $?)"
[[ "$(cat "$work/prune/calls")" == "image rm sha256:web-older" ]] \
    || fail "removing images of earlier releases removed: $(tr '\n' ' ' <"$work/prune/calls")"
pass "install.sh removes only the release images nothing refers to any more"

# --- 4. Caddyfile generation -----------------------------------------------------------------------------------------
mkdir -p "$work/root/rmm-a-example" "$work/root/rmm-b-example" "$work/empty" "$work/caddy-two" "$work/caddy-empty"
printf 'FLEETO_INSTANCE=rmm-a-example\nFLEETO_FQDN=rmm.a.example\nEDGE_SUBNET=10.211.7.0/24\nFIXED_ADDRESSES=true\nWEB_ADDRESS=10.211.7.10\nGATEWAY_ADDRESS=10.211.7.11\n' >"$work/root/rmm-a-example/instance.conf"
# An instance on a release from before 0.9.1: ports on 127.0.0.1, and from before 0.3.0 no relay port, so no relay route.
printf 'FLEETO_INSTANCE=rmm-b-example\nFLEETO_FQDN=rmm.b.example\nWEB_PORT=20002\nAGENT_PORT=20003\n' >"$work/root/rmm-b-example/instance.conf"
FLEETO_ROOT="$work/root" bash -c "source '$repo_root/deploy/install.sh'; generate_caddyfile" >"$work/caddy-two/Caddyfile"
FLEETO_ROOT="$work/empty" bash -c "source '$repo_root/deploy/install.sh'; generate_caddyfile" >"$work/caddy-empty/Caddyfile"
grep -q 'tls sni agents.rmm.b.example' "$work/caddy-two/Caddyfile" || fail "SNI route missing"
grep -q 'proxy 127.0.0.1:20003 ' "$work/caddy-two/Caddyfile" || fail "gateway upstream missing"
grep -q 'proxy 10.211.7.11:8443 ' "$work/caddy-two/Caddyfile" || fail "the gateway is not reached on its own address"
grep -q '^[[:space:]]*protocols h1 h2$' "$work/caddy-two/Caddyfile" || fail "HTTP/3 is not switched off"
for limit in 'read_header 15s' 'read_body 1h' 'read_body_idle 1m' 'write 1h' 'write_idle 1m'; do
    grep -q "^[[:space:]]*$limit$" "$work/caddy-two/Caddyfile" || fail "the time limit '$limit' is missing"
done
[[ "$(grep -c 'half_close_timeout 10s' "$work/caddy-two/Caddyfile")" == 2 ]] || fail "an agent route has no limit for half closed connections"
grep -q 'proxy_protocol v2' "$work/caddy-two/Caddyfile" || fail "PROXY protocol towards the gateway missing"
grep -q 'reverse_proxy 10.211.7.10:8080$' "$work/caddy-two/Caddyfile" || fail "web upstream missing"
grep -qF 'handle /relay/* {' "$work/caddy-two/Caddyfile" || fail "remote session relay route missing"
grep -q 'reverse_proxy 10.211.7.11:8082$' "$work/caddy-two/Caddyfile" || fail "remote session relay upstream missing"
[[ "$(grep -cF 'handle /relay/' "$work/caddy-two/Caddyfile")" -eq 1 ]] || fail "a relay route was generated for an instance without a relay port"
grep -q 'reverse_proxy 127.0.0.1:20002' "$work/caddy-two/Caddyfile" || fail "web upstream of the instance without a relay port missing"
# What a container was made with counts more than instance.conf: an update that was interrupted leaves them different until it runs again,
# and an update of another instance writes every route again.
mkdir -p "$work/running/bin"
cat >"$work/running/bin/docker" <<'EOF'
#!/usr/bin/env bash
case "$*" in
    "ps "*fleeto-rmm-a-example*service=web*) printf '%s\n' aaaaaaaaaaaa ;;
    "ps "*fleeto-rmm-b-example*service=web*) printf '%s\n' bbbbbbbbbbbb ;;
    "ps "*fleeto-rmm-b-example*service=gateway*) printf '%s\n' cccccccccccc ;;
    inspect*PortBindings*aaaaaaaaaaaa) printf '127.0.0.1:20000 \n' ;;
    inspect*rmm-b-example_edge*bbbbbbbbbbbb) printf '10.211.9.10:8080\n' ;;
    inspect*rmm-b-example_edge*cccccccccccc) printf '192.0.2.7:8443\n' ;;
esac
exit 0
EOF
chmod +x "$work/running/bin/docker"
PATH="$work/running/bin:$PATH" FLEETO_ROOT="$work/root" bash -c "source '$repo_root/deploy/install.sh'; generate_caddyfile" >"$work/running/Caddyfile"
grep -q 'reverse_proxy 127.0.0.1:20000$' "$work/running/Caddyfile" || fail "a container still on its port is not reached there"
grep -q 'reverse_proxy 10.211.9.10:8080$' "$work/running/Caddyfile" || fail "a container on its own address is not reached there"
grep -q 'proxy 10.211.7.11:8443 ' "$work/running/Caddyfile" || fail "without a container instance.conf does not decide"
if grep -q '192.0.2.7' "$work/running/Caddyfile"; then fail "a route to an address install.sh never gives was generated"; fi
pass "the routes follow the containers that run, also after an interrupted update"

mkdir -p "$work/wrong/rmm-a-example"
printf 'FLEETO_FQDN=rmm.a.example\nEDGE_SUBNET=192.0.2.0/24\nFIXED_ADDRESSES=true\n' >"$work/wrong/rmm-a-example/instance.conf"
if FLEETO_ROOT="$work/wrong" bash -c "source '$repo_root/deploy/install.sh'; generate_caddyfile" >/dev/null 2>&1; then fail "a route to an address outside the edge networks was generated"; fi
# What the network of an instance is for: nothing is published on the VPS, and every service has its limits.
if grep -qE '^[[:space:]]+ports:' "$repo_root/deploy/compose/compose.yml"; then fail "a service publishes a port on the VPS"; fi
[[ "$(grep -cE '^    image:' "$repo_root/deploy/compose/compose.yml")" == "$(grep -cE '^    mem_limit:' "$repo_root/deploy/compose/compose.yml")" ]] || fail "a service has no memory limit"
grep -q '127.0.0.1:1020' "$repo_root/deploy/caddy/Dockerfile" || fail "the image checks another health address than the proxy has"
pass "Caddyfile generated for two instances and for none, on their own addresses or on the ports of an older release"

# The database passwords are renewed once: the new ones take the place of the old ones only after the database has them, a run that
# failed keeps them for the next one, and no password is on a command line.
renewal="$work/renewal/rmm-a-example"
mkdir -p "$renewal/secrets" "$renewal/state"
for role in migrator web gateway signer workers backup; do printf 'old-%s' "$role" >"$renewal/secrets/db-$role.password"; done
printf 'keep' >"$renewal/secrets/root.key"
renew() {
    FLEETO_ROOT="$work/renewal" CALLS="$work/renewal/calls" SQL="$work/renewal/sql" DATABASE_FAILS="$1" bash -c "source '$repo_root/deploy/install.sh'
        chown() { :; }
        dc_instance() {
            printf '%s\n' \"\$*\" >>\"\$CALLS\"
            case \"\$*\" in *--quiet*--dbname=postgres*) cat >\"\$SQL\"; [[ \"\$DATABASE_FAILS\" == no ]] ;; esac
        }
        renew_role_passwords rmm-a-example" >/dev/null 2>&1
}
renew yes
[[ "$(cat "$renewal/secrets/db-web.password")" == old-web && ! -f "$renewal/state/role-passwords-renewed" ]] || fail "a failed renewal changed a password"
pending="$(cat "$renewal/secrets/db-web.password.new")"
renew no
[[ "$(cat "$renewal/secrets/db-web.password")" == "$pending" && -f "$renewal/state/role-passwords-renewed" ]] || fail "the renewal did not continue with the same passwords"
[[ "$(grep -c '^ALTER ROLE fleeto_' "$work/renewal/sql")" -eq 6 && "$(head -n 1 "$work/renewal/sql")" == "SET pg_stat_statements.track_utility = off;" ]] \
    || fail "the renewal did not set six passwords outside the statement statistics"
if grep -q "$pending" "$work/renewal/calls"; then fail "a database password is on a command line"; fi
grep -q 'pg_stat_statements_reset' "$work/renewal/calls" || fail "the recorded statements were not removed"
if compgen -G "$renewal/secrets/*.new" >/dev/null; then fail "a new password file was left behind"; fi
renew no
[[ "$(cat "$renewal/secrets/db-web.password")" == "$pending" && "$(cat "$renewal/secrets/root.key")" == keep ]] || fail "a second run renewed again"
pass "the database passwords are renewed once, and a failed renewal continues"

# --- 5. Docker-based checks ------------------------------------------------------------------------------------------
if [[ -z "$caddy_image" ]]; then
    echo "SKIP: Docker checks (no --caddy-image)"
    exit 0
fi

for config in caddy-two caddy-empty; do
    # The same validation install.sh runs, with the same container restrictions as the running proxy.
    bash -c "source '$repo_root/deploy/install.sh'; caddy_adapt '$caddy_image' '$work/$config'" || fail "caddy adapt rejected $config"
done
pass "fleeto-caddy image adapts both generated Caddyfiles under the restrictions of the running proxy"

# The health check of the image, with and without instances. Without a network: no certificate is requested, port 443 listens anyway.
for config in caddy-two caddy-empty; do
    chmod 0755 "$work" "$work/$config" && chmod 0644 "$work/$config/Caddyfile"
    proxy="$(docker run --detach --network none --read-only --user 0:0 --cap-drop ALL --cap-add NET_BIND_SERVICE --security-opt no-new-privileges:true \
        --health-interval 2s --tmpfs /data --tmpfs /config --tmpfs /run/caddy --volume "$work/$config:/etc/caddy:ro" "$caddy_image")"
    state=""
    for _ in $(seq 40); do
        state="$(docker inspect -f '{{.State.Status}}/{{.State.Health.Status}}' "$proxy")"
        [[ "$state" == "running/healthy" || "$state" == exited/* ]] && break
        sleep 1
    done
    [[ "$state" == "running/healthy" ]] || docker logs "$proxy" >&2
    docker rm --force "$proxy" >/dev/null
    [[ "$state" == "running/healthy" ]] || fail "the proxy with $config is $state"
done
pass "the health check of the proxy passes with and without instances"

instance="$work/root/rmm-a-example"
mkdir -p "$instance/secrets"
for file in root.key signer.key web.key db-postgres.password db-migrator.password db-web.password db-gateway.password db-signer.password db-workers.password db-backup.password; do
    printf 'not-a-real-secret' >"$instance/secrets/$file"
done
cp "$repo_root/deploy/compose/compose.yml" "$instance/compose.yml"
cat >>"$instance/instance.conf" <<CONF
FLEETO_VERSION=9.9.9
NETWORK_MTU=1400
POSTGRES_IMAGE=timescale/timescaledb:2.30.0-pg17@sha256:3113d12b78392c064aa7475caf7a52b447b29ddd4f9bfd23526733fcb03e3459
TOOL_IMAGE=ghcr.io/404-developer-ai/fleeto-tool@$digest
SIGNER_IMAGE=ghcr.io/404-developer-ai/fleeto-signer@$digest
GATEWAY_IMAGE=ghcr.io/404-developer-ai/fleeto-gateway@$digest
WORKERS_IMAGE=ghcr.io/404-developer-ai/fleeto-workers@$digest
WEB_IMAGE=ghcr.io/404-developer-ai/fleeto-web@$digest
EDGE_GATEWAY=10.211.7.1
CONF
docker compose --project-name fleeto-rmm-a-example --project-directory "$instance" --env-file "$instance/instance.conf" \
    -f "$instance/compose.yml" config >"$work/rendered.yml" || fail "docker compose rejected compose.yml"
if grep -q 'published:' "$work/rendered.yml"; then fail "a port is published on the VPS"; fi
if ! grep -q 'ipv4_address: 10.211.7.10' "$work/rendered.yml" || ! grep -q 'ipv4_address: 10.211.7.11' "$work/rendered.yml"; then
    fail "web and the gateway have no fixed address"
fi
[[ "$(grep -c '^    mem_limit:' "$work/rendered.yml")" -eq 6 && "$(grep -c '^    pids_limit:' "$work/rendered.yml")" -eq 6 ]] || fail "a service has no limit on memory or processes"
grep -q 'subnet: 10.211.7.0/24' "$work/rendered.yml" || fail "the edge network does not use EDGE_SUBNET"
grep -q 'ReverseProxy__KnownNetworks__0: 10.211.7.1/32' "$work/rendered.yml" || fail "web does not trust exactly the edge gateway"
grep -q 'Gateway__ProxyProtocol__TrustedNetworks__0: 10.211.7.1/32' "$work/rendered.yml" || fail "the gateway does not trust exactly the edge gateway"
if grep -Eq '(KnownNetworks|TrustedNetworks)__[1-9]' "$work/rendered.yml"; then fail "a forwarded address is trusted from more than the edge gateway"; fi
[[ "$(grep -c 'com.docker.network.driver.mtu: "1400"' "$work/rendered.yml")" -eq 3 ]] || fail "the instance networks do not use NETWORK_MTU"
if grep -q 'docker.sock' "$work/rendered.yml"; then fail "Docker socket mounted"; fi
outside() { docker compose --project-name fleeto-rmm-a-example --project-directory "$instance" --env-file "$instance/instance.conf" -f "$instance/compose.yml" config --format json | jq -r '.networks.egress.internal // false'; }
[[ "$(outside)" == false ]] || fail "the workers of an instance have no way out"
printf 'REHEARSAL=true\n' >>"$instance/instance.conf"
[[ "$(outside)" == true ]] || fail "the workers of a rehearsal can reach the outside"
pass "instance compose.yml renders with docker compose"

cp "$repo_root/deploy/caddy/compose.yml" "$work/caddy-compose.yml"
printf 'CADDY_IMAGE=%s\n' "$caddy_image" >"$work/caddy.conf"
docker compose --project-name fleeto-caddy --env-file "$work/caddy.conf" -f "$work/caddy-compose.yml" config >/dev/null \
    || fail "docker compose rejected caddy/compose.yml"
pass "host proxy compose.yml renders with docker compose"
