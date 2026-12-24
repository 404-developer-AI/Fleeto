# syntax=docker/dockerfile:1
#
# fleeto-caddy: the host-level reverse proxy, one per VPS. Caddy with the layer4 module (caddy-l4), so connections
# for agents.<fqdn> are routed by TLS SNI to the instance gateway without being decrypted. Build context: this
# directory (caddy-l4.patch is copied in). Released as ghcr.io/404-developer-ai/fleeto-caddy and pulled by digest.
#
# Versions are pinned: Caddy by tag, caddy-l4 by tag (module content is verified against the Go checksum database),
# base images by digest. Bump them together, renew the patch and re-run the Caddyfile adapt test in CI.
#
# caddy-l4.patch is a small change of our own to the listener of caddy-l4, with its tests, which the build runs: an error that passes
# (no free file descriptor) never stops port 443, and a write to a client that no longer reads ends after a minute. Drop it when the
# module does both.
ARG CADDY_BUILDER_IMAGE=caddy:2.11.9-builder-alpine@sha256:9b3b78b3c3217d80a9c3b1ed0bef225f88a08b13b6ab49d2acb9c25236ce2d8b
ARG CADDY_RUNTIME_IMAGE=caddy:2.11.9-alpine@sha256:003a97808e781aa9f7e75cc2f43d34d461099031faf5e20faefb9f61126836f0

FROM ${CADDY_BUILDER_IMAGE} AS build
SHELL ["/bin/ash", "-o", "pipefail", "-c"]
ARG CADDY_VERSION=v2.11.9
ARG CADDY_L4_VERSION=v0.1.3
ENV GOTOOLCHAIN=local GOFLAGS=-trimpath
COPY caddy-l4.patch /src/
RUN go mod download "github.com/mholt/caddy-l4@${CADDY_L4_VERSION}" \
    && cp -r "$(go env GOMODCACHE)/github.com/mholt/caddy-l4@${CADDY_L4_VERSION}" /src/caddy-l4 \
    && chmod -R u+w /src/caddy-l4 \
    && cd /src/caddy-l4 \
    && git apply /src/caddy-l4.patch \
    && go test -count=1 -timeout 2m -run 'Fleeto' ./layer4 ./modules/l4proxy
RUN xcaddy build "${CADDY_VERSION}" \
        --with "github.com/mholt/caddy-l4=/src/caddy-l4" \
        --output /out/caddy \
    && /out/caddy list-modules > /tmp/caddy-modules \
    && grep -qx 'layer4' /tmp/caddy-modules \
    && /out/caddy version

FROM ${CADDY_RUNTIME_IMAGE} AS runtime
COPY --from=build /out/caddy /usr/bin/caddy
# Certificates and the ACME account live in /data (a volume); the generated Caddyfile is mounted read-only in
# /etc/caddy. The admin API listens on a unix socket in /run/caddy only, never on TCP.
ENV XDG_DATA_HOME=/data XDG_CONFIG_HOME=/config
# The generated Caddyfile always contains a loopback-only health site on 127.0.0.1:2020. With an instance, port 443
# must listen too (01BB, state 0A); looking it up makes no connection, which the log would show as an error.
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD wget -q -O /dev/null http://127.0.0.1:2020/ && { ! grep -q 'servers :443' /etc/caddy/Caddyfile || grep -qE ':01BB [0-9A-F]+:0000 0A' /proc/net/tcp /proc/net/tcp6; }
ENTRYPOINT ["caddy"]
CMD ["run", "--config", "/etc/caddy/Caddyfile", "--adapter", "caddyfile"]
