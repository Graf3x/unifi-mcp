# Context is the app folder's ./build, so ./config (the API key) is never sent to the builder. It holds src/UnifiMcp and
# the bundled API documents (openapi/network), both covered by SHA256SUMS; the build downloads nothing.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
COPY . .
RUN sha256sum -c SHA256SUMS
RUN dotnet publish src/UnifiMcp/UnifiMcp.csproj -c Release -o /app && chmod -R a+rX /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "unifi-mcp.dll"]
