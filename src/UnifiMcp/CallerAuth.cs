using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace UnifiMcp;

public enum CallerDecision { Allow, DenyUntrustedTransport, DenyNoIdentity, DenyNotAllowed }

public enum CallerTransport { UnixSocket, LoopbackTcp, RemoteTcp }

/// <summary>
/// Who may call on the tailnet socket. In production the server listens only on a Unix socket; only
/// <c>tailscale serve</c> on the host connects to it, and it stamps the tailnet caller's login in
/// <c>Tailscale-User-Login</c>. TCP is refused (loopback can be enabled for local development) because anyone who
/// can reach a TCP port could forge that header.
/// </summary>
public static class CallerPolicy
{
    public const string LoginHeader = "Tailscale-User-Login";

    public static CallerTransport TransportOf(IPAddress? remote) =>
        remote is null ? CallerTransport.UnixSocket
        : IPAddress.IsLoopback(remote) ? CallerTransport.LoopbackTcp
        : CallerTransport.RemoteTcp;

    public static CallerDecision Evaluate(CallerTransport transport, string? login, IReadOnlyCollection<string> allowed, bool allowLoopback)
    {
        var trusted = transport == CallerTransport.UnixSocket || (transport == CallerTransport.LoopbackTcp && allowLoopback);
        if (!trusted) return CallerDecision.DenyUntrustedTransport;
        if (string.IsNullOrWhiteSpace(login)) return CallerDecision.DenyNoIdentity;
        return allowed.Any(a => string.Equals(a.Trim(), login.Trim(), StringComparison.OrdinalIgnoreCase))
            ? CallerDecision.Allow
            : CallerDecision.DenyNotAllowed;
    }
}

/// <summary>
/// Refuses what only a browser sends: any Origin header, and POSTs that are not JSON. MCP clients send neither.
/// The public listener's browser pages (<see cref="RouteTable.IsBrowserPage"/>: OAuth, sign-in, metadata) are the
/// exception: a browser talks to them, so they accept the connector's own origin and form posts, and the setup page its
/// own origin.
/// </summary>
public static class RequestGuard
{
    /// <param name="selfOrigin">The request's own origin: the setup page's scripts call back to it.</param>
    public static int? Check(Listener listener, string path, string method, string? origin, string? contentType, string? publicOrigin,
        string? selfOrigin = null)
    {
        var media = contentType?.Split(';')[0].Trim();
        if (listener == Listener.Setup)
        {
            if (!string.IsNullOrEmpty(origin) && !string.Equals(origin, selfOrigin, StringComparison.OrdinalIgnoreCase))
                return StatusCodes.Status403Forbidden;
            if (HttpMethods.IsPost(method) && !string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase))
                return StatusCodes.Status415UnsupportedMediaType;
            return null;
        }
        var browserPage = listener == Listener.Public && RouteTable.IsBrowserPage(new PathString(path));
        if (!browserPage)
        {
            if (!string.IsNullOrEmpty(origin)) return StatusCodes.Status403Forbidden;
            if (HttpMethods.IsPost(method) && !string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase))
                return StatusCodes.Status415UnsupportedMediaType;
            return null;
        }

        if (!string.IsNullOrEmpty(origin) && !string.Equals(origin, publicOrigin, StringComparison.OrdinalIgnoreCase))
            return StatusCodes.Status403Forbidden;
        if (HttpMethods.IsPost(method)
            && !string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(media, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return StatusCodes.Status415UnsupportedMediaType;
        return null;
    }
}

/// <summary>
/// The bearer scheme of a connector that is not configured (no JWT scheme is registered then): never authenticates,
/// challenges 401. The public listener answers 503 before authentication in that state anyway.
/// </summary>
public sealed class PlaceholderBearerHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpBearer";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Turns <see cref="CallerPolicy"/> into ASP.NET authentication. Every refusal is a bare 403.
/// Authentication runs on every request, anonymous endpoints such as <c>/healthz</c> included, so a refusal is logged
/// only once an endpoint actually needs a caller: in the challenge or forbid step, never while authenticating.
/// </summary>
public sealed class TailscaleServeAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, Settings settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TailscaleServe";

    // A handler instance serves one request. The decision made while authenticating is the one a refusal reports: the
    // allow-list file is re-read on each use, so deciding again could disagree with the 403 being sent.
    private CallerDecision? _decision;

    private (CallerDecision Decision, string Login) Decide()
    {
        var login = Request.Headers[CallerPolicy.LoginHeader].ToString();
        var transport = CallerPolicy.TransportOf(Context.Connection.RemoteIpAddress);
        return (CallerPolicy.Evaluate(transport, login, settings.AllowedLogins(), settings.AllowLoopbackTcp), login);
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var (decision, login) = Decide();
        _decision = decision;
        // No login at all is an anonymous request, not a failed one: the container health check sends none.
        if (decision == CallerDecision.DenyNoIdentity) return Task.FromResult(AuthenticateResult.NoResult());
        if (decision != CallerDecision.Allow) return Task.FromResult(AuthenticateResult.Fail(decision.ToString()));

        // SPIKE: stateful MCP sessions bind to the first of NameIdentifier, sub or Upn (type, value and issuer), and refuse
        // a principal with none (403). The issuer names the listener, so a session minted here never matches another one's.
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, login.Trim()),
            new Claim(ClaimTypes.NameIdentifier, login.Trim(), ClaimValueTypes.String, "tailnet")], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) => RefuseAsync();

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) => RefuseAsync();

    private Task RefuseAsync()
    {
        var decision = _decision ?? Decide().Decision;
        if (decision != CallerDecision.Allow)
            Logger.LogWarning("Refused caller {Remote} ({Decision})", Context.Connection.RemoteIpAddress, decision);
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
