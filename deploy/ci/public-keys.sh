#!/usr/bin/env bash
# Prints the public keys of a file in deploy/keys/ on one line, separated by semicolons: the value of the build properties
# FLEETO_RELEASE_PUBLIC_KEYS and FLEETO_LICENSE_PUBLIC_KEYS. Fails on a line that is not an ed25519 public key.
#
# Usage: deploy/ci/public-keys.sh <file>
set -Eeuo pipefail

keys=()
while IFS= read -r line; do
    line="${line%$'\r'}"
    [[ -n "$line" && "$line" != \#* ]] || continue
    [[ "$line" =~ ^[A-Za-z0-9+/]{43}=$ ]] || { echo "public-keys: $1 holds a line that is not a public key" >&2; exit 1; }
    keys+=("$line")
done <"$1"
[[ ${#keys[@]} -gt 0 ]] || { echo "public-keys: $1 holds no key" >&2; exit 1; }
(IFS=';'; printf '%s\n' "${keys[*]}")
