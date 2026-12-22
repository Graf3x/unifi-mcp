---
status: accepted
---

# A route to claude.ai without a domain

Claude's connector servers must reach the server over HTTPS from the internet. Guide 2 does that with a Cloudflare
tunnel, which needs a domain on Cloudflare. This note weighs a route without one, so the owner can decide before any of
it ships.

## The candidate: Tailscale Funnel to the public socket

`tailscale funnel` on the host publishes one local target at `https://<machine>.<tailnet>.ts.net` on port 443. Pointed
at `run-public/public.sock`, it would stand in for the `cloudflared` container: `MCP_PUBLIC_BASE_URL` becomes the
`ts.net` address, and nothing else on the server changes. It needs a free Tailscale account, MagicDNS and HTTPS turned
on for the tailnet, and the `funnel` node attribute in the tailnet policy (`tailscale funnel` offers to add the last two).

What the internet reaches is the same as with the Cloudflare tunnel: the public socket's routes and nothing else
(`RouteTable`), behind the same sign-in. Anyone can load the sign-in page and register a client; a client gets tokens
only after the owner signs in with a code or a listed Google account. A caller gets 5 wrong tries at a code, and 100
from all callers together end it; the sign-in page makes at most 10 codes an hour. The setup page has a code of its own,
outside those limits (20 an hour, ended by 1,000 wrong tries), so strangers who use up the first kind do not lock the
owner out while that page is on. The tailnet socket and the setup page stay off the internet either way.

## How it differs from the Cloudflare tunnel

- **Better: nobody in the middle reads the traffic.** Tailscale's relay passes TLS through, and the certificate's key
  stays on the host. Cloudflare ends TLS at its edge and sees every request and answer, tool results included.
- **Better: fewer accounts.** No domain and no Cloudflare account. Many self-hosters already run Tailscale.
- **Worse: no edge in front.** Cloudflare can absorb floods and apply rate limits before a request reaches the host
  (guide 2 already asks for no challenge or WAF rule on the hostname, since Claude's servers cannot pass one). With
  Funnel, every request reaches the server, and its own limits are all there is: rate limits on authorize, consent, code
  sign-in, registration and token requests, 64 KB for the body of any public request but `/mcp`'s, and at most 1,000 registrations
  that were never used. The ceiling on a code's wrong tries, the hourly number of codes and the registrations are counted
  over all callers. The rate limits stay per caller: tailscaled's
  HTTP proxy strips a client's `X-Forwarded-*` and sends every request it proxies with `Host: localhost`, the name in
  `X-Forwarded-Host` and the source in `X-Forwarded-For`, whether it came from the internet or from a tailnet device
  that reached the same name over MagicDNS. Only an internet request also carries `Tailscale-Funnel-Request: ?1`. With
  a ts.net `MCP_PUBLIC_BASE_URL` the server takes the host from `X-Forwarded-Host` alone (a request without it gets
  421, whatever its `Host`) and the caller from `X-Forwarded-For`, and never `CF-Connecting-IP`, which Funnel passes
  through from the client. The Funnel header gates nothing: a tailnet caller reaches only the public routes, and the
  public listener drops its `Tailscale-User-Login` as it does anyone's. On the Cloudflare route it is the other way
  round. On either route a caller means an IPv4 address or an IPv6 /64, since one
  subscriber usually holds a whole /64 and could otherwise take a fresh limit per request; the log keeps the full
  address.
- **Worse: the name says whose it is.** The address carries the machine and tailnet names, and like every public
  certificate it is listed in Certificate Transparency logs, so it can be found. A Cloudflare hostname is also logged,
  but it is a name you choose.
- **Worse: beta, with limits.** Tailscale calls Funnel beta and applies bandwidth limits it does not publish. Tool
  answers are small, so this matters little, but it is outside our control.
- **Worse: the wrong socket is one word away.** This is the real risk. `run/mcp.sock` admits a caller on the
  `Tailscale-User-Login` header. Funnel requests carry no identity headers, and Tailscale documents stripping a
  client's own copy for tailnet requests, not for Funnel ones. Funnel pointed at `mcp.sock`, or a `tailscale serve`
  of `mcp.sock` on port 443 that Funnel is then turned on for, could let anyone on the internet send an allowed login.
  The guide must name `run-public/public.sock` and port 443 only, and say why. `mcp.sock` on port 7420, as guide 3
  serves it, cannot be funnelled: Funnel takes only 443, 8443 and 10000. As a second line, `/healthz` names the
  listener it came in on, and the setup page's tunnel check fails when the public address reaches the tailnet one.
- **To check: the setup page's tunnel check.** It fetches the public `/healthz`. Inside the container the `ts.net` name
  may resolve through the internet as intended, but on a host that uses MagicDNS it could go over the tailnet instead.
  That request is answered too, so a pass does not prove Funnel works. The guide should ask for one test from a phone
  off Wi-Fi and off Tailscale.

## Routes ruled out

- **The plain-HTTP LAN listener.** claude.ai cannot reach a LAN address, and a port forward to it would put a bearer
  token on the internet over plain HTTP.
- **A port forward with a certificate of your own.** It needs a domain anyway, and an open inbound port.
- **Cloudflare quick tunnels (`trycloudflare.com`).** No account or domain, but a new random hostname on every start,
  so `MCP_PUBLIC_BASE_URL` and the connector break each time; Cloudflare offers them for testing only.
- **Other tunnel services.** Each adds an account and a party that ends TLS, like Cloudflare, without Funnel's gain.

## Recommendation

Offer Funnel as a second way through guide 2, after the Cloudflare tunnel, with its own Compose file (no `cloudflared`)
and the warning above. Keep Cloudflare first: it is the route with an edge in front, and the one the owner runs.

Accepted by the owner on 2026-11-28, for 0.13.
