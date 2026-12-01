# Context is the app folder's ./build, so ./config (the API key) is never sent to the builder. It holds src/UnifiMcp and
# the bundled API documents (openapi/network), both covered by SHA256SUMS; the build downloads nothing.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src
COPY . .
RUN sha256sum -c SHA256SUMS
RUN dotnet publish src/UnifiMcp/UnifiMcp.csproj -c Release -o /app && chmod -R a+rX /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "unifi-mcp.dll"]
