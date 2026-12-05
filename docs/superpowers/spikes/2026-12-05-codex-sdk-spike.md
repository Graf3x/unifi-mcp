# Spike: MCP C# SDK 2.4.0 and owner approval for 2025-06-18 clients (Codex)

Phase 0, step 4 of `docs/superpowers/plans/2026-12-04-codex-support.md` (untracked in the main checkout). Branch
`spike/codex-sdk`; not for merging as is. No live clients and no live console: everything below is SDK source plus tests
on a `TestServer`.

**Sources.** SDK `ModelContextProtocol.AspNetCore` / `ModelContextProtocol.Core` **2.4.0**, the versions both projects
reference (`src/UnifiMcp/UnifiMcp.csproj:19`, `tests/UnifiMcp.Tests/UnifiMcp.Tests.csproj:17`). Source read at
`modelcontextprotocol/csharp-sdk` tag `v2.4.0`, commit `4cbf42ef1077`, which is the commit stamped in the 2.4.0 DLL's
informational version. SDK paths below are relative to that repo's `src/`.

**Spike code** (commits `e8fb1b4`, `c841801`):

- `src/UnifiMcp/McpHost.cs:44,119-127`: a `sessionMode` parameter on `Build`. `SPIKE_MCP_SESSION_MODE` sets the
  default (`:261`), so the whole suite can run under any mode. `IdleTimeout` 30 min and `MaxIdleSessionCount` 100 are set
  explicitly (`:269-272`).
- `src/UnifiMcp/CallerAuth.cs:127-130`: the tailnet principal gets a `NameIdentifier` claim with issuer `tailnet`.
- `src/UnifiMcp/SseKeepAlive.cs` plus `McpHost.cs:164-165`: an SSE comment keep-alive on held `/mcp` POST streams. It is
  off unless asked for, and `SPIKE_MCP_SSE_KEEPALIVE_SECONDS` sets it.
- `tests/UnifiMcp.Tests/CodexSessionSpikeTests.cs`: 14 tests, all passing. `Harness.StartAsync` takes `sessionMode` and
  `sseKeepAlive`.
- `WriteApproval.cs` is **unchanged**: the elicit path works without touching it (Q2).

## Q1. Does `StatefulForInitializeClients` exist, and what does it do?

**Yes.** `ModelContextProtocol.AspNetCore/HttpServerSessionMode.cs:14-64` has three values: `Stateless`, `Stateful`
and `StatefulForInitializeClients`. You set it with `HttpServerTransportOptions.SessionMode`
(`HttpServerTransportOptions.cs:92`; the default is `Stateless`). `Stateless = true/false` is only a proxy for it
(`:111-115`): `false` means **plain `Stateful`**, not the hybrid mode.

The decision is made per request, from the `MCP-Protocol-Version` header alone. In
`StreamableHttpHandler.GetOrCreateSessionAsync` (`StreamableHttpHandler.cs:461-522`):

- A header that names 2026-07-28 or later (`RequiresPerRequestMetadataProtocol`, `:530-534`) is served statelessly in
  `Stateless` and `StatefulForInitializeClients` (`:477-478`). In plain `Stateful` it is refused with -32022 (`:467-475`).
- Anything else with no `Mcp-Session-Id` must be `initialize`. The server mints a session for it and returns
  `Mcp-Session-Id` (`:502-509`, `:544-560`). Any other method gets **400** "A new session can only be created by an
  initialize request" (`:486-495`).
- With an `Mcp-Session-Id`, it looks up the session (`:518-521`, see Q4).

For a 2026-07-28 request, GET and DELETE answer 405 (`:217-224`, `:335-342`). For a session client they open the
standalone SSE stream and end the session.

Evidence from tests:

- `A_2026_07_28_client_on_the_same_host_stays_stateless_and_still_gets_the_form_as_input_required` (`:99`): no response
  carries `Mcp-Session-Id`, the form comes back as `input_required`, and the write runs once. **Claude keeps MRTR.**
- `A_2025_06_18_client_with_form_elicitation_gets_a_session_…` (`:66`): the `initialize` answer carries a session id, and
  every later request sends it.
