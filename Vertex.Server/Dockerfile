FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
# curl runs the health check (below), and is there for probing the server from inside the container.
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
USER $APP_UID
WORKDIR /app
EXPOSE 5000

# The web UI (Vertex.Web) is built here rather than by the server's dotnet build, which has no Node.js in this image.
# Its output is the same on every platform, so it runs on the build machine's own architecture.
FROM --platform=$BUILDPLATFORM node:26-alpine AS web
WORKDIR /src/Vertex.Web
COPY ["Vertex.Web/package.json", "Vertex.Web/package-lock.json", "./"]
RUN npm ci --include=dev
COPY Vertex.Web/ ./
RUN npm run build

# The SDK stage runs on the build machine's own architecture and cross-compiles for the target (amd64 or arm64),
# so multi-platform builds don't run the compiler under emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS publish
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
# Set by the Release workflow (e.g. VERSION=1.3.0-beta.1, ASSEMBLY_VERSION=1.3.0.0). Empty keeps the .csproj version.
ARG VERSION=
ARG ASSEMBLY_VERSION=
WORKDIR /src
COPY ["Vertex.Server/Vertex.Server.csproj", "Vertex.Server/"]
COPY ["Vertex.Core/Vertex.Core.csproj", "Vertex.Core/"]
# ReadyToRun precompiles the server for the target, so a fresh container serves at full speed from the first request
# instead of JIT-compiling under load (about 90 s on a Raspberry Pi 4). Restore needs it too, for the crossgen package.
RUN dotnet restore "Vertex.Server/Vertex.Server.csproj" -a $TARGETARCH -p:PublishReadyToRun=true
COPY . .
WORKDIR "/src/Vertex.Server"
RUN dotnet publish "./Vertex.Server.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/publish /p:UseAppHost=false -p:PublishReadyToRun=true \
    ${VERSION:+-p:Version=$VERSION} \
    ${ASSEMBLY_VERSION:+-p:AssemblyVersion=$ASSEMBLY_VERSION -p:FileVersion=$ASSEMBLY_VERSION}

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
COPY --from=web /src/Vertex.Web/dist /app/wwwroot
COPY LICENSE /app/LICENSE
# Asks the running server for /healthz on its own port, over whatever that port speaks: HTTPS when VX_TLS_CERT is set
# (any certificate, since it's made out to the public name, not 127.0.0.1), else HTTP/2 without TLS. curl starts in a
# few milliseconds, where 'dotnet VertexServer.dll health' (still there to run by hand) starts a whole runtime every
# 30 s. Unhealthy when Postgres is unreachable; Redis down is only degraded. The start period covers schema upgrades.
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 CMD \
    if [ -n "$VX_TLS_CERT" ]; then curl -fsSk -m 4 "https://127.0.0.1:${VX_HTTP_PORT:-5000}/healthz"; \
    else curl -fsS -m 4 --http2-prior-knowledge "http://127.0.0.1:${VX_HTTP_PORT:-5000}/healthz"; fi || exit 1
ENTRYPOINT ["dotnet", "VertexServer.dll"]
