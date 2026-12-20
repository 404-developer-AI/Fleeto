#!/usr/bin/env bash
# Builds the release install.sh from deploy/install.sh:
#   - sets INSTALLER_VERSION,
#   - replaces the STEAAN_RELEASE_PUBLIC_KEY_PEM placeholder line with the release public keys as PEM,
#   - embeds the templates install.sh needs on a VPS (Compose files, PostgreSQL scripts) as quoted heredocs, so one
#     file, covered by one hash in the signed release manifest, carries everything.
#
# The status host (--product status-host) is bundled the same way from deploy/status-host/status-host.sh. Its script also gets the
# functions it names in SHARED_FUNCTIONS and SHARED_CONSTANTS, copied from deploy/install.sh.
#
# Usage:
#   deploy/ci/bundle-install.sh [--product status-host] --version 0.1.0 --release-public-keys "<base64>;<base64>" --out dist/install.sh
#
# --release-public-keys takes the same value as the FLEETO_RELEASE_PUBLIC_KEYS build property: semicolon-separated
# base64 raw ed25519 public keys, current key first. Public keys only; no private key is ever an input.
set -Eeuo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source_script="$repo_root/deploy/install.sh"
product="fleeto"
version=""
keys=""
output=""

fail() { echo "bundle-install: $*" >&2; exit 1; }

while [[ $# -gt 0 ]]; do
    case "$1" in
        --product) product="${2:-}"; shift 2 ;;
        --version) version="${2:-}"; shift 2 ;;
        --release-public-keys) keys="${2:-}"; shift 2 ;;
        --out) output="${2:-}"; shift 2 ;;
        *) fail "unknown argument $1" ;;
    esac
done

case "$product" in
    fleeto) ;;
    status-host) source_script="$repo_root/deploy/status-host/status-host.sh" ;;
    *) fail "--product must be fleeto or status-host" ;;
esac
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z]{1,10}(\.[0-9A-Za-z]{1,10}){0,4})?$ ]] ||
    fail "--version must be MAJOR.MINOR.PATCH with an optional pre-release such as -alpha.1"
[[ -n "$keys" ]] || fail "--release-public-keys is required (an install.sh without keys cannot verify releases)"
[[ -n "$output" ]] || fail "--out is required"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# --- Release public keys as PEM --------------------------------------------------------------------------------------
pem_file="$work/keys.pem"
: >"$pem_file"
IFS=';' read -r -a key_list <<<"$keys"
key_count=0
for key in "${key_list[@]}"; do
    key="$(tr -d '[:space:]' <<<"$key")"
    [[ -n "$key" ]] || continue
    raw="$work/key-$key_count.raw"
    printf '%s' "$key" | base64 -d >"$raw" 2>/dev/null || fail "release public key $((key_count + 1)) is not valid base64"
    [[ "$(stat -c %s "$raw")" -eq 32 ]] || fail "release public key $((key_count + 1)) is not 32 bytes"
    # SubjectPublicKeyInfo for ed25519: SEQUENCE { SEQUENCE { OID 1.3.101.112 } BIT STRING key } (as Ed25519.PublicKeyToPem)
    {
        echo "-----BEGIN PUBLIC KEY-----"
        { printf '\x30\x2a\x30\x05\x06\x03\x2b\x65\x70\x03\x21\x00'; cat "$raw"; } | base64 -w 0
        echo
        echo "-----END PUBLIC KEY-----"
    } >"$work/key-$key_count.pem"
    openssl pkey -pubin -in "$work/key-$key_count.pem" -noout 2>/dev/null || fail "release public key $((key_count + 1)) is not a valid ed25519 key"
    cat "$work/key-$key_count.pem" >>"$pem_file"
    key_count=$((key_count + 1))
done
[[ "$key_count" -gt 0 ]] || fail "no release public keys given"

