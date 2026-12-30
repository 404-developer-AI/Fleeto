#!/usr/bin/env bash
# =====================================================================================================================
# status-host: installs, updates and links the status host on an Ubuntu VPS of its own (22.04 or 24.04, amd64). Run as root.
#
# The status host shows the public status pages of Fleeto instances (MD-Files/STATUS-PAGES.md). It holds no secrets but the TLS
# keys of its own domains, no database and no token: everything it needs is a public file of a signed release.
#
# Never pipe this script from curl into a shell. The line in Fleeto (Settings, Status host) downloads it with its signature,
# verifies it with the Steaan release public key and only then runs it. After that it verifies everything itself: every release
# manifest, every newer version of this script and the container image.
#
# This file is not complete: deploy/ci/bundle-install.sh adds the functions it shares with install.sh (SHARED_FUNCTIONS), so the
# code that verifies a release exists once.
#
# Usage: status-host help
# =====================================================================================================================
set -Eeuo pipefail
umask 077

# Replaced with the release version by deploy/ci/bundle-install.sh.
readonly INSTALLER_VERSION="0.0.0-dev"
readonly RELEASE_REPOSITORY="404-developer-AI/Fleeto"
readonly TAG_PREFIX="status-host-v"
readonly HOST_ROOT="${STATUS_HOST_ROOT:-/opt/status-host}"
readonly CONFIG_DIR="${STATUS_HOST_CONFIG:-/etc/status-host}"
readonly INSTANCES_DIR="$CONFIG_DIR/instances"
readonly DATA_DIR="${STATUS_HOST_DATA:-/var/lib/status-host}"
readonly INSTALLED_SCRIPT="${STATUS_HOST_COMMAND:-/usr/local/sbin/status-host}"
readonly PUBLIC_ADDRESSES_FILE="$HOST_ROOT/public-addresses"
readonly CONF="$HOST_ROOT/status-host.conf"
readonly CADDY_CONFIG_DIR="$HOST_ROOT/caddy"
# The official Caddy image, pinned by digest (the same version as deploy/caddy/Dockerfile). This script is covered by the signed
# manifest, so this pin is too.
readonly CADDY_IMAGE="caddy:2.11.9-alpine@sha256:003a97808e781aa9f7e75cc2f43d34d461099031faf5e20faefb9f61126836f0"
readonly APP_UID=10001
# The fixed address of the service in deploy/status-host/compose.yml. Not a port on 127.0.0.1: another account could take that one while
# the service is stopped.
readonly APP_ADDRESS="10.213.0.2:8080"

# Read by deploy/ci/bundle-install.sh, which copies these from deploy/install.sh.
# shellcheck disable=SC2034
readonly SHARED_CONSTANTS=(
    "DOCKER_APT_KEY_FINGERPRINT"
)
# shellcheck disable=SC2034
readonly SHARED_FUNCTIONS=(
    "template"
    "step"
    "info"
    "ok"
    "warn"
    "error"
    "die"
    "cleanup"
    "is_version"
    "version_lt"
    "confirm"
    "make_work_dir"
    "download"
    "sha256_of"
    "load_release_keys"
    "verify_signature"
    "package_installed"
    "ensure_packages"
    "ensure_docker"
    "ensure_docker_daemon_config"
    "write_file_atomic"
    "conf_get"
    "validate_fqdn"
    "resolve_addresses"
    "detected_host_addresses"
    "stored_public_addresses"
    "host_addresses"
    "caddy_adapt"
    "wait_for_container_health"
)
# shellcheck disable=SC2034
readonly TEMPLATE_FILES=(
    "status-host/compose.yml"
)

SCRIPT_PATH="$(readlink -f "${BASH_SOURCE[0]}")"
SCRIPT_DIR="$(dirname "$SCRIPT_PATH")"
# shellcheck disable=SC2034 # SCRIPT_DIR is used by template, which comes from install.sh
readonly SCRIPT_PATH SCRIPT_DIR

release_public_keys_pem() {
    cat <<'FLEETO_RELEASE_PUBLIC_KEYS'
STEAAN_RELEASE_PUBLIC_KEY_PEM
FLEETO_RELEASE_PUBLIC_KEYS
}

# >>> fleeto-bundle: templates
# <<< fleeto-bundle: templates

if ! declare -F verify_signature >/dev/null; then
    echo "This copy of status-host is not a release build, so it cannot verify anything. Use the line in Fleeto, Settings, Status host." >&2
    exit 1
