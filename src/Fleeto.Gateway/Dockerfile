# syntax=docker/dockerfile:1
#
# fleeto-gateway: agent endpoint (HTTPS 8443, TLS passed through untouched by the host Caddy) and health endpoint
# (HTTP 8081, container-internal). It also carries the agent and watchdog binaries it serves for agent updates (/app/agent, 0.2.1), built
# exactly as in the web image. Build context: repository root.
#
# Base images are pinned by digest; bump tag and digest together.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd
ARG DOTNET_ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7
ARG GOLANG_IMAGE=golang:1.27.5@sha256:69a66737734b5ce5a8fd0d5f4a6f2cfa052d4c5771d9617947b0603680551deb

# ---------------------------------------------------------------------------------------------------------------
# Agent binaries: must stay identical to the agent stage of src/Fleeto.Web/Dockerfile (the release workflow compares both images).
FROM ${GOLANG_IMAGE} AS agent
SHELL ["/bin/bash", "-o", "pipefail", "-c"]
WORKDIR /src/agent
ENV CGO_ENABLED=0 GOTOOLCHAIN=local GOFLAGS=-mod=readonly
COPY agent/go.mod agent/go.sum ./
RUN go mod download && go mod verify
COPY agent/ ./
ARG FLEETO_VERSION=0.0.0-dev
ARG FLEETO_RELEASE_PUBLIC_KEYS=""
# The agent and the watchdog (0.2.1) for every supported platform: Windows and Linux, amd64 and arm64. Reproducible (-trimpath, no VCS
# stamp, pinned toolchain): the release workflow builds this stage on its own to list the SHA-256 of each binary in the signed manifest,
# then checks the binaries in the web and gateway images against it.
RUN pkg=github.com/404-developer-AI/Fleeto/agent/internal/version \
    && for platform in windows-amd64 windows-arm64 linux-amd64 linux-arm64; do \
        goos="${platform%-*}"; goarch="${platform#*-}"; suffix=""; \
        if [ "$goos" = windows ]; then suffix=".exe"; fi; \
        mkdir -p "/out/${platform}"; \
        for component in agent watchdog; do \
            GOOS="$goos" GOARCH="$goarch" go build -trimpath -buildvcs=false \
                -ldflags "-s -w -buildid= -X ${pkg}.Version=${FLEETO_VERSION} -X '${pkg}.ReleasePublicKeys=${FLEETO_RELEASE_PUBLIC_KEYS}'" \
                -o "/out/${platform}/fleeto-${component}${suffix}" ./cmd/fleeto-${component}; \
        done; \
    done \
    && (cd /out && sha256sum */fleeto-agent */fleeto-agent.exe */fleeto-watchdog */fleeto-watchdog.exe > SHA256SUMS)

# ---------------------------------------------------------------------------------------------------------------

FROM ${DOTNET_SDK_IMAGE} AS build
SHELL ["/bin/bash", "-o", "pipefail", "-c"]
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Fleeto.Core/Fleeto.Core.csproj src/Fleeto.Core/
COPY src/Fleeto.Protocol/Fleeto.Protocol.csproj src/Fleeto.Protocol/
COPY src/Fleeto.StatusPages/Fleeto.StatusPages.csproj src/Fleeto.StatusPages/
COPY src/Fleeto.Infrastructure/Fleeto.Infrastructure.csproj src/Fleeto.Infrastructure/
COPY src/Fleeto.Gateway/Fleeto.Gateway.csproj src/Fleeto.Gateway/
RUN dotnet restore src/Fleeto.Gateway/Fleeto.Gateway.csproj

COPY src/Fleeto.Core/ src/Fleeto.Core/
COPY src/Fleeto.Protocol/ src/Fleeto.Protocol/
COPY src/Fleeto.StatusPages/ src/Fleeto.StatusPages/
COPY src/Fleeto.Infrastructure/ src/Fleeto.Infrastructure/
COPY src/Fleeto.Gateway/ src/Fleeto.Gateway/

# Semicolon-separated base64 ed25519 keys; ';' is escaped as %3B for the MSBuild command line.
ARG FLEETO_LICENSE_PUBLIC_KEYS=""
ARG FLEETO_RELEASE_PUBLIC_KEYS=""
RUN dotnet publish src/Fleeto.Gateway/Fleeto.Gateway.csproj -c Release --no-restore -o /app \
        -p:UseAppHost=false \
        "-p:FleetoLicensePublicKeys=$(printf '%s' "$FLEETO_LICENSE_PUBLIC_KEYS" | sed 's/;/%3B/g')" \
        "-p:FleetoReleasePublicKeys=$(printf '%s' "$FLEETO_RELEASE_PUBLIC_KEYS" | sed 's/;/%3B/g')" \
    && rm -f /app/appsettings.Development.json \
    && test -f /app/Fleeto.Gateway.dll

FROM ${DOTNET_ASPNET_IMAGE} AS runtime
# curl is the only extra package: the HTTP health check needs a client and the gateway has no healthcheck mode.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --system --gid 10001 fleeto \
    && useradd --system --uid 10001 --gid 10001 --home-dir /nonexistent --no-create-home --shell /usr/sbin/nologin fleeto
WORKDIR /app
COPY --from=build --chown=root:root /app/ /app/
COPY --from=agent --chown=root:root /out/ /app/agent/

# Kestrel endpoints come from the Gateway configuration section, not from ASPNETCORE_URLS / ASPNETCORE_HTTP_PORTS.
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0 \
    ASPNETCORE_HTTP_PORTS= \
    Fleeto__Database__Host=postgres \
    Fleeto__Database__Name=fleeto \
    Gateway__ListenAddress=0.0.0.0 \
    Gateway__AgentPort=8443 \
    Gateway__HealthPort=8081 \
    Gateway__AgentBinariesDirectory=/app/agent \
    Gateway__ReleaseDirectory=/app/release

USER 10001:10001
EXPOSE 8443
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD ["curl", "--fail", "--silent", "--show-error", "--max-time", "4", "--output", "/dev/null", "http://127.0.0.1:8081/health"]
ENTRYPOINT ["dotnet", "/app/Fleeto.Gateway.dll"]
