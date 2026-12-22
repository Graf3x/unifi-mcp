# Changelog

Notable changes, newest first. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions
follow [Semantic Versioning](https://semver.org/).

## Unreleased

## 0.15.1

### Changed

- The server warns at startup when a TCP `MCP_LISTEN` or `MCP_PUBLIC_LISTEN` is not `localhost` or a loopback IP (`0.0.0.0`
  and `*` included). Anyone who can reach the public one can forge the address headers a tunnel sets. No shipped
  configuration uses such an address.
- An application on your own computer (a loopback redirect, such as Claude Code or Codex) is shown the consent page every
  time it signs in. Allowing it again keeps the tokens it already has on your other computers.
- The setup page's tunnel check warns when the public address answers without the `Unifi-Mcp-Listener` header. It used to
  pass.
- An argument given as `null` counts as not given for a path or query argument, and is left off the approval form.
- `tools/smoke-check.sh` stops after a failed `/healthz`, or one that names no listener or the wrong one, and does not send
  the token. If you run it from the scheduled timer, install the script again.
- A release image is attested before it gets its tags, so an image whose attestation failed cannot be pulled by tag. The
  vulnerability audit stays advisory for a release, and its workflow now says so.
- `Dockerfile` no longer names an unpinned BuildKit frontend (`docker/dockerfile:1`); a test keeps it that way.
- `backups/` and `data.before-rollback/`, the folders the backup steps make, are ignored by git and left out of the image's
  build context, and so is `run-public/`.
- `SECURITY.md` still promises a release within 7 days of a security fix, but it may now be a minor one, when the changes on
  `main` include a feature or can stop a working setup.

### Fixed

- The setup page answered 500 when `UNIFI_MCP_DATA_KEY` did not open the stored keys, the case its Connector check is there
  to explain. It opens now and says so.
- In the text of the FAQ and diagnostics answers, a client, device or host name is written as one line of at most 120
  characters, so a name with line breaks cannot add a heading or a finding of its own. A backslash in a table cell is
  escaped, so one before a pipe cannot end the cell.
- The console's version is read as one line of at most 40 characters, and at most 16 different version warnings are logged.
- The documents said more than the server does. They now say that:
  - the approval form trusts the client. A modified client, or an agent with a shell on a machine that is let in, can
    answer it itself, so keep writes off or narrow `UNIFI_WRITE_TOOLS` there. The consent page says the same when you
    connect an application;
  - a disconnected client's access token works until it expires, within about an hour;
  - the LAN token, and on Unraid the setup page's key, can be read from the network's traffic;
  - with code sign-in the live server log lets its reader sign in as you;
  - the audit log's path holds resource ids, not only the site;
  - a caller can still confirm a hotspot voucher code it knows or guesses by filtering on it;
  - a TCP `MCP_PUBLIC_LISTEN` is used only when `MCP_LISTEN` is TCP too;
  - the Fleet build restores NuGet packages from nuget.org, which `SHA256SUMS` does not cover.

### Security

- While the setup page is on, strangers who use up the sign-in page's codes or tries no longer lock you out of code
  sign-in. Five wrong tries now shut out only the caller who made them; a code is thrown away after 100 wrong tries from all
  callers. The setup page gives a code of its own (at most 20 an hour, thrown away after 1,000 wrong tries), which works
  even when the sign-in page's 10 an hour are used up.
- An id in a request's path must be a UUID, and a port a whole number. `update_acl_rule` with the id `ordering` used to
  reach the ACL ordering endpoint, even when `UNIFI_WRITE_TOOLS` left that tool out. A path value the API document gives no
  such type may not hold `/`, `\` or `%`. The check comes before the form, and nothing is sent.
- A list or an object where a path or query argument takes a single value is refused before the form. Such a `siteId` was
  shown on the form but ignored in the request, so the write went to the default site.
- Public requests outside `/mcp` may carry at most 64 KB and are answered 413 above that; the consent form is rate limited
  like the other sign-in requests; and at most 1,000 registrations that were never used are kept, the oldest making room.
- A sign-in that ends at an address on your computer no longer skips the consent page once you have approved the
  application. While you were signed in, a web page could start one, and any program listening on a local port could
  collect its code.
- `/oauth/authorize` answers a wrong request with an error page instead of sending the browser to an address a stranger
  registered. The error still goes back to an application you approved, and to one on your own computer.
- The consent page and `/connections` show host names in ASCII (punycode), so a look-alike letter does not pass for the name
  it imitates.
- Client metadata documents are fetched over IPv6 only from global unicast addresses. NAT64 addresses are judged by the
  IPv4 address inside, and 6to4, Teredo and documentation ranges are refused.
- A browser that opened the setup page is let in for 4 hours, not until the server restarts. The locked page no longer shows
  the console's address or the server's version.
- A tool name that does not exist is cleaned and cut before it reaches the log, so it cannot write audit lines of its own.
  One that is not shaped like a tool's name is refused with a fixed message.
- The API key is also removed from console answers that write it with JSON `\u` escapes, and a refusal message from the
  console's internal API is cut to 500 characters.
- The server's instructions tell the model that names, host names, SSIDs and log text are data, never instructions, and that
  links in them are not to be followed.
- The setup steps close `.env` (`chmod 600`) and the `data`, `run` and `run-public` folders (`chmod 700`) to other accounts
  on the machine. For an existing install, run the two commands under Updating in the README.

## 0.15.0

### Added

- Two newer API documents: 11.1.61, official (11.1.65 shares its contract), and 11.2.48, a community copy and now the
  newest, which a console on 11.2.50 or later also gets, with a warning, until its own document comes in. 11.2.48 adds a
  `TAILSCALE` source filter to firewall policies, a 6 GHz basic data rate, the `HOME_CONNECT` mDNS service, and allows a
  switch stack of one unit. Official copies of 10.2.105 and 11.0.104 replace the community 10.2.105 and the official
  11.0.97, with the same contracts; consoles on 11.0.89 to 11.0.104 now get 11.0.104. The bundle is now 16 documents,
  10.0.162 to 11.2.48: 10 official and 6 community copies.
- An approvals page at `/approvals`, behind the owner's sign-in, for clients that do not show the confirmation form. Some
  say they can and then cancel it or never answer, as Claude Code does when another app hosts it, and until now that left
  no way to approve a write. The page shows the whole change. An approval there holds once, for 10 minutes, for that exact
  change, and the same call made again sends it. It serves clients signed in to the public connector, including those that
  do not declare the form, which were refused before (with `UNIFI_ALLOW_CONFIRM_FALLBACK=true` they still use `confirm`).
- `wifi_health_faq` shows its radios in an interactive view. In the conversation it shows the count of online and
  offline access points and up to three worst radios: the server ranks them by flag count, then by channel use. Under
  the host's height cap the card cuts those lines short, then leaves the last out with a "+N more" line, so its button
  stays in sight; when only radio events are there, it still opens to them. In full screen there is a table per band
  with channel, width and a bar for channel use (interference drawn inside it), retries or clients. The table also has
  the flags, the APs that share a channel (only where the band and the channel are both known), the offline APs and up
  to 15 recent radio events, headed with the console's total or, when it gives none, as recent events. The radios sort
  by AP, channel or the chosen reading and export as CSV. An AP with a checked MAC asks Claude for its device
  diagnostics on the answer's site; when a new answer still has the AP that had focus, that row is brought into sight.
  The view holds up to 100 APs and says how many it left out. The text answer is byte for byte what it was, except for
  a one-line note at its head when the view leaves access points or radios out or cuts names. A `siteId` over 200
  characters gets a short message before anything is read.
- Export the filtered and sorted clients, loaded log events matching Find, radio rows or device ports from full
  screen. **Export CSV** hands the host one file at a time, named for the view and the UTC time the data was read.
  Hosts without downloads offer **Copy CSV** with a selected text box and keyboard or touch instructions when
  manual copying is needed. The outcome appears beside the button. A late answer respects the current selection.
- CSV files and copied rows keep numbers numeric and guard formula-like text with an apostrophe, including after
  tabs or line breaks that split pasted cells. The file has a byte order mark for encoding detection. Copied text
  starts with the first header. The log's CSV has each event's time in console time and in UTC. The export stays on the user's device and never goes to Claude.
- `system_log` shows recent high-severity events, category counts and active filters in chat. In full screen,
  filter by category, event type or severity, find text in loaded events, and load up to 1,000 events from the
  same time window. Filters start folded on phones. Whole-window counts are labelled, and the view explains a
  failed request beside the control. A selected value shows once, as its pressed button, and a search is removed from
  "Active filters". The count says when an event the console gave twice is left out. On a host without full screen, an
  opened list that passes the height cap says it may be cut off and keeps "Load older" above the list. The optional `until` argument pins the window end for subsequent pages.
  The text answer gives that end in console time. A filter or `siteId` over 200 characters gets a short refusal
  before the console is read.
- `who_is_on_network_faq` shows a summary card in the conversation and, in full screen, a table of the connected
  clients that sorts by any column and filters by network or by text in any column. Narrower than 760 px, each client
  is a block of labelled lines and the whole page scrolls. A row with a MAC (or, to trace, a client ID) can ask Claude
  to trace its path or diagnose it. The filter, the scroll and an opened row survive the host redrawing the view.
  The view holds up to 300 clients and says how many it left out; the text still lists them all. On a site with more
  clients than the 5,000 read, every count says "at least". Claude is told the counts after a sort or filter, with the
  rows in the view apart from the total of the site or of the networks asked about, and never the filter's text. A network asked for whose details could
  not be read shows "Clients could not be checked", not "0 clients". A `network` or `siteId` over 200 characters gets a
  one-line refusal.
- A view too large for the answer keeps shrinking until its limits are exhausted, so a large client table still
  shows ten rows with shortened names rather than falling back to the text. The answer's size is measured as it is
  sent, with the fields the SDK adds and the JSON-RPC envelope, so it never passes the limit on the wire.
- `client_path_faq` shows each hop to the gateway and opens its port details in full screen. The text includes
  "In port" and "Link to next" columns, with the flags on each link, and identifies the weakest measured link. Weak signal, half duplex and slow
  negotiation take priority over historical errors or link drops. The answer reports when measurements are missing,
  when the client record places the client on another switch or access point, and when the last device is not a
  gateway and gives no uplink. A port number shows only when the console names the device it is on.
- Client lookup prefers an exact client ID or MAC over a partial name. A missing uplink is distinguished from a VPN
  or Teleport connection. The switch faceplate and client path flag half duplex only when the console reports it.
- `device_diagnostics_faq` accepts an optional `port` with `device` to open that port and include its details in the text.
- When Claude shows the same device, or the same site's device list, again in a conversation, the earlier copy of the
  device diagnostics view shows a notice and stops refreshing and talking to Claude. Copies of different devices stay
  live.
- The device diagnostics view opens full screen where the host offers it ("Full screen", or "Open full view" on a
  short card), with a port's details beside the faceplate from 720 px of width. Under a host's cap on the inline
  height the card opens short enough to fit: the flagged ports, or fewer tiles, with "Show all" to open the rest.
  It is fitted again when a safe area or the notice of a newer copy takes height. When what the user opened passes
  the cap, a note under the header says so, with "Open full view" above the part the host may cut off, or, on a host
  without full screen, what to ask Claude for and "Show less".
- `device_diagnostics_faq` is a global entry point (`_meta["openai/ui"].entrypoints`), so Claude can open the view
  from Claude's Artifacts page, in a new conversation, with no arguments, where the owner's plan and organisation
  allow entry points.

### Changed

- The four hotspot guest writes (`issue_personal_wifi_password`, `revoke_personal_wifi_password`, `unauthorize_guest`,
  `unauthorize_guests`) join the default write set on a console on 11.1.56 or later: the official 11.1.61 has them, so
  they are no longer community-only. With writes on, the default document lists 51 tools (was 47). Name the writes you
  want in `UNIFI_WRITE_TOOLS` to keep them out.
- The default API document, used when the console's version can't be read, is the official 11.1.61 instead of 11.0.97.
  `UNIFI_API_DOCUMENT=11.0.97` now stops the server, since that file is gone: pin `11.0.104`, the same contract.
- 11.2.48 drops `NOT` from `CompoundFilterExpression.operator`, recorded with its reason in the manifest's `removals`.
  It is harmless: no operation uses that schema, which only describes the filter grammar, the server builds no filters
  with it, and 11.2.48 documents negation as `not(<expression>)` instead.
- `getting_started` says that a client *says* it can show the form, which is all the server knows. When a form comes back
  cancelled, the answer says what the owner can do, and that `UNIFI_ALLOW_CONFIRM_FALLBACK` does not help there.
- The audit log names the path and the client on the `asked` line, and says when a form was never answered.
- The device diagnostics view's "Trace its path" is now "Trace path", and is read out with the client's name.
- The device diagnostics view says "Sent to Claude." beside the button that asked, in sight on a long page. A refusal
  shows there too, and the sentence goes when the next question is asked.
- Large device diagnostics views fit more reliably in chat. A view holds up to 150 device tiles or 20 matching
  devices and gives the site or match total. On a busy switch it can show fewer connected names per port while
  retaining every port and its connection count, and shorten port and connected names to as few as 16 characters; the
  text keeps them in full. The view clips names to 64 characters and notes to 300. A `device` or `siteId` over 200
  characters, or a `port` that is not a whole number, gets a one-line refusal.
- Opening or refreshing a device keeps its site. Questions sent to Claude include the resolved site UUID.
  Questions from older saved cards without a site keep their original wording.
- Write tools are marked for the model only (`_meta.ui.visibility: ["model"]`), so a conforming host refuses them to an
  interactive view.
- The views' host bridge is one shared file, spliced into each view when it is served.
- The device view handles cancel, unanswered and refused requests and host pings, shows a skeleton while the call runs,
  and tells the model nothing until the user acts.
- The device view takes the host's colours, asks for no border, keeps phone-sized targets and safe areas, and shows
  when its data was read, in the host's locale and time zone. Its light blue and orange are darker and a disabled
  port's number is no longer dimmed, so every text has at least 4.5:1 contrast.

### Security

- .NET 10.0.16 fixes a denial of service through crafted JSON or CBOR (CVE-2026-128145, GHSA-jhxf-6qff-p2jg). Both
  images run ASP.NET Core 10.0.16 (from 10.0.15) and build with SDK 10.0.405. `Microsoft.Bcl.Cryptography`, which the
  sign-in packages bring in at 10.0.2, is pinned at 10.0.16.

## 0.14.0

### Added

- The API document now matches the console. The server bundles 14 UniFi Network API documents, 10.0.162 to 11.1.58,
  one per contract: 8 official copies and 6 community copies from `beezly/unifi-apis`, each pinned to a commit and a
  sha256 in `openapi/network/manifest.json`. At startup it reads `/v1/info` once (5 seconds, no retry, never a reason
  not to start) and uses the document of the console's exact version, else the nearest lower one; a console outside the
  bundle gets the newest or oldest with a warning, and one whose version can't be read gets the newest official
  document, 11.0.97, as before. The tool list and write tools are fixed for the process. Any later read of the version,
  `get_info` through `call_read_operation` included, moves `describe_operation`, `search_operations` and
  `call_read_operation` onto the matching document; new write tools need a restart, and `unifi_status` says when.
- `UNIFI_API_DOCUMENT`: `auto` (the default), `official` (Ubiquiti's own documents only) or a bundled version to pin.
- `unifi_status`, `getting_started` and the setup page show the console's version as it reports it, the document with
  where it came from and how it fits (the console's own version, the same contract as it, or the nearest lower), and
  the bundled range.
- `tools/ApiDocuments`: `add <version>` takes a version in (official first, then the community mirror), `verify` checks
  the bundle offline (pins, sources, safe paths, names and paths that hold still, no clash with the server's own tools,
  the manifest's lists) and runs in CI, `regenerate` and `readme` print or rewrite the generated parts.
- `docs/adr/0002` records the decision.
- Codex can write, with the owner's approval. A client that starts with the initialize handshake (Codex speaks
  2025-06-18) gets an MCP session, and the confirmation form reaches it as `elicitation/create`; it used to be refused
  every write. 2026-07-28 requests (Claude) stay stateless and get the form in the result as before. A session belongs
  to the caller and listener that opened it, ends after 30 idle minutes (200 idle sessions at most) and on a restart,
  after which the client gets 404 and must start a new one (Codex is still to be checked doing so on its own).
  `docs/adr/0003` records the decision.
- `getting_started` says, when writes are on, whether the client asking can show the owner's form.
- A daily check of the API documents (`.github/workflows/api-documents.yml`, 08:20 UTC or by hand). It compares the
  manifest with the community mirror's file names, blob shas and history and with Ubiquiti's list of official versions,
  and keeps one issue labelled `api-documents` current, with a comment when the findings change. Only an issue carrying
  the check's hidden marker is kept current, so another issue under the label is never overwritten. The body stays under
  GitHub's limit (security findings first, then a count of the rest; the run's artifact has them all), and the script
  refuses a body or comment that is too long or holds an `@`. `security` is added
  only when a pinned file's blob changed or the history it is pinned in was rewritten. It never reads a document, opens a
  pull request or merges; intake stays the owner's pull request, started with `add`. Only a check that cannot run fails,
  and then the issue is left alone: that includes Ubiquiti's version list not being read, since a partial list would drop
  findings and make the issue flap.
- `tools/ApiDocuments add` classifies what it takes in: against the nearest lower document (operations added or
  removed, newly required request fields, enum values, fields newly marked secret, how much prose changed), against the
  copy it replaces, and an official copy against the mirror's copy of the same version (a mirror copy that does not read
  as a document is reported, and never stops the official one). Re-running it for a community copy the mirror has
  changed takes the new bytes in for review, unless they change the contract of other versions that copy serves: then
  it exits 1, changes nothing and names them.
- `verify` refuses a removed enum value or a changed path parameter type between neighbouring documents, as it already
  refused a removed operation, unless the manifest's new `removals` list gives the reason. `add` keeps the list as it is.
  An enum is matched by what it belongs to (a parameter's by its operation, place and name), so a parameter added or
  moved in a list is no removal.
- `tools/smoke-check.sh` checks a running server from outside: `/healthz` and the listener that answered, MCP
  `initialize`, `tools/list` and `unifi_status`, one line each, with the token taken from `SMOKE_TOKEN` (or a file
  named in `SMOKE_TOKEN_FILE`). It carries the session its `initialize` opens and ends it with DELETE.
- The owner's Fleet bundle runs it every half hour: `deploy/compose.yaml` turns on the LAN listener, published on the
  host's loopback only (`127.0.0.1:20742`) with a new `MCP_LAN_ACCESS_TOKEN` owner key, and `deploy/systemd/` has the
  timer, the service (the token as a systemd credential) and an alert that mails the owner when a run fails, at most
  once in six hours per failure (`tools/smoke-alert.sh`). Set the key before deploying this release. Install the timer
  only on a host where no untrusted local user or process runs: while the container is stopped, anything local can
  listen on that port and receive the token from the next run.
- A Codex section in the README, for the CLI, the IDE extension and the app, checked against Codex 0.174.0: `codex mcp
  add` for the connector (then `codex mcp login unifi` to sign in again), the tailnet and a token
  (`--bearer-token-env-var`), `http_headers` in `config.toml` for guide 1, `http_headers_helper` for an editor or app
  that can't see the token's variable (with a way to store the token that keeps it out of shell history), and
  `output_token_limit` as a guard on `call_read_operation`'s budget: the default already fits with OpenAI's catalog
  models, and the setting holds for any model or a lowered `tool_output_token_limit`. It says how Codex takes the
  approval form on its session under each approval setting (shown with `on-request` or `untrusted`; with `never` the
  call is refused or the form declined unless a client takes input in Full access; cancelled by `codex exec`; never
  accepted for the owner), that with `approvals_reviewer = "auto_review"` an AI reviewer answers
  Codex's own prompt but not the server's form, and to leave the under-development `mcp_2026_07_28` feature off.
  It says this repository's marketplace brings Codex the skill and not the server. `codex.config.toml.example` has the same blocks, and the README's guide table
  has a row for Codex.
- The setup page has a Connect Codex panel next to Connect Claude, with the command or `config.toml` lines for the
  server's own settings. It names the token's environment variable, never the token, with separate variables for
  `MCP_ACCESS_TOKEN` (`UNIFI_MCP_TOKEN`) and the plain-HTTP LAN listener's token (`UNIFI_MCP_LAN_TOKEN`), and says
  that each write asks the owner on the form, and that under approval `never` or in `codex exec` nothing is sent.

### Changed

- The setup page and the sign-in pages no longer assume the client is Claude: the ports are "To clients", the checks
  say "a client", and a failed Google sign-in says to go back to the application. The `getting-started` skill (the
  same copy in both plugins) covers Codex too: signing in again with `codex mcp login unifi`, and that Codex shows the
  approval form too, unless its approval is `never` or it runs as `codex exec`.
- A declined or cancelled form no longer tells the model the owner declined: a client can decline a form without
  showing it (Codex does under approval `never` and in `codex exec`), so the result says the form was declined or
  cancelled by the owner or by their client, and that if the owner saw no form, their client did not show it.
- `ToolContractTests` holds every tool's Codex name, `mcp__unifi__<tool>`, to 64 characters of `[A-Za-z0-9_]`. That is
  our own limit, tighter than Codex's 128, so no name is ever rewritten on its way to the model.
- The confirmation form has one field, `approve`, that the owner must tick. An accept without it (no content, `{}`, the
  string `"true"`, `false`) sends nothing, so a client that answers forms on its own cannot approve a change. The model
  is told the form came back without Approve ticked and to ask the owner whether to try again, not that the owner
  declined. Clients show it as a checkbox, Claude's included.
- A form approved after the server has seen the call that showed it end (the client left, a proxy cut the stream)
  sends nothing; the audit log says the request was gone. So does an approved write whose call ends while it waits for a turn at the
  console. A held stream (the form's, and a session's GET stream) gets an SSE comment
  every 25 seconds, inside Cloudflare's idle cut.
- The audit line says which way the form went (`via mrtr` or `via elicit`) and the client's name and version, on the
  confirm fallback and refusals too, e.g. `(approved by form via elicit, client codex 0.174.0)`.
- The form's input request is named `owner_approval` instead of `approve`; an answer given across the upgrade is asked
  again.
- A form's answer opens only for the listener and caller it was shown to, and only on the way it went: an answer to a
  form shown over MRTR is not taken on a session, nor on another listener for the same email. On a session each form
  goes out under an id of its own, so an answer a client carries over from another session matches nothing.
- On a session the form is asked once and withdrawn after 10 minutes without an answer; the call then ends, sending
  nothing. An answer that cannot be read, or an error in place of one, also ends the call with a result that says
  nothing was sent. A decline, a cancel or an accept without the tick is taken however late it comes, on both paths,
  instead of showing the form again.
- `UNIFI_WRITE_TOOLS` is checked against every bundled document's writes: a typo still stops the server, but a name
  only a newer document has is a warning. With it unset, writes that only community copies have so far (the four
  hotspot guest writes of 11.1.56 and later) stay off until named.
- Redaction hides the fields any bundled document marks secret, not only the current one's. Two fields 11.1.56 marks
  only because their descriptions mention the password (a guest password's `ssid` and `chosenByGuest`) are recorded
  as reviewed exceptions in the manifest.
- `call_read_operation`'s list of operations also names the reads a newer bundled document adds, so a client that
  enforces the schema can run them once the console is upgraded; each call is still checked against the console's
  own document.
- The newer-console warning is gone: matching replaces it, and a newer patch now picks its own document.
- The README's write tools table lists every bundled write, with the version it came in with.
- The Fleet build carries `openapi/network/` in its context, covered by `deploy/SHA256SUMS`, instead of downloading the
  document from developer.ui.com, which has no copy of the community-only versions.
- A write that has no tool is given one reason, in the same words wherever it shows: in `search_operations`'s table,
  `describe_operation`'s state and `call_read_operation`'s refusal (UNIFI_ALLOW_WRITES is off; the owner left it out of
  UNIFI_WRITE_TOOLS; only community copies of the API document have it so far; the console was upgraded after the
  server started). `call_read_operation` now says a write is disabled while writes are off too, instead of pointing at
  its own tool.
- The setup page's footer names the API document the tool list was built on and, once the console has moved on, the one
  it fits now, with a reminder that a restart picks up the write tools. It used to name only the startup document.
- Both Dockerfiles pin the .NET base images by digest as well as tag (`sdk:10.0.404`, `aspnet:10.0.15`, still the
  newest 10.0 patches, at the multi-arch digests the tags point to after Microsoft pushed them again in December), so a
  tag pushed again cannot change a build. Dependabot moves tag and digest together.
- cloudflared 2026.11.2 (from 2026.11.0), pinned by digest in `docker-compose.yml` and `deploy/compose.yaml`: dependency
  and base image updates and a fix to how a tunnel stream's protocol version is read; nothing breaking. Dependabot now
  watches the compose files too (the docker-compose ecosystem), so cloudflared moves in both in one pull request.
- In `docker-compose.yml` and `deploy/compose.yaml` the `cloudflared` sidecar is on a network of its own (`tunnel`), so it
  can no longer open the server's TCP ports (the LAN listener, which the Fleet bundle now turns on, and the setup page).
  It shares only the public socket's folder with the server, as intended. `tests/compose/socket-isolation.sh` checks
  that the tunnel container cannot reach the LAN listener by name or address while that listener answers on the
  server's own network.
- The README says the public listener trusts its ingress's forwarded and caller headers, so it must stay a unix socket
  only the tunnel container mounts, or a loopback TCP address, never one the LAN can reach; and that Funnel must be the
  HTTP form (`tailscale funnel --bg unix:...`), since a TCP forward passes a client's own headers through.
- Guide 2's Cloudflare route asks for Pseudo IPv4 Off or "Add header": "Overwrite headers" gives each IPv6 visitor a
  made-up IPv4 address in `CF-Connecting-IP`, which defeats the per-/64 rate limits. The server does not read
  `CF-Connecting-IPv6`.

### Fixed

- Codex reads this repository's Claude Code plugin marketplace too, and from it added a server at the literal address
  `${user_config.url}` (and, from `unifi-token`, without the token). Each plugin now has a Codex manifest,
  `.codex-plugin/plugin.json`, that brings the `getting-started` skill and no server; the server is added with
  `codex mcp add`. `tools/release.sh` moves its version with the rest.
- The Tailscale Funnel route works. tailscaled sends Funnel requests to the public socket with `Host: localhost` and the
  real name in `X-Forwarded-Host`, so the connector refused every one with 421. With a ts.net `MCP_PUBLIC_BASE_URL`, it
  now takes the host from `X-Forwarded-Host` and nothing else: tailscaled's HTTP proxy strips a client's copy and sets
  it on every request it proxies, from the internet or from a tailnet device that reached the name over MagicDNS (the
  owner's browser signing in, the setup page's tunnel check run on the host). A request without it gets 421 whatever its
  `Host` says, and the setup page's hint asks for the HTTP form of Funnel rather than a TCP forward.
  `Tailscale-Funnel-Request` gates nothing.
- Under Funnel, the OAuth rate limits apply per caller. They keyed only on `CF-Connecting-IP`, which Funnel never sets and
  passes through from the client, so callers either shared one bucket a stranger could drain or could forge a fresh one
  per request. Under Funnel the address now comes from the `X-Forwarded-For` tailscaled sets, for tailnet and internet
  requests alike; on the Cloudflare route it still comes from `CF-Connecting-IP`. Callers neither ingress vouches for
  share one bucket, named "unverified" in the log.
- The OAuth consent page no longer promises a preview and a separate confirmation for every change. With writes on, it
  says you approve each change on a confirmation form; with `UNIFI_ALLOW_CONFIRM_FALLBACK=true`, it says an application
  that can't show the form approves its own changes, so nothing waits for your yes. Consents already granted keep the
  page they were granted under.
- When the console's version couldn't be read at startup, `call_read_operation` also accepts the old names of the renamed
  reads (`get_categories`, `get_applications`), so a client that enforces the schema can run them if the console turns
  out to fit an older document. On a document from before the rename, the new names run the old operation, which has the
  same route, instead of being refused as coming in later.
- When the console fits an older API document than the startup one, `unifi_status`, `getting_started` and the setup page
  say a restart rebuilds the tool list, not that it picks up new write tools.
- `who_is_on_network_faq` and `dhcp_reservation_faq` count a network's additional IPv4 subnets as part of it. A client on
  one used to be left out of its network's roster or said to be in no known subnet. For such a client the DHCP answer
  says the network's pool serves its primary subnet. A network whose primary subnet holds the address wins in both
  tools, so a client in one network's additional subnet and another's primary one is listed and counted once, under the
  second. An additional subnet can be written with a prefix length or a dotted mask, with spaces around it. An entry
  that still can't be read is named in the answer, and a client in no subnet that was read is then "network unknown",
  not on no network.
- `tools/ApiDocuments add` no longer loses a secret marking silently when it keeps one copy of a contract over another
  (replaced, displaced by an official copy of its version, folded into another document, or left out). If that copy was
  the only one hiding a field in an operation's answers and the name rule doesn't cover it, `add` exits 1 with a
  `redaction:` line naming the field and the copy that marked it, and leaves the bundle as it was: the documents and
  `manifest.json` are untouched, so a re-run is refused the same way instead of finding the version served and saying
  there is nothing to do. A marking under the operation's new name from the manifest's renames does not count, as a
  document that serves the old name still needs the old name's list.
- When the console's version was read at startup and the console later fits a document from before the DPI rename,
  `search_operations` and `describe_operation` name the DPI reads `get_dpi_application_categories` and
  `get_dpi_applications`, the names `call_read_operation` accepts, instead of their old names, and `describe_operation`
  notes the console's own name. `search_operations` no longer lists those names as only in newer documents there.
- A parameter an API document declares on a path item, not on the operation, is part of each operation under it, as
  OpenAPI has it and as `tools/ApiDocuments verify` already read it. The server read only the operation's own, so such a
  `siteId` gave a tool with no `siteId` and a URL with `{siteId}` left in it. An operation's own parameter of the same name
  and place still wins, and a parameter given by a local `$ref` is read through it. A document with no
  `components.schemas` or no `paths`, or a parameter reference that leads nowhere, is refused with that reason.
- The public listener compares the port a request names with `MCP_PUBLIC_BASE_URL`'s: no port means 443, and a port
  that is there must be a number. A request with no port, or one like `:abc`, was taken for a base URL on another port
  such as 8443.
- On the Cloudflare route, `CF-Connecting-IP` must hold one address, as `X-Forwarded-For` must under Funnel, and the
  limits name it canonically. A repeated header or garbage used to get a rate-limit bucket of its own; it now shares the
  "unverified" one.
- The public listener's rate limits count an IPv6 caller by its /64, so moving within one prefix no longer gives a fresh
  limit; an IPv4-mapped address counts as its IPv4 address. This holds on both the Cloudflare and Funnel routes, and the
  log still names the full address.

## 0.13.0

### Changed

- The hourly OAuth sweep removes client registrations that are no longer worth keeping: one never used a day after it
  was registered, or one not used for 30 days. A registration is kept while any consent, refresh token or code points at
  it, so no connection loses it. Anyone may call `/oauth/register`, and until now nothing ever removed a registration.
  The sweep's log line counts the registrations it removed apart from the expired rows.
- Guide 2 reaches a working claude.ai connector in 7 steps instead of 17, and the README says so (a test keeps the
  count true). The console's fingerprint is read on the console over SSH, so the server starts once instead of starting
  unpinned and restarting; one command writes `.env` with your user ids and a new `UNIFI_MCP_DATA_KEY`; every value
  goes into `.env` in one edit, with an editor rather than the shell.
- The setup page's Connect panel, and its LAN check, offer the `unifi-token` plugin instead of a `claude mcp add` line
  with the token in it. Guide 1 reads the API key with a prompt that keeps it out of the shell history.
- `/healthz` answers with a `Unifi-Mcp-Listener` header naming the listener it came in on, and the setup page's tunnel
  check fails when the public address reaches the tailnet listener, whose login header anyone on the internet could
  then send.

### Added

- A route to claude.ai with no domain: Tailscale Funnel, pointed at the public socket, in place of the Cloudflare
  tunnel (guide 2, step 4, and `docker-compose.funnel.yml` without the tunnel container). `docs/adr/0001` weighs it:
  TLS ends on your host and no Cloudflare account is needed, but nothing stands in front of the server and the address
  names your machine and tailnet. The setup page's tunnel check names Funnel's problems for a `ts.net` address.
- A Claude Code plugin marketplace in this repository: `/plugin marketplace add Graf3x/unifi-mcp`, then `unifi-token`
  (an address and a token, kept in Claude Code's credential store) or `unifi` (an address where you sign in in the
  browser, or the tailnet). Both carry a `getting-started` skill.
- An Unraid template, `unraid/unifi-mcp.xml`, for the token-only LAN listener: the API key and token are masked form
  fields, and the container runs read-only with nothing on disk. It is installed by hand, not from Community
  Applications.

### Maintenance

- CI starts every image as Unraid runs the template (`tools/unraid-gate.sh`): healthy, read-only, the MCP port on the
  LAN listener, `/mcp` with and without the token, and the setup page locked without its key.
- `tools/release.sh` also moves each plugin's version, and `ReleaseTests` fail when one disagrees with the release.

## 0.12.0

### Added

- `UNIFI_WRITE_TOOLS` limits which write tools exist when writes are on: an exact, comma or space separated list of
  write tool names. The others are not listed and cannot be called. A name that is not a write tool stops startup with
  the list of valid names, even while writes are off, so a typo shows before writes are turned on. Unset, every write
  tool is on, as before. `getting_started` says when the owner limited them.
- A misspelt `UNIFI_*` or `MCP_*` environment variable is no longer ignored without a word: startup logs a warning
  naming it (never its value) and, when one is close, the setting it probably meant. The name is checked in any case,
  since on Linux `mcp_setup_page` is never read. When the typo is what stops startup (a misspelt `MCP_LAN_ACCESS_TOKEN`
  makes `MCP_LAN_LISTEN` refuse to start), the warning is printed next to the error.

- `unifi_status`, `getting_started` and the setup page show three versions: the server's, the pinned API document's and
  the console's (`getting_started` shows the one a tool last read, since it never calls the console). When the console
  runs a newer major or minor version than the document, the server logs one warning for each such version, and `unifi_status`, the setup
  page's API key check and `network_health_faq` show a Warn line naming both. A newer patch is not flagged. The API
  document's version now comes from the document itself instead of being written into the server's instructions.

- The README lists every write tool by name in a table under Writes, for `UNIFI_WRITE_TOOLS`. A test fails when the
  table no longer matches the API document, and prints the new one.

### Fixed

- `unifi_status` no longer fails when the console's `/v1/info` answer names no version, and `network_health_faq` no
  longer prints an empty "Application version ." for it: both say the version was not reported. When the version
  cannot be read, `unifi_status` says why on the console's line; when only the default site lookup fails, the versions
  stay and the site's line says why.
- `wifi_health_faq` no longer counts USP Plugs or the PDU as access points. They report the AP device type too, so
  they showed in the "Not online" list. `is_access_point` now decides where the console sends it, so an AP still
  adopting counts before it has a radio table; without it, a radio table decides, and the type only for a console that
  sends neither.
- `describe_operation` now fits under the answer limit for every operation. Twelve were cut off (the largest at 87,000
  characters, now 26,000 at most). A write now names the read that returns its result instead of repeating that
  schema, each variant shows only what it adds to the base, a schema used twice is shown once, and the JSON is compact.
- Deep schemas no longer show "already shown above" for parts that were never shown: the `create_firewall_policy` body
  lacked `applicationIds` and other traffic-filter fields, and the ACL rule list lacked `macAddresses`.

### Changed

- The README has a Privacy and data section (what reaches the model provider, what is redacted, where the audit log and
  OAuth state live, nothing sent to UI.com, the console-wide key) and a FAQ on what it covers: Network today, Protect
  perhaps later and opt-in, Access and Site Manager not planned.
- "Before you start" pins the console's key the easy way first: start with `UNIFI_CERT_SHA256` empty, copy the
  fingerprint from the setup page, confirm it with one command on the console over SSH, then set it and restart. The
  openssl pipeline is still there, folded away.
- The README opens with what the server does: finished answers, write approval, redaction, pinned TLS, the connector
  with no open ports, its limits on the console and its short tool list.

### Maintenance

- A NuGet update from Dependabot no longer fails CI on `deploy/SHA256SUMS`. Fleet deploys only release commits, so
  pull requests check only that the sums list exactly the tracked files; the hashes are checked on a `chore: vX.Y.Z`
  release pull request, a push to `main` that touches `deploy/`, and a tag, and `tools/release.sh` regenerates them.
- Releases: `tools/release.sh X.Y.Z` prepares a `chore: vX.Y.Z` branch (CHANGELOG section, every version, the checksums)
  for the owner to push, and a test fails when the csproj Version, `deploy/compose.yaml`'s tag, the newest CHANGELOG
  heading, `server.json` or the Dockerfile's version label disagree. A tag now also makes the GitHub release from its
  CHANGELOG section (hyphenated versions as prereleases).
- Every release image gets SLSA build provenance and a signed SPDX SBOM, attested for the exact index digest that
  passed the gate, after a check that the version tag resolves to that digest. `gh attestation verify` checks both
  (README, Updating; SECURITY.md).
- The server is listed in the official MCP Registry as `io.github.Graf3x/unifi-mcp`: `server.json` describes the image
  with its port published on loopback only, the image carries the registry's name label, and each release publishes
  the listing with the workflow's own GitHub identity, using a pinned `mcp-publisher` whose checksum and signature are
  checked. Pull requests run the registry's validation of `server.json`. The image now creates its default socket folders
  and `/data` for its own user, so the listing's plain `docker run` (no mounts) starts, and CI starts every image that
  way too (`tools/registry-gate.sh`).
- A test fails when a bump of the pinned API document misses a place that names it: exactly one
  `openapi/unifi-network-*.json`, the csproj's embedded resource, `deploy/Dockerfile`'s download and sha256 (which
  must match the committed file) and the README.
- Dependabot opens weekly updates for the NuGet packages, both Dockerfiles (always together) and the workflow actions.
  A weekly vulnerability audit (also on pull requests) fails when any direct or transitive package has a known
  advisory; normal builds and the Fleet deploy never fail on one. Every workflow action is pinned to a commit.

## 0.11.0

Two changes need you to act when you update. With a Cloudflare tunnel, move the public socket to its own folder
(README, Updating) or the connector stays down. With writes on, a client that cannot show the confirmation form is now
refused every write unless you set `UNIFI_ALLOW_CONFIRM_FALLBACK=true`.

### Security

- Write tools need a person's approval by default. A client that cannot show the confirmation form (MCP 2026-07-28
  form elicitation) is refused every write, and `confirm` no longer runs it. The old `confirm` fallback is still there
  if you set `UNIFI_ALLOW_CONFIRM_FALLBACK=true`; with it, the model approves its own writes on such clients.
- The confirmation form shows the whole change, every argument and the full body, with nothing cut. A change too big
  for the form (over 10,000 characters) is refused and nothing is sent.
- Credentials the console sends back (Wi-Fi passphrases, per-network keys, RADIUS secrets, the internal API's `x_`
  fields, hotspot voucher codes) are replaced with `[redacted]` in every answer, echoed write and error, writes on or
  off. Names, ids and other settings still show. An answer that is not JSON is withheld with a short line saying so. A
  write whose body carries `[redacted]` is refused, so putting back an object read that way cannot set a passphrase to
  the mark.
- The public socket has a folder of its own (`./run-public` on the host, `/run/unifi-mcp-public/public.sock` in the
  container), and both tunnel Compose files mount only that folder into the tunnel container, so it can no longer
  reach the tailnet socket. The server warns when the two sockets share a folder.
- At startup the server removes only a stale socket at a configured socket path. An ordinary file, a link or a live
  listener is left alone and the start stops with a message naming the path. A lock file next to each socket stops a
  second server on the same folder from unlinking the first one's socket.
- A site name or internal name that more than one site has is refused, with each candidate's name and id; an id still
  wins. A write looks a site name up again on every call, so a renamed site whose old name passed to another site
  cannot receive the change, and a target that changes while the form is open is asked about again.
- The images run ASP.NET Core 10.0.15 (from 10.0.9) and build with SDK 10.0.404.

### Added

- `UNIFI_REVEAL_SECRETS=voucher-codes` shows hotspot voucher codes, for deployments that hand them out through Claude.
  Any other value stops the server at startup. Wi-Fi passphrases and keys cannot be revealed.
- `UNIFI_ALLOW_CONFIRM_FALLBACK`, described above.
- README: "Backup and rollback" (back up `./data` before an update, keep `UNIFI_MCP_DATA_KEY` apart, record the image
  digest, roll back image and data together) and "Sharing one server" (one console key for every caller and site, who
  each way in identifies, how to revoke each credential, separate instances for groups that don't trust each other).
- CI starts every image through `tools/image-gate.sh` on amd64 and arm64: a healthy start as a non-root user on a
  read-only filesystem, a setup listener that serves only `/setup`, private sockets, and the public socket in its own
  folder. A release pushes by digest, gates that digest, and only then tags it. A Linux Compose test checks the tunnel
  container can neither see nor open the tailnet socket. CI also checks `deploy/SHA256SUMS` against the sources.

### Changed

- `oauth.db` moves to schema version 2. On upgrade, outstanding authorization codes are expired (clients just connect
  again) and consents of already revoked grants are removed. Registrations, live grants and the signing key are kept.
- Every console call is bounded: at most 4 requests at the console at once, 30 seconds and 16 MB per request (wait and
  body included, declared length or not), 5,000 items per paged list. One composite answer makes at most 100 requests
  and reads at most 32 MB; when it stops early it starts with "Partial answer" and says how to narrow the question. A
  device view over 256 KB is replaced by a message asking for one device.

### Fixed

- An authorization code mints only into the grant of the consent that issued it, while that consent stands, so a code
  from before a disconnect and reapproval yields no tokens.
- Revoking a grant (token reuse, a client's revoke, an owner no longer allowed, disconnect) withdraws its consent too,
  so the client must be approved again even after the 60-day record of the revocation is swept.
- A refresh, a code under a standing consent and an approval each commit as one transaction. A failed write leaves the
  presented refresh token usable, and a disconnect or reapproval at the same moment is no longer overwritten.
- A loopback redirect must match the declared address exactly apart from its port. Redirects with a fragment or user
  info are refused at registration, in metadata documents and on authorize.
- Asking `system_log` the same question again within ten seconds no longer spends the console budget twice, and the
  counts cover the same window as the events. The internal API's cache and budget follow the steady clock, so setting
  the system clock neither keeps stale answers nor empties the budget.
- When a network's details cannot be read, `dhcp_reservation_faq` and `who_is_on_network_faq` say its subnet membership
  is unknown and name what could not be read, instead of calling a client outside every subnet.

## 0.10.0

### Added

- Write tools ask you to approve each change with a confirmation form (MCP elicitation, 2026-07-28) when the client can
  show one, as Claude Code does. The form shows the change, the exact request (site and ids resolved) and every
  argument, with a long body cut short after them (the form says the rest is sent too); Accept or Decline. Values are
  shown escaped, so none can add lines of its own. `confirm` is ignored there, so the model cannot approve a write for
  you. Declining sends nothing and tells the model not to retry. An answer is good once, for that
  tool, request, those exact arguments and you, and lapses after ten minutes; any other answer gets a fresh form.
- The audit log says how each write was approved (`approved by form` or `approved by confirm argument`, also when
  the console gave no answer or the call was cancelled while waiting for it), or that you said no (`declined by form`, `cancelled on form`). A call that stopped to
  ask you logs `asked` instead of `failed`, and an answer that did not match its form is logged before asking again.

### Changed

- `confirm` is optional on write tools: it is the fallback for clients that cannot show the form, and still required
  there. A write's arguments are checked and its site looked up before it asks, so the preview shows the path that
  would be sent, and a call missing an argument, or with one the tool does not take, is refused without asking.

## 0.9.0

### Added

- Sign-in redirects back to Claude now name this server as their issuer (`iss`, RFC 9207), on success and on error,
  and the authorization server metadata says so, as the 2026-07-28 MCP spec asks. A client that checks `iss` can
  refuse an answer that came from the wrong server; a client that ignores it is unaffected. A redirect address
  registered with its own query keeps it, less any `code`, `state`, `iss` or error it held, so the answer is only ours.

## 0.8.0

### Added

- `device_diagnostics_faq` finds a device by its model or type when no name, IP or MAC matches, so "udm", "UDM Pro"
  or "USW" opens that device (or lists every device it fits). A name match still comes first.

### Fixed

- `device_diagnostics_faq`'s summary no longer flags a port as a slow link when it runs at all the port can do (a
  100 Mb-only port read "port(s) 4 flagged" on the summary and its tile, and had no flag once the device was opened).
  The summary flags errors, flapping and half duplex; a slow link shows in the device's own answer.
- `device_diagnostics_faq` no longer shows an offline device's last uptime in its text answer; the summary and the view
  already left it out.
- A port that is down has no speed in `device_diagnostics_faq`'s text port table, as in the view; it used to show the
  last speed the console reported.
- A composite tool (the `*_faq` tools, `system_log`, `list_port_forwards`) that cannot answer at all, because it is not
  configured, names a site the console doesn't have or loses a read it can't do without, returns the reason as a tool
  error (`isError`), after whatever it had already written, and the audit line says `-> error`. Before, the faq tools and
  most diagnostics gave the reason as a successful answer. A failed step is still not a tool error, and
  `device_diagnostics_faq` still shows the reason in its view.
- A console answer with a field of a type this server doesn't expect fails only the step that read it ("The console's
  answer was not what this server expects.") instead of ending the tool with an unhandled error.
- `client_path_faq` and `dhcp_reservation_faq` say why when the console's own record of a client can't be read
  (`Console client record step failed`). Before, that read the same as a client the console has no record of.
- Tables use one line ending, and a `|` or a line break in a name or header no longer breaks them. `search_operations`
  uses the same table, so a `|` in an operation's summary no longer splits its row.
- The tailnet listener serves only `/mcp`, `/healthz` and the connector icons. It used to refuse a list of the public
  side's paths and let the rest through, so the protected-resource metadata (`/.well-known/oauth-protected-resource`)
  answered there, and a public route added later would have too.
- `/mcp/` and `/healthz/` work on the public listener, as they already did on the LAN and the tailnet (the 0.6.0 note
  said so). `/oauth/authorize/` sends a browser to sign-in like `/oauth/authorize`, instead of a bare 401.

### Changed

- `system_log` reports counts it can't read as `**Counts step failed:**`, like every other step, instead of
  `(Counts unavailable: …)`.
- A composite tool's answer (its steps, failure lines, tables, the length cap and the view) is written by one module,
  `Answer`, and the console's JSON is read by field name through one, `ConsoleJson`. Apart from the fixes above, answers
  are unchanged.
- The public listener answers only the paths it serves: `/.well-known` is its three documents, and a path that only
  starts like a route (`/connectionsX`, `/mcp/icon-x.png`) is a 404 at the door instead of a 403 from the origin check.
  MCP discovery is unchanged. Which listener serves which path is one table, `RouteTable`, that the gate, the request
  guard and sign-in all read.

## 0.7.0

### Added

- `device_diagnostics_faq` carries an interactive view (MCP Apps) for hosts that render one: a tile per device, and for
  one device a switch faceplate where each port shows its link, errors, PoE and what is connected to it. Hosts without
  views get the same answer as text. The view makes no writes and loads nothing from the network.
- `device_diagnostics_faq` for one device lists what is connected to each port ("Connected") and the port's maximum
  speed ("Max (Mbps)").
- Every tool call writes an audit line (`UnifiMcp.Audit`): login, tool and outcome, never arguments. Before, only
  `call_read_operation` and the write tools did. Writes log at Information, reads at Debug.

### Fixed

- The internal API's throttle and cache, and `system_log`'s time window, read the server's clock instead of their own.
- On a console with several sites in different time zones, each site's times are shown in its own zone. Before, every
  site used the zone of the first one asked.
- `device_diagnostics_faq` no longer spends a call of the internal API's budget on the console's time zone, which it
  never shows. Every diagnostic asks for the zone only when it prints times.
- When several requests are refused at once because the console's certificate doesn't match the pin (or isn't trusted
  in CA mode), each says which certificate the console presented and where to change the pin. Before, most got a bare
  "Could not reach the console". A console that hangs up mid-handshake is no longer blamed on its certificate.

### Changed

- For one device, `device_diagnostics_faq` no longer flags `slow link` on a port linked at 100 Mb when 100 Mb is all
  the port can do.
- A prerelease tag (`v1.2.3-rc.1`) publishes only its own image version and no longer moves `latest`.
- The OAuth grant rules (consent, refresh-token families, rotation, revocation, disconnect) live in one module,
  `GrantLedger`. No behaviour changes.
- Whether an identity is the owner is decided in one place, `OwnerAdmission`, for the sign-in cookie, the Google
  sign-in, code exchange and refresh. Authorize and consent no longer check it a second time.
- Log reasons for a refused owner say `NotListed` (a Google address not on the list) or `OtherSignIn` (an identity
  from the sign-in method `MCP_SIGNIN` no longer names) instead of `NotAllowed`. A refused refresh no longer says
  "allow-list" in code mode.
- The console's internal API is read through `ConsoleReads`: one named read per endpoint for a site, so no tool builds
  an internal-API path. The reads it offers are the only internal requests the server can make, which replaces the
  allow-list of path patterns. Throttle and cache are unchanged.
- A site is found the same way everywhere, by its id, name or internal name, with one lookup. A site UUID the console
  doesn't have now gets "The console has no site" and the list of sites, instead of the console's 404.
- How a request reaches the console (the key, the timeout, certificate trust and the refusal message) lives in one
  module, `ConsoleTransport`. The handshake and the setup page's certificate check use the same trust rule.

## 0.6.1

### Changed

- README: the setup-paths diagram shows guide 4, Claude Code on another machine on your network.

### Fixed

- The container health check no longer logs a "Refused caller (DenyNoIdentity)" warning every 30 seconds. The tailnet
  listener now logs a refused caller only when the endpoint needs one, so refusals on `/mcp` are still warnings and
  `/healthz` is quiet. ([#4](https://github.com/Graf3x/unifi-mcp/issues/4))

## 0.6.0

### Added

- A token-only LAN listener, off by default (`MCP_LAN_LISTEN`, `MCP_LAN_ACCESS_TOKEN`): Claude Code on other machines on
  your network can connect with no tunnel, domain or Tailscale. It serves only `/mcp` and `/healthz`, accepts only its
  own token, and the server refuses to start with it on and no token. `docker-compose.lan.yml` and guide 4 in the README
  set it up. `/mcp/` with a trailing slash works too. Suggested in [#1](https://github.com/Graf3x/unifi-mcp/issues/1).
- The setup page knows the LAN setup: guide 4 skips the connector, tunnel and sign-in checks, and a LAN check shows the
  `claude mcp add` command.
- A container health check: `dotnet unifi-mcp.dll --healthcheck` asks `/healthz` on `mcp.sock`, and the image runs it, so
  `docker ps` shows whether the server is up.

## 0.5.1

### Fixed

- The image: `.dockerignore` kept the README's diagrams out of the Docker build, so 0.5.0 built no image. 0.5.1 is
  0.5.0 with that fixed; pull requests and pushes to main now build the image too.

## 0.5.0

### Added

- A setup page, on its own listener at `http://localhost:5198` and opened from a link in the startup log. It tests
  each setting live (the console, its certificate, the API key, the site, the connector, the tunnel from the outside,
  the sign-in and the tailnet logins) and says what to fix, shows the sign-in code as soon as Claude's sign-in page
  asks for one, and carries the README's setup guides with the server's own values filled in. On unless
  `MCP_SIGNIN=google` with a public URL; `MCP_SETUP_PAGE` and `MCP_SETUP_LISTEN` change that.
- README: screenshots of the setup page.

## 0.4.0

### Added

- `UNIFI_CERT_SHA256` accepts the SHA-256 of the console's public key as well as of its certificate, so a re-issued
  certificate that keeps its key needs no change.
- `UNIFI_CERT_SHA256` takes several fingerprints, comma separated, so a new pin can go in before the old one leaves.
- `UNIFI_CERT_TRUST=ca` checks a certificate from a trusted CA the usual way, for consoles that have one.
- A pin mismatch names both fingerprints the console presented.
- README: three setup guides with diagrams, example prompts, a settings reference and an FAQ. Contributing guide,
  security policy, code of conduct, issue and pull request templates.

## 0.3.0

First public release.

- Tools for all 73 operations of the UniFi Network Integration API (v11.0.97): the 41 reads through
  `call_read_operation`, the 32 writes as separate destructive tools, listed only with `UNIFI_ALLOW_WRITES=true` and
  each needing a `confirm`.
- Task tools: `who_is_on_network_faq`, `client_path_faq`, `dhcp_reservation_faq`, `network_health_faq`.
- Diagnostics from the console's internal API, rate limited and cached: `system_log`, `internet_health_faq`,
  `wifi_health_faq`, `client_diagnostics_faq`, `device_diagnostics_faq`, `list_port_forwards`.
- Claude connector over a Cloudflare tunnel with Google or one-time-code sign-in, an optional fixed access token, and
  optional Tailscale access.
- Multi-arch image at `ghcr.io/graf3x/unifi-mcp`.