fi

# Used by the shared functions.
# shellcheck disable=SC2034
if [[ -t 1 ]]; then
    C_RESET=$'\033[0m' C_BOLD=$'\033[1m' C_BLUE=$'\033[34m' C_GREEN=$'\033[32m' C_YELLOW=$'\033[33m' C_RED=$'\033[31m'
else
    C_RESET="" C_BOLD="" C_BLUE="" C_GREEN="" C_YELLOW="" C_RED=""
fi
# shellcheck disable=SC2034
WORK_DIR="" KEYS_DIR="" ARG_YES=false

on_unexpected_error() {
    error "status-host stopped: '$3' failed with exit code $1 (line $2)."
    printf '       %s\n' "Fix the cause shown above and run the same command again; it is safe to repeat." >&2
}
trap 'on_unexpected_error $? $LINENO "$BASH_COMMAND"' ERR
trap cleanup EXIT

# The addresses of a proxy in front, with a comma between them; empty when this VPS faces the internet itself.
PROXY=""
COMMAND=""
ARG_FQDN=""
ARG_VERSION=""
ARG_INSTANCE=""
ARG_KEY=""
ARG_DOMAIN=""
ARG_PROXY=""
ORIGINAL_ARGS=("$@")

usage() {
    cat <<USAGE
status-host ${INSTALLER_VERSION}: the server behind the public status pages of Fleeto.

Usage:
  status-host install --fqdn <name>       Install the status host under <name>
  status-host update [--version <x.y.z>]  Update it; the linked instances stay
  status-host check                       Show the installed and the latest version; change nothing
  status-host link --instance <id> --key <key> --domain <name>
                                          Let an instance show pages under a domain (Fleeto shows this line)
  status-host unlink --instance <id>      Take every page of an instance off
  status-host list                        List the linked instances

Options:
  --proxy <address>  With install or update: visitors arrive through a proxy, web server or WAF of your own, which holds the
                     certificates. <address> is where its requests come from, as this VPS sees it; several with a comma, a
                     network as 192.0.2.0/29. The proxy sends every name here over HTTPS on port 443. "none" goes back to
                     certificates on this VPS
  --yes              Do not ask for confirmation

DNS records needed before: an A or AAAA record for the name of the status host, and one for every domain of an instance. With a
proxy of your own they point to that proxy.
USAGE
}

parse_args() {
    if [[ $# -gt 0 && "$1" != -* ]]; then
        COMMAND="$1"
        shift
    fi
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --fqdn | --version | --instance | --key | --domain | --proxy)
                [[ $# -ge 2 ]] || die "$1 needs a value." "Run status-host help to see the commands."
                case "$1" in
                    --fqdn) ARG_FQDN="$2" ;;
                    --version) ARG_VERSION="$2" ;;
                    --instance) ARG_INSTANCE="$2" ;;
                    --key) ARG_KEY="$2" ;;
                    --domain) ARG_DOMAIN="$2" ;;
                    --proxy) ARG_PROXY="$2" ;;
                esac
                shift 2
                ;;
            --yes | -y)
                # shellcheck disable=SC2034 # used by confirm, which comes from install.sh
                ARG_YES=true
                shift
                ;;
            --help | -h) COMMAND="help"; shift ;;
            *) die "Unknown argument '$1'." "Run status-host help to see the commands." ;;
        esac
    done
    if [[ -n "$ARG_VERSION" ]] && ! is_version "$ARG_VERSION"; then
        die "'$ARG_VERSION' is not a valid version." "Use the form MAJOR.MINOR.PATCH, for example 0.1.0."
    fi
    if [[ -n "$ARG_PROXY" && "$ARG_PROXY" != "none" ]]; then validate_proxy "$ARG_PROXY"; fi
    if [[ -z "$COMMAND" ]]; then
        if installed; then COMMAND="update"; else COMMAND="install"; fi
    fi
}

installed() { [[ -f "$CONF" ]]; }
require_installed() {
    installed || die "The status host is not installed on this VPS." "Run status-host install --fqdn <name> first."
    PROXY="$(conf_get "$CONF" PROXY)"
}

