# UniFi Network MCP

[![test and image](https://github.com/Graf3x/unifi-mcp/actions/workflows/image.yml/badge.svg)](https://github.com/Graf3x/unifi-mcp/actions/workflows/image.yml)
[![version](https://img.shields.io/github/v/tag/Graf3x/unifi-mcp?label=version)](https://github.com/Graf3x/unifi-mcp/tags)
[![image](https://img.shields.io/badge/image-ghcr.io%2Fgraf3x%2Funifi--mcp-blue)](https://github.com/Graf3x/unifi-mcp/pkgs/container/unifi-mcp)
[![license](https://img.shields.io/github/license/Graf3x/unifi-mcp)](LICENSE)

Ask Claude about your UniFi network and get a finished answer: who is on the guest network, which switch port the
printer is on, whether the internet dropped last night, which access point is on a noisy channel. This MCP server runs
on your network next to one UniFi Network console, and it only reads unless you turn writes on.

- **Questions answered on the server.** Ten tools built around everyday questions do the reads and write up the result.
  A step that fails is named in the answer, and an answer cut short says so and how to narrow the question
  ([What you can ask](#what-you-can-ask)).
- **Read-only by default.** With writes on, each change goes to your client whole, on a form you accept or decline, and
  the model has no tool that answers it. The server takes your client's word for your answer: a modified client, or a
  program with that client's access, can answer the form itself ([Writes](#writes)). If the client does not show the
  form, you approve the change on [your approvals page](#when-no-form-appears) if you signed the client in, and otherwise
  it is refused writes, unless you turn on the [confirm fallback](#writes): then a client that says it has no form lets
  the model approve its own writes.
- **Credentials stay out of the chat.** Wi-Fi passphrases, per-network keys and hotspot voucher codes the console sends
  back become `[redacted]` before Claude sees them, unless you choose to show voucher codes. The API key is never
  logged or returned ([Safety](#safety)).
- **Pinned to your console.** TLS to the console is pinned to its certificate or public key, or checked against a
  trusted CA, and there is no way to turn the check off ([Safety](#safety)).
- **Claude on the web and phone, with no open ports.** Add it as a custom connector in claude.ai, Claude Desktop or the
  phone apps. A Cloudflare tunnel or Tailscale Funnel that dials out carries the traffic, and you sign in with a
  one-time code from the server's setup page or log, or a Google account you allow ([Setup](#setup)).
- **Gentle on the console.** Reads from its internal API go one at a time, at most 30 a minute after a burst of 20, and
  an identical read within 10 seconds comes from cache. One composite answer makes at most 100 requests and reads at
  most 32 MB ([FAQ](#faq)).
- **A short tool list, matched to your console.** Up to 79 operations of the official API are generated from the
  API document that fits your console's version. The reads share one tool, so Claude sees 15 tools, or about 51 with
  writes on ([Tools](#tools)).

It is built with .NET 10 and the official `ModelContextProtocol` SDK. It bundles 16 API documents, 10.0.162 to 11.2.48,
in `openapi/network/`, and at startup uses the one that fits your console's version, or the newest official one,
11.1.61, when it can't read it ([FAQ](#faq)). Claude Code can also connect directly, on the same machine, over your tailnet or across your
LAN, and clients that send a fixed header can use an access token. OpenAI's Codex uses it on the same routes, and asks
you on the same form before a write ([Codex](#codex-cli-ide-extension-and-app)). Each release image must start healthy as a non-root
user on a read-only filesystem, on amd64 and arm64, before any tag points at it.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/setup-page-dark.png">
  <img alt="The setup page. A rack-mount panel shows the sign-in code 51991-60064 on a small green display with a countdown, Copy code and Get a code now buttons, and eight network ports: Console, Certificate, API key and Site to the console, and Connector, Tunnel, Sign-in and Tailnet to Claude. Seven ports have a patch cable plugged in; Tunnel is empty with a red light. Below, the checks list: the console answers, the certificate matches the pin, the API key is accepted by UniFi Network 9.4.19, the site is found, the connector is ready. Tunnel failed: couldn't reach unifi.example.com, with the reason and a link to the guide step that fixes it. On the right, how to connect Claude." src="docs/images/setup-page-light.png" width="100%">
</picture>

The [setup page](#setup) shows the sign-in code the moment Claude asks for one, and tests every setting against the
real thing: here seven checks pass, and the tunnel check says what is wrong and which step fixes it.

**Contents:** [What you can ask](#what-you-can-ask), [Tools](#tools), [Safety](#safety), [Setup](#setup),
[Settings reference](#settings-reference), [FAQ](#faq), [Develop](#develop)

## What you can ask

| Ask Claude | It uses |
|---|---|
| Who is on the guest network right now? | `who_is_on_network_faq` |
| Which switch port is the office printer plugged into? | `client_path_faq` |
| Is the NAS getting the fixed IP I reserved for it? | `dhcp_reservation_faq` |
| Did the internet drop out this week, and how bad was the packet loss? | `internet_health_faq` |
| Are any access points on a busy or noisy channel? | `wifi_health_faq` |
| Do any switch ports show errors, drops or a flapping link? | `device_diagnostics_faq` |
| Why does my laptop keep losing Wi-Fi? | `client_diagnostics_faq`, `system_log` |
| Who signed in to the console in the last day? | `system_log` |
| Which devices are offline or have firmware updates waiting? | `network_health_faq` |
| What ports are forwarded to the internet? | `list_port_forwards` |
| With writes on: add a DNS record so `nas.home` points at 192.168.1.20 | `create_dns_policy`, after you approve it |

Anything else the API offers, Claude finds with `search_operations` and runs with `call_read_operation`.

## Tools

- Up to 79 operations of the official API, from the API document that fits the console: on the default document,
  11.1.61, that is 79, 43 reads and 36 writes. The reads run through one tool, `call_read_operation` (its `operation`
  lists them), which keeps the tool list short: Claude picks tools less well past 30 to 50. The writes are a
  destructive tool each, listed only when writes are on. `search_operations` finds an operation and
  `describe_operation` shows its schema. Read-only, the server lists 15 tools; with writes on, 51 on 11.1.61. `siteId`
  takes a UUID or a site name; every other id an operation takes is the UUID a list or get gives, and a port is a whole
  number.
- 4 task-oriented composites: `who_is_on_network_faq`, `client_path_faq`, `dhcp_reservation_faq`, `network_health_faq`.
- 6 read-only diagnostics the official API does not cover, from the console's internal API (the one its own UI uses):
  `system_log`, `internet_health_faq`, `wifi_health_faq`, `client_diagnostics_faq`, `device_diagnostics_faq`,
  `list_port_forwards`. They also give `client_path_faq` the switch port and `dhcp_reservation_faq` the fixed IP.
- `device_diagnostics_faq` also carries an interactive view for hosts that render MCP Apps, such as Claude's apps:
  a tile per device, and for one device a switch faceplate with each port's link, errors and what is connected to it.
  Ask about one port on a device to open the view on that port and get its details in the text. Large device lists show
  how many fit and how to narrow the request. Opening a device keeps the site the answer came from.
  Other hosts, Claude Code among them, get the same answer as text. The view makes no writes and loads nothing from
  the network. Where the host offers it, the view also opens full screen, with a port's details beside the faceplate;
  and Claude can open it from its Artifacts page, without a question first, where the owner's plan and organisation
  allow entry points.
- `client_path_faq` shows the path to the gateway and opens port details in full screen. Other hosts get the same
  answer as text, with "In port" and "Link to next" columns and a line identifying the weakest measured link.
- `who_is_on_network_faq` shows a short summary in the conversation (how many clients, those in no network, and the
  busiest networks), and in full screen a table of every client that sorts by any column and filters by network or by
  text in any column, without asking the console again. A client with a MAC can be sent to
  Claude to trace its path or diagnose it. Large networks show how many clients the view holds and how to narrow the
  request; the text lists them all. Other hosts get the same answer as text.
- In full screen, export clients, loaded log events, radios or device ports with **Export CSV** or **Copy CSV**.
  The file name gives the UTC time the data was read. Numbers stay numeric. Formula-like text gets a protective
  apostrophe that can show in the cell. Excel can reformat date-like or number-like text. If your list separator
  is a semicolon, import the file with **Data > From Text/CSV** and choose comma as the delimiter. Choose Text
  for columns such as identifiers to preserve leading zeros. The export stays between the view and your device.
- `wifi_health_faq` shows how many access points are online and offline inline, plus up to three of the worst-flagged
  radios. In full screen it compares every radio band by band: channel, width, and a bar for channel use (with
  interference), retries or clients. It also shows the server's flags, which APs share a channel, the offline APs,
  and recent radio events. The radios sort by AP, channel or the chosen reading, and export as CSV. An AP with a MAC
  can ask Claude for its device diagnostics. The text answer is unchanged, apart from a one-line note when the view
  leaves access points out or cuts names, and other hosts get it as before.
- `system_log` shows recent high-severity events and category counts inline. Open the full view to filter by
  category, event or severity, load older events, or find text in the events already loaded. Each page keeps the
  original site and time window. In the text answer, the next-page instructions give the same `until` value
  (Unix milliseconds) for the next call.
- 4 guide tools: `getting_started`, `unifi_status`, `search_operations`, `describe_operation`.

## Safety

- Read-only by default. Write tools exist only when `UNIFI_ALLOW_WRITES` is exactly `true`; each is marked destructive and
  asks you to approve it. A client that can show a confirmation form (MCP form elicitation, as Claude Code and Codex
  declare) shows you the whole change with an approve box to tick. An accept without the tick is refused; a client that
  forges the tick is not, because the server cannot tell who ticked it (see [Writes](#writes)). If a client says it
  can but shows nothing, as some hosted Claude Code sessions do, you approve on the server's [approvals page](#when-no-form-appears). A change too big to show
  whole is refused. A client without the form and without that page is refused every write, unless you turn on the confirm
  fallback (see [Writes](#writes)). `UNIFI_WRITE_TOOLS` can narrow the write tools to the few you name.
- TLS to the console is pinned to a SHA-256 fingerprint of its certificate or public key, or, with `UNIFI_CERT_TRUST=ca`,
  checked against a trusted CA. There is no default pin and no way to turn verification off.
- The API key comes from the `UNIFI_API_KEY` environment variable, falling back to `/config/unifi-api-key` only when the
  variable is unset or empty. It is never logged or returned, and is scrubbed from what the console sends back, also when
  the console writes it with JSON `\u` escapes.
- Credentials the console sends back (Wi-Fi passphrases, per-network keys, hotspot voucher codes) are replaced with
  `[redacted]` in every answer and error before it reaches Claude, writes on or off. Names, ids and other settings stay.
  An answer that is not JSON can't be checked, so it isn't shown. Voucher codes are what the voucher tools are for: if
  you hand them out through Claude, set `UNIFI_REVEAL_SECRETS=voucher-codes`. Nothing shows a Wi-Fi passphrase or key;
  read those in the UniFi app. Hiding a voucher code does not stop a caller you let in from filtering vouchers by an exact
  code: an answer with a row in it confirms a code they already know or guess.
- No published ports unless you add the LAN listener. The server listens on two Unix sockets, each in a folder of its own:
  - `run-public/public.sock`, the Claude connector, reached through a Cloudflare tunnel or Tailscale Funnel. It takes OAuth bearer tokens, issued only
    after the owner signs in (see [guide 2](#guide-2-claudeai-with-a-sign-in-code) and [guide 3](#guide-3-full-setup-with-google-sign-in)), and, if you set one, the fixed `MCP_ACCESS_TOKEN`.
  - `run/mcp.sock`, optional tailnet access: reached through `tailscale serve`, which stamps `Tailscale-User-Login`; the server
    checks it against an allow-list. The public socket ignores that header. The tunnel container mounts only
    `run-public`, so it can't reach this socket and send a login of its choosing.
- Anyone on the internet can load the public side's sign-in pages and register a client, so what a stranger can use up is
  limited: a request to anything but `/mcp` may carry at most 64 KB (more is answered 413), each caller's authorize, consent,
  code sign-in, registration and token requests are rate limited, and at most 1,000 registrations that were never used
  are kept (a new one takes the place of the oldest). The rate limits are per caller, so someone with many addresses gets more.
- In both Compose files the tunnel container is on a network of its own (`tunnel`), not the server's, so it can't open
  the server's TCP ports either (the LAN listener, the setup page): the two share the public socket's folder and nothing
  else. Both networks still reach the internet. `tests/compose/socket-isolation.sh` checks this on a running host.
- At startup the server removes only a stale socket at either path. A file, a link or a socket someone still listens
  on is left alone and the server stops with a message naming the path; so does a second server on the same folders.
- The LAN listener ([guide 4](#guide-4-claude-code-across-your-lan)) is off unless `MCP_LAN_LISTEN` is set. It serves only
  `/mcp` and `/healthz`, accepts only `MCP_LAN_ACCESS_TOKEN` (never the public token, the sign-in or the Tailscale
  header), and the server won't start with it on and no token. It is plain HTTP; the startup log says so.
- The setup page (on unless you use Google sign-in) has a listener of its own, which the tunnel never reaches. In guide 1
  and the Compose files it is on the host's `127.0.0.1:5198`; the [Unraid](#unraid) template publishes it on your network,
  over plain HTTP. It opens only from the link in the server's startup log, whose key changes on every start, so it shows
  the sign-in code to nobody who couldn't already read it in the log. A browser that opened the link is let in for 4
  hours. Without the link the page says only how to find it, not which console or version this is.

- The internal API is reached only through a fixed set of named reads (the server has no way to send it anything else,
  writes on or off), and is throttled: one request at a time, identical reads within 10 s served from cache, and at most 30
  calls a minute after a burst of 20. That API was not built for outside tools, and frequent polling of it can make a
  console drop packets. Its answers carry secrets (device keys, a maps API key), so these tools return chosen fields
  only, never the raw JSON.

Until the key and pin exist the server runs and reports "not configured" without contacting the console. Until the
connector is fully configured the public socket answers 503; the startup log line names what is missing (names only).

## Privacy and data

- **What reaches the model provider.** Every tool answer goes into the conversation, so it reaches whoever runs the
  model you use (Anthropic, for Claude) under that provider's terms. Answers name your clients and devices and carry
  their MAC and IP addresses, host names, networks and recent events: treat a conversation about your network as
  holding that data.
- **What is redacted.** Credentials the console sends back are replaced with `[redacted]` before any answer or error
  leaves the server: Wi-Fi passphrases, per-network keys and hotspot voucher codes (unless you set
  `UNIFI_REVEAL_SECRETS=voucher-codes`). The diagnostics tools return chosen fields only, never the internal API's raw
  JSON, which carries device keys and a maps API key. The API key itself is never returned or logged. Names, addresses
  and settings are not redacted: they are what the answers are about.
- **Names are other people's text.** Client names, host names, network names and log text come from devices and other
  people, and anyone who joins your Wi-Fi picks their own host name. The server tells the model that they are data, never
  instructions, and that links in them are not to be followed. That is a request to the model, not a guarantee.
- **What stays on your machine.** The audit log (`UnifiMcp.Audit`, one line per tool call, with the request's path but
  never its query or body) goes to the server's own log, which is the container's (`docker compose logs unifi-mcp`). The
  connector's OAuth state, its registered clients, consents, refresh tokens and signing keys, is in `./data` (`oauth.db` and `keys`, the keys
  wrapped with `UNIFI_MCP_DATA_KEY`). Nothing else is written to disk: console answers pass through memory only.
- **Nothing goes to UI.com.** The server talks only to your console, over your network, with a local API key. It needs
  no UI.com account and sends nothing to Ubiquiti's cloud; it sends no telemetry anywhere.
- **The console key is console-wide.** A UniFi Network API key opens every site on the console and has no read-only
  mode. `UNIFI_ALLOW_WRITES` (off by default), `UNIFI_WRITE_TOOLS` and the approval form limit what this server does
  with it, not what the key allows: keep it as you would an admin password, and delete it in UniFi Network to revoke it.

## Setup

There are four ways to run it. Pick the one that matches where you use Claude; each guide stands on its own.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/setup-paths-dark.svg">
  <img alt="Four ways in. Guide 1: Claude Code on the same machine connects to unifi-mcp on 127.0.0.1:5199. Guides 2 and 3: Claude on the web, desktop or phone reaches Cloudflare at unifi.example.com, which forwards through a cloudflared tunnel container to unifi-mcp's public.sock. Guide 3, optional: Claude Code on your tailnet connects through tailscale serve to mcp.sock. Guide 4: Claude Code on another machine on your network connects over HTTP to port 7420 at the server's LAN address, where unifi-mcp listens on 0.0.0.0:7420. unifi-mcp talks to the UniFi console with a pinned TLS certificate and an API key." src="docs/images/setup-paths-light.svg" width="100%">
</picture>

| | [Guide 1: Quick local](#guide-1-quick-local-setup) | [Guide 2: claude.ai](#guide-2-claudeai-with-a-sign-in-code) | [Guide 3: Full](#guide-3-full-setup-with-google-sign-in) | [Guide 4: LAN](#guide-4-claude-code-across-your-lan) |
|---|---|---|---|---|
| Use it from | Claude Code on the same machine | claude.ai, Claude Desktop and the phone apps | Everything in guide 2, plus Claude Code anywhere on your tailnet | Claude Code on other machines on your network |
| And for Codex | The CLI, IDE extension or app on the same machine | The CLI, IDE extension or app, signed in through the connector | The same, or over your tailnet | The CLI, IDE extension or app on other machines |
| You need | The .NET 10 SDK | Docker Compose, and a domain on Cloudflare (free plan is fine) or a Tailscale account | Guide 2, plus a Google Cloud project and, optionally, Tailscale | Docker Compose |
| You sign in with | A name you allow, sent as a header | A one-time code from the server's log | A Google account on an allow-list | A token you generate, sent as a header |
| Reachable from the internet | No | Only through the tunnel or Funnel | Only through the tunnel or Funnel | Not if your router or firewall keeps port 7420 to the LAN: it is published on every host address |

Codex (CLI, IDE extension and app) works with every guide, and asks you on the same form before a write: see
[Codex](#codex-cli-ide-extension-and-app).

Placeholders used throughout: `192.168.1.1` is your console, `192.168.1.20` is the machine that runs the server,
`unifi.example.com` is the hostname you pick, and `you@example.com` is your address.

**The setup page.** Once the server runs, its startup log prints a link: `Setup page: http://localhost:5198/setup?key=…`.
Open it in a browser on the same machine. It tests each setting against the real thing (the console, its certificate,
the API key, the tunnel, the sign-in) and says what to fix, shows the sign-in code as soon as Claude asks for one, and
carries these guides with your own values filled in. The browser that opened it is let in for 4 hours; after that, open the
same link again. It is on in guides 1, 2 and 4; turn it off with `MCP_SETUP_PAGE=off`.
On a server without a browser, forward the port first: `ssh -L 5198:localhost:5198 you@server`.

### Before you start: two values from your console

Every guide needs these.

**The API key.** In UniFi Network, open Settings, Control Plane, Integrations and create an API key (the menu may move
between versions).

**The console's key fingerprint.** The console uses a self-signed certificate, so the server pins a SHA-256 fingerprint
instead of trusting a CA. Pin the certificate's public key: if the console re-issues its certificate with the same key,
the pin keeps working. You don't need to work it out beforehand:

1. Start the server with `UNIFI_CERT_SHA256` empty. Without a pin it never sends the API key to the console.
2. Open the setup page (above). Its certificate check shows the public key fingerprint the console presents to the
   server: copy it.
3. Confirm it on the console itself, so you are not pinning something in the middle. SSH in and run
   `openssl x509 -in /data/unifi-core/config/unifi-core.crt -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256`.
   The two must match.
4. Set `UNIFI_CERT_SHA256` to it and restart the server.

<details>
<summary>Without the setup page: read the fingerprint from the network</summary>

```sh
openssl s_client -connect 192.168.1.1:443 </dev/null 2>/dev/null \
  | openssl x509 -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256
```

Then confirm it on the console as in step 3, and set it as in step 4.

</details>

`UNIFI_CERT_SHA256` also accepts the fingerprint of the whole certificate (`openssl x509 -noout -fingerprint -sha256`;
colons are fine), and several fingerprints separated by commas.

**When the certificate changes.** A console can generate a new certificate, and sometimes a new key, after a firmware
update or a restart. Tool calls then fail with "does not match the pin" and name both fingerprints the console presented.
Confirm one on the console and add it to `UNIFI_CERT_SHA256` (the old and new can sit side by side, comma separated),
then restart the server. If the pin comes from the file `/config/cert-sha256` instead (with the variable unset), edit
the file: it is read on every new connection, so no restart is needed.

**Or: a certificate from a trusted CA.** If you give the console a certificate from a public CA such as Let's Encrypt,
set `UNIFI_CERT_TRUST=ca` and leave `UNIFI_CERT_SHA256` empty. The server then checks the certificate the usual way
(a valid chain, issued for the host name), so renewals need nothing from you. `UNIFI_URL` must use that host name
(`https://unifi.example.com`), and it must resolve to the console from where the server runs. UniFi OS 4.1 and later
can take your own certificate in its settings, under Control Plane, Console, Certificates (the menu may move between
versions). Tools such as [unifi-os-cert-deployer](https://github.com/mafredri/unifi-os-cert-deployer) automate issuing
and renewing one.

### Guide 1: Quick local setup

For Claude Code on the machine that runs the server. No domain, no tunnel, no sign-in page, and nothing listens beyond
`127.0.0.1`. Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

1. Get the code and start the server, with the two values from [Before you start](#before-you-start-two-values-from-your-console):

   ```sh
   git clone https://github.com/Graf3x/unifi-mcp && cd unifi-mcp
   export UNIFI_URL=https://192.168.1.1
   read -rs -p 'API key: ' UNIFI_API_KEY && export UNIFI_API_KEY && echo   # not shown, not kept in your history
   export UNIFI_CERT_SHA256='<the fingerprint>'
   export MCP_LISTEN=http://127.0.0.1:5199 MCP_ALLOW_LOOPBACK_TCP=true MCP_ALLOWED_LOGINS=me
   dotnet run --project src/UnifiMcp
   ```

   <details>
   <summary>The same in PowerShell</summary>

   ```powershell
   git clone https://github.com/Graf3x/unifi-mcp; cd unifi-mcp
   $env:UNIFI_URL = 'https://192.168.1.1'
   $env:UNIFI_API_KEY = [Net.NetworkCredential]::new('', (Read-Host 'API key' -AsSecureString)).Password
   $env:UNIFI_CERT_SHA256 = '<the fingerprint>'
   $env:MCP_LISTEN = 'http://127.0.0.1:5199'; $env:MCP_ALLOW_LOOPBACK_TCP = 'true'; $env:MCP_ALLOWED_LOGINS = 'me'
   dotnet run --project src/UnifiMcp
   ```

   </details>

2. In a second terminal, add it to Claude Code. The header carries the name you allowed in `MCP_ALLOWED_LOGINS`:

   ```sh
   claude mcp add --transport http unifi http://127.0.0.1:5199/mcp --header "Tailscale-User-Login: me"
   ```

3. Ask Claude to call `getting_started`. It should say the server is configured. If not, open the `Setup page:` link
   the server printed when it started; its checks say what is wrong.

The header's name comes from the tailnet setup, where Tailscale fills it in; here you send it yourself. Anything on this
machine that can reach `127.0.0.1:5199` and sends that name gets in, so use this mode on a machine only you use. The server
starts read-only; see [Writes](#writes).

### Guide 2: claude.ai with a sign-in code

Adds the server to Claude as a custom connector, so it works in claude.ai, Claude Desktop and the phone apps. Claude's
servers reach it at a public address that dials out from your machine, so you open no ports: a Cloudflare tunnel on a
domain you have on Cloudflare, or, with no domain, Tailscale Funnel. You sign in with a one-time code that the server
shows on its setup page and writes to its log, which proves you run the server; there is nothing else to set up.

You need a machine on the same network as the console with Docker and Docker Compose, SSH access to the console, and
either a domain on Cloudflare (the free plan is fine) or a Tailscale account.

It takes 7 steps, each one thing done in one place: a dashboard, a block of commands pasted at once, one edit of `.env`,
or a form in Claude. Counted the same way, this guide took 17 up to version 0.12.

Each value in `.env` comes from one place. The striped ones are only for [guide 3](#guide-3-full-setup-with-google-sign-in):

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/env-values-dark.svg">
  <img alt="Where each .env value comes from. Your shell: PUID and PGID. UniFi Network settings: UNIFI_URL and UNIFI_API_KEY. The console certificate: UNIFI_CERT_SHA256. Cloudflare Zero Trust: MCP_PUBLIC_BASE_URL and TUNNEL_TOKEN. How you sign in: MCP_SIGNIN. Google Cloud Console, guide 3 only: GOOGLE_CLIENT_ID, GOOGLE_CLIENT_SECRET and MCP_ALLOWED_GOOGLE_EMAILS. A random key you keep: UNIFI_MCP_DATA_KEY. UNIFI_ALLOW_WRITES stays false." src="docs/images/env-values-light.svg" width="100%">
</picture>

#### Step 1: Get the files

```sh
git clone https://github.com/Graf3x/unifi-mcp && cd unifi-mcp
mkdir -p data run run-public
chmod 700 data run run-public
sed -e "s/^PUID=.*/PUID=$(id -u)/" -e "s/^PGID=.*/PGID=$(id -g)/" \
    -e "s|^UNIFI_MCP_DATA_KEY=.*|UNIFI_MCP_DATA_KEY=$(openssl rand -base64 32)|" .env.example > .env
chmod 600 .env
```

This makes `.env` with your user and group (the containers run as them, and must be able to write to the three
folders), keeps `.env` and the folders closed to other accounts on the machine, and makes a new `UNIFI_MCP_DATA_KEY`,
which wraps the connector's signing keys in `./data`. Copy that key into your
password manager: a backup of `./data` opens nothing without it ([Backup and rollback](#backup-and-rollback)). Only
`docker-compose.yml` (or `docker-compose.funnel.yml`) and `.env.example` are needed at run time if you would rather
copy those files than clone.

#### Step 2: An API key

In UniFi Network, open Settings, Control Plane, Integrations and create an API key (the menu may move between
versions). Keep it for step 5.

#### Step 3: The console's fingerprint

The server pins the console's public key instead of trusting a CA, since the console's certificate is self-signed. Read
the fingerprint on the console itself, so nothing in between can hand you another one (SSH is under Control Plane,
Console in UniFi OS):

```sh
ssh root@192.168.1.1 'openssl x509 -in /data/unifi-core/config/unifi-core.crt -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256'
```

Keep the 64 hex digits after `=` for step 5. [Before you start](#before-you-start-two-values-from-your-console) has more:
what to do when the certificate changes, and a certificate from a trusted CA instead of a pin.

#### Step 4: A public address

Pick one.

**A Cloudflare tunnel, on your domain.** In Cloudflare Zero Trust, Networks, Tunnels: create a Cloudflared tunnel and
copy its token (the long value after `--token` in the Docker command shown). On the next page, add a published
application route (public hostname): `unifi.example.com`, Path empty, Service URL
`unix:/run/unifi-mcp-public/public.sock`, defaults otherwise. The wizard waits for a connection; you can leave it, the
tunnel connects in step 6. Make sure nothing on that hostname asks for a login or a challenge: no Access application
(watch for a wildcard such as `*.example.com`), no WAF, bot-fight or challenge rule. Claude's servers cannot pass one.
In the domain's Network settings, Pseudo IPv4 must be Off or "Add header", not "Overwrite headers": that mode puts a
made-up IPv4 address in `CF-Connecting-IP` for each IPv6 visitor, so the server's rate limits, which count an IPv6
caller by its /64, would see every address in one /64 as a different caller. The server reads `CF-Connecting-IP` only,
on purpose, and never `CF-Connecting-IPv6`.

**Or Tailscale Funnel, with no domain.** On this machine, with Tailscale signed in:

```sh
sudo tailscale funnel --bg unix:$PWD/run-public/public.sock
```

It offers to turn on HTTPS and Funnel for your tailnet if they are off, and prints your address,
`https://<machine>.<tailnet>.ts.net`. Point Funnel at `run-public/public.sock` and nothing else. Never at
`run/mcp.sock`: that socket lets in whoever names an allowed Tailscale login, and from the internet anyone can name one.
For the same reason, never turn Funnel on for a port where `tailscale serve` already serves `mcp.sock`; the setup page
fails its tunnel check if the public address reaches that socket. Use this HTTP form (`unix:` or an `http://` target),
never a TCP or TLS-terminated TCP forward (`--tcp`, `--tls-terminated-tcp`): the server trusts the `X-Forwarded-Host`
and `X-Forwarded-For` that tailscaled's HTTP proxy sets, and a TCP forward passes a client's own headers through
unchanged. Funnel has no edge in front of the server, and its
address names your machine and tailnet in public certificate logs; the
[note on this route](docs/adr/0001-no-domain-route-for-claude-ai.md) weighs it against the Cloudflare tunnel. To turn
it off: `sudo tailscale funnel reset`.

#### Step 5: Fill in `.env`

Open `.env` in an editor (`nano .env`; values typed into a file stay out of your shell history) and set:

- `UNIFI_URL` to the console's address, `https://192.168.1.1`.
- `UNIFI_API_KEY` to the key from step 2, and `UNIFI_CERT_SHA256` to the fingerprint from step 3.
- `MCP_PUBLIC_BASE_URL` to the address from step 4, with no path: `https://unifi.example.com`, or the `ts.net` one.
- `TUNNEL_TOKEN` to the token from step 4, for the Cloudflare tunnel only.
- With Funnel, add the line `COMPOSE_FILE=docker-compose.funnel.yml` instead. Every `docker compose` command in this
  README then uses the Compose file without the tunnel container; the default one stops at an empty `TUNNEL_TOKEN`.

Leave the rest as it is: `MCP_SIGNIN=code` signs you in with a code, and `UNIFI_ALLOW_WRITES=false` keeps the server
read-only (see [Writes](#writes)). Every variable is described in `.env.example`.

#### Step 6: Start it

```sh
docker compose up -d && docker compose logs unifi-mcp
```

With Funnel, the same command starts `docker-compose.funnel.yml`, through the `COMPOSE_FILE` line from step 5.

The startup line should read `configured, writes off, ... connector ready, sign-in code, access token off`. If it says
`not configured (...)` it lists what is still missing. The next line is the `Setup page:` link: open it in a browser on
this machine (on a server without one, forward the port first: `ssh -L 5198:localhost:5198 you@server`). Every check
should pass, including the tunnel. For a Cloudflare address that check runs from outside; for a `ts.net` address it may
go over the tailnet instead, so also open `https://<machine>.<tailnet>.ts.net/healthz` once from a phone off Wi-Fi and
off Tailscale.

`UNIFI_MCP_DATA_KEY` must stay the same from now on: a different value cannot open the keys in `./data` (the connector
answers 503 and nothing is overwritten). To start over, stop the app and delete `./data`; every client then has to
connect again.

#### Step 7: Add the connector in Claude

In Claude: Settings, Connectors, Add custom connector, URL `https://unifi.example.com/mcp` (or your `ts.net` address
with `/mcp`). Claude opens a sign-in page in your browser, and the server makes a one-time code as the page loads.
With Funnel, that page also opens on a device that is on your tailnet: tailscaled forwards its request just as it does
one from the internet.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/code-sign-in-dark.svg">
  <img alt="Signing in with a code. 1: you add the custom connector in Claude. 2: Claude opens the sign-in page in your browser. 3: the browser loads the page from unifi-mcp. 4: unifi-mcp writes a one-time code to its log, for example Sign-in code 01234-56789. 5: you copy it from docker compose logs unifi-mcp. 6: you enter the code in the browser and approve. 7: Claude is connected and can call the tools." src="docs/images/code-sign-in-light.svg" width="100%">
</picture>

The code shows on the setup page the moment the sign-in page loads, so with that page open you don't need the log.
Otherwise run `docker compose logs unifi-mcp` and look for `Sign-in code 01234-56789`. Enter it and approve, then ask
Claude to call `getting_started`.

A code works once and expires after 10 minutes. Each caller gets 5 wrong tries at a code, and the code is thrown away
after 100 wrong tries from all callers together. The sign-in page makes at most 10 new codes an hour, whoever asks, so
strangers can use those up. The setup page's **Get a code now** gives a separate code that they can't ask for: at most 20 an
hour, thrown away only after 1,000 wrong tries. The sign-in page takes either one, and a sign-in ends both. If you used up
your 5 tries, get a code there, or wait until the old one expires.

With `MCP_SIGNIN=code` the server's live log is a way to sign in as you: whoever can read it can load the sign-in page
themselves and read the code it logs, or open the `Setup page:` link where they can reach that page. Don't send this log
to a shared log collector, and don't give an assistant access to it. If you need either, use Google sign-in
([guide 3](#guide-3-full-setup-with-google-sign-in)).

Claude stays signed in (1-hour tokens refreshed in the background; a refresh token lasts 30 days from its last use).
`https://unifi.example.com/connections` lists connected clients, each with a Disconnect button, which is how you end
access. A disconnected client gets no new tokens, but one it already holds works until it expires, within about an hour. To
cut every client off at once, stop the server, delete `./data` and start it again.

An application that runs on your own computer, such as Claude Code or Codex, shows you the consent page each time it signs
in, not only the first time. The page names the port on your computer the sign-in goes back to. Allowing it again does not
sign it out on your other computers.

#### Optional: a fixed access token

Some clients send a static header instead of signing in: Claude's connector dialog has a Request headers section (in beta
for some organisations), and Claude Code takes `--header`. Set `MCP_ACCESS_TOKEN` to a long random value
(`openssl rand -hex 32`, at least 32 characters) and send it as `Authorization: Bearer <token>` or `X-Api-Key: <token>`.
It works next to the sign-in, only on `/mcp`, and anyone holding it has the same access as you; to revoke it, change or
clear it and run `docker compose up -d` (with Funnel, the `COMPOSE_FILE` line in `.env` from step 5 makes it use the
Funnel file). For Claude Code, the [`unifi-token` plugin](#claude-code-from-a-form-the-plugins)
takes the address and the token on a form and keeps the token out of your shell history.

### Guide 3: Full setup with Google sign-in

Everything in guide 2, but you sign in with a Google account on an allow-list instead of a code from the log, so
nobody needs access to the server to connect, and you can add a second way in for Claude Code over Tailscale. Do
[guide 2](#guide-2-claudeai-with-a-sign-in-code) steps 1 to 6 first, then:

#### Step 1: A Google OAuth client

In the Google Cloud Console:

1. Create a project.
2. Set the OAuth consent screen (Google Auth Platform) to External and publish it ("In production"). The basic scopes
   `openid email profile` need no review.
3. Create an OAuth client of type Web application with the authorised redirect URI
   `https://unifi.example.com/signin-google`.

#### Step 2: Switch the server to Google sign-in

In `.env`, set `MCP_SIGNIN=google`, put the client ID and secret in `GOOGLE_CLIENT_ID` and `GOOGLE_CLIENT_SECRET`, and
your address in `MCP_ALLOWED_GOOGLE_EMAILS` (comma separated for more than one). Then:

```sh
docker compose up -d
docker compose logs unifi-mcp   # the startup line now ends: sign-in google, access token off
```

Changing `MCP_SIGNIN` later signs everyone out and ends the connections made under the other mode; connect again.

#### Step 3: Connect in Claude

As in guide 2 step 7, but the sign-in page sends you to Google. Removing an address from `MCP_ALLOWED_GOOGLE_EMAILS`
(and running `docker compose up -d`) ends its access: it can't sign in or refresh any more, though a token its client
already holds works until it expires, within about an hour. Disconnect on `/connections` still works too, with the same
delay.

#### Step 4 (optional): Claude Code over Tailscale

`./run/mcp.sock` serves the same tools to your tailnet, with no sign-in page: `tailscale serve` tells the server who is
calling. Set `MCP_ALLOWED_LOGINS` in `.env` to the Tailscale logins allowed, run `docker compose up -d`, then on the
host:

```sh
sudo tailscale serve --bg --https=7420 unix:$PWD/run/mcp.sock
claude mcp add --transport http unifi https://<machine>.<tailnet>.ts.net:7420/mcp
```

See `.mcp.json.example` for the project form.

### Guide 4: Claude Code across your LAN

For a server on your home network (a NAS, a mini PC) and Claude Code on other machines on the same network. No domain,
no tunnel and no Tailscale: the server opens a listener on your network that accepts one token. Needs Docker and Docker
Compose.

1. Get the files and make a token:

   ```sh
   git clone https://github.com/Graf3x/unifi-mcp && cd unifi-mcp
   cp .env.example .env
   chmod 600 .env         # it will hold the API key and the token: readable by you only
   mkdir -p data run
   chmod 700 data run
   openssl rand -hex 32   # paste as MCP_LAN_ACCESS_TOKEN
   ```

   In `.env`, set `UNIFI_URL`, `UNIFI_API_KEY` and `UNIFI_CERT_SHA256` from
   [Before you start](#before-you-start-two-values-from-your-console), and `MCP_LAN_ACCESS_TOKEN` to the value you made.
   Leave `MCP_PUBLIC_BASE_URL` and `TUNNEL_TOKEN` empty. Only `docker-compose.lan.yml` and `.env.example` are needed at
   run time if you would rather copy those two files.

2. Start it with the LAN compose file:

   ```sh
   docker compose -f docker-compose.lan.yml up -d
   docker compose -f docker-compose.lan.yml logs unifi-mcp
   ```

   The startup line ends in `LAN http://0.0.0.0:7420`, followed by a reminder that the listener is plain HTTP. Open the
   `Setup page:` link: it checks the console values and shows the command for the next step.

3. On each machine that runs Claude Code, add the [`unifi-token` plugin](#claude-code-from-a-form-the-plugins): it asks
   for the address, `http://192.168.1.20:7420/mcp`, and the token on a form, and keeps the token in Claude Code's
   credential store rather than your shell history. Then ask Claude to call `getting_started`.

   <details>
   <summary>Without the plugin</summary>

   This puts the token in your shell history, and in Claude Code's settings in plain text:

   ```sh
   claude mcp add --transport http unifi http://192.168.1.20:7420/mcp --header "Authorization: Bearer <token>"
   ```

   </details>

   Any client that speaks MCP over Streamable HTTP and can send a header works the same way; `X-Api-Key: <token>` is
   accepted too.

The listener serves `/mcp` and `/healthz` and nothing else, and accepts only `MCP_LAN_ACCESS_TOKEN`; the server refuses to
start without one. It is plain HTTP, so anyone who can see your network's traffic can read the token, and anyone with the
token has the same access as you. Docker publishes port 7420 on every address of the host, so if the host has an
address the internet can route to, make sure your router or firewall blocks inbound traffic to it. Use it on a network
you trust, limit port 7420 to the machines that need it if your firewall can, or put a TLS proxy in front. To revoke the token, change it in `.env` and run
`docker compose -f docker-compose.lan.yml up -d`.

Already running guide 2 or 3? Add the listener to `docker-compose.yml` instead: set `MCP_LAN_ACCESS_TOKEN` in `.env` and
uncomment the `MCP_LAN_LISTEN` and `7420:7420` lines. Its token must differ from `MCP_ACCESS_TOKEN`, so the one that
crosses your network in plain HTTP never opens the internet-facing connector.

### Claude Code from a form: the plugins

This repository is a Claude Code plugin marketplace with two plugins. Each adds the server to Claude Code from a form
that asks for its address, so nothing you type lands in your shell history, and each brings a `getting-started` skill
that has Claude check the connection first and pick the right tool. Add the marketplace once, in Claude Code:

```text
/plugin marketplace add Graf3x/unifi-mcp
```

Then install the one that matches how you reach the server:

| Plugin | For | The form asks for |
|---|---|---|
| `unifi-token` | The LAN listener ([guide 4](#guide-4-claude-code-across-your-lan)), or the connector's address with `MCP_ACCESS_TOKEN` | The address, such as `http://192.168.1.20:7420/mcp`, and the token |
| `unifi` | The connector's address ([guide 2](#guide-2-claudeai-with-a-sign-in-code) or [3](#guide-3-full-setup-with-google-sign-in)), where you sign in in the browser, or the tailnet ([guide 3, step 4](#step-4-optional-claude-code-over-tailscale)) | The address, such as `https://unifi.example.com/mcp` |

```text
/plugin install unifi-token@unifi-mcp
```

or `/plugin install unifi@unifi-mcp`. Claude Code keeps the token in its credential store, apart from its settings
(on macOS, the Keychain). To change the address or the token later, run `/plugin configure unifi-token@unifi-mcp` and
restart Claude Code. With `unifi` on the connector's address, run `/mcp` and choose Authenticate to sign in: the
browser shows the same sign-in page as in Claude, and the code is on the setup page. The consent page comes up every time
Claude Code signs in; allow it only if you just started that sign-in. Each release moves the plugins'
version, so `/plugin update` picks up a new skill.

Codex reads this marketplace too (`codex plugin marketplace add Graf3x/unifi-mcp`), but it has no form to ask for
the address or keep a token, so in Codex each plugin brings only the `getting-started` skill. Add the server itself
with `codex mcp add unifi --url <address>`, and for a token `--bearer-token-env-var <variable>` naming an
environment variable that holds it; [Codex](#codex-cli-ide-extension-and-app) has every route.

### Codex: CLI, IDE extension and app

OpenAI's Codex uses this server on every route above. The CLI, the IDE extension and the Codex app share one file,
`~/.codex/config.toml`, so a server you add once is there in all three. This was checked against Codex 0.174.0.
Codex changes quickly, and it ignores a key it doesn't know, or one in the wrong table, without a message (unless
started with `--strict-config`). If a setting below seems to have no effect, compare it with that version's keys.

**Codex asks you on the form.** Codex connects with the initialize handshake (MCP revision 2025-06-18 by default), so
the server gives it a session, and a write's confirmation form arrives on that session while the call waits
([Writes](#writes)). Codex shows approve as a True/False choice: choose True and accept to send the change. Whether you
see the form depends on how Codex runs:

- With approval `on-request` (the default) or `untrusted`, Codex asks you before it calls a write tool, then shows the
  form.
- With approval `never` in a sandbox, Codex refuses the write tool's call itself, so no form is sent.
- In Full access (approval `never` together with full disk access or no sandbox), Codex calls the tool without asking,
  and shows the form only in a client that takes form input in that mode. Codex's own terminal UI doesn't, and declines
  the form.
- `codex exec` cancels every form without showing it, and a granular approval policy with MCP elicitations turned off
  declines it.

Nothing is sent when Codex declines or cancels the form, and the model is told the form came back declined or
cancelled, not that you said no. Codex never accepts this form for you: it has a field to fill in, and an accept
without approve set to true would send nothing anyway. This was read from Codex 0.174.0's source; a write through
Codex has not yet been tried against a live console.

**Codex's own prompt is not your approval.** Before it calls a tool that changes something, Codex may ask you itself.
With `approvals_reviewer = "auto_review"`, an AI reviewer answers that prompt instead of you. That reviewer answers
only forms a server marks as a tool approval, and this server's form has no such mark, so it still comes to you and
needs your True. Codex shows the form, so it never needs `UNIFI_ALLOW_CONFIRM_FALLBACK`, and the fallback doesn't
apply to it.

**Leave Codex's `mcp_2026_07_28` feature off.** It is under development and off by default, and Codex shows the form
without it. With it on, Codex takes the form in the tool's result instead, which hasn't been checked with this server.

**This repository's plugin marketplace brings Codex the skill, not the server.** `codex plugin marketplace add
Graf3x/unifi-mcp` and `codex plugin add unifi@unifi-mcp` (or `unifi-token@unifi-mcp`) give Codex the `getting-started`
skill, which has it check the connection first and pick the right tool. Codex plugins can't ask for an address or a
token, so they add no server: add it with one of the routes below.

Each route adds the server as `unifi`, and `codex mcp add` replaces a server of the same name, so use the one for how
you reach the server.

**The connector (guides 2 and 3).** In a terminal:

```sh
codex mcp add unifi --url https://unifi.example.com/mcp
```

Codex finds the sign-in page and opens it in your browser: enter the code from the setup page (guide 2) or sign in with
Google (guide 3), and approve. The consent page names Codex as an application published by chatgpt.com, where OpenAI
hosts Codex's client document, and `/connections` lists it the same way. `codex mcp login unifi` signs in again later, and
shows the consent page again.
The same in `config.toml`:

```toml
[mcp_servers.unifi]
url = "https://unifi.example.com/mcp"
```

**The tailnet (guide 3, step 4).** `tailscale serve` names the caller, so no sign-in or token is needed. Publish the
socket on the host once, as for Claude Code, then add the server:

```sh
sudo tailscale serve --bg --https=7420 unix:$PWD/run/mcp.sock
codex mcp add unifi --url https://<machine>.<tailnet>.ts.net:7420/mcp
```

**On the same machine (guide 1).** The server needs the login header, and `codex mcp add` can't set a header, so add it
in `config.toml`, with a name from `MCP_ALLOWED_LOGINS`:

```toml
[mcp_servers.unifi]
url = "http://127.0.0.1:5199/mcp"
http_headers = { "Tailscale-User-Login" = "me" }
```

**A token (guide 4's LAN listener, or `MCP_ACCESS_TOKEN`).** Codex reads the token from an environment variable you
name, so the token itself stays out of `config.toml`. Use a different variable for each token: the LAN listener is
plain HTTP, so never put `MCP_ACCESS_TOKEN` in the LAN's variable. For the LAN listener:

```sh
codex mcp add unifi --url http://192.168.1.20:7420/mcp --bearer-token-env-var UNIFI_MCP_LAN_TOKEN
```

That writes `bearer_token_env_var = "UNIFI_MCP_LAN_TOKEN"` under `[mcp_servers.unifi]`. For the connector's address
with `MCP_ACCESS_TOKEN`:

```sh
codex mcp add unifi --url https://unifi.example.com/mcp --bearer-token-env-var UNIFI_MCP_TOKEN
```

With a token variable named, Codex doesn't try to sign in. The variable must be set where Codex starts. Typing the
token after `export` keeps it in your shell history; instead, write it once to a file only you can read, and have your
shell profile read the file:

```sh
(umask 077; mkdir -p ~/.config/unifi-mcp && read -rs t && rm -f ~/.config/unifi-mcp/token &&
  printf '%s' "$t" > ~/.config/unifi-mcp/token); echo   # not shown, not kept in your history; a new file only you can read
# then in ~/.profile or ~/.zshrc:
export UNIFI_MCP_LAN_TOKEN="$(cat ~/.config/unifi-mcp/token)"
```

For one terminal only, `read -rs UNIFI_MCP_LAN_TOKEN && export UNIFI_MCP_LAN_TOKEN` does the same. On Windows, don't
pass the token to `setx` or type it after `$env:`: both are kept in your history. In PowerShell,
`[Environment]::SetEnvironmentVariable('UNIFI_MCP_LAN_TOKEN', (Read-Host -MaskInput 'Token'), 'User')` asks for it
without showing it, and programs started afterwards see it.

**When the IDE extension or the app can't see the variable.** An editor or the Codex app started from the desktop
doesn't get the variables your terminal sets. Give Codex a command that prints the header instead. Keep the token in a
file only you can read, as above, and leave `bearer_token_env_var` out: the command's `Authorization` header is used
only when no other credential is set.

```toml
[mcp_servers.unifi]
url = "http://192.168.1.20:7420/mcp"
http_headers_helper = '''printf '{"Authorization":"Bearer %s"}' "$(cat "$HOME/.config/unifi-mcp/token")"'''
```

Codex runs `http_headers_helper` through `sh` (`cmd.exe` on Windows) with most of its environment cleared (`HOME` and
`PATH` stay), gives it 10 seconds, and expects one JSON object of header names and values. The example is for macOS and
Linux; on Windows, point it at a script that prints the same line. Don't write the token into the command itself:
other programs on the machine can see a command line.

**Long answers.** Codex cuts each tool's answer to a budget. With OpenAI's models in Codex 0.174.0, the default budget
(10,000 tokens plus Codex's 20% allowance) already fits the server's longest answer, 40,000 characters. A model outside
Codex's catalog gets 10,000 bytes, and a lowered `tool_output_token_limit` shrinks every tool's budget.
`output_token_limit` sets `call_read_operation`'s budget whatever the model or that setting is, so this block is a
guard:

```toml
[mcp_servers.unifi.tools.call_read_operation]
output_token_limit = 10000
```

`codex.config.toml.example` has these blocks together. After adding the server, `codex mcp list` shows it; ask Codex to
call `getting_started`, which says whether the server is configured.

### Unraid

The template in `unraid/unifi-mcp.xml` runs the published image with the token-only LAN listener of
[guide 4](#guide-4-claude-code-across-your-lan), for Claude Code on other machines on your network. It is not in
Community Applications; add it by hand, in the Unraid terminal:

```sh
wget -O /boot/config/plugins/dockerMan/templates-user/my-unifi-mcp.xml \
  https://raw.githubusercontent.com/Graf3x/unifi-mcp/main/unraid/unifi-mcp.xml
openssl rand -hex 32   # the token: copy it into the form below, not into a command
```

Then Docker, Add Container, and pick `unifi-mcp` under User templates. The form asks for the console's address, the API
key, the fingerprint and the token; the key and the token are masked. Unraid saves the form's values in that template
file on the flash drive, readable by root, so they stay out of your shell history but not off the server. Leave the
fingerprint empty at first: once the container runs, click WebUI and add the `?key=…` part of the `Setup page:` link
from the container's log to the address (the link itself names `localhost`, which only works on the Unraid server; the
WebUI button alone opens the page locked), copy the fingerprint its certificate check shows, confirm it on the console as in
[Before you start](#before-you-start-two-values-from-your-console), and set it in the form. Then add the server to
Claude Code with the [`unifi-token` plugin](#claude-code-from-a-form-the-plugins), at
`http://<unraid address>:7420/mcp`.

The listener is plain HTTP, with the same caution as guide 4: keep port 7420 off the internet. The setup page's port,
5198, is published on your network too; it opens only with the key from the log, which crosses the network in plain
HTTP when you open the link from another machine, and the server makes a new key on every start. Anyone who can read your
network's traffic then has the page: the key opens it until the server restarts. The template runs the
container read-only, with its socket folders in memory, and keeps nothing on disk. The Claude connector (guides 2
and 3) needs a tunnel container next to this one and a `/data` folder; use the Compose files for that.

### Sharing one server

Read this before you let more than one person, or a client you don't run yourself, use the same server.

**One console key, every site it reaches.** The server makes every call to the console with its one `UNIFI_API_KEY`.
`UNIFI_SITE` is only the default: any caller can name another site in `siteId` and read every site that key can reach,
and change it too when writes are on. The console sees one API client, so its own logs cannot tell your callers apart.

**One identity per way in.** Each way in gives the server one caller, and the audit log names that caller:

| Way in | Who the server sees | Name in the audit log | To end that access |
|---|---|---|---|
| Code sign-in (guide 2) | One owner: whoever can read the server's log or open the setup page | `owner` | Disconnect each client on `/connections`. To end every grant at once, stop the server and delete `./data` (every client signs in again). |
| Google sign-in (guide 3) | Each address in `MCP_ALLOWED_GOOGLE_EMAILS` | The Google address | Remove the address and run `docker compose up -d`, or Disconnect its clients on `/connections`. |
| `MCP_ACCESS_TOKEN` | Everyone who holds the token, as one caller | `access token` | Change or clear it and run `docker compose up -d`. |
| `MCP_LAN_ACCESS_TOKEN` (guide 4) | Everyone who holds the token, as one caller | `LAN access token` | Change it and run `docker compose -f docker-compose.lan.yml up -d`. |
| Tailnet (`mcp.sock`) | Each login in `MCP_ALLOWED_LOGINS` | The Tailscale login | Remove the login and run `docker compose up -d`. |
| The console key itself | Not a caller: what the server uses for everyone | | Delete it in UniFi Network under Settings > Control Plane > Integrations. The server then reaches nothing until you give it a new key. |

A sign-in grant ends at the client's next refresh: the access token it already holds works until it expires, within
about an hour. Stopping the server and deleting `./data` ends them all at once, since the tokens were signed with a key kept
there. The two tokens and the tailnet logins end as soon as the server restarts with the new values.

**What the audit can tell you.** The log category `UnifiMcp.Audit` has one line per tool call: the name above, the tool
and how it ended. A call to the Integration API also logs its method and path and, for a write, how it was approved. The
path names the site and the ids of what the call touched, such as a policy or a device; the query and the body are never
logged. A call to a tool that does not exist is logged with the tool name the caller sent, as one line cut to 100 characters.
Writes are logged by default. Reads are logged at Debug only; to keep
them too, set `Logging__LogLevel__UnifiMcp.Audit=Debug` in `.env`. The audit cannot tell apart two people who share a
token, a Tailscale login or the sign-in code. A write approval comes from whoever made the call, in their own client or
on the approvals page of the same sign-in, so it does not protect one caller from another.

**The log is a key too.** With code sign-in, whoever reads the live server log can sign in as the owner
([guide 2 step 7](#step-7-add-the-connector-in-claude)). Keep it off shared log collectors and away from assistants.

**Groups that don't trust each other** each need a separate instance: its own folder, `.env`, `./data`,
`UNIFI_MCP_DATA_KEY`, tokens and public hostname, and its own console key. A key can do what the console lets it do, and
this server cannot narrow it. If your console can make a key with less access (for example under an admin limited to
some sites, or to viewing only), give each group such a key; check what your UniFi Network version offers.

### Updating

Before you update, note the image you run and back up `./data`: see [Backup and rollback](#backup-and-rollback).

For guides 2, 3 and 4 (add `-f docker-compose.lan.yml` to both commands for guide 4, or `-f docker-compose.funnel.yml`
with Funnel). On Unraid, the Docker tab's update link pulls the new image. If `image:` is pinned to a
digest, set it to the new release's verified digest first (below), since a pull keeps a pinned digest:

```sh
docker compose pull && docker compose up -d
```

If you set this up before the guides closed the files to other accounts, do it once, in the folder that holds them (guide 4
has no `run-public`). `.env` holds the console's API key, and `data` holds who signed in and from where; under the usual
defaults other accounts on the machine can read both:

```sh
chmod 600 .env
chmod 700 data run run-public
```

To build from your checkout instead of pulling the published image, uncomment `build: .` and `pull_policy: build` in
`docker-compose.yml`, then `docker compose up -d --build`. For guide 1, `git pull` and run `dotnet run` again.

To check a running server from outside, after an update or any time, run `tools/smoke-check.sh` from a checkout on any
machine with bash and curl. In order, it calls `/healthz` and names the listener that answered, then runs MCP
`initialize`, `tools/list` and `unifi_status` (which reads the console). It prints one pass or fail line per check, exits
non-zero if any failed, and changes nothing. If `/healthz` fails, or names no listener or not the one you asked for, it
stops there and never sends the token. Give it the address and, in `SMOKE_TOKEN`, the token that address takes:
`MCP_ACCESS_TOKEN` for the public address, `MCP_LAN_ACCESS_TOKEN` for the LAN listener (guide 4). The token is never an
argument, so it stays out of your shell history; read it without echoing it:

```sh
read -rs SMOKE_TOKEN && export SMOKE_TOKEN
tools/smoke-check.sh http://192.168.1.20:7420 lan
```

The second argument is optional: the listener `/healthz` must name (`public`, `lan` or `tailnet`). The script needs a token,
so a server that takes neither (sign-in only) can be checked only as far as `/healthz`, with
`curl -fsS <address>/healthz`.

To check a release image before you run it, with the GitHub CLI: the first command checks it was built and signed by
this repository's release workflow for the tag `v<version>`, the second checks its SBOM (what it contains) was signed
the same way. A tag can move (`latest` does with every release), so the commands resolve the tag to a digest once and check that
digest. Each step runs only if the one before it passed, so a digest is printed only once both checks pass. Run that
one: set `image:` to `ghcr.io/graf3x/unifi-mcp@<digest>` (the value printed last) in your compose file before
`docker compose pull`. A pinned digest never moves, so `docker compose pull` alone keeps the old image: repeat these
steps for each new release, and set `image:` to its digest before you pull.

```sh
digest=$(docker buildx imagetools inspect ghcr.io/graf3x/unifi-mcp:<version> --format '{{.Manifest.Digest}}') &&
gh attestation verify "oci://ghcr.io/graf3x/unifi-mcp@$digest" -R Graf3x/unifi-mcp \
  --signer-workflow Graf3x/unifi-mcp/.github/workflows/image.yml --source-ref refs/tags/v<version> &&
gh attestation verify "oci://ghcr.io/graf3x/unifi-mcp@$digest" -R Graf3x/unifi-mcp \
  --signer-workflow Graf3x/unifi-mcp/.github/workflows/image.yml --source-ref refs/tags/v<version> \
  --predicate-type https://spdx.dev/Document/v2.3 &&
echo "Verified: $digest"
```

#### Moving the public socket to its own folder

Guides 2 and 3 set up before this change put both sockets in `./run` and mounted all of it into the tunnel container,
so that container could also reach `mcp.sock`, which trusts the login its caller names. The public socket now lives in
`./run-public`, and the tunnel container mounts only that folder. A new image looks for the public socket there; until
you move it, the connector is down (the log says `Public socket not bound`) and the tailnet side keeps working.

1. Create the folder as yourself: `mkdir -p run-public`.
2. Take the new `docker-compose.yml`, or change yours: add `- ./run-public:/run/unifi-mcp-public` under the
   `unifi-mcp` service's `volumes`, and replace `- ./run:/run/unifi-mcp` under `cloudflared` with
   `- ./run-public:/run/unifi-mcp-public`. Don't keep `./run` in the tunnel container, not even read-only.
3. If you set `MCP_PUBLIC_LISTEN` in `.env`, remove it or point it into `/run/unifi-mcp-public`. Do this before the
   next step, which recreates the containers with whatever `.env` says.
4. In Cloudflare Zero Trust, Networks, Tunnels, edit the route's Service URL to
   `unix:/run/unifi-mcp-public/public.sock`.
5. `docker compose pull && docker compose up -d`, then open the setup page: the tunnel check should pass.
   Once it does, you may delete the old `run/public.sock`.

### Backup and rollback

Do this before every update. `./data` holds the connector's state: `oauth.db` (clients, consents, refresh tokens as
hashes, revoked grants and the signing key) and `keys/` (the keyring that seals the signing key under
`UNIFI_MCP_DATA_KEY`). A new version may change the layout of `oauth.db`, and an older image is not promised to read
the newer one, so a rollback is the old image together with the data from before the update. Guide 4 without the
connector keeps nothing there; noting the image is enough.

Note the image by digest, stop the server so SQLite finishes its write-ahead log, copy the whole folder (with
`oauth.db-wal` and `oauth.db-shm` if they are there), and start it again (add `-f docker-compose.lan.yml` for guide 4):

```sh
stamp=$(date +%Y%m%d-%H%M%S)
mkdir -p backups && chmod 700 backups && mkdir -m 700 "backups/$stamp"
docker image inspect --format '{{index .RepoDigests 0}}' "$(docker compose images -q unifi-mcp)" > "backups/$stamp/image"
docker compose stop unifi-mcp
(umask 077 && tar -cf "backups/$stamp/data.tar" data)
docker compose start unifi-mcp
```

`backups/<stamp>/image` now reads `ghcr.io/graf3x/unifi-mcp@sha256:…`, the exact image you ran. An image you built
yourself has no digest; write down the commit you built (`git rev-parse HEAD`) instead.

**Keep the data key apart.** The backup does not hold `UNIFI_MCP_DATA_KEY` (it lives in `.env`); keep a copy of it
somewhere else, such as a password manager, and never next to the backup. Without it a backup opens nothing: the
connector answers 503. With it, a backup can sign tokens this server accepts, so anyone who has both has your access.

**Roll back** with the data key unchanged:

```sh
docker compose stop unifi-mcp
mv data data.before-rollback
tar -xf backups/<stamp>/data.tar
```

Then set `image:` in `docker-compose.yml` to the line in `backups/<stamp>/image` and run `docker compose up -d`. Delete
`data.before-rollback` once you are sure.

**A backup is old authorization state.** Restoring it brings back every client and grant that existed when it was made,
including ones you disconnected since, and forgets clients that connected later (they sign in again). After a restore,
open `/connections` and Disconnect anything that should not be there. Keep backups readable only by you, as above, off
shared drives, and delete the ones you no longer need. If the data key ever leaks, stop the server, delete `./data` and
every backup made under that key, and set a new key: every client signs in again.

### Troubleshooting

- Guide 1, 403 from `http://127.0.0.1:5199/mcp`: the `Tailscale-User-Login` header is missing, or its value is not in
  `MCP_ALLOWED_LOGINS`.
- 503 from `https://unifi.example.com/mcp`: the connector is not configured or its keys cannot be opened; the startup log
  line says why.
- 502 from `https://unifi.example.com/mcp`: the tunnel can't reach the public socket. The route's Service URL must be
  `unix:/run/unifi-mcp-public/public.sock`, and `./run-public` must be mounted in both containers (see
  [Moving the public socket to its own folder](#moving-the-public-socket-to-its-own-folder)).
- Guide 4, 401 from `http://192.168.1.20:7420/mcp`: the header is missing, or its token isn't `MCP_LAN_ACCESS_TOKEN`
  (`MCP_ACCESS_TOKEN` is not accepted there). No answer at all: the port isn't published, or a firewall is in the way.
- `docker ps` shows the container as unhealthy: the server doesn't answer `/healthz` on `mcp.sock`. The image checks it
  every 30 seconds with `dotnet unifi-mcp.dll --healthcheck`; it tells whether the server is up, not whether it is
  configured (the setup page says that).
- 421: the request reached the server under another hostname. `MCP_PUBLIC_BASE_URL` must match the tunnel's public
  hostname exactly. With Funnel, the server takes the name only from the `X-Forwarded-Host` header that tailscaled's
  HTTP proxy sets, on requests from the internet and from your tailnet alike, so a request without it also gets 421.
  Publish the socket in the HTTP form, `sudo tailscale funnel --bg unix:$PWD/run-public/public.sock`, not as a TCP
  forward.
- The tunnel never connects: the host may be blocked from Cloudflare on outbound port 7844.
- Funnel: `sudo tailscale funnel status` shows what is published. The tunnel check fails with "reaches this server's
  tailnet listener" when Funnel (or a proxy) points at `run/mcp.sock`: run `sudo tailscale funnel reset` and point it at
  `run-public/public.sock` as in [guide 2 step 4](#step-4-a-public-address).
- Start with the setup page: its checks name most of the problems below and link to the step that fixes each.
- The setup page says it is locked: open the `Setup page:` link from the server's latest start. A browser is let in for 4
  hours, then needs the link again, and the key in it changes each time the server starts.
- "Too many sign-in codes", or your code is refused after 5 wrong tries: get a code on the setup page and enter that one.
- "Request not accepted" while signing in: the application sent a sign-in request this server can't take, and the page says
  what was wrong with it. The server shows it here instead of sending your browser on to an address you haven't approved.
- The tunnel check warns that the answer names no listener: something other than this server may answer at that address,
  or something in between removes the `Unifi-Mcp-Listener` header.
- The log warns that `MCP_LISTEN` or `MCP_PUBLIC_LISTEN` listens on an address "which other machines may reach": use the
  default Unix socket or a loopback address. For clients elsewhere on your network use `MCP_LAN_LISTEN`
  ([guide 4](#guide-4-claude-code-across-your-lan)).
- 421 from the setup page: open it as `localhost` or by IP address (`http://192.168.1.20:5198`), not by a host
  name; that refusal is what keeps other sites from reaching it through DNS tricks.
- "does not match the pin": the console has a new certificate; see [Before you start](#before-you-start-two-values-from-your-console).
- "not trusted" with `UNIFI_CERT_TRUST=ca`: the console's certificate is not from a CA the server trusts, has expired, or was not
  issued for the host in `UNIFI_URL`; the message says which.

## Writes

With `UNIFI_ALLOW_WRITES=true` the write tools appear. Each asks you first, on a confirmation form that shows the whole
change: the request and every field of its body. You tick approve and accept, or decline. An accept without approve
ticked sends nothing, so a client that accepts forms unread, without filling them in, approves nothing. A change too big
for the form (over 10,000 characters) is refused and nothing is sent, so Claude has to make it in smaller steps.

**What the form does not protect against.** The form goes to your client, and your client sends back the answer. The
model has no tool that answers it, but the server cannot check that a person did. A modified client, or any program that
has a client's access, can send `approve: true` itself, and the audit log then says `approved by form` as it does for
you. That includes an AI agent with a shell on a machine that is let in: one on your tailnet under an allowed login, one
that can reach guide 1's `127.0.0.1` address, or one that holds a token. It can call the server directly, without the
client that shows you the form. Where such an agent runs, keep writes off, or list only the few you accept in
`UNIFI_WRITE_TOOLS`. This is a known limit ([ADR 0003](docs/adr/0003-stateful-sessions-for-initialize-clients.md)), and
`UNIFI_ALLOW_CONFIRM_FALLBACK=false` does not change it. Only the [approvals page](#when-no-form-appears) takes your yes
outside the client, and no setting makes the server accept that page alone.

The form needs a client that declares form elicitation. On MCP revision 2026-07-28 (Claude) it comes back in the tool's
answer. A client that starts with the initialize handshake (Codex, on 2025-06-18) gets a session, and the form arrives
on it while the call waits; if that call's connection is gone by the time you answer, nothing is sent, and the model
must call the tool again. Sessions end after 30 idle minutes and when the server restarts; the client gets 404 and
must start a new one, which Codex is still to be checked doing on its own ([ADR 0003](docs/adr/0003-stateful-sessions-for-initialize-clients.md)). A client without form elicitation
uses the [approvals page](#when-no-form-appears) if you signed it in to the connector, and is refused every write otherwise.
If yours has neither and you still want writes there, set `UNIFI_ALLOW_CONFIRM_FALLBACK=true`. Then such a
client's write is sent when the model calls the tool with `confirm` set to the tool's own name. It can do that on the first
call; a call without it returns a preview and sends nothing. Know what that means: the model sets `confirm` itself, so on
that client the model approves its own writes. Nothing checks that you saw a preview or said yes, and the consent page
says so when the fallback is on. Turn it on only if you trust the model, and what it reads, with your network.
Clients that say they can show the form still get it, and ignore `confirm`, so the fallback does not help a client that
says so and then shows nothing. With the fallback on, a client without the form uses `confirm`, not the approvals page.

### When no form appears

Some clients say they can show the form and then don't. Claude Code can do this when another app or a cloud session runs
it: the form comes back cancelled at once, or the call ends with no answer. The server cannot tell that from a real cancel,
so nothing is sent.

If you connected the client by signing in (guides 2 and 3), approve the change on the server itself:

1. Open `https://<your public address>/approvals` and sign in, as for `/connections`. Claude gives you the link.
2. Read the change. The page shows all of it, as the form does. Decline anything you did not ask for.
3. Click **Approve this change**, then tell Claude you approved it. Claude calls the tool again with the same arguments, and
   the change is sent once.

A change waits 10 minutes, and an approval is good for 10 minutes, for that exact change. If Claude alters anything, it needs
a new approval. Only the owner whose client asked sees it, and the page needs the sign-in cookie, which Claude does not
have. If you let an AI control the browser you are signed in with, it could click Approve for you: don't. An agent with a
shell on a machine that is let in needs no browser: it can call the server and answer the form itself, so keep writes off
or narrow `UNIFI_WRITE_TOOLS` there (see [Writes](#writes)). The page holds
50 changes. When it is full, a new one is not listed. Make room (decline a change, or have Claude send an approved
one), then ask Claude to call the tool again. The page forgets everything when the server restarts.

A client that uses the tailnet, the LAN token or `MCP_ACCESS_TOKEN` has no approvals page. Use a client that shows the form,
or make the change in the UniFi console.

To allow only some writes, list their tool names in `UNIFI_WRITE_TOOLS`, separated by commas or spaces, for example
`UNIFI_WRITE_TOOLS=create_dns_policy,update_dns_policy,delete_dns_policy`. Only those are listed; the others do not exist
for the client and cannot be called, nor reached through another tool: an id that goes in a request's path must be a UUID
(a port, a whole number), and an argument that is a list or an object where a single value belongs is refused. Both are
checked before any form is shown. Names are exact and case-sensitive, with no wildcards. A name that no bundled API
document has as a write stops the server at startup, and the error lists the write tools ([below](#write-tools), and
`search_operations` shows them too). A name only a newer document has (the console runs an older version) is not an
error: the server logs a warning and `getting_started` says so. Leave it empty for every write tool. It does nothing
while `UNIFI_ALLOW_WRITES` is off, but the names are still checked, so a typo shows before you turn writes on.
`getting_started` tells the model how many write tools you allowed.

With `UNIFI_WRITE_TOOLS` empty, a write that so far only [community copies](#faq) of the API document have stays off
until you name it, or until an official document has it. No bundled write is like that today: the four hotspot guest
writes of UniFi Network 11.1.56 and later, one of which sets a guest's Wi-Fi password, were until the official 11.1.61
document came in.

The write tools are chosen when the server starts, from the document that fits the console then. If you upgrade the
console while the server runs, `describe_operation`, `search_operations` and `call_read_operation` follow the new
version as soon as anything reads it, but new write tools appear only after a restart; `unifi_status` says when one is
due.

The audit log says how each change was approved, or why it was refused. Set `UNIFI_ALLOW_WRITES` back to `false` and
restart to make the server read-only.

### Write tools

These are the names `UNIFI_WRITE_TOOLS` takes. "Deletes" marks the ones that remove something from the console.
"Since" is the UniFi Network version whose API document first has it; 10.0.162 is the oldest this server supports, so
there it means "10.0.162 or earlier". The table is generated (`dotnet run --project tools/ApiDocuments -- readme`).

<!-- write-tools:start -->

| Tool | Category | What it does | Deletes | Since |
|---|---|---|---|---|
| `create_acl_rule` | Access Control (ACL Rules) | Create ACL Rule | no | 10.0.162 |
| `delete_acl_rule` | Access Control (ACL Rules) | Delete ACL Rule | yes | 10.0.162 |
| `update_acl_rule` | Access Control (ACL Rules) | Update ACL Rule | no | 10.0.162 |
| `update_acl_rule_ordering` | Access Control (ACL Rules) | Reorder User-Defined ACL Rules | no | 10.1.68 |
| `execute_connected_client_action` | Clients | Execute Client Action | no | 10.0.162 |
| `create_dns_policy` | DNS Policies | Create DNS Policy | no | 10.1.68 |
| `delete_dns_policy` | DNS Policies | Delete DNS Policy | yes | 10.1.68 |
| `update_dns_policy` | DNS Policies | Update DNS Policy | no | 10.1.68 |
| `create_firewall_policy` | Firewall | Create Firewall Policy | no | 10.1.68 |
| `create_firewall_zone` | Firewall | Create Custom Firewall Zone | no | 10.0.162 |
| `delete_firewall_policy` | Firewall | Delete Firewall Policy | yes | 10.1.68 |
| `delete_firewall_zone` | Firewall | Delete Custom Firewall Zone | yes | 10.0.162 |
| `patch_firewall_policy` | Firewall | Patch Firewall Policy | no | 10.1.68 |
| `update_firewall_policy` | Firewall | Update Firewall Policy | no | 10.1.68 |
| `update_firewall_policy_ordering` | Firewall | Reorder User-Defined Firewall Policies | no | 10.1.68 |
| `update_firewall_zone` | Firewall | Update Firewall Zone | no | 10.0.162 |
| `create_vouchers` | Hotspot | Generate Vouchers | no | 10.0.162 |
| `delete_voucher` | Hotspot | Delete Voucher | yes | 10.0.162 |
| `delete_vouchers` | Hotspot | Delete Vouchers | yes | 10.0.162 |
| `issue_personal_wifi_password` | Hotspot | Issue Personal WiFi Password | no | 11.1.56 |
| `revoke_personal_wifi_password` | Hotspot | Revoke Personal WiFi Password | yes | 11.1.56 |
| `unauthorize_guest` | Hotspot | End Hotspot Guest Access | yes | 11.1.56 |
| `unauthorize_guests` | Hotspot | End Hotspot Guest Access by Filter | yes | 11.1.56 |
| `create_network` | Networks | Create Network | no | 10.0.162 |
| `delete_network` | Networks | Delete Network | yes | 10.0.162 |
| `update_network` | Networks | Update Network | no | 10.0.162 |
| `create_traffic_matching_list` | Traffic Matching Lists | Create Traffic Matching List | no | 10.0.162 |
| `delete_traffic_matching_list` | Traffic Matching Lists | Delete Traffic Matching List | yes | 10.0.162 |
| `update_traffic_matching_list` | Traffic Matching Lists | Update Traffic Matching List | no | 10.0.162 |
| `adopt_device` | UniFi Devices | Adopt Devices | no | 10.1.68 |
| `execute_adopted_device_action` | UniFi Devices | Execute Adopted Device Action | no | 10.0.162 |
| `execute_port_action` | UniFi Devices | Execute Port Action | no | 10.0.162 |
| `remove_device` | UniFi Devices | Remove (Unadopt) Device | yes | 10.1.78 |
| `create_wifi_broadcast` | WiFi Broadcasts | Create Wifi Broadcast | no | 10.0.162 |
| `delete_wifi_broadcast` | WiFi Broadcasts | Delete Wifi Broadcast | yes | 10.0.162 |
| `update_wifi_broadcast` | WiFi Broadcasts | Update Wifi Broadcast | no | 10.0.162 |

<!-- write-tools:end -->

## Settings reference

All settings come from the environment (`.env` with Docker Compose). After changing one, run `docker compose up -d`.
At startup the server logs a warning, by name only, for any `UNIFI_*` or `MCP_*` variable it does not read, and names
the setting it probably meant when one is close (a misspelt `MCP_SETUP_PAGE` would otherwise leave the setup page on).
If such a typo is what stops the server starting, the warning is printed next to the error.

| Variable | Default | What it does |
|---|---|---|
| `UNIFI_URL` | `https://192.168.1.1` | The console's address as the server reaches it. https only. |
| `UNIFI_SITE` | `default` | The site tools use when they don't name one. |
| `UNIFI_API_KEY` | none | Network API key ([Before you start](#before-you-start-two-values-from-your-console)). |
| `UNIFI_CERT_SHA256` | none | Pinned fingerprints of the console's public key or certificate, comma separated. |
| `UNIFI_CERT_TRUST` | `pin` | `ca` checks a CA-issued certificate instead of a pin. |
| `UNIFI_ALLOW_WRITES` | `false` | Exactly `true` lists the write tools; see [Writes](#writes). |
| `UNIFI_WRITE_TOOLS` | none (all) | With writes on, only these write tools, by exact name, comma or space separated; see [Writes](#writes). A name that is no bundled document's write tool stops the server. |
| `UNIFI_API_DOCUMENT` | `auto` | Which bundled API document to use: `auto` matches the console's version, `official` does the same among Ubiquiti's own documents only, and an exact bundled version (e.g. `11.1.61`) pins that one; see [FAQ](#faq). Any other value stops the server. |
| `UNIFI_REVEAL_SECRETS` | none | `voucher-codes` shows hotspot voucher codes in answers; see [Safety](#safety). Any other value stops the server. |
| `UNIFI_ALLOW_CONFIRM_FALLBACK` | `false` | Exactly `true` lets a client that cannot show the confirmation form write with `confirm`, so the model approves its own writes there; see [Writes](#writes). |
| `MCP_PUBLIC_BASE_URL` | none | The connector's public origin, e.g. `https://unifi.example.com`. |
| `MCP_SIGNIN` | `google` | `code` or `google`; `.env.example` sets `code`. |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET` | none | Google OAuth web client, for `google` sign-in. |
| `MCP_ALLOWED_GOOGLE_EMAILS` | none | Google addresses allowed to sign in, comma separated. |
| `MCP_ACCESS_TOKEN` | none | Optional fixed token for clients that send a header; at least 32 characters. |
| `MCP_LAN_ACCESS_TOKEN` | none | The only token the LAN listener ([guide 4](#guide-4-claude-code-across-your-lan)) accepts; at least 32 characters, not the same as `MCP_ACCESS_TOKEN`. |
| `UNIFI_MCP_DATA_KEY` | none | Wraps the connector's signing keys in `./data`. Generate once and keep it. |
| `MCP_ALLOWED_LOGINS` | none | Logins allowed on the tailnet socket, or in [guide 1](#guide-1-quick-local-setup). |
| `TUNNEL_TOKEN` | none | Read by the `cloudflared` container, not the server. |
| `PUID`, `PGID` | `1000` | The user and group the containers run as. |
| `MCP_SETUP_PAGE` | on, except with Google sign-in and a public URL | `off` turns the setup page off; `on` turns it on in guide 3. |

<details>
<summary>Advanced: files and listeners</summary>

| Variable | Default | What it does |
|---|---|---|
| `UNIFI_API_KEY_FILE` | `/config/unifi-api-key` | Read when `UNIFI_API_KEY` is empty. |
| `UNIFI_CERT_SHA256_FILE` | `/config/cert-sha256` | Read when `UNIFI_CERT_SHA256` is empty; re-read on each new connection. |
| `MCP_ALLOWED_LOGINS_FILE` | `/config/allowed-logins` | Read when `MCP_ALLOWED_LOGINS` is empty. |
| `MCP_ALLOWED_GOOGLE_EMAILS_FILE` | `/config/allowed-google-emails` | Read when `MCP_ALLOWED_GOOGLE_EMAILS` is empty. |
| `MCP_LISTEN` | `unix:/run/unifi-mcp/mcp.sock` | The tailnet listener. Use `localhost` or a loopback IP for a TCP address, where callers are refused unless `MCP_ALLOW_LOOPBACK_TCP=true`. On any other TCP address the server warns at startup, and callers from other machines are always refused. |
| `MCP_PUBLIC_LISTEN` | `unix:/run/unifi-mcp-public/public.sock` | The connector's listener. Keep it in a folder of its own: that folder is all the tunnel container mounts. This listener trusts the forwarded and caller headers its ingress sets (`X-Forwarded-Host` and `X-Forwarded-For` under Funnel, `CF-Connecting-IP` behind Cloudflare), so only the tunnel may reach it: a unix socket only the tunnel container mounts, or a loopback TCP address. On any other TCP address the server warns at startup: anyone who can reach it can send those headers themselves, and so forge the addresses in the log and get around the per-address limits. The tools still need a sign-in or token. A TCP address here is used only when `MCP_LISTEN` is TCP too; with `MCP_LISTEN` on its default socket it is not bound, and nothing in the log says so. |
| `MCP_ALLOW_LOOPBACK_TCP` | `false` | Lets callers in on a loopback `MCP_LISTEN`, as in guide 1. |
| `MCP_DATA_DIR` | `/data` | Where the connector keeps its sign-in store and keys. |
| `MCP_LAN_LISTEN` | off | The token-only LAN listener: an IP address and a port, e.g. `http://0.0.0.0:7420`. Serves `/mcp` and `/healthz` over plain HTTP; needs `MCP_LAN_ACCESS_TOKEN`. `docker-compose.lan.yml` sets it. |
| `MCP_SETUP_LISTEN` | `http://127.0.0.1:5198` | The setup page's own listener: an IP address (or `localhost`) and a port. `docker-compose.yml` sets `http://0.0.0.0:5198` in the container and publishes it on the host's `127.0.0.1` only. |

</details>

## FAQ

**Does it need a UI.com account or cloud access?** No. The server talks to the console over your network with a local
API key. Claude reaches the server only the way you set up: locally, through your Cloudflare tunnel or Tailscale Funnel, over Tailscale, or
over your LAN with a token.

**Can Claude change my network?** Only if you set `UNIFI_ALLOW_WRITES=true`. Even then each change asks you first, on a
confirmation form where you see the whole change and click Accept or Decline yourself. The server trusts your client to
show it and pass on your answer; [Writes](#writes) says when that is not enough. If your client shows no form, you
approve on the server's [approvals page](#when-no-form-appears) instead. A client with neither
cannot write at all, unless you also set `UNIFI_ALLOW_CONFIRM_FALLBACK=true`; then Claude approves its own writes there
with `confirm`, as [Writes](#writes) explains.

**Will it slow the console down?** The official API is made for this. The diagnostics tools also read the console's
internal API, which is not, so those calls are limited to 30 a minute and repeats within 10 seconds come from a cache.
Every call is bounded too: at most 4 requests are at the console at once, each gets 30 seconds and 16 MB, and a list is
read to 5,000 items. One composite answer makes at most 100 requests and reads at most 32 MB. When it stops early it
starts with "Partial answer" and says how to narrow the question.

**Does it keep my network data?** No. `./data` holds only the connector's sign-in records and keys, the keys wrapped with
`UNIFI_MCP_DATA_KEY` ([Privacy and data](#privacy-and-data)). Console answers go to Claude in the conversation; the diagnostics tools leave out the secrets the
internal API returns, such as device keys.

**I have several sites.** Every tool takes `siteId` (a UUID or a site name); `UNIFI_SITE` sets the default. If two sites share a name, use the UUID: the server refuses a name that fits more than one site.

**Which UniFi versions work?** UniFi Network 10.0.162 and later. The server bundles 16 API documents, 10.0.162 to
11.2.48, one for each version of the API's contract (its operations and their shapes). At startup it asks the console
its version once (`GET /v1/info`, 5 seconds, no retry) and uses the document of that exact version, or else of the
nearest lower version a document exists for: no operation has ever been removed, so everything that document lists is
on the console. A console newer than every document gets the newest, and one older than 10.0.162 the oldest, each with
a warning. When the version can't be read (the console is still booting, say), it uses the newest official one,
11.1.61, and says why. The tool list is fixed for the life of the server, since Claude caches it; any later read of
the console's version (`unifi_status`, `get_info`, the setup page) moves `describe_operation`, `search_operations` and
`call_read_operation` onto the matching document, and a restart rebuilds the tool list for it (new write tools after
an upgrade). Until then, a read renamed since that document goes by whichever of its names `call_read_operation`
accepts. `unifi_status`, `getting_started` and the setup page show the server's version, the document with where it
came from and how it fits the console (its own version, the same contract as it, or the nearest lower), and the
console's version as it reports it.

**Where do the documents come from?** Ubiquiti publishes some versions at developer.ui.com, the official copies. Other
versions, early-access ones included, come from [beezly/unifi-apis](https://github.com/beezly/unifi-apis), a community
mirror of the documents the consoles themselves carry, credited here with thanks. Each community copy is pinned to a
commit and a sha256, an official copy replaces it as soon as one is published, and every new document comes in through a
reviewed pull request with the tool in `tools/ApiDocuments`. The server reads them from its own build: at run time it
talks to your console and nothing else, never to developer.ui.com or GitHub. To use only official documents, set
`UNIFI_API_DOCUMENT=official`. A new UniFi Network version is covered once its document has come in and a release has
shipped it, which usually takes days after the build appears.

The diagnostics use internal endpoints Ubiquiti can change without notice; if one moves, that tool says so and the rest
keep working.

**What does it cover?** UniFi Network only, today: the Network application's official Integration API, and read-only
diagnostics from its internal API. USP Plugs and the USP PDU are Network devices, so they are covered as devices.
UniFi Protect may come later, through its own official local API and only as an opt-in. UniFi Access is not planned.
Site Manager is not planned either: it is a cloud API, and this server works without the cloud.

**Can I use another MCP client?** Yes, any client that speaks MCP over Streamable HTTP. With guide 1, guide 4, Tailscale
or the access token it only needs to send a header. Codex has its own section: [Codex](#codex-cli-ide-extension-and-app).

## Owner's Fleet setup

<details>
<summary>How the owner runs it under Fleet. None of this is needed to run it yourself.</summary>

The owner runs this in their own homelab under Fleet, from the bundle in `deploy/` (`fleet.yaml`, `compose.yaml`,
`Dockerfile`, `SHA256SUMS`). Fleet builds it from checksummed source (`deploy/Dockerfile`, context `./build`), and
supplies values as owner keys set with `fleet-key`; the public hostname is set in `deploy/compose.yaml`. It uses Google sign-in (`MCP_SIGNIN` unset) and no access token. None of this is
needed to run it yourself. The bundle's `build` folder holds `src/UnifiMcp/` and the API documents in
`openapi/network/`, so no API document is downloaded. The build does restore NuGet packages from nuget.org, at the versions
in the csproj, and `SHA256SUMS` does not cover their contents. After changing anything in either folder, regenerate
`deploy/SHA256SUMS` from the repo root and check it:

```sh
sha256sum -b $(git ls-files src/UnifiMcp openapi/network | LC_ALL=C sort) > deploy/SHA256SUMS && sha256sum -c deploy/SHA256SUMS
```

### Who does what

Claude never sees key values and holds no Google or Cloudflare credentials. Everything below marked **owner** is the owner's
to run: every `fleet-key` command, the Google Cloud Console, the Cloudflare dashboard, deleting files in `config/`, and any
UniFi firewall change. Fleet releases (the owner's merge) gate each deploy.

### Owner setup (on fleet-mini)

The Network API key, the console's certificate pin, and the Google and Cloudflare values are owner keys set with
`fleet-key`. Allow-lists live in files in `/srv/fleet/apps/unifi-mcp/config` (run as a user with sudo).

The app's `run`, `run-public`, `data` and `config` folders must sit under a folder that other accounts on the host cannot
enter (`/srv/fleet/apps/unifi-mcp` or one above it, with no access for others). Nothing in the bundle sets their modes, and
under the usual defaults the files in `data` and `config` are readable by every account that can get to them.

```powershell
# The console's certificate SHA-256 (64 hex digits, colons allowed), after confirming it on the console:
#   ssh to the console, then: openssl x509 -in /data/unifi-core/config/unifi-core.crt -noout -fingerprint -sha256
.\fleet-key set UNIFI_CERT_SHA256
.\fleet-key allow UNIFI_CERT_SHA256 unifi-mcp
```

When the console regenerates its certificate, run `fleet-key set UNIFI_CERT_SHA256` again with the new fingerprint (or the
old and new, comma separated);
Fleet redeploys the app with the new value. `config/cert-sha256` still works as a fallback while the key is unset.

```sh
cd /srv/fleet/apps/unifi-mcp/config
# Tailscale logins allowed on the tailnet address, one per line.
echo 'you@example.com' | sudo tee allowed-logins >/dev/null
# Publish on the tailnet. 7420 is already open to tailnet admins in Fleet's ACL.
sudo tailscale serve --bg --https=7420 unix:/srv/fleet/apps/unifi-mcp/run/mcp.sock
```

Then, for Claude Code: `claude mcp add --transport http unifi https://fleet-mini.<tailnet>.ts.net:7420/mcp`.

Files are read on each use, so no restart is needed. Writes are on in `deploy/compose.yaml` (`UNIFI_ALLOW_WRITES: "true"`);
set it to `"false"` and redeploy to make the server read-only. `UNIFI_ALLOW_CONFIRM_FALLBACK` is not set there, so only a
client that can show the confirmation form can write.

### Runbook: two stages

The keys arrive in two deploys, so a tailnet-only fix is never blocked on the Google or Cloudflare setup (Fleet refuses to
deploy an app that declares a key that is unset or not granted to it). `<host>` is the public hostname in
`deploy/compose.yaml`.

#### Stage 1: API key from Fleet, writes on, tailnet only (v0.2.0)

`fleet.yaml` declares `keys: [UNIFI_API_KEY]`; `compose.yaml` passes `UNIFI_API_KEY: ${UNIFI_API_KEY}` and sets
`UNIFI_ALLOW_WRITES: "true"`. `MCP_PUBLIC_BASE_URL` stays unset, so the public socket answers 503.

1. Owner: `fleet-key set UNIFI_API_KEY` (if not set yet), then `fleet-key allow UNIFI_API_KEY unifi-mcp`.
2. Deploy through Fleet (the owner merges the release). Check the logs for `configured, writes ON` and
   `connector not configured (...)`, and have Claude call `getting_started`: it should say configured.
3. Owner: delete `config/unifi-api-key`, then restart the app. The API key now comes only from the environment
   (the file is read only when `UNIFI_API_KEY` is unset or empty). Confirm the logs still say `configured`.

#### Stage 2: the connector

1. Owner, Google Cloud Console: as in step 1 of [guide 3](#step-1-a-google-oauth-client), with redirect URI
   `https://<host>/signin-google`. Store the client ID and secret with `fleet-key set GOOGLE_CLIENT_ID` and
   `fleet-key set GOOGLE_CLIENT_SECRET`, then `fleet-key allow` each for `unifi-mcp`.
2. Owner, Cloudflare Zero Trust: as in [guide 2 step 4](#step-4-a-public-address), route `<host>` to
   `unix:/run/unifi-mcp-public/public.sock`. Store the token with `fleet-key set UNIFI_MCP_TUNNEL_TOKEN` and `fleet-key allow` it.
3. Owner: put your Google address in `config/allowed-google-emails`, one per line:
   `echo 'you@example.com' | sudo tee allowed-google-emails >/dev/null`.
4. Owner, only if the tunnel will not connect: fleet-mini may be blocked from Cloudflare on outbound port 7844. Opening it
   is a UniFi firewall change for the owner to approve.
5. Deploy 2 (the owner merges the release). It adds the three keys to `keys:`, `secrets: [UNIFI_MCP_DATA_KEY]` (Fleet
   generates it), `MCP_PUBLIC_BASE_URL`, `./data:/data` and the `cloudflared` sidecar. No ports are published.
6. In Claude: Settings, Connectors, Add custom connector, URL `https://<host>/mcp`. Sign in with Google, approve,
   and ask Claude to call `getting_started`.

#### Migration: the public socket's own folder

The release that moves the public socket out of `./run` changes the live tunnel's origin. The connector is down from the
deploy until step 3 is done; the tailnet side keeps working throughout.

1. Owner, on fleet-mini, before the deploy: create `run-public` next to `run`, with the same owner, unless Fleet has
   already made it:
   `cd /srv/fleet/apps/unifi-mcp && sudo install -d -o "$(stat -c %u run)" -g "$(stat -c %g run)" -m 700 run-public`.
2. Deploy (the owner merges the release). `deploy/compose.yaml` mounts `./run-public` into both containers and no longer
   mounts `./run` into `cloudflared`.
3. Owner, Cloudflare Zero Trust: edit the route for `<host>`, Service URL `unix:/run/unifi-mcp-public/public.sock`.
4. Check: the logs have no `Public socket not bound` line, and `https://<host>/healthz` answers `ok`. The tailnet route
   (`tailscale serve` on `run/mcp.sock`) needs no change. The old `run/public.sock` can be deleted.

#### The scheduled smoke check

A systemd timer on fleet-mini runs `tools/smoke-check.sh` every half hour against the LAN listener, which
`deploy/compose.yaml` publishes on the host's loopback only (`127.0.0.1:20742`), and mails you when a run fails: at most
once in six hours for one failure, and again at once if it fails after passing. The units are in `deploy/systemd/`.

> **Install the timer only on a host where no untrusted local user or process runs.** The check sends the LAN token only
> after `/healthz` on `127.0.0.1:20742` answers 200 and names the `lan` listener, but any program can send that answer.
> While the container is stopped (a deploy, a restart, a crash), a local process that listens on that port and imitates
> it gets the token at the next run, and the token works on the LAN listener. On fleet-mini, where
> only you and Fleet run things, that is acceptable; on a shared host, leave the timer off. The units are opt-in: nothing
> installs them but you.

1. Owner, before the deploy that brings the listener (Fleet refuses to deploy while a declared key is unset): make a
   token and keep it for step 3, then `fleet-key set MCP_LAN_ACCESS_TOKEN` with it and
   `fleet-key allow MCP_LAN_ACCESS_TOKEN unifi-mcp`. `openssl rand -hex 32` makes one; it must be at least 32 characters.
2. Deploy (the owner merges the release). Check `curl -s -D - -o /dev/null http://127.0.0.1:20742/healthz` on
   fleet-mini answers 200 with `Unifi-Mcp-Listener: lan`.
3. Owner, on fleet-mini, from a checkout of the release:

   ```sh
   sudo install -D -m 755 tools/smoke-check.sh /usr/local/lib/unifi-mcp/smoke-check.sh
   sudo install -D -m 755 tools/smoke-alert.sh /usr/local/lib/unifi-mcp/smoke-alert.sh
   sudo install -m 644 deploy/systemd/unifi-mcp-smoke-* /etc/systemd/system/
   sudo install -d -m 700 /etc/unifi-mcp
   sudo bash -c 'umask 077; read -rs t; printf "%s\n" "$t" > /etc/unifi-mcp/smoke-token'   # paste the token from step 1
   echo 'SMOKE_ALERT_TO=you@example.com' | sudo tee /etc/unifi-mcp/smoke-alert.env >/dev/null
   sudo systemctl daemon-reload && sudo systemctl enable --now unifi-mcp-smoke-check.timer
   ```

4. The alert needs a working `mail` command on fleet-mini, for example `bsd-mailx` with `msmtp-mta` relaying through
   your mail provider. Test it with `echo test | mail -s test you@example.com`, then run the check once by hand:
   `sudo systemctl start unifi-mcp-smoke-check.service && journalctl -u unifi-mcp-smoke-check.service -n 10`.
   To test the alert itself, `sudo systemctl start unifi-mcp-smoke-alert.service`.

After a release that changes either script, install it again (step 3's first two lines).

#### Allow-list behaviour

- `config/allowed-google-emails` (one address per line) is re-read on every use. Removing an address ends access: the next
  refresh fails, and its sign-in cookie stops opening `/connections` and `/oauth/authorize` at once. An access token its
  client already holds works until it expires, within about an hour.
- Exception: if the file is empty or missing at startup, the connector reports "not configured" and stays that way until the
  app is restarted, even after you add an address.
- `MCP_ALLOWED_GOOGLE_EMAILS` (a comma or newline separated list) overrides the file. `MCP_ALLOWED_GOOGLE_EMAILS_FILE`
  moves the file.
- If `UNIFI_MCP_DATA_KEY` is missing or cannot open the existing keyring in `./data/keys`, or the Google keys or base URL are
  missing, the public socket refuses everything (503) and the log names what is wrong; the tailnet side keeps working.
  Nothing is regenerated over old keys.

</details>

## Develop

`dotnet test unifi-mcp.slnx`. Tests run against a fake UniFi handler; nothing here talks to a real console.
For a local run: `MCP_LISTEN=http://127.0.0.1:5199 MCP_ALLOW_LOOPBACK_TCP=true MCP_ALLOWED_LOGINS=you@example.com dotnet run --project src/UnifiMcp`.
To exercise a view without a host, serve the repository root with a static file server and open
`tests/view-host/index.html?view=system-log` for the log. Other `view` values are `clients`, `client-path`, `radios`
and `device-diagnostics` (the default). The page plays the host's side with sample answers and splices the shared bridge
(`src/UnifiMcp/Views/mcp-app-bridge.js`) into the view exactly as the server does. The host declares no capability
until you tick it, as a strict host would, and answers `-32601` to what it does not offer. `?selftest=1` runs the scripted
checks in both themes and prints a pass/fail table; keep its tab in the foreground, since one check waits out a real
10 s lock. The page can also send a host's colours and a safe area, withdraw them, and load the view at 320 px as a
host on a phone would, saying the user touches the screen. It plays a host's display modes as well: full screen (as
large as the window, or a 400 px side panel), a host that refuses the mode or never answers, a cap of 600 px on the
inline height, and a view that starts full screen as an entry point does. With downloadFile ticked it takes the CSV
exports (the file is in its log), and can answer that a download didn't finish, never answer one, or answer `-32601`
though it declared downloads. For the log, use `?view=system-log&selftest=1&input=real` to run the checks
that need a real click or key press, from a person or a browser driver.

Pushing a `v*` tag runs `.github/workflows/image.yml`: tests, then a multi-arch (amd64, arm64) image pushed to
`ghcr.io/<owner>/unifi-mcp` as the version, `<major>.<minor>` and `latest`. Bump `<Version>` in `src/UnifiMcp/UnifiMcp.csproj`
to match. A prerelease tag (`v1.2.3-rc.1`) pushes only its own version and leaves `latest` alone.

Issues and pull requests are welcome; [CONTRIBUTING.md](CONTRIBUTING.md) covers the conventions, and
[SECURITY.md](SECURITY.md) how to report a vulnerability privately. Changes are listed in [CHANGELOG.md](CHANGELOG.md).

## Credits

Developed with [Claude Code](https://claude.com/claude-code) and Claude Opus 5.5, by [Anthropic](https://www.anthropic.com).

Not affiliated with or endorsed by Ubiquiti Inc. UniFi is a trademark of Ubiquiti Inc.

## License

[MIT](LICENSE)
