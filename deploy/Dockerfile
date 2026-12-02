# Context is the app folder's ./build, so ./config (the API key) is never sent to the builder. It holds src/UnifiMcp and
# the bundled API documents (openapi/network), both covered by SHA256SUMS; the build downloads nothing.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src
COPY . .
RUN sha256sum -c SHA256SUMS
RUN dotnet publish src/UnifiMcp/UnifiMcp.csproj -c Release -o /app && chmod -R a+rX /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "unifi-mcp.dll"]