require_host() {
    [[ "$(id -u)" -eq 0 ]] || die "status-host must run as root." "Run it again with sudo."
    local id version_id
    # shellcheck source=/dev/null
    id="$(. /etc/os-release 2>/dev/null && printf '%s' "${ID:-}")"
    # shellcheck source=/dev/null
    version_id="$(. /etc/os-release 2>/dev/null && printf '%s' "${VERSION_ID:-}")"
    [[ "$id" == "ubuntu" && "$version_id" =~ ^(22\.04|24\.04)$ && "$(dpkg --print-architecture)" == "amd64" ]] \
        || die "This VPS runs ${id:-unknown} ${version_id:-}; the status host supports Ubuntu 22.04 and 24.04 on amd64." "Use a VPS with a supported Ubuntu version."
    [[ ! -d /opt/fleeto ]] \
        || die "This VPS runs Fleeto. The status host needs a VPS of its own, or the pages are down together with Fleeto." "Run this on another VPS."
}

acquire_lock() {
    install -d -m 0700 -o root -g root "$HOST_ROOT"
    # fd 9 stays open (and locked) across the exec into a newer version of this script.
    exec 9>"$HOST_ROOT/.lock"
    flock -n 9 || die "Another status-host command is in progress." "Wait for it to finish and run this one again."
}

# ---------------------------------------------------------------------------------------------------------------------
# Releases
# ---------------------------------------------------------------------------------------------------------------------
asset_url() { printf 'https://github.com/%s/releases/download/%s%s/%s' "$RELEASE_REPOSITORY" "$TAG_PREFIX" "$1" "$2"; }

# published <version>: the release is published, so its signed manifest can be downloaded by everybody.
published() {
    curl --fail --silent --location --head --proto '=https' --proto-redir '=https' --tlsv1.2 --connect-timeout 15 --max-time 60 \
        --output /dev/null "$(asset_url "$1" manifest.json.sig)"
}

# latest_version: prints the newest published version. The list of tags is only a hint: what it names is used after its manifest
# verifies. A pre-release counts when this VPS runs one, or when there is nothing else.
latest_version() {
    local file="$WORK_DIR/tags.json" version current="" stable="" pre=""
    download "https://api.github.com/repos/$RELEASE_REPOSITORY/git/matching-refs/tags/$TAG_PREFIX" "$file" \
        || die "Could not read the list of versions from GitHub." "Check the outbound HTTPS connection of this VPS and try again."
    if installed; then current="$(conf_get "$CONF" VERSION)"; fi
    while IFS= read -r version; do
        is_version "$version" || continue
        if [[ "$version" == *-* ]]; then
            if [[ -n "$pre" ]] && ! version_lt "$pre" "$version"; then continue; fi
            if published "$version"; then pre="$version"; fi
        else
            if [[ -n "$stable" ]] && ! version_lt "$stable" "$version"; then continue; fi
            if published "$version"; then stable="$version"; fi
        fi
    done < <(jq -r --arg prefix "refs/tags/$TAG_PREFIX" '.[].ref | select(startswith($prefix)) | ltrimstr($prefix)' "$file" | sort -rV)
    if [[ -n "$pre" ]] && { [[ -z "$stable" ]] || { [[ "$current" == *-* ]] && version_lt "$stable" "$pre"; }; }; then
        printf '%s' "$pre"
    else
        printf '%s' "$stable"
    fi
}

MANIFEST=""
# load_manifest <version>: downloads the manifest and verifies its signature, product and version.
load_manifest() {
    local version="$1"
    step "Verifying release $version"
    MANIFEST="$WORK_DIR/manifest.json"
    if ! download "$(asset_url "$version" manifest.json)" "$MANIFEST" || ! download "$(asset_url "$version" manifest.json.sig)" "$MANIFEST.sig"; then
        die "Release $version could not be downloaded." "Check the version and the outbound HTTPS connection of this VPS."
    fi
    verify_signature "$MANIFEST" "$MANIFEST.sig" \
        || die "The signature of release $version does not verify against the Steaan release public keys. It was not used." "Do not continue: the release may have been tampered with. Check it with the Steaan release manager."
    # The product: the same key signs Fleeto itself, and neither release may ever pass for the other.
    jq -e --arg version "$version" '.formatVersion == 1 and .product == "status-host" and .version == $version
        and (.scriptSha256 | test("^[0-9a-f]{64}$")) and (.imageSha256 | test("^[0-9a-f]{64}$"))' "$MANIFEST" >/dev/null \
        || die "The manifest of release $version is not one of the status host $version." "Report this to Steaan; the download was not used."
    ok "manifest verified"
}

