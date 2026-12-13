# MCP Apps program: design

Status: requirements agreed by the owner on 2026-12-08. The decisions below go with plan revision 3,
`docs/superpowers/plans/2026-12-08-mcp-apps.md`, which was reworked after the plan reviews by Astra and Fable, then amended
after Astra's re-check (the plan's appendix lists every finding and its disposition). The sections under "Records" are filled in as the program runs: a
dated entry each time, never rewritten.

Base: `origin/main` at `2cfe133` (v0.14.0). The faceplate spec, `2026-11-21-switch-faceplate-design.md`, still holds
unless "Faceplate rules this program changes" below says otherwise.

## Intent

unifi-mcp ships one MCP App: the device diagnostics view (`ui://unifi-network/device-diagnostics.html`). This program
does four things:

- makes that view a well-behaved MCP App in every host;
- shares its bridge with five more read-only views;
- adds CSV export;
- if a spike shows it is safe and useful, adds a render-only preview of the change the owner is asked to approve on the
  confirmation form.

## Sources

The sources are cited separately because they differ in status:

- **[R]** the dated MCP Apps release `2026-01-26`, in `github.com/modelcontextprotocol/ext-apps`. This is the normative
  text.
- **[D]** the draft on that repository's main branch (SEP-1865, "Status: Draft"). The copy read while writing the plan was
  this draft.
- **[T]** the SDK's types, `src/spec.types.ts`, under the same protocol version. Some newer capability fields, such as
  `downloadFile`, are documented there.
- **[C]** Claude's MCP Apps guides: getting started, design guidelines, display modes, instance supersession, transparent
  theming, entry points, download files and troubleshooting.

P2 checks each row of the plan's Protocol reference against [R] and [T], and records any difference under "Records".

## Requirements (agreed by the owner)

**Scope**

1. **View hygiene on device diagnostics:**
   - handle `ui/notifications/tool-cancelled`;
   - a skeleton on `tool-input`;
   - `<meta name="color-scheme">`, plus the host's colour variables with today's palette as `var()` fallbacks. Relax the
     style-variable filter to allow `light-dark()` and `rgb()`, but never `url()`;
   - decide `prefersBorder`;
   - targets of at least 44 pt at narrow widths, and `safeAreaInsets`;
   - no `update-model-context` on mount, only after a user's action;
   - request timeouts and a recoverable state;
   - answer unknown host requests correctly.
2. **Supersession, scoped per device.**
   - A BroadcastChannel election keyed by a server-minted `builtAt` (ms) and a per-process `seq`.
   - Older copies of the same device show a notice and stop sending `ui/message` and `update-model-context`. Different
     devices stay live.
   - Never set `ui.domain`.
3. **Display modes.**
   - `availableDisplayModes: ["inline","fullscreen"]`, a user-clicked fullscreen button via `ui/request-display-mode`,
     and a layout that reacts to `displayMode` and `containerDimensions` (two columns in fullscreen).
   - No `preferredDisplayMode` by default.
4. **Entry point and icon.**
   - `_meta["openai/ui"] = {"entrypoints":[{"type":"global"}]}` on `device_diagnostics_faq`.
   - A per-tool inline `data:` PNG icon, 64-128 px and under 10 KB.
5. **A shared bridge and a `client_path_faq` view.**
   - Extract the bridge so several views share it, keeping "one self-contained HTML page that loads nothing".
   - A hop-by-hop path view (client, then AP or port, then uplinks, then gateway) with link speeds, the weak hop, and
     the ambiguous, unknown and VPN cases.
   - An optional `port` argument on `device_diagnostics_faq`.
   - Cap or paginate view models.
6. **More views:**
   - an `internet_health_faq` WAN timeline: latency, loss, outages and failovers on one axis;
   - a `wifi_health_faq` comparison of APs and radios;
   - a `who_is_on_network_faq` sortable, filterable client table;
   - a `system_log` filterable event list with counts, paging through the view's own `tools/call`.

   No polling. Client-chosen names never go into `ui/message` or `update-model-context`.