- `On_todays_stateless_host_the_same_2025_06_18_client_is_refused` (`:127`) shows today's behaviour, for contrast.
- `A_non_initialize_request_with_no_session_id_gets_400_at_2025_06_18` (`:252`).
- Plain `Stateful` across the suite (`SPIKE_MCP_SESSION_MODE=Stateful`): **7 failures**. Five are MRTR-specific
  `WriteApprovalTests` (tampered and garbage tokens, one-shot answers, unreadable answer). The SDK client, refused with
  -32022, fell back to `initialize`, so the MRTR round trips those tests drive never happened. The other two are the
  intended change below. This confirms the plan: plain `Stateful` would push Claude off MRTR.

## Q2. Is `InputRequiredException` turned into `elicitation/create`, or must the tool call `ElicitAsync`?

**The SDK does it.** The tool keeps throwing `InputRequiredException` exactly as today. The code path:

1. `McpServerImpl.ConfigureMrtr` wraps `tools/call` (`ModelContextProtocol.Core/Server/McpServerImpl.cs:2333-2340`).
   For a client that is not MRTR, the wrapper calls `InvokeWithInputRequiredResultHandlingAsync` (`:2411-2414`).
2. That method catches the exception (`:2156-2160`). An MRTR client gets the serialized `InputRequiredResult`
   (`:2164-2167`). A stateless transport throws "the server is stateless and the client does not support MRTR"
   (`:2172-2177`). That is the error a 2025-06-18 client would hit today if `WriteApproval` let it through.
3. On a stateful transport (`HasStatefulTransport`, `:2103-2104`), each `InputRequest` is sent to the client as an
   ordinary request through a destination-bound server, so it goes out **on the `tools/call` POST's own SSE stream**
   (`:2192-2199`). For elicitation that is `destinationServer.ElicitAsync(...)` (`:2286-2290`).
4. The handler is then **called again** with `inputResponses` set to the client's answers. `requestState` is set to the
   exception's `RequestState`, which is our sealed token, kept on the server (`:2201-2223`). It retries at most 10 rounds
   (`:2134`, `:2186-2190`).

Consequences for this codebase:

- `WriteApproval.CanAsk` (`src/UnifiMcp/WriteApproval.cs:109`) already returns true for these clients.
  `McpServer.IsMrtrSupported` is `ClientSupportsMrtr || HasStatefulTransport` (`McpServerImpl.cs:2120`), so it is true
  on every stateful session. The plan's `CanAsk = form AND (MRTR or stateful)` is today's code under its current name.
  Only the comment and the refusal text (`WriteApproval.cs:13-27, 62-67, 108`) are stale.
- `Seal`/`Open`/`Spend` still run unchanged. The retry carries the sealed token server-side, and the client never sees
  it. The binding to tool, path, arguments and login, the single use, and the lapse all hold on the elicit path
  without any inline duplicate. The spike's end-to-end test only passes because `Open` and `Spend` succeeded on the retry.
- `ElicitAsync` checks the capability: there must be an `elicitation` capability, `form` must be declared in form mode,
  and `RequestedSchema` must be non-null (`McpServer.Methods.cs:618-642`). A bare `"elicitation": {}` counts as form
  (`Protocol/ElicitationCapability.cs:92-93`). `A_2025_06_18_client_without_elicitation_is_still_refused_on_the_hybrid_host`
  (`:143`) shows that a client with no elicitation still gets today's refusal.
- **D3 pitfall: the SDK fills in schema defaults on the server.** `ElicitAsync` returns
  `ElicitResult.WithDefaults(requestParams, result)` (`McpServer.Methods.cs:370`). For an accepted answer, that copies
  every property's `default` that the client left out into `Content` (`Protocol/ElicitResult.cs:63-88`). If the D3
  boolean had `default: true`, then `accept, {}` would reach `Answer()` as `approve: true`. The theory
  `The_tool_sees_the_answers_content_and_schema_defaults_are_filled_in_server_side` (`:290`) shows all four cases:
  `{}` stays `{}`, `{}` with a default becomes `{"approve":true}`, `true` stays `true`, and the string `"true"` stays a
  string.

**End-to-end proof** (`:66`):

