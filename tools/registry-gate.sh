#!/usr/bin/env bash
# Starts one built image the way the MCP Registry's listing (server.json) runs it, and fails unless it serves: a plain
# `docker run` as the image's own user, no mounts, the token-only listener published on 127.0.0.1 only, with the port
# and listener read from server.json itself. CI runs it beside tools/image-gate.sh on every image it builds.
#
#   tools/registry-gate.sh <image> [platform]
#
# Needs Docker, curl and jq. Every value is synthetic and no API key is set, so the server never contacts a console.
set -euo pipefail

image=${1:?usage: tools/registry-gate.sh <image> [platform]}
platform=${2:-}
host_port=${GATE_LAN_PORT:-17420}
name="unifi-mcp-registry-gate-$$"
listing=$(jq -c '.packages[0]' server.json)
publish=$(jq -r '.runtimeArguments[] | select(.name == "-p") | .value' <<< "$listing")
listen=$(jq -r '.environmentVariables[] | select(.name == "MCP_LAN_LISTEN") | .value' <<< "$listing")
container_port=${publish##*:}
token=$(head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')

cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    echo "---- container log ----" >&2
    docker logs "$name" >&2 2>&1 || true
  fi
  docker rm -f "$name" >/dev/null 2>&1 || true
}
trap cleanup EXIT

# As the listing runs it, on another host port so it never meets a server already on 7420.
docker run -d --name "$name" ${platform:+--platform "$platform"} \
  -p "127.0.0.1:$host_port:$container_port" \
  -e UNIFI_URL=https://192.168.1.1 -e MCP_LAN_LISTEN="$listen" -e MCP_LAN_ACCESS_TOKEN="$token" \
  "$image" >/dev/null

base="http://127.0.0.1:$host_port"
code=000
for _ in $(seq 1 60); do
  if [ "$(docker inspect -f '{{.State.Running}}' "$name")" != true ]; then
    echo "registry-gate: FAIL: the container stopped" >&2
    exit 1
  fi
  code=$(curl -s -o /dev/null -w '%{http_code}' "$base/healthz" || true)
  if [ "$code" = 200 ]; then break; fi
  sleep 1
done
if [ "$code" != 200 ]; then echo "registry-gate: FAIL: $base/healthz answered $code, not 200" >&2; exit 1; fi
echo "registry-gate: ok: healthy, with no mounts, as the image's own user"

# An MCP initialize through the listing's transport: with the token from its Authorization header, and without.
initialize='{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"registry-gate","version":"1"}}}'
mcp() {
  curl -s -o /dev/null -w '%{http_code}' -X POST "$base/mcp" -H 'Content-Type: application/json'     -H 'Accept: application/json, text/event-stream' "$@" --data "$initialize" || true
}
with=$(mcp -H "Authorization: Bearer $token")
if [ "$with" != 200 ]; then echo "registry-gate: FAIL: /mcp with the token answered $with, not 200" >&2; exit 1; fi
echo "registry-gate: ok: /mcp answers with the token"
without=$(mcp)
if [ "$without" != 401 ]; then echo "registry-gate: FAIL: /mcp without the token answered $without, not 401" >&2; exit 1; fi
echo "registry-gate: ok: and refuses a caller without it"