7. **CSV export via `ui/download-file`.** Check `hostCapabilities.downloadFile`, one request at a time, neutralise
   formula cells, and fall back to copying when downloads are absent.
8. **Change preview.**
   - A render-only view of the canonical change `WriteApproval` builds, starting with DNS and firewall policies.
   - The host-rendered owner form stays the only approval: no new token and no app-only apply tool.
   - First, a spike on how a view-originated `tools/call` meets an MRTR "input required" result in Claude.
   - Mark the generated write tools `_meta.ui.visibility: ["model"]`.

**Delivery:**

- Several phases, each its own branch, stacked or off the plan branch, each one PR-sized change.
- Each phase has one implementer, and the other two of {Opus, Astra, Fable} review it.
- `dotnet test` is green except the 7 `ReleaseTests` that fail on local git 2.17.
- Each phase adds a CHANGELOG line and regenerates `deploy/SHA256SUMS`.
- No push and no PR until the owner says.

**Standing constraints:**

- A public repository with synthetic test data only (`192.168.1.x`, `aa:00:00:00:00:xx`, `example.com`).
- The owner's real host never enters git.
- No JS SDK, bundler, CDN or network in views.
- View data only in `_meta["unifi-network/view"]`, never `structuredContent`.
- Console reads are throttled and cached (`ConsoleReads`).

## Non-goals

- Any write from a view, and any app-only tool.
- Live updating or polling. A view fetches only when the user clicks.
- A JavaScript build step, package manager or test runner. The view-host self-test runs in a browser.
- `preferredDisplayMode`, `ui.domain`, CSP domains or permissions.

## Decisions

Each decision states what was chosen and why. The plan holds the implementation detail.

**D1. The shared bridge.**

- What: one embedded file, `Views/mcp-app-bridge.js`, spliced in place of a single marker line in each page when the
  server first reads the page.
- What the host gets: one self-contained document, as today.
- Rejected:
  - build-time inlining: no build step, and `SHA256SUMS` would not cover a generated file;
  - `<script src>`: it loads something;
  - copies: they drift.
- The bridge's pure functions are DOM-free, so the view-host self-test can run table cases on them.

**D2. Supersession.**

- **The key.** The server takes one stamp at the start of each call (ms `builtAt` and a per-process `seq`), so a slower,
  earlier call never outranks a later one. The key comes only from the result the host delivered; a view's own calls
  never change it.
- **The instance.** The instance id is random per mount. `toolInfo.id` is only a tie-break: [D] defines it as a JSON-RPC
  id, which can repeat, and iOS rehydration leaves it out.
- **What takes part.** Only device subjects (`device:<mac>`, `devices:<site>`) and path subjects take part. Log, client,
  radio, WAN and change views are usually deliberately different investigations, so they show their age (D13) instead.
- **Ordering.** Compare the server timestamp, assuming a nondecreasing server clock, then the sequence. With equal stamps, compare host ties only when both exist and differ. Twin mounts stay live. A persisted page sends `bye` before closing its channel and rejoins on restore.
- **The channel.** Its name, `unifi-network/views/v1`, is a constant in each page that elects, passed to the bridge with
  the result's meta key. The bridge stays free of anything UniFi.
- **The banner:** "A newer copy of `<device name>` is further down the conversation. This one no longer refreshes or asks Claude."

**D3. Border and ground.**

- `prefersBorder: false`, set explicitly.
- When the host gives valid background and text colours, `html` and `body` are both transparent (`data-host-colours="1"`).
  Valid means each passes the style filter and is a usable colour (`CSS.supports("color", v)`, no `var(`, no CSS-wide
  keyword and no `currentcolor`), so a value such as `banana` or `inherit` never makes the ground transparent. The
  text colour must also be at least half opaque as the browser resolves it for the theme shown, and so must
  `--color-text-secondary` when the host gives one, so `transparent` never leaves text that cannot be seen. Otherwise
  the page paints its own ground.
- The status colours stay the page's own, each at least 4.5:1 as text on the page's own ground and on a host's grounds
  for the same theme.
