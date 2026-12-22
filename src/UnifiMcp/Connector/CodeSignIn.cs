using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;

namespace UnifiMcp;

/// <summary>
/// The one-time codes of MCP_SIGNIN=code: ten digits, valid for <see cref="Lifetime"/>, good for one sign-in. At most two
/// are live: the one the sign-in page writes to the log for whoever asks, and the one the setup page gives the owner, which
/// anonymous traffic can neither ask for nor easily end. A caller gets <see cref="MaxAttempts"/> wrong guesses at a code, so
/// one caller cannot take it from another; a code is thrown away only after <see cref="MaxTotalAttempts"/> from all callers
/// (<see cref="MaxSetupAttempts"/> for the setup page's). With the hourly caps on new codes, guessing stays hopeless however
/// many addresses an attacker uses. In memory only: a restart forgets it.
/// </summary>
public sealed class SignInCodes(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int MaxAttempts = 5;
    public const int MaxTotalAttempts = 100;
    public const int MaxCodesPerHour = 10;
    public const int MaxSetupAttempts = 1000;
    public const int MaxSetupCodesPerHour = 20;

    private readonly Lock _lock = new();
    private readonly Slot _page = new(MaxTotalAttempts, MaxCodesPerHour);
    private readonly Slot _setup = new(MaxSetupAttempts, MaxSetupCodesPerHour);

    public sealed record Active(string Code, DateTimeOffset ExpiresAt);

    /// <summary>The sign-in page's live code, or a new one; null when <see cref="MaxCodesPerHour"/> were issued in the last hour.</summary>
    public Active? Current()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            return _page.Live(now) ?? _page.Issue(now);
        }
    }

    /// <summary>
    /// The setup page's live code, or a new one; null when none is live and <see cref="MaxSetupCodesPerHour"/> were issued in
    /// the last hour. A code some caller has no tries left at is replaced: that caller may be the owner.
    /// </summary>
    public Active? CurrentForSetup()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            var live = _setup.Live(now);
            return live is not null && !_setup.AnyoneShutOut ? live : _setup.Issue(now) ?? live;
        }
    }

    /// <summary>A live code, the setup page's own first, if there is one; never issues a new one (the setup page waits with this).</summary>
    public Active? Peek()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            return _setup.Live(now) ?? _page.Live(now);
        }
    }

    /// <summary>
    /// True once for a live code (spaces and the dash are ignored), which ends both. A wrong guess counts against
    /// <paramref name="caller"/> (<see cref="OAuthEndpoints.ClientBucket"/>) at each live code; a caller with no tries left is
    /// refused even the right one, and adds nothing more to the total.
    /// </summary>
    public bool TryRedeem(string? presented, string caller)
    {
        var digits = Encoding.ASCII.GetBytes(new string((presented ?? "").Where(char.IsAsciiDigit).ToArray()));
        lock (_lock)
        {
            var now = time.GetUtcNow();
            // No short cut: a wrong guess counts at both, and the time taken does not say which one a right guess met.
            if (!(_page.Matches(digits, caller, now) | _setup.Matches(digits, caller, now))) return false;
            _page.Retire();
            _setup.Retire();
            return true;
        }
    }

    /// <summary>One live code with its tries and its hourly allowance. Used under the lock only.</summary>
    private sealed class Slot(int maxTotal, int maxPerHour)
    {
        private readonly Queue<DateTimeOffset> _issued = new();
        /// <summary>Wrong tries by caller. Every entry took a counted try, so there are never more than the total allows.</summary>
        private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
        private Active? _live;
        private int _total;

        public bool AnyoneShutOut => _failures.Values.Any(n => n >= MaxAttempts);

        public Active? Live(DateTimeOffset now)
        {
            if (_live is not null && now >= _live.ExpiresAt) Retire();
            return _live;
        }

        /// <summary>A new code in place of the live one; null (and the live one kept) when the hour's allowance is used up.</summary>
        public Active? Issue(DateTimeOffset now)
        {
            while (_issued.Count > 0 && now - _issued.Peek() >= TimeSpan.FromHours(1)) _issued.Dequeue();
            if (_issued.Count >= maxPerHour) return null;
            Retire();
            _issued.Enqueue(now);
            return _live = new(string.Create(CultureInfo.InvariantCulture, $"{RandomNumberGenerator.GetInt32(100_000):D5}-{RandomNumberGenerator.GetInt32(100_000):D5}"), now + Lifetime);
        }

        public bool Matches(byte[] digits, string caller, DateTimeOffset now)
        {
            if (Live(now) is not { } live) return false;
            var failures = _failures.GetValueOrDefault(caller);
            if (failures >= MaxAttempts) return false;
            if (CryptographicOperations.FixedTimeEquals(digits, Encoding.ASCII.GetBytes(live.Code.Replace("-", "", StringComparison.Ordinal)))) return true;
            _failures[caller] = failures + 1;
            if (++_total >= maxTotal) Retire();
            return false;
        }

        public void Retire()
        {
            _live = null;
            _failures.Clear();
            _total = 0;
        }
    }
}

