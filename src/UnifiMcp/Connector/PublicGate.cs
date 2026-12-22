using Microsoft.AspNetCore.Http.Features;

namespace UnifiMcp;

/// <summary>
/// Keeps the listeners apart. Runs before authentication: an unknown listener is refused outright, a public
/// request never carries the Tailscale header on to the tailnet handler, and each listener only reaches the paths
/// <see cref="RouteTable"/> gives it; anything else is a 404. On the public listener it also settles, once, which host the
/// caller asked for and who the caller is, from the headers only the configured ingress can set, and caps the body of
/// every request but the MCP endpoint's.
/// </summary>
public sealed class PublicGate(RequestDelegate next, Settings settings, ConnectorState state)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        var capped = false;
        switch (ctx.ListenerOf())
        {
            case Listener.Unknown:
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;

            case Listener.Public:
            {
                var (host, caller) = Ingress(ctx.Request);
                ctx.Items[CallerKey] = caller;
                // With no PublicBaseUrl there is nothing to compare against; the 503 below answers instead.
                if (settings.PublicBaseUrl is { } baseUrl)
                {
                    if (!HostMatches(host, baseUrl))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                        return;
                    }
                    // The match forgives case and an explicit default port; the URLs this side builds from the host (the
                    // SDK's resource_metadata challenge, the metadata documents) must not echo either.
                    ctx.Request.Host = baseUrl.IsDefaultPort ? new HostString(baseUrl.Host) : new HostString(baseUrl.Host, baseUrl.Port);
                }
                ctx.Request.Headers.Remove(CallerPolicy.LoginHeader);
                // cloudflared and tailscaled terminate TLS and reach the socket over plain http; every URL this side builds
                // (the resource_metadata challenge, redirects) must name the public https address.
                ctx.Request.Scheme = Uri.UriSchemeHttps;
                if (!state.Ready)
                {
                    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    ctx.Response.ContentType = "text/plain; charset=utf-8";
                    await ctx.Response.WriteAsync("The connector isn't set up yet.");
                    return;
                }
                if (!RouteTable.Serves(Listener.Public, ctx.Request.Path))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                capped = CapBody(ctx);
                break;
            }

            case Listener.Setup:
                // The setup listener serves the setup page and nothing else: no MCP, no OAuth, no sign-in pages.
                if (!RouteTable.Serves(Listener.Setup, ctx.Request.Path))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!SetupPage.HostAllowed(ctx.Request.Host))
                {
                    ctx.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                    ctx.Response.ContentType = "text/plain; charset=utf-8";
                    await ctx.Response.WriteAsync("Open the setup page as localhost or by IP address, from the link in the server's log.");
                    return;
                }
                ctx.Request.Headers.Remove(CallerPolicy.LoginHeader);
                break;

            case Listener.Lan:
                // Token-only: the MCP endpoint and the health check, nothing else. The Tailscale header means nothing here.
                if (!RouteTable.Serves(Listener.Lan, ctx.Request.Path))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                ctx.Request.Headers.Remove(CallerPolicy.LoginHeader);
                break;

            case Listener.Tailnet:
                // The MCP endpoint, the health check and the icons: none of the public side's OAuth, metadata or sign-in.
                if (!RouteTable.Serves(Listener.Tailnet, ctx.Request.Path))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                break;
        }
        try
        {
            await next(ctx);
        }
        catch (Exception e) when (capped && !ctx.Response.HasStarted
            && e is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } or InvalidDataException)
        {
            // The cap, met when a route read its form: a declared length over it is refused unread, a chunked body as
            // soon as it proves larger. The form reader has limits of its own (1,024 values, for one) and can meet one
            // first, in the part of a chunked body that has arrived. The answer is a bare 413, never an unhandled exception.
            ctx.Response.Clear();
            ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        }
    }

    /// <summary>
    /// The most a public request outside <c>/mcp</c> may send. Anyone may post to these routes before any sign-in, and
    /// the server's default would let each request buffer about 30 MB. The largest honest body is the consent form, which
    /// carries the signed request back (the client's redirect and state): a few KB. Registration reads less still
    /// (<see cref="OAuthEndpoints.MaxRegistrationBytes"/>) and answers for itself.
    /// </summary>
    internal const int MaxPublicBodyBytes = 64 * 1024;

    /// <summary>
    /// Sets <see cref="MaxPublicBodyBytes"/> on a public request to anything but the MCP endpoint, whose limit stays the
    /// server's own. False where there is nothing to set: on <c>/mcp</c>, and on a test server, which has no limit.
    /// </summary>
    private static bool CapBody(HttpContext ctx)
    {
        if (SessionBinding.IsMcp(ctx.Request.Path)) return false;
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is not { IsReadOnly: false } body) return false;
        body.MaxRequestBodySize = MaxPublicBodyBytes;
        return true;
    }

    /// <summary>Where <see cref="OAuthEndpoints.ClientIp"/> finds the public caller's address, set once per request here.</summary>
    internal const string CallerKey = "UnifiMcp.PublicCaller";

    /// <summary>The caller's label when the ingress vouches for no address: one shared rate-limit bucket, and named so in the log.</summary>
    internal const string Unverified = "unverified";

    /// <summary>
    /// The host the caller asked for and the caller's address, from the headers the configured ingress sets and the client
    /// can't. Under Funnel, tailscaled's HTTP proxy (ipn/ipnlocal/serve.go, ReverseProxy in Rewrite mode) strips a
    /// client's X-Forwarded-* and sets X-Forwarded-Host to the name asked for and X-Forwarded-For to the source on every
    /// request it proxies, from the internet or from a tailnet device that reached the same name over MagicDNS; it sends
    /// Host: localhost to a unix: target. So the host is X-Forwarded-Host and nothing else: a request without it did not
    /// come through that proxy, and gets 421 whatever its Host says. Tailscale-Funnel-Request, which only internet
    /// requests carry, gates nothing: a tailnet caller reaches only the public routes, and loses its login header on the
    /// way in like anyone else. tailscaled passes CF-Connecting-IP through untouched, so under Funnel that header is the
    /// client's own. Cloudflare sets CF-Connecting-IP and passes a client's X-Forwarded-* through, so on that route those
    /// mean nothing. On either route the caller is one address, written canonically; anything else (a repeated header,
    /// which arrives comma-joined, or garbage) is <see cref="Unverified"/>, never a bucket of its own.
    /// </summary>
    private (HostString Host, string Caller) Ingress(HttpRequest request)
    {
        if (!settings.PublicViaFunnel)
            return (request.Host, Address(request.Headers["CF-Connecting-IP"].ToString()));
        return (new HostString(request.Headers["X-Forwarded-Host"].ToString()), Address(request.Headers["X-Forwarded-For"].ToString()));
    }

    /// <summary>One address, written canonically, or <see cref="Unverified"/> for anything else (a list, garbage, nothing).</summary>
    private static string Address(string value) =>
        System.Net.IPAddress.TryParse(value, out var address) ? address.ToString() : Unverified;

    /// <summary>
    /// The same name, ignoring case, on the same effective port: a port that is there must be a number equal to the
    /// base URL's, and none means the scheme's default. HostString.Port is null both for no port and for one that is not
    /// a number, so the text decides which.
    /// </summary>
    private static bool HostMatches(HostString host, Uri baseUrl)
    {
        if (!string.Equals(host.Host, baseUrl.Host, StringComparison.OrdinalIgnoreCase)) return false;
        var value = host.Value ?? "";
        // A port follows the last colon, unless that colon is inside an IPv6 literal's brackets.
        var hasPort = value.LastIndexOf(':') > value.LastIndexOf(']');
        return hasPort ? host.Port == baseUrl.Port : baseUrl.IsDefaultPort;
    }
}
