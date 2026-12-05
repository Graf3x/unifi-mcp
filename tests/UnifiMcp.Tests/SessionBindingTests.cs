using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace UnifiMcp.Tests;

/// <summary>
/// One process serves the public, tailnet and LAN listeners from one session store. A session opened on one listener, or
/// by one caller, is refused on every other (<see cref="SessionBinding"/>).
/// </summary>
public sealed class SessionBindingTests
{
    private const string LanToken = "lan-token-0123456789abcdef0123456789ab";
    private const string PublicToken = "public-token-0123456789abcdef01234567";
    private const string ListenerHeader = "X-Test-Listener";

    private static Listener ByHeader(HttpContext ctx) => ctx.Request.Headers[ListenerHeader].ToString() switch
    {
        "tailnet" => Listener.Tailnet,
        "lan" => Listener.Lan,
        _ => Listener.Public,
    };

    /// <summary>Every listener on, with every way in: the tailnet login, the LAN token, the public token and a connector token.</summary>
    private static Task<PublicHarness> StartAsync() =>
        PublicHarness.StartAsync(accessToken: PublicToken, listenerOf: ByHeader,
            settings: s => s with { LanListen = "http://0.0.0.0:7420", LanAccessToken = LanToken });

    public static TheoryData<string> Callers => ["tailnet", "lan", "public token", "public oauth"];

    public static TheoryData<string, string> Pairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var from in (string[])["tailnet", "lan", "public token", "public oauth"])
            foreach (var to in (string[])["tailnet", "lan", "public token", "public oauth"])
                if (from != to) data.Add(from, to);
        return data;
    }

    /// <summary>Makes <paramref name="request"/> come from <paramref name="caller"/>, on its listener with its credential.</summary>
    private static async Task<Action<HttpRequestMessage>> AsAsync(PublicHarness h, string caller)
    {
        var jwt = caller == "public oauth"
            ? await h.App.Services.GetRequiredService<ITokenIssuer>().IssueAccessTokenAsync(
                new OAuthUser { Subject = "google-subject", Email = PublicHarness.GoogleEmail, Name = "Owner" }, "mcp_client", "mcp:tools")
            : null;
        return r =>
        {
            r.Headers.Host = PublicHarness.Host;
            switch (caller)
            {
                case "tailnet":
                    r.Headers.Add(ListenerHeader, "tailnet");
                    r.Headers.Add(CallerPolicy.LoginHeader, Harness.Login);
                    break;
                case "lan":
                    r.Headers.Add(ListenerHeader, "lan");
                    r.Headers.Add("Authorization", "Bearer " + LanToken);
                    break;
                case "public token":
                    r.Headers.Add("Authorization", "Bearer " + PublicToken);
                    break;
                default:
                    r.Headers.Add("Authorization", "Bearer " + jwt);
                    break;
            }
        };
    }

    private static HttpRequestMessage ToolsList(string sessionId) =>
        Raw.Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", login: null, sessionId);

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task Each_caller_opens_a_session_and_uses_reads_and_ends_it_on_its_own_listener(string caller)
    {
        await using var h = await StartAsync();
        using var http = h.NewClient();
        var me = await AsAsync(h, caller);
        var sessionId = await Raw.InitializeAsync(http, login: null, me);

        using (var list = ToolsList(sessionId))
        {
            me(list);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(list)).StatusCode);
        }
        using (var cts = new CancellationTokenSource())
        using (var get = Raw.Get(null, sessionId))
        {
            me(get);
            using var stream = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
            Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
            await cts.CancelAsync();
        }
        using (var delete = Raw.Delete(null, sessionId))
        {
            me(delete);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(delete)).StatusCode);
        }
        using var after = ToolsList(sessionId);
        me(after);
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(after)).StatusCode);
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task A_session_opened_by_one_caller_is_refused_to_every_other(string from, string to)
    {
        await using var h = await StartAsync();
        using var http = h.NewClient();
        var opener = await AsAsync(h, from);
        var other = await AsAsync(h, to);
        var sessionId = await Raw.InitializeAsync(http, login: null, opener);

        foreach (var method in (string[])["POST", "GET", "DELETE"])
        {
            using var req = method switch
            {
                "GET" => Raw.Get(null, sessionId),
                "DELETE" => Raw.Delete(null, sessionId),
                _ => ToolsList(sessionId),
            };
            other(req);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            Assert.True(resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{method}: {resp.StatusCode}");
        }

        // Still the opener's.
        using var mine = ToolsList(sessionId);
        opener(mine);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(mine)).StatusCode);
    }

    // ---- the rule itself ----------------------------------------------------------------------------------------------

    private static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public void A_caller_bound_to_its_own_listener_passes()
    {
        foreach (var listener in (Listener[])[Listener.Tailnet, Listener.Public, Listener.Lan])
            Assert.Null(SessionBinding.Check(listener, "/mcp", Principal(SessionBinding.Claim(listener, "someone"))));
    }

    [Theory]
    [InlineData(Listener.Tailnet, Listener.Lan)]
    [InlineData(Listener.Tailnet, Listener.Public)]
    [InlineData(Listener.Lan, Listener.Public)]
    [InlineData(Listener.Lan, Listener.Tailnet)]
    [InlineData(Listener.Public, Listener.Tailnet)]
    [InlineData(Listener.Public, Listener.Lan)]
    public void A_caller_bound_to_another_listener_is_refused(Listener boundTo, Listener cameIn) =>
        Assert.Equal(StatusCodes.Status403Forbidden, SessionBinding.Check(cameIn, "/mcp", Principal(SessionBinding.Claim(boundTo, "someone"))));

    [Fact]
    public void A_caller_with_no_binding_two_bindings_or_one_from_elsewhere_is_refused()
    {
        Assert.Equal(403, SessionBinding.Check(Listener.Tailnet, "/mcp", Principal(new Claim(ClaimTypes.Name, Harness.Login))));
        Assert.Equal(403, SessionBinding.Check(Listener.Tailnet, "/mcp", Principal(
            SessionBinding.Claim(Listener.Tailnet, "a"), SessionBinding.Claim(Listener.Tailnet, "b"))));
        Assert.Equal(403, SessionBinding.Check(Listener.Tailnet, "/mcp", Principal(
            new Claim(ClaimTypes.NameIdentifier, "tailnet:someone", ClaimValueTypes.String, "elsewhere"))));
        Assert.Equal(403, SessionBinding.Check(Listener.Tailnet, "/mcp", Principal(SessionBinding.Claim(Listener.Tailnet, ""))));
    }

    [Fact]
    public void Only_authenticated_calls_to_mcp_are_checked()
    {
        Assert.Null(SessionBinding.Check(Listener.Tailnet, "/mcp", new ClaimsPrincipal(new ClaimsIdentity())));
        Assert.Null(SessionBinding.Check(Listener.Tailnet, "/healthz", Principal(new Claim(ClaimTypes.Name, Harness.Login))));
        Assert.Equal(403, SessionBinding.Check(Listener.Tailnet, "/MCP/", Principal(new Claim(ClaimTypes.Name, Harness.Login))));
    }
}
