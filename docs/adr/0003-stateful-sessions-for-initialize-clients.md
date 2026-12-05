---
status: accepted
---

# Stateful sessions for clients that use the initialize handshake

Until now the server was stateless. Every MCP request stood alone, and the owner's confirmation form for a write
travelled as a multi round-trip request (MRTR, revision 2026-07-28): the first call answered "input required" with the
form and a sealed token, and the client called again with the owner's answer and the token. Claude speaks 2026-07-28,
so this worked for Claude.

Codex speaks 2025-06-18. It starts with the initialize handshake and expects the server to send the form as an ordinary
`elicitation/create` request. A stateless server has nowhere to send that request, so every write from Codex was
refused (or, with the confirm fallback on, approved by the model itself). The spike in
`docs/superpowers/spikes/2026-12-05-codex-sdk-spike.md` tested the MCP C# SDK 2.4.0 against this case.

## The decision

- **Sessions for initialize clients only.** The transport runs in
  `HttpServerSessionMode.StatefulForInitializeClients` (`McpHost.SessionMode`). The SDK decides per request, from the
  `MCP-Protocol-Version` header. A 2026-07-28 request is still served statelessly, so Claude keeps MRTR and gets no
  session. An `initialize` at an earlier revision gets an `Mcp-Session-Id`, and every later request must carry it. Plain
  `Stateful` was rejected: it refuses 2026-07-28 requests with -32022 and would push Claude off its revision.
- **`WriteApproval` sends a session's form itself.** On a 2026-07-28 request the tool still throws
  `InputRequiredException`, and the form goes back in the result. On a session `WriteApproval` sends the same form as
  `elicitation/create` on the held `tools/call` stream (`server.SendRequestAsync`) and waits for the answer in the same
  call, under a request id of its own: a fresh GUID string. It does not let the SDK send it (by throwing, as on MRTR),
  because the SDK (2.4.0) numbers a session's outgoing requests from 1 (`McpSessionHandler`'s `_lastRequestId`), so
  every session's first form is id 1. A client that carried an outstanding answer (accept, `approve: true`, for change
  A) into a new session and sent it there would have it paired with that session's pending form for change B, and B
  would run. The SDK keeps an id the caller set (`SendRequestAsync` numbers only a request with none), so a GUID per
  form matches only the form it was made for, and a stray answer matches nothing; the SDK logs it as an unknown id and
  drops it. Honest clients see no difference: they answer the id they were sent. On MRTR, `Seal`, `Open` and `Spend`
  bind the answer to the exact tool, request, arguments and login; it is good once, and lapses after 10 minutes. The
  token also names the way the form went (`mrtr` or `elicit`), the session it went on, and the caller's binding claim
  (its listener and identity, below), and `Open` refuses any difference. The login alone is not enough: the owner's
  Google email on the public connector and their tailnet login can be the same string. A session seals no token: the
  form and its answer never leave the call, so there is nothing to carry. A session's `tools/call` can still carry
  `inputResponses` and `requestState` of its own (the SDK hands them to the tool), and they are never looked at, so a
  token shown over MRTR and carried onto a session with `approve: true` runs nothing. The audit line says which path the
  form took (`mrtr` or `elicit`) and the client's name and version.
