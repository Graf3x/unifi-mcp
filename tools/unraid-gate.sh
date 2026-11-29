#!/usr/bin/env bash
# Starts one built image the way Unraid runs unraid/unifi-mcp.xml, and fails unless it serves: every port, variable and
# Extra Parameter comes from the template itself (each port on 127.0.0.1 here, on another host port), the masked token is
# filled with a random one and the API key left empty, so the server never contacts a console. CI runs it beside
# tools/registry-gate.sh on every image it builds.
#
#   tools/unraid-gate.sh <image> [platform]
#
# Needs Docker, curl and python3.
set -euo pipefail

image=${1:?usage: tools/unraid-gate.sh <image> [platform]}
platform=${2:-}
template=${UNRAID_TEMPLATE:-unraid/unifi-mcp.xml}
name="unifi-mcp-unraid-gate-$$"
token=$(head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')
lan_port=18420
setup_port=18198

# The template's docker run arguments, NUL separated, as Unraid's Docker manager builds them from the form.
mapfile -d '' args < <(python3 -I - "$template" "$token" "$lan_port" "$setup_port" <<'PY'
import shlex, sys, xml.etree.ElementTree as ET

template, token, lan_port, setup_port = sys.argv[1:5]
root = ET.parse(template).getroot()
out = []
host_ports = {"7420": lan_port, "5198": setup_port}
for c in root.iter("Config"):
    kind, target = c.get("Type"), c.get("Target")
    value = (c.text or c.get("Default") or "").strip()
    if kind == "Port":
        if target not in host_ports:
            sys.exit(f"unraid-gate: FAIL: the template publishes port {target}, which this gate does not know")
        out += ["-p", f"127.0.0.1:{host_ports[target]}:{target}/{c.get('Mode') or 'tcp'}"]
    elif kind == "Variable":
        if target == "MCP_LAN_ACCESS_TOKEN":
            value = token
        elif target == "UNIFI_API_KEY":
            continue
        if value:
            out += ["-e", f"{target}={value}"]
    else:
        sys.exit(f"unraid-gate: FAIL: a {kind} entry ({c.get('Name')}); this gate knows ports and variables only")
out += shlex.split(root.findtext("ExtraParams") or "")
sys.stdout.write("".join(a + "\0" for a in out))
PY
)
if [ "${#args[@]}" -eq 0 ]; then echo "unraid-gate: FAIL: no arguments from $template" >&2; exit 1; fi

cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    echo "---- container log ----" >&2
    docker logs "$name" >&2 2>&1 || true
  fi
  docker rm -f "$name" >/dev/null 2>&1 || true
}
trap cleanup EXIT

docker run -d --name "$name" ${platform:+--platform "$platform"} "${args[@]}" "$image" >/dev/null

# Healthy: the image's own HEALTHCHECK, which reaches mcp.sock in the template's tmpfs.
deadline=$((SECONDS + ${GATE_TIMEOUT:-150}))
while :; do
  state=$(docker inspect -f '{{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' "$name")
  case $state in
    "running healthy") break ;;
    "running unhealthy") echo "unraid-gate: FAIL: unhealthy" >&2; exit 1 ;;
    running\ *) ;;
    *) echo "unraid-gate: FAIL: the container stopped ($state)" >&2; exit 1 ;;
  esac
  if [ "$SECONDS" -ge "$deadline" ]; then echo "unraid-gate: FAIL: not healthy in time ($state)" >&2; exit 1; fi
  sleep 2
done
echo "unraid-gate: ok: healthy"
if [ "$(docker inspect -f '{{.HostConfig.ReadonlyRootfs}}' "$name")" != true ]; then
  echo "unraid-gate: FAIL: the template's root filesystem is writable" >&2; exit 1
fi
echo "unraid-gate: ok: read-only root filesystem"

base="http://127.0.0.1:$lan_port"
listener=$(curl -s --max-time 5 -D - -o /dev/null "$base/healthz" | tr -d '\r' | sed -n 's/^[Uu]nifi-[Mm]cp-[Ll]istener: //p')
if [ "$listener" != lan ]; then echo "unraid-gate: FAIL: port $lan_port's /healthz came from '${listener:-nothing}', not the LAN listener" >&2; exit 1; fi
echo "unraid-gate: ok: the MCP port reaches the LAN listener"

initialize='{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"unraid-gate","version":"1"}}}'
mcp() {
  local status rc=0
  status=$(curl -s --max-time 10 -o /dev/null -w '%{http_code}' -X POST "$base/mcp" -H 'Content-Type: application/json' \
    -H 'Accept: application/json, text/event-stream' "$@" --data "$initialize") || rc=$?
  if [ "$rc" -ne 0 ]; then status="no complete answer (curl exit $rc, HTTP ${status:-none})"; fi
  echo "$status"
}
with=$(mcp -H "Authorization: Bearer $token")
if [ "$with" != 200 ]; then echo "unraid-gate: FAIL: /mcp with the token answered $with, not 200" >&2; exit 1; fi
without=$(mcp)
if [ "$without" != 401 ]; then echo "unraid-gate: FAIL: /mcp without the token answered $without, not 401" >&2; exit 1; fi
echo "unraid-gate: ok: /mcp answers with the token and refuses a caller without it"

# The WebUI button opens the setup page without its key: locked, never the page itself.
setup=$(curl -s --max-time 5 -o /dev/null -w '%{http_code}' "http://127.0.0.1:$setup_port/setup") || true
if [ "$setup" != 401 ]; then echo "unraid-gate: FAIL: the setup page without its key answered $setup, not 401" >&2; exit 1; fi
echo "unraid-gate: ok: the setup page port answers, locked without the key from the log"
