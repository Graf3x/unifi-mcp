# unifi-mcp

An MCP server that lets an MCP client, such as Claude or OpenAI's Codex, read one home UniFi Network console, and with the owner's leave change it. The public side acts as an OAuth authorization server so a client can connect as a custom connector. Codex connects on MCP 2025-06-18 with the initialize handshake, gets a session, and the owner's form reaches it as elicitation/create (ADR 0003).

## Console

**Site**:
One network managed by the console. It can be named by its id, its name, or its internal name. An id always wins; a name or internal name that more than one site has names none of them. A write looks a name up again each time, since a renamed site's old name can pass to another.
_Avoid_: network (a site holds many networks), location

**Integration API**:
The console's official, documented API. Everything the server changes goes through it.

**API document**:
The OpenAPI description of the Integration API for one UniFi Network version. The server bundles one for each contract, from 10.0.162 up, and uses the one that fits the console: the operations it offers are the ones that document lists. Each bundled document is an official copy or a community copy.
_Avoid_: spec, schema

**Operation**:
One call of the Integration API as an API document lists it, a read or a write. Its name is its tool name.

**Contract**:
What an API document promises, without its prose: its operations and the shapes of their requests and answers. Several UniFi Network versions often share one, and then the bundle keeps one document for all of them; it also changes inside a patch series, so all three parts of a version count.
_Avoid_: API version (a contract has no version of its own)

**Official copy**, **community copy**:
Where a bundled document came from: Ubiquiti's own site, or a community mirror of the documents consoles carry, pinned to a commit. Once Ubiquiti publishes an official copy and a maintainer takes it in with the intake tool, it replaces the community one in the next release; a running server only ever uses the documents built into it. A write only community copies have stays off until the owner names it.
_Avoid_: unofficial, third-party document

**Console version**:
The UniFi Network application version the console reports, as major.minor.patch; one without a patch cannot be read. It chooses the API document through the manifest's map of known console versions: an exact match picks the document that version maps to (console 10.1.80 gets document 10.1.84, the same contract), and otherwise the nearest lower known version decides. UNIFI_API_DOCUMENT can pin a document instead. The document chosen at startup gives the tool list and the write tools; a later reading moves describe, search and reads onto the document that fits it.
_Avoid_: firmware (UniFi OS and each device have their own), controller version

**Internal API**:
The undocumented API behind the console's own web interface. The server only reads from it, slowly and with short-lived caching, because it answers what the Integration API cannot.
_Avoid_: private API, legacy API

**Device reading**:
What the server makes of one device as the console reports it at one moment: whether it is online, its health, firmware and uplink, its ports and what is plugged into each. The summary, the device's own answer and its view all show the same reading.

**Online**:
The console reports the device as connected. Every other state (upgrading, adopting, heartbeat missed, …) counts as not online.
_Avoid_: up (a port is up), connected (a client is connected)

**Port flag**:
A problem a switch port shows: errors, flapping, half duplex or a slow link. A slow link depends on what the port can do at most, so only the device's own answer can raise it; the summary flags the rest.
_Avoid_: alert, warning

## Answers

