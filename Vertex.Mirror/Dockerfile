# VertexMirror: keeps a Vertex branch and a git repository and/or Perforce depot path in step. See https://github.com/EntexInteractive/Vertex/wiki/mirroring.
#
#   docker build -f Vertex.Mirror/Dockerfile -t vertex-mirror .
#   docker build -f Vertex.Mirror/Dockerfile --build-arg P4=1 -t vertex-mirror:p4 .   (adds the Perforce CLI)
#
# The Perforce command-line client is proprietary, so published images don't include it: build with P4=1 (it comes
# from Perforce's own package repository), or mount a p4 binary at /usr/local/bin/p4.

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS base
ARG P4=
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends git ca-certificates openssh-client \
    && if [ -n "$P4" ]; then \
         apt-get install -y --no-install-recommends curl gnupg \
         && curl -fsSL https://package.perforce.com/perforce.pubkey | gpg --dearmor -o /usr/share/keyrings/perforce.gpg \
         && echo "deb [signed-by=/usr/share/keyrings/perforce.gpg] https://package.perforce.com/apt/ubuntu noble release" > /etc/apt/sources.list.d/perforce.list \
         && apt-get update && apt-get install -y --no-install-recommends helix-cli; \
       fi \
    && rm -rf /var/lib/apt/lists/* \
    && git config --system --add safe.directory "*" \
    && mkdir -p /var/lib/vertex-mirror && chown $APP_UID /var/lib/vertex-mirror
USER $APP_UID
# The root folder: config.yml, keys and the mirrors' work folders.
ENV VX_MIRROR_ROOT=/var/lib/vertex-mirror
VOLUME /var/lib/vertex-mirror
WORKDIR /app

# The SDK stage runs on the build machine's own architecture and cross-compiles for the target (amd64 or arm64).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS publish
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
# Set by the release workflows (e.g. VERSION=1.3.0-beta.1, ASSEMBLY_VERSION=1.3.0.0). Empty keeps the .csproj version.
ARG VERSION=
ARG ASSEMBLY_VERSION=
WORKDIR /src
COPY ["Vertex.Mirror/Vertex.Mirror.csproj", "Vertex.Mirror/"]
COPY ["Vertex.Core/Vertex.Core.csproj", "Vertex.Core/"]
RUN dotnet restore "Vertex.Mirror/Vertex.Mirror.csproj" -a $TARGETARCH -p:PublishReadyToRun=true
COPY . .
WORKDIR "/src/Vertex.Mirror"
RUN dotnet publish "./Vertex.Mirror.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH -o /app/publish /p:UseAppHost=false -p:PublishReadyToRun=true \
    ${VERSION:+-p:Version=$VERSION} \
    ${ASSEMBLY_VERSION:+-p:AssemblyVersion=$ASSEMBLY_VERSION -p:FileVersion=$ASSEMBLY_VERSION}

FROM base AS final
COPY --from=publish /app/publish .
COPY LICENSE /app/LICENSE
# The mirror keeps <root>/.health fresh; this reads it. Unhealthy when the process is stuck, can't write its root
# folder, or has no valid config.yml to run (docker inspect shows the reason).
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 CMD ["dotnet", "VertexMirror.dll", "health"]
ENTRYPOINT ["dotnet", "VertexMirror.dll"]