/// <summary>
/// The owner's sign-in page in code mode: GET writes the live code to the server log (never to the page), POST takes it
/// and issues the same <c>unifi.auth</c> cookie Google sign-in does, for a fixed owner identity.
/// </summary>
public static class CodeSignIn
{
    public const string Path = "/signin-code";
    /// <summary>The subject every code sign-in shares: there is one owner, whoever can read the log.</summary>
    public const string Subject = "owner";
    public const string Label = "the owner (signed in with a code)";
    public const string RateLimitPolicy = "signin-code";
    private const string MethodClaim = "signin";
    private const string LogCategory = "UnifiMcp.SignIn";

    public static void Map(WebApplication app)
    {
        app.MapGet(Path, async Task<IResult> (HttpContext http, SignInCodes codes, Settings settings, ILoggerFactory lf) =>
            {
                var returnUrl = LocalReturnUrl(http.Request.Query["returnUrl"].ToString());
                var log = lf.CreateLogger(LogCategory);
                if (codes.Current() is not { } active)
                {
                    log.LogWarning("No new sign-in code: {Max} were issued in the last hour (from {Ip})", SignInCodes.MaxCodesPerHour, OAuthEndpoints.ClientIp(http));
                    await Pages.WriteAsync(http.Response, StatusCodes.Status429TooManyRequests,
                        // Still with the form: the setup page has codes of its own, and this is where they are typed.
                        FormPage(returnUrl, "Too many sign-in codes were asked for in the last hour. Try again later, or enter a code from the server's setup page."));
                    return Results.Empty;
                }
                // The one place the code appears: whoever can read this log is the owner.
                log.LogWarning("Sign-in code {Code} for {Url}: one use, valid until {Expires} UTC (asked from {Ip})", active.Code,
                    new Uri(settings.PublicBaseUrl!, Path), active.ExpiresAt.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture), OAuthEndpoints.ClientIp(http));
                await Pages.WriteAsync(http.Response, StatusCodes.Status200OK, FormPage(returnUrl, null));
                return Results.Empty;
            })
            .RequireRateLimiting(RateLimitPolicy).ExcludeFromDescription();

        app.MapPost(Path, async Task<IResult> (HttpContext http, SignInCodes codes, ILoggerFactory lf, CancellationToken ct) =>
            {
                if (!http.Request.HasFormContentType) return Results.StatusCode(StatusCodes.Status400BadRequest);
                var form = await http.Request.ReadFormAsync(ct);
                var returnUrl = LocalReturnUrl(form["returnUrl"].ToString());
                var log = lf.CreateLogger(LogCategory);
                if (!codes.TryRedeem(form["code"].ToString(), OAuthEndpoints.ClientBucket(http)))
                {
                    log.LogWarning("Code sign-in refused from {Ip}", OAuthEndpoints.ClientIp(http));
                    await Pages.WriteAsync(http.Response, StatusCodes.Status400BadRequest, FormPage(returnUrl,
                        $"That code isn't right, or it was used or has expired. Reload this page and use the code the server log shows now. After {SignInCodes.MaxAttempts} wrong tries you need another code: get one on the setup page, or wait until this one expires."));
                    return Results.Empty;
                }

                var identity = new ClaimsIdentity([new Claim("sub", Subject), new Claim("name", Label), new Claim(MethodClaim, "code")],
                    GoogleSignIn.CookieScheme, "name", null);
                await http.SignInAsync(GoogleSignIn.CookieScheme, new ClaimsPrincipal(identity));
                log.LogInformation("Code sign-in from {Ip}", OAuthEndpoints.ClientIp(http));
                http.Response.StatusCode = StatusCodes.Status303SeeOther;
                http.Response.Headers.Location = returnUrl;
                http.Response.Headers.CacheControl = "no-store";
                return Results.Empty;
            })
            .RequireRateLimiting(RateLimitPolicy).ExcludeFromDescription();
    }

    /// <summary>A path on this server, or /connections: never another host (no scheme, no "//" or "/\" start, no control characters).</summary>
    internal static string LocalReturnUrl(string? url) =>
        url is { Length: > 0 } u && u[0] == '/' && (u.Length == 1 || (u[1] != '/' && u[1] != '\\')) && !u.Any(char.IsControl)
            ? u : "/connections";

    private static string FormPage(string returnUrl, string? error)
    {
        var problem = error is null ? "" : $"<p><b>{Pages.Encode(error)}</b></p>";
        var body = $"""
            <h1>Sign in to UniFi Network</h1>
            {problem}
            <p>Enter the sign-in code from the server's setup page or its log. It looks like <code>01234-56789</code>, works once,
            and expires after {(int)SignInCodes.Lifetime.TotalMinutes} minutes. With Docker Compose: <code>docker compose logs unifi-mcp</code>.</p>
            <form method="post" action="{Path}">
              <input type="hidden" name="returnUrl" value="{Pages.Encode(returnUrl)}">
              <input name="code" inputmode="numeric" autocomplete="one-time-code" required autofocus>
              <button type="submit">Sign in</button>
            </form>
            """;
        return Pages.Html("Sign in", body);
    }
}