- Withdrawn variables are cleared.
- No `preferredDisplayMode`: it would move every answer card to the side panel.

**D4. Icon.**

- The connector artwork at 64 px, inline, with `mimeType` and `sizes`.
- It is set by a `tools/list` filter on every tool that declares a view, so later views get it without further changes.
- Each icon is under 10 KB, and all icons together under 40 KB.

**D5. Size.**

- The budget is the whole serialised tool result: 120,000 characters. Claude stops hydrating a view at about 150,000
  characters when code execution is active ([C] troubleshooting), and the text alone may take 40,000.
- The view gets what the text leaves, at most 80 KiB.
- Builders shrink their lists by halving until the view fits, then fall back to a message. Strings are clipped on the
  server.
- The text is clipped too, when escaping swells it, so the message fallback always fits.
- Log pages never lose rows: a page shrinks only to a limit that divides its own, and the echoed query rescales the page
  number, so the next page starts after the last row delivered.
- Tests assert that a usable view survives the worst case.

**D6. Log paging.**

- **Calls.** The view calls `system_log` itself, with the arguments the server echoed, in the tool's own shapes.
- **The window.** Older pages and changes to category, event or severity keep the same `until`. A filter change starts at page 0 of that window. The text gives the next page and its `until` together.
- **Dedupe.** Events are deduplicated by the console's event id. Without an id they are never dropped.
- **Counts.** They come with every first page for the view. The text keeps today's rule.
- **Continuing.** "Load older" uses the page and limit the latest answer echoed, so a page shrunk to fit (D5) skips and
  repeats nothing.

**D7. CSV.**

A spreadsheet never evaluates a cell as a formula, and numbers stay numbers. The export is built in the page and goes only to the user.

- Finite numbers are written unquoted. Every other cell is quoted with doubled internal quotes. Null and undefined become empty text. NUL characters are dropped.
- Text starting with `=`, `+`, `-`, `@`, tab, CR, LF or full-width `＝ ＋ － ＠` gets a leading apostrophe. The same guard applies after leading whitespace, controls or invisible marks, and after each run of tabs or line breaks inside a cell, where a paste may split it.
- A guarded cell can display its apostrophe. Excel can reformat date-like or number-like text. Where the list separator is a semicolon, use **Data > From Text/CSV** and choose comma as the delimiter. Choose Text for columns whose spelling matters.
- File rows end in CRLF and the file starts with a UTF-8 BOM. The selected box and clipboard get the same text without the BOM so the first header pastes cleanly.
- Filenames use the kind and UTC `builtAt` time in `unifi-<kind>-<yyyyMMdd-HHmm>.csv`. A timed-out download keeps the lock until the host answers.

**D8. Change preview.**

- **One canonical `Change`.** It is built once and carried through decision and dispatch, and the form text is
  unchanged (a golden test).
- **The preview is a bounded, redacted copy:**
  - every field in the form's order, fully expanded;
  - secret values withheld, with an explicit marker, by the redactor's own rule (one shared predicate, so bare
    pre-shared keys are withheld as the redactor hides them). The form itself shows every value, because the owner must
    see what is sent; the preview stays in the transcript, so it never holds a secret.
  - the path as the document's template, never the expanded path, so no typed id or query value can make it unbounded;
  - an explicit too-large state when the change is too large for the form, on every branch.
- **Outcomes** are fixed codes: `awaiting`, `not-sent` (with a reason), `confirm-preview`, `sent` (with status and
  approval), `refused` and `unknown`. A non-2xx answer never claims that nothing changed: a 500 after dispatch cannot
  show it.
- **Instructions follow what happened.** The server says whether a form was actually shown (`FormShown`). The card's
  first line, its too-large sentence and its withheld marker come from a fixed table keyed by outcome, reason and
  `FormShown`, so a card never sends the reader to a form that did not open.
