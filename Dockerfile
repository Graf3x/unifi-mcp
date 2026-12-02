# syntax=docker/dockerfile:1
# The published image (ghcr.io/<owner>/unifi-mcp) and `docker compose build`. Build context: the repository root.
# deploy/Dockerfile is the owner's Fleet build (a checksummed ./build folder) and is separate from this one.
#
# Multi-arch without emulation: the SDK stage runs on the build machine and cross-publishes for TARGETARCH
# (amd64 or arm64); the runtime stage only copies files.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
ARG TARGETARCH
WORKDIR /src
COPY src/UnifiMcp/UnifiMcp.csproj src/UnifiMcp/
RUN dotnet restore src/UnifiMcp/UnifiMcp.csproj -a "$TARGETARCH"
COPY openapi/ openapi/
# The setup page carries the README's setup guides and diagrams.
COPY README.md ./
COPY docs/images/ docs/images/
COPY src/UnifiMcp/ src/UnifiMcp/
RUN dotnet publish src/UnifiMcp/UnifiMcp.csproj -c Release -a "$TARGETARCH" --self-contained false --no-restore -o /app \
 && chmod -R a+rX /app

# The servicing patch the tests run on: never older than the ASP.NET packages in UnifiMcp.csproj (ReleaseTests checks),
# and the same in deploy/Dockerfile. CI starts every build of this image with tools/image-gate.sh before it is published.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21
# The MCP Registry checks this label against server.json's name before it lists the image (ReleaseTests: byte for byte).
LABEL io.modelcontextprotocol.server.name="io.github.Graf3x/unifi-mcp"
# The release, for a local build too; tools/release.sh moves it with the csproj Version (ReleaseTests check they agree).
LABEL org.opencontainers.image.version="0.13.0"
ENV DOTNET_EnableDiagnostics=0
# The default socket folders and /data, owned by the image's user, so a plain `docker run` with no mounts (the MCP
# Registry's listing, server.json) starts. Compose and the gate mount their own folders over them.
RUN mkdir -p /data /run/unifi-mcp /run/unifi-mcp-public  && chown "$APP_UID" /data /run/unifi-mcp /run/unifi-mcp-public  && chmod 700 /data /run/unifi-mcp /run/unifi-mcp-public
WORKDIR /app
COPY --from=build /app .
# The image's non-root user; docker-compose.yml overrides it with PUID:PGID so the bind mounts are writable.
USER $APP_UID
# Up or not (not whether it is configured): GETs /healthz on mcp.sock, since the image has no curl.
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 CMD ["dotnet", "unifi-mcp.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "unifi-mcp.dll"]