# The script that applies a release is the one its manifest lists: its templates and pins belong to it.
ensure_script_of_release() {
    local version="$1" expected candidate
    expected="$(jq -r '.scriptSha256' "$MANIFEST")"
    if [[ "$(sha256_of "$SCRIPT_PATH")" != "$expected" ]]; then
        [[ "${STATUS_HOST_HANDOFF:-}" != "1" ]] || die "The script of release $version does not match its manifest." "Report this to Steaan."
        candidate="$WORK_DIR/status-host.sh"
        download "$(asset_url "$version" status-host.sh)" "$candidate" || die "The script of release $version could not be downloaded." "Try again later."
        [[ "$(sha256_of "$candidate")" == "$expected" ]] || die "The script of release $version does not match its signed manifest. It was not used." "Report this to Steaan."
        install -m 0700 -o root -g root "$candidate" "$INSTALLED_SCRIPT"
        cleanup
        exec env STATUS_HOST_HANDOFF=1 bash "$INSTALLED_SCRIPT" "${ORIGINAL_ARGS[@]}" --version "$version"
    fi
    if [[ "$SCRIPT_PATH" != "$INSTALLED_SCRIPT" ]]; then
        install -m 0700 -o root -g root "$SCRIPT_PATH" "$INSTALLED_SCRIPT"
    fi
}

# The image is a file of the release, because the packages of Fleeto on ghcr.io are private and this VPS holds no token.
load_image() {
    local version="$1" file="$WORK_DIR/status-host-image.tar.gz"
    step "Loading the image of $version"
    download "$(asset_url "$version" status-host-image.tar.gz)" "$file" || die "The image of release $version could not be downloaded." "Try again later. Nothing was changed."
    [[ "$(sha256_of "$file")" == "$(jq -r '.imageSha256' "$MANIFEST")" ]] || die "The image of release $version does not match its signed manifest. It was not used." "Report this to Steaan."
    docker load --quiet --input "$file" >/dev/null
    docker image inspect "status-host:$version" >/dev/null 2>&1 || die "The image of release $version has another name than its version." "Report this to Steaan."
    rm -f -- "$file"
    docker image inspect "$CADDY_IMAGE" >/dev/null 2>&1 || docker pull --quiet "$CADDY_IMAGE" >/dev/null \
        || die "The Caddy image could not be downloaded." "Check that this VPS can reach Docker Hub. Nothing was changed."
    ok "image verified and loaded"
}

# ---------------------------------------------------------------------------------------------------------------------
# Host
# ---------------------------------------------------------------------------------------------------------------------
dc() { docker compose --project-name status-host --project-directory "$HOST_ROOT" --env-file "$CONF" -f "$HOST_ROOT/compose.yml" "$@"; }

# validate_proxy <addresses>: the addresses end up in the proxy configuration and decide who may reach the pages and name the
# visitor, so only plain addresses and small networks pass.
validate_proxy() {
    local address part
    local -a addresses parts
    local hint="Give the address the requests of the proxy come from, for example 192.0.2.1, or a network such as 192.0.2.0/29."
    [[ "$1" != *, ]] || die "'$1' is not a list of addresses." "$hint"
    IFS=, read -r -a addresses <<<"$1"
    [[ ${#addresses[@]} -ge 1 && ${#addresses[@]} -le 8 ]] || die "Give 1 to 8 addresses of the proxy." "$hint"
    for address in "${addresses[@]}"; do
        if [[ "$address" =~ ^([0-9]{1,3}(\.[0-9]{1,3}){3})(/(1[6-9]|2[0-9]|3[0-2]))?$ ]]; then
            IFS=. read -r -a parts <<<"${BASH_REMATCH[1]}"
            for part in "${parts[@]}"; do
                [[ "$part" =~ ^(0|[1-9][0-9]*)$ && "$part" -le 255 ]] || die "'$address' is not an address." "$hint"
            done
        elif [[ ! "$address" =~ ^[0-9a-f]{0,4}(:[0-9a-f]{0,4}){2,7}(/(4[89]|[5-9][0-9]|1[01][0-9]|12[0-8]))?$ ]]; then
            die "'$address' is not an address, or a network that is too large." "$hint"
        fi
    done
}

# choose_proxy: asks at the first installation who holds the certificates. Without a terminal it is this VPS, unless --proxy says so.
choose_proxy() {
    [[ -z "$ARG_PROXY" && -t 0 ]] || return 0
    local answer gateway
    info "How do visitors reach this status host?"
    info "  1) Directly: it gets its own certificates (TCP 80 and 443 open to the internet)"
    info "  2) Through a proxy, web server or WAF of your own, which holds the certificates"
    read -r -p "    Choice [1]: " answer
    case "${answer:-1}" in
        1) return 0 ;;
        2) ;;
        *) die "'$answer' is not one of the choices." "Run the same command again and answer 1 or 2." ;;
    esac
    gateway="$(ip -4 route show default 2>/dev/null | awk 'NR == 1 { print $3 }' || true)"
    read -r -p "    Address the requests of the proxy come from, as this VPS sees it${gateway:+ [$gateway]}: " ARG_PROXY
    ARG_PROXY="${ARG_PROXY:-$gateway}"
    [[ -n "$ARG_PROXY" ]] || die "No address given." "Run the same command again."
    validate_proxy "$ARG_PROXY"
}

