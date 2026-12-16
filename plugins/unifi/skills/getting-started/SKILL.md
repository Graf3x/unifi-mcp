---
name: getting-started
description: Check that the unifi-mcp server is connected and configured, and find the right tool for a question about the UniFi network. Use when the user first asks about their UniFi network, clients, devices, Wi-Fi or internet health, or when a unifi tool call fails to connect.
---

# Getting started with unifi-mcp

The `unifi` MCP server answers questions about one UniFi Network console that the user runs at home. It reads only,
unless its owner turned writes on. These steps are the same in Claude Code and in Codex.

## First call

Call the server's `getting_started` tool. It says whether the server is configured, which version it runs, whether
writes are on, and which tools to use. If it says the server is not configured, tell the user which setting it names
and point them to the setup page link in the server's startup log; don't guess values.

## Picking a tool

- Who is on a network: `who_is_on_network_faq`. Where a client plugs in: `client_path_faq`. A fixed IP:
  `dhcp_reservation_faq`. Offline devices and firmware: `network_health_faq`.
- Internet drops: `internet_health_faq`. Wi-Fi channels: `wifi_health_faq`. Port errors: `device_diagnostics_faq`.
  One client's trouble: `client_diagnostics_faq`, then `system_log`.
- Anything else: `search_operations` to find an operation, `describe_operation` for its fields, then
  `call_read_operation`.

## When the connection fails

- **401**: the token is wrong or missing, or the sign-in has lapsed.
  - Claude Code with the `unifi-token` plugin: the user fixes it with `/plugin configure unifi-token@unifi-mcp` and
    restarts Claude Code. With the `unifi` plugin on the connector's address, they sign in again from `/mcp`.
  - Codex: `codex mcp login unifi` signs in again on the connector's address. With a token, the environment variable
    that Codex's config names must hold it where Codex starts; the IDE extension and the app may not see a variable set
    only in a terminal.
- **403** on a tailnet address: their Tailscale login is not in `MCP_ALLOWED_LOGINS`.
- **503**: the server runs but the connector is not configured; its startup log line names what is missing.
- **No answer**: the address or port is wrong, or the server is down (`docker compose ps` on its host).

## Rules

- Never ask the user to paste the UniFi API key, a token or a sign-in code into the chat. Each belongs in the server's
  `.env`, a plugin form or the client's own settings.
- A write needs the owner's approval on a confirmation form that shows the whole change: they set approve
  to true (a checkbox in Claude, True in Codex) and accept. `getting_started` says whether this client can show it.
- If no form appears and the tool's answer gives an approvals page (a client signed in to the connector has one), give
  the user that link. Only they can approve there: never open the page or click on it for them. Once they say they
  approved it, call the tool again with exactly the same arguments.
- A client with neither the form nor that page is refused writes. If the owner turned on the confirm fallback
  (`getting_started` says), a client without the form writes only when called again with `confirm` set to the tool's
  name: show the user the preview and wait for their yes first. Don't call a write tool to see what happens, and don't set `confirm` unless the user asked for
  that exact change.
- Answers name the user's clients and carry their addresses: keep them to what the user asked.