**Step**:
One part of a composite tool's answer that reads from the console. When a step fails the answer says so and the rest still runs; when a read the tool cannot do without fails, there is no answer, only the reason.
_Avoid_: stage, check (a check is the setup page's)

**Budget**:
What one answer may ask of the console: a number of requests and bytes over all its steps, and a number of items per list. When it runs out the answer is a partial answer: it says so first, and how to narrow the question.
_Avoid_: quota, rate limit (the internal API's rate limit is a different thing)

## Access

**Listener**:
One way into the server, with its own callers and its own short list of what it serves: the public side (the connector, reached through the tunnel), the tailnet, the LAN, and the setup page. A request that doesn't come in through a known listener is refused.
_Avoid_: socket, port, side (except "the public side")

**Owner**:
The one person allowed to use the server: a listed Google address, or whoever holds the sign-in code.
_Avoid_: user, admin, account

**Write approval**:
The owner's yes to one change to the network, given for that change alone on a confirmation form that shows the whole change, by ticking its one field, approve, and accepting. An accept without approve ticked is a no. The form reaches a 2026-07-28 client in the tool's result, and a client that used the initialize handshake as an elicitation on its session (ADR 0003). A yes holds once, for that exact request and arguments, and lapses within minutes. On a session, the call that showed the form must still be open: a yes that arrives after the server has seen it end sends nothing. In a tool result, the yes comes back with a later call, carried by a token bound to that request, its arguments and its caller, which is spent when used. The server has only the client's word that the owner gave it: whoever controls the client can send a yes of their own. The owner can also give it on the approvals page, for a client that does not show the form. A change too big to show whole is refused, and so is any write from a client that has neither the form nor an approvals page, unless the owner turned on the confirm fallback. Not the same as consent, which lets a client connect at all.
_Avoid_: consent, permission, confirmation (except the form itself)

**Approvals page**:
The owner's page at `/approvals` on the public side, behind their sign-in, that lists the changes their signed-in clients asked for and did not get a yes for. A yes there is a write approval: it holds once, for that exact change, and the same call made again uses it. The page sends nothing to the console itself. Clients on the tailnet, the LAN or the fixed access token have none.
_Avoid_: pending writes, approval queue

**Enabled write**:
A write operation of the API document chosen at startup that has its own tool under the current settings: writes are on (UNIFI_ALLOW_WRITES), and the owner named it in UNIFI_WRITE_TOOLS, or set no such list and an official document has it (a write only community copies have stays off until named). A write that is not enabled has no tool at all, so nothing can call it; describing it still works. Each call to an enabled write still needs a write approval, unless the owner turned on the confirm fallback and the client cannot show the form.
_Avoid_: allowed write, active write

**Confirm fallback**:
The owner's opt-in (UNIFI_ALLOW_CONFIRM_FALLBACK) that lets a client without the form write when the model sends the tool's own name in `confirm`, which it can do on the first call: a preview comes only from a call without it. It is not a write approval: the model gives it in the same call it makes, so the model approves its own writes. Without the opt-in, such a client uses the approvals page if it has one, and is refused every write otherwise.
_Avoid_: preview approval, confirm approval

**Admission**:
The decision that an identity is the owner under the current settings. It is made again each time the identity is used, so changing the allowed addresses or the sign-in method ends access for anyone who no longer qualifies. An access token already issued is not looked at again: it works until it expires, within about an hour.
_Avoid_: authorization, allow-listing

**Client**:
An application that asks for access on the owner's behalf, such as Claude or Codex. It is identified by a registration or by a published metadata document.
_Avoid_: app, connector (the connector is this server's public side)

**Registration**:
A client that introduced itself to this server and was given an id. Registering alone grants nothing. It is kept while a consent, refresh token or code points at it; otherwise it is removed a day after registering if it was never used, or 30 days after its last use. At most 1,000 that were never used are kept; past that, a new one takes the place of the oldest.
_Avoid_: app registration, account

**Metadata document**:
A client's description of itself, published at the address it uses as its id. Its publisher vouches for it, so the owner is shown the publisher's host, not the name the document gives.
_Avoid_: manifest, client file

**Consent**:
The owner's standing approval of one client. It is given once and holds until it is withdrawn or its family is revoked. A client on the owner's own computer (a loopback redirect) is still asked about at every sign-in, and a yes there keeps the consent and family that stand.
_Avoid_: authorization, approval (a write approval is a different thing)

**Family**:
Every refresh token descended from one consent. A family is revoked as a whole, never token by token.
_Avoid_: chain, session

**Grant**:
A consent together with its family: what lets a client keep getting access tokens without the owner signing in again.
_Avoid_: connection, session

**Grant ledger**:
The record of every grant, and the rules that decide whether a grant still stands.

**Authorization code**:
A single-use proof that the owner just approved a client. The client exchanges it for its first tokens, which start in the family of the consent that issued the code, and only while that consent stands.

**Refresh token**:
A secret the client trades for a new access token and a new refresh token. Each one can be used once.

**Reuse**:
A refresh token presented after it was already used. It means the token leaked, so the whole family is revoked.
_Avoid_: replay

**Disconnect**:
The owner withdrawing a client's consent on the Connections page. It revokes the family, and the client has to be approved again. An access token the client already holds works until it expires.
_Avoid_: unlink, remove