check_dns() {
    local name="$1" resolved own address answer
    local -a addresses
    resolved="$(resolve_addresses "$name")"
    [[ -n "$resolved" ]] || die "$name has no A or AAAA record." "Create the DNS record, wait until it resolves and run the same command again."
    if [[ -n "${PROXY:-}" ]]; then
        # Only the proxy knows its public address. It is not stored as an address of this VPS: others may be behind it too.
        info "$name resolves to ${resolved//$'\n'/, }; that has to be your proxy."
        return
    fi
    own="$(host_addresses)"
    mapfile -t addresses <<<"$resolved"
    for address in "${addresses[@]}"; do
        grep -qxF "$address" <<<"$own" && continue
        info "$name resolves to $address, which is not an address of this VPS."
        answer=""
        if [[ -t 0 ]]; then
            read -r -p "    Does a firewall or NAT forward TCP 80 and 443 on $address to this VPS? [y/N] " answer
        fi
        [[ "$answer" =~ ^[Yy]([Ee][Ss])?$ ]] || die "$name does not point to this VPS." "Correct the DNS record and run the same command again."
        { stored_public_addresses; printf '%s\n' "$address"; } | sort -u | write_file_atomic "$PUBLIC_ADDRESSES_FILE" 0600
    done
    ok "$name points to this VPS"
}

check_ports() {
    local port
    local -a ports=(80 443)
    if [[ -n "$PROXY" ]]; then ports=(443); fi
    for port in "${ports[@]}"; do
        [[ -z "$(ss -Htln "sport = :$port" 2>/dev/null)" ]] || die "Port $port is in use on this VPS." "Stop the program that uses it (ss -ltnp shows it); the status host needs a VPS of its own."
    done
}