1. The client is an SDK `McpClient` pinned to `2025-06-18`, declaring `elicitation.form`, and it answers
   `accept, {"approve": true}`.
2. The host is `StatefulForInitializeClients`, and the client calls `create_dns_policy`.
3. The recorded wire shows a `text/event-stream` response to `tools/call` that carries
   `"method":"elicitation/create"` and no `input_required`. The answer goes back on its own POST, which gets 202.
4. The tool finishes: one POST reaches the fake console, and the audit line reads
   `owner@example.test create_dns_policy POST /v1/sites/…/dns/policies -> 201 (approved by form)`.

## Q3. Does the SDK send keep-alives on the held POST stream?

**No, and nothing can be configured for it.**

- `StreamableHttpPostTransport.HandlePostAsync` (`ModelContextProtocol.Core/Server/StreamableHttpPostTransport.cs:79-111`)
  writes one priming event, and only when an `EventStreamStore` is configured (`:81-86`). Otherwise it flushes the
  headers (`:94-101`). Then it waits for the final response (`:109`).
- The only writes are the messages themselves (`:132-186`).
- No source file has a timer or keep-alive. The only `PeriodicTimer` in the SDK is idle-session pruning
  (`ModelContextProtocol.AspNetCore/IdleTrackingBackgroundService.cs:52`).
- `Nothing_is_written_on_the_held_stream_while_the_form_is_open` (`:157`): with the form held open for 3 s, the client
  reads the `elicitation/create` chunk and then nothing until the result.

The SDK's only alternative is resumability: `RequestContext.EnablePollingAsync` (`Server/RequestContext.cs:70-77`)
together with an `ISseEventStreamStore`. Those options are `[Obsolete]` (MCP9006) and need a client that reconnects
with `Last-Event-ID`. It is not a good fit.

**A keep-alive works, done in the app.** `SseEventWriter` writes each event with one `WriteAsync` and a flush
(`Common/ServerSentEvents/SseEventWriter.cs:42-58`). So a wrapper around `Response.Body` that serialises writes can put
an SSE comment between events and never inside one.

`src/UnifiMcp/SseKeepAlive.cs` does that. It writes `": keep-alive\n\n"` once the response has started, is
`text/event-stream`, and has been idle for the interval. It writes nothing before the response starts, because on
2026-07-28 requests the SDK holds the status line back until the first message (`StreamableHttpPostTransport.cs:87-93`).

`With_the_keep_alive_on_comments_fill_the_held_stream_and_the_write_still_runs_once` (`:178`) runs with a 500 ms
interval and a 3 s form. It sees 3 to 8 comments between the form and the result, and the SDK client ignores them. The
whole suite also passes with it on at 1 s in hybrid mode, apart from the two intended failures. Recommended interval:
about 25 s. The ~100 s Cloudflare cut is Phase 0 step 5's to confirm, and Funnel's is unknown.

**Contradicts the plan ("A cut stream sends nothing, which is safe").** The handler's token is the session's
message-processing token (`ModelContextProtocol.Core/McpSessionHandler.cs:255-258`), not the POST's `RequestAborted`.
`RequestAborted` only ends the HTTP wait (`StreamableHttpServerTransport.cs:243-249`). So the tool keeps waiting on the
elicitation after the stream is cut. If the client still shows the form and the owner accepts, the answer arrives on a
POST of its own and **the write runs, with nowhere to send the result**.

`A_form_accepted_after_its_stream_was_cut_still_runs_the_write` (`:200`) runs that sequence on a raw session:

1. Read the `elicitation/create` event.
2. Cancel and dispose the `tools/call` response.
3. POST `{"action":"accept","content":{"approve":true}}` with the request's id.
4. Exactly one POST reaches the console, audited "approved by form".

The model then sees a failed call and may retry. The retry asks again, so nothing runs unapproved, but the owner can
approve the same change twice.

The test cancels the client's token and disposes the response. That `TestServer` turns this into `RequestAborted` is
assumed, not asserted. The claim that a cut does not cancel the handler rests on the SDK code cited above.

## Q4. Session settings, unknown sessions, user binding