# --- Embedded templates ----------------------------------------------------------------------------------------------
templates_file="$work/templates.sh"
# names_in <array>: the entries of an array of the source script, one per line between its parentheses.
names_in() {
    awk -v start="readonly $1=(" '$0 == start { inside = 1; next } inside && /^\)/ { exit } inside { gsub(/[" ]/, ""); if ($0 != "") print }' "$source_script"
}
mapfile -t template_names < <(names_in TEMPLATE_FILES)
mapfile -t shared_constants < <(names_in SHARED_CONSTANTS)
mapfile -t shared_functions < <(names_in SHARED_FUNCTIONS)
[[ ${#template_names[@]} -gt 0 ]] || fail "TEMPLATE_FILES not found in $source_script"
{
    if [[ ${#shared_functions[@]} -gt 0 ]]; then
        # bash itself prints the functions, so nothing depends on how they are laid out. Their messages name the other script.
        echo "# Copied from deploy/install.sh by deploy/ci/bundle-install.sh."
        bash -c 'set -e; script="$1"; shift; source "$script"; trap - ERR EXIT
            count="$1"; shift
            for name in "${@:1:count}"; do declare -p "$name"; done
            for name in "${@:count+1}"; do declare -f "$name"; done' _ \
            "$repo_root/deploy/install.sh" "${#shared_constants[@]}" "${shared_constants[@]}" "${shared_functions[@]}" | sed 's/install\.sh/status-host/g'
    fi
    for name in "${template_names[@]}"; do
        file="$repo_root/deploy/$name"
        [[ -f "$file" ]] || fail "template deploy/$name does not exist"
        delimiter="FLEETO_TEMPLATE_END_$(sha256sum "$file" | cut -c1-16)"
        if grep -qx "$delimiter" "$file"; then
            fail "deploy/$name contains its heredoc delimiter"
        fi
        if [[ -n "$(tail -c 1 "$file")" ]]; then
            fail "deploy/$name must end with a newline"
        fi
        function_name="bundled_template_${name//[^a-zA-Z0-9]/_}"
        printf '%s() {\n' "$function_name"
        printf "    cat <<'%s'\n" "$delimiter"
        cat "$file"
        printf '%s\n' "$delimiter"
        printf '}\n'
    done
} >"$templates_file"

# --- Assemble --------------------------------------------------------------------------------------------------------
start_marker='# >>> fleeto-bundle: templates'
end_marker='# <<< fleeto-bundle: templates'
[[ "$(grep -cxF "$start_marker" "$source_script")" -eq 1 && "$(grep -cxF "$end_marker" "$source_script")" -eq 1 ]] \
    || fail "template markers not found exactly once in install.sh"
[[ "$(grep -cx 'STEAAN_RELEASE_PUBLIC_KEY_PEM' "$source_script")" -eq 1 ]] || fail "key placeholder line not found exactly once"
[[ "$(grep -cx 'readonly INSTALLER_VERSION="0.0.0-dev"' "$source_script")" -eq 1 ]] || fail "INSTALLER_VERSION line not found"

awk -v version="$version" -v pem="$pem_file" -v templates="$templates_file" \
    -v start="$start_marker" -v end="$end_marker" '
    $0 == "readonly INSTALLER_VERSION=\"0.0.0-dev\"" { print "readonly INSTALLER_VERSION=\"" version "\""; next }
    $0 == "STEAAN_RELEASE_PUBLIC_KEY_PEM" { while ((getline line < pem) > 0) print line; close(pem); next }
    $0 == start { print; while ((getline line < templates) > 0) print line; close(templates); skipping = 1; next }
    $0 == end { skipping = 0; print; next }
    !skipping { print }
' "$source_script" >"$work/install.sh"

# --- Checks ----------------------------------------------------------------------------------------------------------
bash -n "$work/install.sh" || fail "the bundled install.sh has a syntax error"
if grep -qx 'STEAAN_RELEASE_PUBLIC_KEY_PEM' "$work/install.sh"; then
    fail "the key placeholder is still present"
fi
for name in "${template_names[@]}"; do
    function_name="bundled_template_${name//[^a-zA-Z0-9]/_}"
    # The embedded copy must be byte-identical to the source file.
    diff -q <(bash -c "source '$work/install.sh'; $function_name") "$repo_root/deploy/$name" >/dev/null \
        || fail "embedded template $name differs from deploy/$name"
done

mkdir -p "$(dirname "$output")"
install -m 0755 "$work/install.sh" "$output"
echo "bundle-install: wrote $output (version $version, $key_count release key(s), ${#template_names[@]} templates, sha256 $(sha256sum "$output" | cut -c1-64))"
