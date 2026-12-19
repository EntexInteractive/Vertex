FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 5000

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
COPY LICENSE /app/LICENSE
# Asks the running server for /healthz on its own port (HTTP/2 or HTTPS, whichever VX_HTTP_PORT serves); the image has
# no curl. Unhealthy when Postgres is unreachable; Redis down is only degraded. The start period covers schema upgrades.
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 CMD ["dotnet", "VertexServer.dll", "health"]
ENTRYPOINT ["dotnet", "VertexServer.dll"]
