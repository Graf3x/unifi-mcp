#!/usr/bin/env bash
# The smoke check: asks a running server, from outside, the four things that show it can serve Claude, in order:
# /healthz and the listener it came in on, MCP initialize, tools/list, and a call to unifi_status that reads the console.
#
#   SMOKE_TOKEN=<token> tools/smoke-check.sh <address> [listener]
#
# <address> is the server's base address: the connector's public address with MCP_ACCESS_TOKEN as the token (e.g.
# https://unifi.example.com), or the LAN listener with MCP_LAN_ACCESS_TOKEN (e.g. http://192.168.1.20:7420).
# [listener] is the Unifi-Mcp-Listener value /healthz must name: public, lan or tailnet. Without it any listener passes.
# The token is read from SMOKE_TOKEN, never an argument, so it stays out of shell history; curl reads it from a file only
# you can read, so it stays out of the process list too. Read it into the variable without echoing, e.g.
#   read -rs SMOKE_TOKEN && export SMOKE_TOKEN
# Or name a file that holds it in SMOKE_TOKEN_FILE, as the systemd unit in deploy/systemd does with a credential.
#
# The initialize is at 2025-06-18, so the server opens a session (docs/adr/0003): the check carries its Mcp-Session-Id on
# the later requests and ends it with DELETE on the way out, so a timer that runs it leaves no idle sessions behind.
#
# Prints one "smoke: ok:" or "smoke: FAIL:" line per check and exits 1 when any failed (2 for bad usage). When /healthz
# fails, or names no listener or another one, it stops there: whatever answers may not be the server, so it never gets the
# token. It changes nothing: unifi_status only reads. Needs bash and curl; nothing it prints is secret.
set -euo pipefail

base=${1:?usage: SMOKE_TOKEN=<token> tools/smoke-check.sh <address> [listener]}
base=${base%/}
want=${2:-}
if [ -z "${SMOKE_TOKEN:-}" ] && [ -n "${SMOKE_TOKEN_FILE:-}" ]; then
  if [ ! -r "$SMOKE_TOKEN_FILE" ]; then echo "smoke: SMOKE_TOKEN_FILE names no file this user can read" >&2; exit 2; fi
  SMOKE_TOKEN=$(head -n 1 "$SMOKE_TOKEN_FILE" | tr -d '\r\n')
fi
if [ -z "${SMOKE_TOKEN:-}" ]; then
  echo "smoke: set SMOKE_TOKEN to the server's access token first (read -rs SMOKE_TOKEN && export SMOKE_TOKEN)," \
    "or SMOKE_TOKEN_FILE to a file that holds it" >&2
  exit 2
fi

umask 077
work=$(mktemp -d)
session=
# Ends the session the initialize opened, if any, then removes the work folder.
finish() {
  if [ -n "$session" ]; then
    curl -s -o /dev/null --max-time 10 -X DELETE -H @"$work/auth" -H "Mcp-Session-Id: $session" "$base/mcp" || true
  fi
  rm -rf "$work"
}
trap finish EXIT
printf 'Authorization: Bearer %s\n' "$SMOKE_TOKEN" > "$work/auth"
failed=0
pass() { echo "smoke: ok: $*"; }
fail() { echo "smoke: FAIL: $*"; failed=1; }

# The JSON-RPC answer in a response body: the data line of an event stream, or the body itself.
answer() { if grep -q '^data: ' "$1"; then sed -n 's/^data: //p' "$1"; else cat "$1"; fi; }

# rpc <name> <JSON-RPC request>: POSTs it to /mcp with the token and the session, if there is one; the body lands in
# $work/<name>, the headers in $work/<name>.headers, and the status is printed.
protocol=
rpc() {
  printf '%s' "$2" > "$work/$1.request"
  : > "$work/$1.headers"
  curl -s -o "$work/$1" -D "$work/$1.headers" -w '%{http_code}' --max-time 30 -H @"$work/auth" \
    -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
    ${protocol:+-H "MCP-Protocol-Version: $protocol"} ${session:+-H "Mcp-Session-Id: $session"} \
    --data-binary @"$work/$1.request" "$base/mcp" || true
}

# ---- 1. /healthz, and the listener that answered ----
: > "$work/health.headers"
code=$(curl -s -o /dev/null -D "$work/health.headers" -w '%{http_code}' --max-time 10 "$base/healthz" || true)
listener=$(tr -d '\r' < "$work/health.headers" | grep -i '^unifi-mcp-listener:' | tail -n 1 | cut -d: -f2- | tr -d ' ' || true)
if [ "$code" != 200 ] || [ -z "$listener" ]; then
  fail "healthz -> ${code:-000}${listener:+ on the $listener listener}, expected 200 with a Unifi-Mcp-Listener header"
elif [ -n "$want" ] && [ "$listener" != "$want" ]; then
  fail "healthz came in on the $listener listener, expected $want"
else
  pass "healthz -> 200 on the $listener listener"
fi
# Every request below carries the token.
if [ "$failed" -ne 0 ]; then echo "smoke: failed; the token was not sent, so the other checks did not run" >&2; exit 1; fi

# ---- 2. MCP initialize ----
code=$(rpc initialize '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"unifi-mcp-smoke-check","version":"1"}}}')
init=$(answer "$work/initialize" 2>/dev/null || true)
protocol=$(sed -n 's/.*"protocolVersion":"\([0-9A-Za-z.-]*\)".*/\1/p' <<< "$init" | head -n 1)
# The session the answer opened, if it opened one; the initialized notification completes the handshake.
session=$(tr -d '\r' < "$work/initialize.headers" | grep -i '^mcp-session-id:' | tail -n 1 | cut -d: -f2- | tr -d ' ' || true)
if [ -n "$session" ]; then
  rpc initialized '{"jsonrpc":"2.0","method":"notifications/initialized"}' > /dev/null
fi
if [ "$code" = 200 ] && grep -q '"result"' <<< "$init" && [ -n "$protocol" ]; then
  pass "initialize -> protocol $protocol"
else
  fail "initialize -> ${code:-000}$( [ "$code" = 401 ] && echo ' (the token was refused)' )"
fi

# ---- 3. tools/list ----
code=$(rpc tools-list '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}')
tools=$(answer "$work/tools-list" 2>/dev/null || true)
count=$( (grep -o '"inputSchema"' <<< "$tools" || true) | wc -l | tr -d ' ')
if [ "$code" = 200 ] && grep -q '"name":"unifi_status"' <<< "$tools"; then
  pass "tools/list -> $count tools, unifi_status among them"
else
  fail "tools/list -> ${code:-000}, expected a list with unifi_status"
fi

# ---- 4. unifi_status, which reads the console ----
code=$(rpc unifi-status '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"unifi_status","arguments":{}}}')
status=$(answer "$work/unifi-status" 2>/dev/null || true)
console=$(grep -o 'Console: UniFi Network [0-9][0-9.]*' <<< "$status" | head -n 1 || true)
if [ "$code" = 200 ] && grep -q '"result"' <<< "$status" && ! grep -q '"isError":true' <<< "$status" && [ -n "$console" ]; then
  pass "unifi_status -> ${console#Console: }"
elif [ "$code" = 200 ] && grep -q 'Console: could not read it' <<< "$status"; then
  fail "unifi_status -> the server could not read the console"
else
  fail "unifi_status -> ${code:-000}, expected the console's version"
fi

if [ "$failed" -ne 0 ]; then echo "smoke: failed" >&2; exit 1; fi
echo "smoke: passed"