- **Kept out:** MRTR state, answers, tokens and console bodies.
- **The gate:** a single table, G0-G6 in the plan.
  - The spike must approve once (a synthetic record, removed afterwards) as well as decline, and must show whether the
    final result reaches the view; without that evidence there is no decision (G0).
  - P7b proceeds as a preview only if all of these hold:
    - the form is unchanged (S2);
    - the host refuses a view's call to a model-only write (S4);
    - Claude Code and Codex still work (S6);
    - the view holds the change while the form is open (S1, S3).
  - If the view gets the change only with the final result, and that result is shown to reach it on both runs and after
    a reload, P7b is cut, or rescoped to an "outcome receipt" only with the owner's written agreement. If the final
    result does not reach it, P7b is cancelled.

**D9. What may reach the model.**

- **Allowed:**
  - fixed phrases;
  - validated MACs and UUIDs;
  - numbers;
  - `token()`-checked enum values: only values in a fixed allow-list, else `(other)`. The lists are constants in C#
    (severities, the known log categories and events, `WAN` to `WAN4`, the flag words the readings emit), never read from
    the console; a well-shaped console string such as `PRIVATE_CUSTOMER` is `(other)`;
  - owner-set device and port names.
- **Never:** client names or hostnames, log messages, SSIDs, search text, or unvalidated identifiers.
- **Actions without a valid target are not drawn.**

**D10. Capabilities.**

- Negotiated capabilities are kept from the handshake.
- **Strict by default.** Tool calls need `serverTools`, messages need `message.text` and model context needs
  `updateModelContext.text` ([T] `McpUiHostCapabilities`). A `-32601` turns a method off for the page on any host.
- **A compatibility exception for verified hosts only.** A constant table, keyed by the handshake's `hostInfo.name`, lists
  the methods a host is verified to serve without declaring the capability. Only those get "allowed until the first
  `-32601`". The table starts empty, and an entry needs a record under "Host handshakes" (the spike's S0 or owner check
  A). Kept because a strict gate could silently remove today's drill-in on a Claude surface that serves calls without
  declaring `serverTools`; scoped so that no unverified host gets a call it did not advertise.
- **Downloads:** only with `downloadFile`.
- **Fullscreen:** only when it is in `availableDisplayModes`.
- **A failed handshake:** shows a sentence pointing to the text reply, instead of waiting forever.

**D11. The site and follow-ups.**

- Every view model carries the resolved site UUID and the exact query that built it.
- Follow-ups change only the keys they need, and prompts name the site by UUID. A card saved before the site UUID was
  carried has none, and its prompts keep their original wording without a site.

**D12. Inline and fullscreen.**

- **Inline cards are summaries** that fit under the host's height cap: about four or five data points, at most two
  actions ("Open full view" among them), and no nested scroll or drill-ins.
- **Tables, filters, paging, drill-ins and CSV live in fullscreen.**
- **Fixed height and a maximum height are honoured separately.**

**D13. Staleness.** Every view shows "As of <time>" from the pinned window end for log data and from `builtAt` for other results, plus "(older than 10 minutes)" once it is. There is
no timer. A message screen is a view too. The time is written in `hostContext.locale` and `hostContext.timeZone` where
the host gives them and the browser knows them, else in the browser's own; "today" is today in that time zone.
The system log's header and window end are the exception: they use the console's time zone, as its events do, and the
summary line names it.

**D14. Rules in C#, once.**

- Path links use the faceplate's port flags and one weak-signal constant.
- Radio flags move into `DeviceReading`.
- WAN bucketing is by time on the server, and keeps gaps and the worst loss. Levels and the worst intervals use the
  text's own rules.
- Pages hold no thresholds.

**D15. Testing page code.**

- `tests/view-host/index.html?selftest=1` runs table cases on the bridge's pure functions, and scripted host scenarios
  on each page.
- Each phase pastes a green run in its PR.
- C# tests pin what a host checks.

## Faceplate rules this program changes