**Idle limits** (`HttpServerTransportOptions.cs:206-244`):

- `IdleTimeout` defaults to **2 h** and `MaxIdleSessionCount` to **10,000**. Both are pruned every 5 s
  (`IdleTrackingBackgroundService.cs:52-57`). Past the count, the oldest idle sessions are ended and a critical error is
  logged.
- A session with any open request is not idle. That includes an open GET stream (`:214-215`, `:234-235`), so sessions
  holding a GET are bounded by neither limit.
- Both properties, like `EventStreamStore` and `SessionMigrationHandler`, carry `[Obsolete]` with diagnostic
  **MCP9006** ("back-compat-only escape hatch"). Setting them needs `#pragma warning disable MCP9006`, as at
  `McpHost.cs:123-126`. The project does not treat warnings as errors, so this is a warning, not a build break.

**Stale or unknown session id.** `GetSessionAsync` (`StreamableHttpHandler.cs:370-416`) checks in this order:

1. The identity check: the principal must carry a usable claim, or the answer is **403** (`:382-387`).
2. The lookup, then the migration handler (none is configured).
3. If both miss: **404** with JSON-RPC error **-32001** "Session not found" (`:389-402`).

A DELETE with an unknown id returns quietly (`:344-347`). Evidence: `An_unknown_session_id_gets_404_with_code_32001`
(`:238`). A restart empties the store, so after a deploy every legacy client gets this 404. Whether Codex re-initializes
on it is still a live check (plan, Risks 8).

**User binding.** `GetSessionIdentity` (`StreamableHttpHandler.cs:740-759`) takes the first claim, across the
authenticated identities, of `ClaimTypes.NameIdentifier`, then `sub`, then `ClaimTypes.Upn`. The session stores it as
`UserIdClaim(Type, Value, Issuer)`, a record compared on all three fields (`UserIdClaim.cs:3`). Every later POST, GET
and DELETE must match, or it gets **403** "does not match the user who initiated the session" (`:405-411`, `:356-362`).

- An authenticated principal with none of those claims gets 403 on every stateful request (`:502-507`,
  `MissingUserIdClaimMessage` at `:34-36`).
- An unauthenticated principal binds as `null`, but `/mcp` requires an authenticated user anyway.

What each listener presents today:

| Listener / scheme | Claim the SDK binds to | Source |
|---|---|---|
| tailnet (`TailscaleServeAuthHandler`) | **none** before the spike (only `ClaimTypes.Name`); with the spike: `NameIdentifier` = login, issuer `tailnet` | `CallerAuth.cs:127-130` |
| public connector JWT | `sub` from the token (`MapInboundClaims = false`), issuer = our issuer | `Connector/ConnectorHosting.cs:66-69, 94` |
| public `MCP_ACCESS_TOKEN` | `sub` = `access-token`, issuer `LOCAL AUTHORITY` | `Connector/AccessTokenAuth.cs:21, 46` |
| LAN token | `sub` = `lan-access-token`, issuer `LOCAL AUTHORITY` | `Connector/AccessTokenAuth.cs:22, 46` |

Without the tailnet claim, the hybrid suite has **12 failures**, all 403 with `MissingUserIdClaimMessage`: 9 spike tests,
the 2 "older revision" `WriteApprovalTests`, and `TailnetRefusalLogTests.Mcp_with_an_allowed_login_logs_no_refusal`.
`A_session_is_refused_to_another_login` (`:265`) shows two allowed logins on one session: the second gets 403.

Because the claim type, value and issuer all differ between listeners, a session minted on one listener does not match
a principal from another today. That is by accident of the values, not by design.

The plan's "decide what tailnet-loopback callers with no login get" is moot. With no login the decision is
`DenyNoIdentity`, which yields `NoResult`, so the caller is never authenticated and the `unifi` policy refuses `/mcp`
(`CallerAuth.cs:32, 124`).

## Q5. Whole suite with the switch on

