#!/usr/bin/env bash
# Installs the MCP Registry's publisher CLI into ./bin for the registry jobs in .github/workflows/image.yml, after two
# checks: the archive's SHA-256 pinned below, and its Sigstore bundle, which must be signed by the registry repository's
# own release workflow for exactly this tag. Needs cosign on PATH (sigstore/cosign-installer). Linux amd64 only.
# To move to a newer publisher, change version and sha256 together (the release's mcp-publisher_linux_amd64.tar.gz).
set -euo pipefail

version=v1.8.21
sha256=ca2e5b24e8fc2718be4bb58ab086b39b7d60c79840c24b2057bc3f36d6ab2a59
asset=mcp-publisher_linux_amd64.tar.gz
base="https://github.com/modelcontextprotocol/registry/releases/download/${version}"

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
curl -fsSL -o "$work/$asset" "$base/$asset"
curl -fsSL -o "$work/$asset.sigstore.json" "$base/$asset.sigstore.json"
echo "$sha256  $work/$asset" | sha256sum -c -
cosign verify-blob --bundle "$work/$asset.sigstore.json" \
  --certificate-identity "https://github.com/modelcontextprotocol/registry/.github/workflows/release.yml@refs/tags/$version" \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  "$work/$asset"
mkdir -p bin
tar -xzf "$work/$asset" -C bin mcp-publisher
bin/mcp-publisher --version
