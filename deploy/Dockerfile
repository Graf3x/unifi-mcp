# Context is the app folder's ./build, so ./config (the API key) is never sent to the builder. It holds src/UnifiMcp and
# the bundled API documents (openapi/network), both covered by SHA256SUMS; the build downloads nothing.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /src
COPY . .
RUN sha256sum -c SHA256SUMS
RUN dotnet publish src/UnifiMcp/UnifiMcp.csproj -c Release -o /app && chmod -R a+rX /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "unifi-mcp.dll"]