| Faceplate rule | Becomes | Why |
|---|---|---|
| The view's `siteId` is the argument as given | The resolved site UUID (as given only when the lookup failed) | A renamed site or a changed default must not move a follow-up (D11) |
| Context is sent when a device renders | Context is sent only from a user's click | Requirement 1 |
| The page paints its own ground | Transparent under valid host colours | Requirement 1, [C] theming |
| No `_meta.ui` on the resource | `{"prefersBorder": false}` | D3 |
| The bridge lives inside the page | Spliced from a shared file | D1 |
| An up port without `full_duplex` is flagged and shown as half duplex | Half only when `full_duplex` is present and false; missing is unknown ("?") | One rule for faceplate and path (D14); unknown is never half (Astra re-check A12) |

## Records

### Protocol sources check (P2)

*One entry per row of the plan's Protocol reference that differs between [R], [D] and [T]. Fill in during P2.*

| Date | Row | [R] | [T] | Decision |
|---|---|---|---|---|
| 2026-12-08 | `ui/notifications/size-changed` | `{width, height}`, both shown | `{width?, height?}`, both optional | Keep `{height}` only ([T] allows it; a host applies a width it is given). Unchanged from today. |
| 2026-12-08 | `ui/message` | `content` shown as one block object | `content: ContentBlock[]`; result `{isError?}` | Keep a list of blocks: hosts built on the SDK validate against [T]. Keep treating `isError` as a refusal. Unchanged from today. |
| 2026-12-08 | `ui/download-file` | Absent: no method and no `downloadFile` capability | `McpUiDownloadFileRequest` (`contents: (EmbeddedResource \| ResourceLink)[]`) → `{isError?}`; `hostCapabilities.downloadFile` | [R] does not have it, so it is [T]/[D] only, as the plan's Source column says. P6c gates on `hostCapabilities.downloadFile` and keeps the copy fallback. |
| 2026-12-08 | `ui/notifications/tool-cancelled` | `{reason: string}` | `{reason?: string}` | Treat `reason` as optional (P3a); show it only when it is a string. |
| 2026-12-08 | `ui/resource-teardown` | `params: {reason: string}` | `params: {}` | Accept either; the reason is not needed and not shown (P3a). Answer `{}`, or `-32603` "Internal error" when a teardown handler threw (P3a review). |
| 2026-12-08 | `ping` | Listed under lifecycle, no shape | Not in the UI types (it is MCP base `ping`) | Answer `{}`, as MCP base does (P3a). |
| 2026-12-08 | anything else → `-32601` | Not stated | Not stated | The code is JSON-RPC 2.0's "Method not found"; neither [R] nor [T] defines another. Keep (P3a). |
| 2026-12-08 | `ui/request-display-mode` gate | View MUST check `HostContext.availableDisplayModes` before requesting; modes include `pip` | Same; `availableDisplayModes` on both `HostContext` and `McpUiAppCapabilities` | The plan's gate "`availableDisplayModes` has it" means the host's `hostContext.availableDisplayModes`; the view declares its own in `appCapabilities` (P4). We never request `pip`. |
| 2026-12-08 | (not in the plan) `ui/notifications/request-teardown` | Absent | View → host, asks the host to tear the view down | Not used; no view asks to be closed. |
| 2026-12-08 | `hostCapabilities.message`, `hostCapabilities.updateModelContext` (D10 gates) | Absent: `HostCapabilities` lists neither | Both present, each a `McpUiSupportedContentBlockModalities` (`text`, `image`, `audio`, `resource`, `resourceLink`, `structuredContent`, all optional); [D] has both too | P3a gates `ui/message` on `message.text` and `ui/update-model-context` on `updateModelContext.text` (D10). A host built to [R] alone declares neither, so there both are absent: "Ask Claude" controls are not drawn and context is skipped silently, unless the host is in `COMPAT` for that method. Until P3a the bridge does not gate; the development host offers both (text) by default, with a checkbox each, and answers `-32601` with one off. |
| 2026-12-08 | `tools/call` to a tool without `"app"` in its visibility | Host MUST reject; no error code stated | No code stated | The development host refuses any tool its sample set does not list, with `-32000` (the draft's "implementation-defined" error). A view treats any error as a refusal, so no code is relied on. |

Checked against `specification/2026-01-26/apps.mdx` ([R]), `specification/draft/apps.mdx` ([D]) and `src/spec.types.ts`
([T], `LATEST_PROTOCOL_VERSION = "2026-01-26"`) at ext-apps `main` `87bcdc8` (2026-11-25). Every other row matches in [R]
and [T]: `ui/initialize` (`protocolVersion`, `appInfo`, `appCapabilities`), `ui/notifications/initialized`, `tools/call`
(and the host MUST reject an app's call to a tool without `"app"` in its visibility), `ui/update-model-context`
(`content?`, `structuredContent?`), `tool-input`, `tool-input-partial`, `tool-result`, `host-context-changed`, and
`hostCapabilities.serverTools`.

### P2 acceptance amendment

| Date | Change | Why |
|---|---|---|
| 2026-12-08 | P2's acceptance now allows the added `createApp.pure = {};` line besides the two bracketing comment lines | Astra re-check N1: the old wording contradicted the plan's own "Bridge file" step. P2 shipped at `3319b36` with that line (`mcp-app-bridge.js:69`), so the amendment records what was accepted; no code changes. |

### Host handshakes (S0, owner check A)

*What each host reports at `ui/initialize`: `hostInfo.name` and version, the keys of `hostCapabilities` (with the
modality keys under `message` and `updateModelContext`), and whether drill-in (`tools/call`), "Ask Claude"
(`ui/message`) and context (`ui/update-model-context`) worked. Keys only, never values a user typed. D10's `COMPAT` table
may hold an entry only when a row here shows that host serving a method it did not declare: the row names the entry and
gives that host's `hostInfo.name`, and its "worked" column for the method says `yes` (`ViewTests` checks all three).
Write the entry's own pipe as `\|`, for example `` `claude-web\|tools/call` ``. Record S0 before P3a merges.*

| Date | Host and surface | `hostInfo.name` | Capability keys | `tools/call` worked | `ui/message` worked | `ui/update-model-context` worked | `COMPAT` entry |
|---|---|---|---|---|---|---|---|
| 2026-12-13 | Claude web | `Claude` (1.0.0) | `openLinks`, `downloadFile`, `updateModelContext` (`text`, `image`), `message` (`text`), `serverTools`, `serverResources`, `logging`, `sandbox` | declared, not yet tried | declared, not yet tried | declared, not yet tried | none needed |

Claude web, the same day: protocol `2026-01-26`; display modes `inline` and `fullscreen`; the inline card had a width of
about 423 px and a `maxHeight` of 5000 px. The host context carried `theme`, `locale`, `timeZone`, `userAgent`,
`platform` (`web`), `deviceCapabilities`, `availableDisplayModes`, `styles`, `displayMode`, `safeAreaInsets`,
`containerDimensions` and `toolInfo`. It declares every method the views use, so no method there needs a `COMPAT` entry.
It declares downloads too, so a view offers **Export CSV** there and not **Copy CSV**. Desktop and iOS are not recorded yet.

### Spike outcomes (P7a)

*Fill in after the spike prerelease. Record the host, its version, the audit lines (`via mrtr` or `via elicit`), and only
synthetic values.*

| Id | Question | Outcome | Date | Evidence |
|---|---|---|---|---|
| S0 | The handshake per Claude surface (also recorded under "Host handshakes") | Claude web declares every method the views use; desktop and iOS open | 2026-12-13 | A second `ui/initialize` sent from the device view's console, keys only |
| S1 | When the view mounts during an MRTR write; the order of notifications; the MRTR or session path; whether the `final` marker reaches the view on the declined and the approved run | | | |
| S2 | The owner's form is unchanged; decline and the required approve (one synthetic record, sent once, then removed in the UniFi app) behave as today | | | |
| S3 | `_meta` on the input-required result reaches the view while the form is open | | | |
| S4 | Claude refuses a view's `tools/call` to a `["model"]` write; no audit line for it | | | |
| S5 | What Claude does with a view-originated call that answers "input required" | | | |
| S6 | Claude Code and Codex still list and run the write; Codex still shows the form | | | |
| S7 | A reloaded conversation redraws the view with the final result and its `final` marker | | | |

### P7 gate decision

*The matching row of the plan's D8 table (G0-G6) and what follows. A G5 rescope to "outcome receipt" needs the owner's
written agreement, quoted here with its date.*

| Date | Row | Decision | Owner's agreement (G5 only) |
|---|---|---|---|

### Owner-check outcomes

**Check A** (`v0.15.0-views.1`, P1-P4 and P4i):

| Item | Claude web | Claude desktop | Claude iOS | Claude Code | Codex |
|---|---|---|---|---|---|
| `hostInfo.name`, `hostCapabilities` (keys only, with `message`/`updateModelContext` modalities) and `availableDisplayModes` | | | | n/a | n/a |
| Writes listed and run, form shown (P1 visibility) | | | | | |
| Supersession: the older copy of the same switch shows its notice and locks its controls | | | | n/a | n/a |
| Theme blends in light and dark | | | | n/a | n/a |
| Full screen, and the side panel | | | | n/a | n/a |
| Artifacts tile and opening with no arguments | | | n/a | n/a | n/a |
| Icon in the panel title bar | | | | n/a | n/a |

**Check B** (`v0.15.0-views.2`, P5a-P6e):

| Item | Outcome | Date |
|---|---|---|
| Each new view in light and dark, inline and full screen | | |
| A capped inline card on Windows desktop fits without a scrollbar | | |
| A large view still hydrates (budget D5) | | |
| CSV export, and the copy fallback where downloads are missing | | |
| Log paging across more than 10 s keeps one window | | |
| Path drill-in to a port | | |
| WAN event key names under `INTERNET_AND_WAN` (names only; no messages or identifiers) | | |

### Accepted risks

| Id | Risk | Why accepted | Revisit when |
|---|---|---|---|
| R1 | A newer copy that unmounts without `pagehide` leaves an older copy superseded (notice up, controls locked) | The user scrolls to the newer copy; there is no safe timer-free alternative | A host reports teardown reliably |
| R1a | A host sharing one origin across conversations can supersede the same subject across chats on the fixed channel | Claude scopes the origin to the conversation and connector | A supported host shares an origin across conversations |
| R2 | The entry point may not show (it needs a remote connector, organisation access, the unified experience and a tools refresh) | This is outside the server's control; the view works without it | Never: this is a documentation matter |
| R3 | A host that ignores the CSV BOM shows one stray character in the first header | It is harmless, and the BOM is needed for names in non-Latin scripts | A host is reported to break on it |
| R4 | A host listed in `COMPAT` gets one undeclared `tools/call` or `ui/message` before a `-32601` latches it off (D10) | Only hosts with a "Host handshakes" record showing they serve the method undeclared are listed, so today's drill-in keeps working there; every other host is strict | Check A recorded; delete the table if every surface declares its capabilities |
| R5 | `_meta` may or may not count toward Claude's ~150,000-character threshold | The budget assumes it does (120,000 characters combined) | Check B records large-view hydration |
| R6 | WAN `downtime_history` fields other than `start`/`end`, and some WAN event keys, are unknown | Unknown fields are left out, and unknown keys are `other`, never guessed | Check B captures the key names |
| R7 | The model can type a secret into a write body, which the form shows | The owner must see what is sent; the preview withholds secret-named values | Never: this is by design |
| R8 | A host font family written in quotes (`"Anthropic Sans", sans-serif`) is refused by the style filter, which takes no quote, so the page keeps its own system font | A quoted family that names a web font could not be shown anyway: the page loads nothing (no CSP entry, and `styles.css.fonts` is never read). One that is installed on the device is lost with it; unquoted families and the generic ones pass. Taking quotes would widen the filter for no font a host can count on | A page is allowed to load the host's fonts, or a host is seen to send only quoted families |

*Add rows as phases accept further risks. Each row says why it was accepted, and when to look again.*