| Run | Result |
|---|---|
| `origin/main` baseline | 1319 passed, 1 skipped |
| spike branch, default (`Stateless`) | **1333 passed**, 1 skipped, 0 failed (the 14 spike tests pass with explicit modes) |
| `SPIKE_MCP_SESSION_MODE=StatefulForInitializeClients` | **1331 passed, 2 failed**, 1 skipped |
| same, plus `SPIKE_MCP_SSE_KEEPALIVE_SECONDS=1` | 1331 passed, the same 2 failed |
| hybrid **without** the tailnet `NameIdentifier` claim | 1319 passed, 12 failed (all 403, see Q4) |
| `SPIKE_MCP_SESSION_MODE=Stateful` (plain) | 1325 passed, 7 failed (see Q1) |

The two hybrid failures are the intended change, and they show why D3 cannot wait:

- `WriteApprovalTests.By_default_a_client_that_cannot_show_a_form_is_refused_even_with_confirm(client: "older revision")`
- `WriteApprovalTests.With_the_fallback_on_a_client_on_an_older_revision_falls_back_to_confirm`

Both connect at `2025-11-25`, declare form elicitation, and answer `"accept"` with **no content**. On the hybrid host
they now get the form, auto-accept it, and the write runs: 2 console changes where the tests expect 0. That is the
silent auto-accept of plan Risk 1, reproduced.

Every other test that talks to `/mcp` either uses the SDK client at its default revision (2026-07-28, stateless) or
sends a raw `initialize` at 2025-06-18 and checks only status codes. Those pass unchanged.

## Go / no-go

**Go** for Phase 2's approach: `StatefulForInitializeClients` plus the existing `InputRequiredException` flow.

- The SDK resolves the form into `elicitation/create` for 2025-06-18 clients by itself.
- It keeps 2026-07-28 clients stateless on MRTR.
- It carries our sealed token through the retry, so `WriteApproval`'s invariant holds without a second code path.

Three things must ship **in the same change**, or the change is unsafe:

1. **D3:** the required boolean with **no default**, checked as the JSON `true`.
2. **The tailnet claim:** without it, every tailnet session request gets 403.
3. **One of two cut-stream guards:**
   - a keep-alive (prevents the cut), and
   - a refusal to send once the originating POST has gone (makes a cut safe).

   Do both.

## Concrete changes for Phase 2

- `src/UnifiMcp/McpHost.cs:115` (main: `.WithHttpTransport(o => o.Stateless = true)`) becomes
  `o.SessionMode = HttpServerSessionMode.StatefulForInitializeClients`. **Not** `Stateless = false`, which selects plain
  `Stateful`. Set `IdleTimeout` and `MaxIdleSessionCount` inside `#pragma warning disable MCP9006`. Drop the spike's
  `SPIKE_*` switches and the `sessionMode` parameter, or keep the parameter for tests only. Update the summary at `:9`
  ("stateless MCP over HTTP").
- `src/UnifiMcp/CallerAuth.cs:127`: add `ClaimTypes.NameIdentifier`. Use the **lower-cased** login: matching is
  case-insensitive (`:33`), but the SDK compares the value case-sensitively. Give it an explicit issuer, e.g. `tailnet`.
  Do the same in `Connector/AccessTokenAuth.cs:46`, with issuers `public` and `lan`, so listener separation is by
  design. Test it in `ListenerTests` / `LanListenerTests` / `AuthAndHostTests`: a session minted on one listener gets
  403 on another.
- `src/UnifiMcp/WriteApproval.cs`:
  - `:103`: `RequestedSchema` gets `approve` as a `BooleanSchema` with **no `Default`**, plus `Required = ["approve"]`.
  - `:112-117` and `:91`: run only when `answer.IsAccepted` **and** `answer.Content["approve"]` is
    `JsonValueKind.True`. Treat anything else as declined.
  - `:40`: `InputKey` is also `"approve"`. Rename one of them to avoid confusion; the input-request key and the schema
    property are different things.
  - `:13-27`, `:62-67`, `:108`: the "stateless" and "2026-07-28" wording. `CanAsk` (`:109`) can stay as it is, but say
    in its comment that `IsMrtrSupported` is true on any stateful session.
- Audit the path taken. `request.Server.IsMrtrSupported` is true on both paths, so it cannot tell them apart. Tell
  `mrtr` from `elicit` with the request's protocol version, or with `request.Server.SessionId` (null when stateless),
  and log the client name and version (`request.Server.ClientInfo`).