linked_domains() {
    local file
    for file in "$INSTANCES_DIR"/*.json; do
        if [[ -f "$file" ]]; then jq -r '.domains[]' "$file"; fi
    done
}

generate_caddyfile() {
    local fqdn="$1" name proxies=""
    validate_fqdn "$fqdn"
    if [[ -n "$PROXY" ]]; then
        validate_proxy "$PROXY"
        proxies="${PROXY//,/ }"
    fi
    cat <<'CADDY'
# Generated by status-host. Do not edit: it is overwritten.
{
	admin unix//run/caddy/admin.sock
CADDY
    if [[ -n "$proxies" ]]; then
        # The proxy in front holds the real certificates and redirects HTTP. A proxy may connect without naming the site (SNI), so
        # there is always a certificate to answer with.
        cat <<CADDY
	auto_https disable_redirects
	skip_install_trust
	default_sni $fqdn
	fallback_sni $fqdn
	servers {
		# No HTTP/3: nobody needs it here, and it opens a second way in over UDP.
		protocols h1 h2
		# Pages and messages are small: nobody keeps a request open for longer.
		timeouts {
			read_header 15s
			read_body 1m
			write 1m
			write_idle 30s
			idle 1m
		}
		trusted_proxies static $proxies
		trusted_proxies_strict
	}
CADDY
    else
        cat <<'CADDY'
	servers {
		# No HTTP/3: nobody needs it here, and it opens a second way in over UDP.
		protocols h1 h2
		# Pages and messages are small: nobody keeps a request open for longer.
		timeouts {
			read_header 15s
			read_body 1m
			write 1m
			write_idle 30s
			idle 1m
		}
	}
CADDY
    fi
    cat <<'CADDY'
}

http://127.0.0.1:1020 {
	bind 127.0.0.1
	respond "ok" 200
}
CADDY
    while IFS= read -r name; do
        # Values from files end up in the proxy configuration; a damaged file never adds a directive.
        validate_fqdn "$name"
        if [[ -n "$proxies" ]]; then
            # A certificate of its own, so the messages of Fleeto and the addresses of pages are not readable on the way from the proxy.
            # Nobody passes by the proxy, and the service sees the visitor instead of the proxy, for its limit per address.
            cat <<CADDY

$name {
	tls internal
	@other not remote_ip $proxies
	respond @other 403
	header Strict-Transport-Security "max-age=31536000"
	reverse_proxy $APP_ADDRESS {
		header_up X-Forwarded-For {client_ip}
	}
}
CADDY
            continue
        fi
        printf '\n%s {\n\theader Strict-Transport-Security "max-age=31536000"\n\treverse_proxy %s\n}\n' "$name" "$APP_ADDRESS"
    done < <({ printf '%s\n' "$fqdn"; linked_domains; } | sort -u)
}

write_caddyfile() {
    local candidate="$WORK_DIR/caddy"
    install -d -m 0700 "$candidate" "$CADDY_CONFIG_DIR"
    generate_caddyfile "$1" >"$candidate/Caddyfile"
    caddy_adapt "$CADDY_IMAGE" "$candidate" || die "The proxy configuration is not valid; nothing was changed." "Send the output above to Steaan."
    write_file_atomic "$CADDY_CONFIG_DIR/Caddyfile" 0600 <"$candidate/Caddyfile"
}

write_configuration() {
    local fqdn="$1" version="$2" index=0 address
    install -d -m 0755 -o root -g root "$CONFIG_DIR" "$INSTANCES_DIR"
    install -d -m 0700 -o "$APP_UID" -g "$APP_UID" "$DATA_DIR"
    write_file_atomic "$CONF" 0600 <<SETTINGS
# Written by status-host. Holds no secrets.
FQDN=$fqdn
VERSION=$version
CADDY_IMAGE=$CADDY_IMAGE
PROXY=$PROXY
SETTINGS
    # Its own addresses, which it never measures for anybody.
    {
        printf 'StatusHost__Fqdn=%s\n' "$fqdn"
        while IFS= read -r address; do
            [[ -n "$address" ]] || continue
            printf 'StatusHost__OwnAddresses__%s=%s\n' "$index" "$address"
            index=$((index + 1))
        done < <(host_addresses)
    } | write_file_atomic "$HOST_ROOT/app.env" 0600
    template "status-host/compose.yml" | write_file_atomic "$HOST_ROOT/compose.yml" 0600
}

start_and_check() {
    dc up -d --remove-orphans >/dev/null && wait_for_container_health status-host 90 && wait_for_container_health status-host-caddy 90 || return 1
    # A change of the directory it is mounted from does not restart Caddy.
    docker exec status-host-caddy caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile --address unix//run/caddy/admin.sock >/dev/null 2>&1
}

show_logs() {
    dc logs --no-color --tail 30 >&2 2>/dev/null || true
}

remove_old_images() {
    local keep="$1" previous="$2" tag
    while IFS= read -r tag; do
        if [[ "$tag" != "status-host:$keep" && "$tag" != "status-host:$previous" ]]; then docker image rm "$tag" >/dev/null 2>&1 || true; fi
    done < <(docker image ls --format '{{.Repository}}:{{.Tag}}' status-host)
}

# ---------------------------------------------------------------------------------------------------------------------
# Commands
# ---------------------------------------------------------------------------------------------------------------------
command_install() {
    if installed; then
        info "The status host is installed already; updating it."
        command_update
        return
    fi
    if [[ -z "$ARG_FQDN" ]]; then
        [[ -t 0 ]] || die "No name given." "Run status-host install --fqdn <name>."
        read -r -p "Name of the status host (for example status.example.net): " ARG_FQDN
    fi
    ARG_FQDN="$(tr '[:upper:]' '[:lower:]' <<<"${ARG_FQDN%.}")"
    validate_fqdn "$ARG_FQDN"
    prepare_release
    choose_proxy
    if [[ "$ARG_PROXY" != "none" ]]; then PROXY="$ARG_PROXY"; fi
    check_ports
    check_dns "$ARG_FQDN"
    ensure_docker
    load_image "$ARG_VERSION"
    step "Starting the status host"
    # The configuration marks it as installed, so it comes after the last check that can still refuse.
    write_caddyfile "$ARG_FQDN"
    write_configuration "$ARG_FQDN" "$ARG_VERSION"
    if ! start_and_check; then
        show_logs
        dc down >/dev/null 2>&1 || true
        # Not installed: the next run starts again from the beginning.
        rm -f -- "$CONF"
        die "The status host did not start." "Solve the cause above and run the same command again."
    fi
    ok "The status host runs on $ARG_FQDN"
    show_proxy_settings
    info "Next: save $ARG_FQDN in Fleeto under Settings, Status host, and run the link line it shows here."
}

show_proxy_settings() {
    [[ -n "$PROXY" ]] || return 0
    info "Set your proxy to send $(conf_get "$CONF" FQDN), and every domain you link, to this VPS over HTTPS on port 443, with the original"
    info "host name and X-Forwarded-For. The certificate here is self-signed. Only $PROXY may connect."
}

# prepare_release: the version to use, its verified manifest, and this script handed over to the one of that version.
prepare_release() {
    load_release_keys
    if [[ -z "$ARG_VERSION" ]]; then
        ARG_VERSION="$(latest_version)"
        [[ -n "$ARG_VERSION" ]] || die "There is no published version of the status host." "Publish one first (deploy/RELEASING.md)."
        # The list of versions is not signed. Every release is, also an old one with weaknesses that were fixed since.
        if version_lt "$ARG_VERSION" "$INSTALLER_VERSION"; then
            die "The newest version GitHub lists is $ARG_VERSION, but this script is of $INSTALLER_VERSION. Nothing was changed." \
                "Check the releases on GitHub with the Steaan release manager: one may have been removed. Use --version to choose one yourself."
        fi
    fi
    # Before anything of that version is used: its script would run as root.
    if installed && version_lt "$ARG_VERSION" "$(conf_get "$CONF" VERSION)"; then
        die "The status host runs $(conf_get "$CONF" VERSION); it is not downgraded to $ARG_VERSION." ""
    fi
    load_manifest "$ARG_VERSION"
    ensure_script_of_release "$ARG_VERSION"
}

command_update() {
    require_installed
    local current fqdn previous="$HOST_ROOT/previous"
    if [[ -f "$HOST_ROOT/.updating" && -d "$previous" ]]; then
        warn "An earlier update was interrupted; starting again from the version before it."
        cp -a "$previous/." "$HOST_ROOT/"
    fi
    current="$(conf_get "$CONF" VERSION)"
    fqdn="$(conf_get "$CONF" FQDN)"
    prepare_release
    if [[ -n "$ARG_PROXY" ]]; then
        PROXY="$ARG_PROXY"
        if [[ "$PROXY" == "none" ]]; then
            PROXY=""
            # An array: check_dns may ask a question, and reads the answer from stdin.
            local name
            local -a names
            mapfile -t names < <({ printf '%s\n' "$fqdn"; linked_domains; } | sort -u)
            for name in "${names[@]}"; do check_dns "$name"; done
        fi
    fi
    ensure_docker
    load_image "$ARG_VERSION"
    step "Updating from $current to $ARG_VERSION"
    rm -rf -- "$previous"
    install -d -m 0700 "$previous"
    cp -a "$CONF" "$HOST_ROOT/app.env" "$HOST_ROOT/compose.yml" "$CADDY_CONFIG_DIR" "$previous/"
    : >"$HOST_ROOT/.updating"
    write_caddyfile "$fqdn"
    write_configuration "$fqdn" "$ARG_VERSION"
    if ! start_and_check; then
        show_logs
        error "Version $ARG_VERSION did not start. Going back to $current."
        cp -a "$previous/." "$HOST_ROOT/"
        rm -f -- "$HOST_ROOT/.updating"
        start_and_check || die "Version $current did not start again either." "Send the output above to Steaan."
        die "The update failed; $current is running again." "Send the output above to Steaan before trying again."
    fi
    rm -f -- "$HOST_ROOT/.updating"
    remove_old_images "$ARG_VERSION" "$current"
    ok "The status host runs $ARG_VERSION"
    if [[ -n "$ARG_PROXY" ]]; then show_proxy_settings; fi
}

command_check() {
    load_release_keys
    local latest
    latest="$(latest_version)"
    if installed; then
        require_installed
        info "Name:      $(conf_get "$CONF" FQDN)"
        info "Installed: $(conf_get "$CONF" VERSION)"
        info "Proxy:     ${PROXY:-none, certificates on this VPS}"
    else
        info "Installed: no"
    fi
    info "Latest:    ${latest:-none}"
}

validate_instance() {
    ARG_INSTANCE="$(tr '[:upper:]' '[:lower:]' <<<"$ARG_INSTANCE")"
    [[ "$ARG_INSTANCE" =~ ^[0-9a-f]{8}-([0-9a-f]{4}-){3}[0-9a-f]{12}$ ]] || die "That is not the id of an instance." "Copy the whole line from Fleeto, Settings, Status host."
}

# restart_with_instances: the service reads the linked instances when it starts.
restart_with_instances() {
    write_caddyfile "$(conf_get "$CONF" FQDN)" && dc restart status-host >/dev/null 2>&1 && start_and_check
}

command_link() {
    require_installed
    validate_instance
    [[ "$ARG_KEY" =~ ^[A-Za-z0-9+/]{43}=$ ]] || die "That is not a public key." "Copy the whole line from Fleeto, Settings, Status host."
    ARG_DOMAIN="$(tr '[:upper:]' '[:lower:]' <<<"${ARG_DOMAIN%.}")"
    validate_fqdn "$ARG_DOMAIN"
    local fqdn file="$INSTANCES_DIR/$ARG_INSTANCE.json" other before="$WORK_DIR/before.json"
    fqdn="$(conf_get "$CONF" FQDN)"
    [[ "$ARG_DOMAIN" != "$fqdn" ]] || die "$ARG_DOMAIN is the name of the status host itself." "Use another domain for the pages."
    for other in "$INSTANCES_DIR"/*.json; do
        [[ -f "$other" && "$other" != "$file" ]] || continue
        if jq -e --arg domain "$ARG_DOMAIN" '.domains | index($domain) != null' "$other" >/dev/null; then
            die "$ARG_DOMAIN belongs to instance $(basename "$other" .json) already." "An instance never shows pages under the domain of another one. Unlink that instance first if it is gone."
        fi
    done
    if [[ -f "$file" ]]; then
        cp -p "$file" "$before"
        if [[ "$(jq -r '.publicKey' "$file")" != "$ARG_KEY" ]]; then
            warn "This instance was linked with another key. From now on only the new key counts."
            confirm "Replace the key of instance $ARG_INSTANCE?" || die "Nothing was changed." ""
        fi
    fi
    check_dns "$ARG_DOMAIN"
    step "Linking $ARG_DOMAIN"
    jq -n --arg id "$ARG_INSTANCE" --arg key "$ARG_KEY" --arg domain "$ARG_DOMAIN" '{instanceId: $id, publicKey: $key, domains: [$domain]}' \
        | write_file_atomic "$file" 0644
    if ! restart_with_instances; then
        show_logs
        if [[ -f "$before" ]]; then cp -p "$before" "$file"; else rm -f -- "$file"; fi
        restart_with_instances || true
        die "The status host did not start with this instance; it was not linked." "Send the output above to Steaan."
    fi
    ok "$ARG_DOMAIN is linked. The pages appear within a minute after Fleeto sends them."
}

command_unlink() {
    require_installed
    validate_instance
    local file="$INSTANCES_DIR/$ARG_INSTANCE.json"
    [[ -f "$file" ]] || die "Instance $ARG_INSTANCE is not linked." "Run status-host list to see the linked instances."
    confirm "Take every page under $(jq -r '.domains | join(", ")' "$file") off?" || die "Nothing was changed." ""
    rm -f -- "$file"
    restart_with_instances || { show_logs; die "The status host did not start again." "Send the output above to Steaan."; }
    # The folder of an instance: its id without dashes (InstanceRegistry).
    rm -rf -- "${DATA_DIR:?}/${ARG_INSTANCE//-/}"
    ok "The instance is no longer linked and its pages are gone."
}

command_list() {
    require_installed
    local file
    for file in "$INSTANCES_DIR"/*.json; do
        [[ -f "$file" ]] || continue
        info "$(basename "$file" .json)  $(jq -r '.domains | join(", ")' "$file")"
    done
}

main() {
    parse_args "$@"
    case "$COMMAND" in
        help) usage; return 0 ;;
        install | update | check | link | unlink | list) ;;
        *) die "Unknown command '$COMMAND'." "Run status-host help to see the commands." ;;
    esac
    require_host
    make_work_dir
    ensure_packages
    case "$COMMAND" in
        check) command_check; return 0 ;;
        list) command_list; return 0 ;;
    esac
    acquire_lock
    "command_$COMMAND"
}

# Sourcing the script (tests) defines the functions without running anything.
if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    main "$@"
fi
