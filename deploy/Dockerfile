# Context is the app folder's ./build, so ./config (the API key) is never sent to the builder. It holds src/UnifiMcp and
# the bundled API documents (openapi/network), both covered by SHA256SUMS, so no document is downloaded. The publish does
# restore NuGet packages from nuget.org, at the versions in the csproj; SHA256SUMS does not cover their contents.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /src
COPY . .
RUN sha256sum -c SHA256SUMS
RUN dotnet publish src/UnifiMcp/UnifiMcp.csproj -c Release -o /app && chmod -R a+rX /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "unifi-mcp.dll"]
