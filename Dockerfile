# syntax=docker/dockerfile:1
# Pinned multi-platform image manifests: update deliberately with security patches.
FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine@sha256:92a0af16d2c12d44bcbac29e985153764654e7242a42f3627cb5e03aa0a71a73 AS build
WORKDIR /source
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
COPY src/AgentHarness.csproj src/packages.lock.json ./src/
RUN dotnet restore src/AgentHarness.csproj --locked-mode
COPY src/ ./src/
# Microsoft's screen-share embed script is served same-origin but not redistributed in this repository:
# download the pinned version and fail the build unless it matches the audited SHA-256.
COPY container/screenshare-sdk.sha256 ./screenshare-sdk.sha256
RUN mkdir -p src/wwwroot/vendor \
 && wget -q -O src/wwwroot/vendor/screenshare-embed-1.0.0.js \
      https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0/screenshare-embed.js \
 && sha256sum -c screenshare-sdk.sha256
RUN dotnet publish src/AgentHarness.csproj --configuration Release \
    --no-restore --self-contained false --output /publish \
    -p:UseAppHost=false -p:ContinuousIntegrationBuild=true -p:DebugType=None -p:DebugSymbols=false
# Never copy workstation appsettings; this reviewed template contains no credentials.
COPY container/appsettings.json /publish/appsettings.json
# Readable by the app user whatever modes the build context carried (umask, Windows or temp-dir uploads).
RUN chmod -R u=rwX,go=rX /publish

# Alpine-extra includes ICU/timezone data and BusyBox wget (health probe); no Node/SDK.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine-extra@sha256:3c7d55d04c67ac942591cc4a2b03f59477c13b904d2220be39264c235d8dbc93 AS runtime
RUN apk add --no-cache ffmpeg font-dejavu
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0 \
    HOME=/tmp
# Keep application binaries root-owned and non-writable by the app user.
COPY --from=build --chown=0:0 /publish/ ./
# .NET Linux images provide the app account with UID/GID 1654.
USER 1654:1654
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD ["wget", "-q", "-T", "4", "-O", "/dev/null", "http://127.0.0.1:8080/api/health"]
ENTRYPOINT ["dotnet", "AgentHarness.dll"]