- Cut-stream guard, in `src/UnifiMcp/ApiTool.cs` around `:62`: after `Decide` returns `Run`, refuse to send if the
  originating POST was aborted.
  - With `FlowExecutionContextFromRequests` (the default in stateful mode, `StreamableHttpHandler.cs:551`), the
    handler runs on the POST's execution context, so `IHttpContextAccessor.HttpContext.RequestAborted` should be
    reachable. Verify that it is registered, and that it is the *tools/call* POST's context and not the answer POST's.
  - Flip the spike test `A_form_accepted_after_its_stream_was_cut_still_runs_the_write` to expect 0 console calls.
- Keep-alive: promote `src/UnifiMcp/SseKeepAlive.cs`, on at about 25 s by default, configurable (setting name to
  decide). Test it with the Q3 tests. Confirm the cut interval live through cloudflared and Funnel (Phase 0 step 5).
- GET and DELETE `/mcp` now serve session clients. `RouteTable.cs:32` is path-only, so they pass the gate.
  - Through Cloudflare, an idle GET stream will be cut and the client reconnects. The keep-alive wrapper only wraps
    POSTs, so extend it to GET if that churn matters.
  - Sessions with an open GET are never idle, so `MaxIdleSessionCount` does not bound them. Note it in the ADR.
- Tests: `Harness.cs:97-109` already takes `sessionMode`. Move the spike tests into `WriteApprovalTests` and a new
  session test class. Rewrite the two "older revision" tests so the client answers `accept` with `{}` and nothing is
  sent (D3), and add a test where it answers `{"approve": true}` and the write is sent once. Keep a
  plain-`Stateful` guard test that 2026-07-28 is *not* refused, as a regression check for MRTR.
- ADR 0003, GLOSSARY, README :88 / :731, `GuideTools.cs:118` as the plan lists. Add three points: the MCP9006
  obsoletion, the server-side default filling (D3), and the cut-stream behaviour.

## What contradicts or sharpens the plan

1. **"Check whether `InputRequiredException` is resolved … or must be replaced with `ElicitAsync`":** it is resolved by
   the SDK. No `ElicitAsync` is needed, and `WriteApproval`'s structure stays (Q2).
2. **"`CanAsk` = declares form elicitation AND (MRTR, or a stateful session)":** that is already what
   `WriteApproval.cs:109` computes, because `IsMrtrSupported` includes stateful sessions. No logic change; only the
   comments change.
3. **"If the legacy path bypasses `Seal/Open/Spend`, enforce the same rules inline":** it does not bypass them. The
   sealed token rides the SDK's retry on the server (`McpServerImpl.cs:2206-2209`).
4. **"A cut stream sends nothing, which is safe but confusing":** false in stateful mode. A form accepted after the
   cut still runs the write (Q3). A guard is required, not optional.
5. **D3 default:** the SDK copies schema defaults into an accepted answer on the server, so the boolean must have no
   default. The plan didn't say.
6. **`IdleTimeout`/`MaxIdleSessionCount`:** the defaults are as the plan says (2 h, 10,000), but the properties are
   `[Obsolete]` (MCP9006) and need a pragma.
7. **"Decide what tailnet-loopback callers with no login get":** moot. They are never authenticated (Q4).
8. **Confirmed as written:** plain `Stateful` refuses 2026-07-28 with -32022 (7 suite failures under it). The tailnet
   principal needs a `NameIdentifier` or `sub` (12 suite failures without it). An unknown session gets 404. Sessions bind
   to the principal.
9. **New:** a 2025-06-18 request other than `initialize` with no session id now gets 400 instead of being served
   statelessly. No real client does this, but it changes the behaviour for anything that skips `initialize`.

## Still open (needs live clients)

- Whether Codex 0.174.0 re-initializes after a 404 -32001 on a stale `Mcp-Session-Id` (Fleet restarts).
- Whether Codex keeps showing the form after its `tools/call` stream is cut, which decides how likely Q3's double
  approval is.
- The real idle cut through cloudflared and Funnel, and whether SSE comments reset both (Phase 0 step 5).