- **A session's form is asked once, for at most 10 minutes.** The wait for the answer is bound to `WriteApproval.Lifetime`
  on the host's `TimeProvider`. When it runs out the form is withdrawn (cancelling the wait makes the SDK send
  `notifications/cancelled` for the form's id, on the stream that showed it), the call ends with "the owner's form was
  not answered within 10 minutes", and the audit line says `not sent: no answer to its form in time`. Without the bound
  the call waited as long as the session lasted, and an answer that came after the form lapsed showed the form again,
  even when the stream that would show it was gone. An approval is taken only if it arrives within 10 minutes of the
  form, measured on the same clock, so one that slips in between the lapse and the cancel is refused the same way. A
  form is never shown twice for one call. An answer that cannot be read ends the call (`not sent: the answer to its
  form could not be read`), and so does a JSON-RPC error in place of an answer (`not sent: its form was answered with
  an error, code …`; the client's message is not logged), each with a result that says nothing was sent, not a protocol
  error.
- **A no is taken however late it comes.** A decline, a cancel or an accept without the tick sends nothing, so it is
  judged as it is, with no token or time check, on both paths: a late no ends the call instead of showing the form
  again. On MRTR a no whose token still opens spends it, so the token answers once. Only an approval needs the token
  (MRTR) or the 10 minutes (session).
- **The form has one required boolean, `approve`, with no default.** Only an accept whose `approve` is the JSON `true`
  sends the change. An accept with no content or with `{}`, the string `"true"`, `false`, a decline and a cancel all
  send nothing. An accept without the tick is answered as such ("The form came back without Approve ticked, so nothing
  was sent. Ask the owner whether to try again."), not as a decline: the owner may only have missed the box. Under its Full access settings Codex answers a form with no fields by `accept, {}` on its own, so a form with
  nothing to fill in would let it approve the write for the owner. The field must have no default: the SDK copies a
  schema default into an accepted answer that left the field out, which would turn `accept, {}` into `approve: true`.
  The check applies on both paths, so Claude's form shows a checkbox too.
- **A session belongs to one caller on one listener.** One process serves the public socket, the tailnet socket and the
  LAN listener, with one session store. The SDK binds a session to the first `NameIdentifier` claim of the principal
  that opened it (type, value and issuer) and answers 403 to any other. `SessionBinding` (in `CallerAuth.cs`) gives
  every principal exactly one such claim, naming its listener: the tailnet login (lower-cased, since logins match
  ignoring case), the public connector token's subject, the public access token, or the LAN token. A principal whose
  claim names another listener than the one the request came in on is refused with 403 before the SDK sees it. So a
  session opened on one listener, or by one caller, is refused on every other, for POST, GET and DELETE alike.
- **Idle limits are set, not left to the SDK.** A session idle for 30 minutes is dropped (`McpHost.IdleTimeout`; the
  SDK's default is 2 hours), and at most 200 idle sessions are kept (`McpHost.MaxIdleSessions`; the default is 10,000),
  the oldest dropped first. One owner's clients hold a handful of sessions; the cap only bounds a client that opens
  sessions and leaves them. The SDK marks both settings obsolete (diagnostic MCP9006, a "back-compat escape hatch"),
  which is what they are here, so `McpHost` sets them inside a pragma.
- **A held stream gets a keep-alive.** The SDK writes nothing on the `tools/call` stream while the owner reads the
  form, nor on a session's GET stream until it has a message for it, and Cloudflare closes a quiet response at about
  100 seconds. `SseKeepAliveStream` writes an SSE comment on a held MCP stream, POST or GET, on `/mcp` or `/mcp/` in any
  case, after 25 quiet seconds (`McpHost.KeepAlive`), between events and never inside one. The GET stream needs it as
  much as the form's: the SDK lets a session open its GET stream only once, and answers every later GET on that
  session with 400 ("This server does not support multiple GET requests"). With this SDK, a lost GET stream means the
  client must start a new session. The interval is a constant, not a setting: nothing gains from tuning it, and a new
  setting would be one more name to document.
- **A form approved after its stream was cut sends nothing, once the server has seen the request end.** On a session the tool waits on the session, not on the
  request, so a cut stream does not stop it. If the client still shows the form and the owner accepts, the answer
  arrives on a POST of its own. Without a guard the write would run and its result would have nowhere to go; the model
  would see a failed call and might retry, so the owner could approve the same change twice. `WriteApproval` checks
  that the `tools/call` request is still there (through `IHttpContextAccessor`; the tool waits for the answer on that
  request's flow). If it has ended or been aborted, nothing is sent, and the audit log says
  `not sent: approved by form after its request was gone`. An approved write can still wait up to 30 seconds for a turn
  at the console (`ConsoleTransport.MaxInFlight` requests at once, from every call), so the request's `RequestAborted`
  is linked into that wait and checked once more just before the write is handed to the HTTP client. A request that
  ends in that time sends nothing, and the audit line says `-> not sent: its request had ended`. After that check the
  write goes out: if no connection to the console is open, the client opens one first (a TCP connect and the TLS
  handshake), and a request that ends during it no longer stops the write. Nor can a cut once the console has the
  write take it back: the write stands, and the audit line has the console's status. Either way it is the write the
  owner approved, sent once; the client only misses its result.

## What it costs

- **The server is no longer stateless for every client.** It assumes one process: sessions live in that process's
  memory, and a second replica behind a load balancer would answer 404 to sessions the other one opened. That holds
  today (one container), and the deploy bundle runs one.
- **A restart drops every session.** The next request from a session client gets 404 with JSON-RPC error -32001,
  "Session not found", and the client must initialize again. Fleet deploys restart the server. Whether Claude Code,
  claude.ai and Codex all initialize again after this 404 is still to be checked live; Claude is unaffected on
  2026-07-28, where there is no session.
- **The LAN binding is weak.** Every holder of `MCP_LAN_ACCESS_TOKEN` is the same caller, so one LAN client that learns
  another's session id can use that session. The same holds for `MCP_ACCESS_TOKEN` on the public side. Connector
  tokens bind to the owner's subject, shared by every client the owner connected. The binding keeps listeners and
  people apart, not one client of the same caller from another.
- **Sessions with an open GET stream are never idle**, so neither limit bounds them. Only a caller who is allowed in
  can open one.
- **The idle-session cap is for the whole process, not per caller.** The 200 idle sessions are counted across every
  listener and caller, and sessions holding a GET stream are not counted. At the cap, a new `initialize` drops the
  least recently used idle session, whoever owns it. So a caller who is allowed in can, by opening sessions and leaving
  them, push out another client's idle session (that client then gets 404 and starts a new one). Only authenticated
  callers can do this; it is a known limit, accepted because every caller here is the owner's. An `initialize` that
  fails (for example with -32022, a revision the SDK refuses on a session) still leaves a session behind, which counts
  until it idles out.
- **"Sends nothing" holds once the server has seen the request end, and only until the write is handed to the HTTP
  client.** The cut-stream guard and the console-queue check act when the `tools/call` request is over or aborted on
  the server; a request that ends while the connection to the console opens, or later, no longer stops the write (see
  the guard above). A client or proxy that keeps reading a response
  nobody will show (the form's stream dropped from view, but the connection still drained) keeps the request alive,
  and an approved answer then runs the write.
- **A cut GET stream cannot be reopened.** The keep-alive stops an idle cut, but a GET stream lost any other way (a
  network change, a proxy restart) leaves the session unable to open another: every later GET gets 400. The client
  must start a new session. How Codex takes that 400 is still to be checked live.
- **A non-`initialize` request at an earlier revision with no session id now gets 400** instead of being served
  statelessly. No real client sends one.
- **The tool list still cannot change** (ADR 0002). Session clients could be told of a change, but 2026-07-28 clients
  have no session to tell, so there is still no `list_changed`.
- **Still no proof a person answered.** A modified client can send `approve: true` itself. That was already so for
  Claude. The required field defeats a client that answers forms by itself, and the audit line names the client.

## Still to check live

- Codex initializing again after a 404 on a stale `Mcp-Session-Id`.
- Codex showing the form again after its stream was cut.
- What Codex does after a 400 on GET (a session whose GET stream was lost): whether it starts a new session.
- What each Codex approval mode does with the required `approve` form, as read from 0.174.0's source: with
  `on-request` or `untrusted` it waits for a person; with `never` in a sandbox the tool call is refused before any form;
  in Full access the form is shown only where the client takes form input (the terminal UI declines it); `codex exec`
  cancels it. No mode answers `approve: true` on its own.
- Codex's own tool-call timeout (reportedly 60 s by default) does not cancel the call while the owner reads the form.
- Codex takes the form's request id as a string (a GUID), not only a number.
- The real idle cut through cloudflared and Tailscale Funnel, and that an SSE comment resets both. In both, cut the
  stream while the form is open, approve it, and check the audit line says `not sent`.
- Claude Code over the tailnet logs `via mrtr`. If it is on an older revision it moves to sessions (`via elicit`)
  without anyone noticing.
- How the `approve` field looks in claude.ai, and in the Codex TUI (a True/False choice, from its source), IDE
  extension and app.
