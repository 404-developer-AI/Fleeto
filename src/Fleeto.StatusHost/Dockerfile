# syntax=docker/dockerfile:1
#
# status-host: shows the public status pages and measures web sites and lines from outside (MD-Files/STATUS-PAGES.md). Released as a
# file of its own signed release, not as a package. Build context: repository root.
#
# Base images are pinned by digest; bump tag and digest together.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd
ARG DOTNET_ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7

FROM ${DOTNET_SDK_IMAGE} AS build
SHELL ["/bin/bash", "-o", "pipefail", "-c"]
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Fleeto.StatusPages/Fleeto.StatusPages.csproj src/Fleeto.StatusPages/
COPY src/Fleeto.StatusHost/Fleeto.StatusHost.csproj src/Fleeto.StatusHost/
RUN dotnet restore src/Fleeto.StatusHost/Fleeto.StatusHost.csproj

COPY src/Fleeto.StatusPages/ src/Fleeto.StatusPages/
# The one rule for addresses that may be measured; nothing else of Fleeto is in this image.
COPY src/Fleeto.Infrastructure/Security/NetworkAddressPolicy.cs src/Fleeto.Infrastructure/Security/
COPY src/Fleeto.StatusHost/ src/Fleeto.StatusHost/
RUN dotnet publish src/Fleeto.StatusHost/Fleeto.StatusHost.csproj -c Release --no-restore -o /app -p:UseAppHost=false \
    && test -f /app/status-host.dll

FROM ${DOTNET_ASPNET_IMAGE} AS runtime
# curl is the only extra package: the health check needs a client.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --system --gid 10001 status \
    && useradd --system --uid 10001 --gid 10001 --home-dir /nonexistent --no-create-home --shell /usr/sbin/nologin status \
    && install -d -o 10001 -g 10001 -m 0700 /var/lib/status-host
WORKDIR /app
COPY --from=build --chown=root:root /app/ /app/

ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0 \
    ASPNETCORE_HTTP_PORTS=8080

USER 10001:10001
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --start-interval=2s --retries=3 \
    CMD ["curl", "--fail", "--silent", "--max-time", "4", "--output", "/dev/null", "http://127.0.0.1:8080/health"]
ENTRYPOINT ["dotnet", "/app/status-host.dll"]
