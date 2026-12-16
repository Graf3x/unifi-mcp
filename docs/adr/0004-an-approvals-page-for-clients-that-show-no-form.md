---
status: accepted
---

# An approvals page for clients that show no form

A write needs the owner's yes on a confirmation form that the client shows (ADR 0003). The server can ask only a client
that declares form elicitation, and it believes the declaration. On 2026-12-15 two hosted Claude Code clients declared it
and showed nothing: one answered `cancel` by itself, the other never answered. Nothing unsafe happened, but the owner could
not approve any write, and the confirm fallback did not apply, because it is only for clients that declare no form.

## The decision

- **The owner approves on the server.** `/approvals` on the public listener lists the changes that wait, each shown whole
  with the same text as the form. It takes the `unifi.auth` cookie only, checked against the owner list on every use, and a
  decision only from its own origin. No access token opens it.
- **Every change a signed-in client asks for is listed when it is asked, not when the form fails.** A client that never
  answers gets no further reply from the server, so there is no later moment to list it.
- **The page records a yes; it sends nothing.** The same call made again takes the approval and runs. The result then
  reaches the model and the owner in the conversation, and the request goes through the same checks as any other write.
- **An approval is bound and single use.** It names the tool, the request, the arguments (byte for byte, less `confirm`),
  the caller's binding and the login. It lapses 10 minutes after it is given, on the monotonic clock. Asking again does not
  stretch it. Using it ends every form that showed the change, and an approval on a form takes the change off the page with
  its other forms, so one change is never sent twice. A decline on the page ends those forms at once.
- **On a session, a decision on the page releases the call that waits for the form.** The form is withdrawn.
- **Only a client signed in to the connector has the page.** Its token names the same subject as the owner's cookie. A
  tailnet login, the LAN token and `MCP_ACCESS_TOKEN` name nobody who can sign in on the page, and matching them by email
  would join two listeners that are kept apart.

## Rejected

- **Accepting `confirm` after a cancel, or reading a fast cancel as "could not show it".** Either lets the model approve its
  own write.
- **A longer wait.** The 2026-07-28 path does not wait at all, and the 120 seconds one client gave up after were its own.
- **Sending the change from the page.** The model would not see the result, and could ask for the same change again.
- **A secret link.** The model would hold it.

## Consequences

- Changes and approvals live in memory; a restart forgets them. An owner's page holds 50. Past that a new change is not
  listed, because dropping an old one could lose a yes. A client with the form still gets it, and the change is kept off the
  page, so a later approval there ends that form too. Past 500 open changes no form goes out.
- An approval belongs to the sign-in, not to one app. Another app signed in by the same owner that asks for exactly the same
  change can use it. The owner approved that change, and it is still sent once.
- An approval is used up when the write starts, not when it succeeds. If the call ends before the console is asked, nothing
  is sent and the owner must approve again. The other order could send a change twice.
- A form that comes back declined or cancelled does not undo an approval on the page: the server cannot tell the owner's no
  from one the client gave by itself. The answer tells the model the approval stands, and the owner can take it back.
- The model must repeat the call exactly. If it alters anything, the owner sees a new change to approve.
- An AI that controls the browser the owner is signed in with can click Approve. The server cannot tell; the README warns.
