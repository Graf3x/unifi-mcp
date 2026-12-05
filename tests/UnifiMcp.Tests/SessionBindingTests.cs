using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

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
    private static Task<PublicHarness> StartAsync(bool writes = false) =>
        PublicHarness.StartAsync(accessToken: PublicToken, listenerOf: ByHeader, writes: writes,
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

    // ---- a form's answer belongs to the listener, caller and path it was shown on -----------------------------------------

    private const string Tool = "create_dns_policy";
    private static readonly string PostPath = $"/v1/sites/{Harness.SiteId}/dns/policies";
    private static readonly string Arguments = """{"body":{"type":"A_RECORD","domain":"x.test"}}""";

    private static int Posts(PublicHarness h) => h.Unifi.Requests.Count(r => r.Method == "POST");

    /// <summary>Applies a caller's listener and credential to every request, and lets <paramref name="change"/> see the
    /// call that carries the owner's answer: it may change it, or return false to stop it before it is sent.</summary>
    private sealed class As(Action<HttpRequestMessage> caller, Func<JsonObject, bool> change, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            caller(request);
            if (request.Content is not null && JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) is JsonObject json
                && json["params"] is JsonObject p && p["inputResponses"] is not null)
            {
                if (!change(p)) throw new HttpRequestException("stopped before the answer was sent");
                request.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
            }
            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>A 2026-07-28 client (no session: the form comes back in the result) for <paramref name="caller"/> that ticks approve.</summary>
    private static async Task<McpClient> MrtrClientAsync(PublicHarness h, string caller, Func<JsonObject, bool> change, Action? asked = null)
    {
        var http = new HttpClient(new As(await AsAsync(h, caller), change, h.App.GetTestServer().CreateHandler())) { BaseAddress = PublicHarness.BaseAddress };
        var options = new McpClientOptions { ClientInfo = new Implementation { Name = "claude-like", Version = "1" } };
        options.Handlers.ElicitationHandler = (_, _) => { asked?.Invoke(); return new ValueTask<ElicitResult>(Harness.Owner("accept")); };
        var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(PublicHarness.BaseAddress, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, http, loggerFactory: null, ownsHttpClient: true), options);
        Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);
        return client;
    }

    /// <summary>The sealed token of a form shown to <paramref name="caller"/> over MRTR, with the owner's answer never sent.</summary>
    private static async Task<string> UnspentMrtrTokenAsync(PublicHarness h, string caller)
    {
        string? token = null;
        await using var client = await MrtrClientAsync(h, caller, p => { token = p["requestState"]!.GetValue<string>(); return false; });
        await Assert.ThrowsAnyAsync<Exception>(() => client.CallToolAsync(Tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(Arguments)!).AsTask());
        Assert.Equal(0, Posts(h));
        return Assert.IsType<string>(token);
    }

    // claude.ai signs in on the public listener as the owner's Google email; the tailnet login can be the same email. A
    // token shown over MRTR on the public side, carried with approve:true into a tools/call on a tailnet session, must not
    // run the write. A session never looks at an answer carried in the call, whatever its token: the form goes out as
    // elicitation/create, and that is the only answer it takes. So this shows the carried answer is ignored, not that the
    // token's way, session or listener refuse it; WriteApprovalTests checks those on the token itself
    // (A_token_does_not_open_for_another_request_arguments_tool_owner_listener_path_or_session_or_late).
    [Fact]
    public async Task An_mrtr_answer_from_the_public_listener_carried_into_a_tailnet_session_is_ignored_and_the_owner_is_asked_there()
    {
        await using var h = await StartAsync(writes: true);
        h.Unifi.WithSite().Route("POST", PostPath, """{"id":"new"}""", 201);
        Assert.Equal(PublicHarness.GoogleEmail, Harness.Login); // one person, two listeners
        var token = await UnspentMrtrTokenAsync(h, "public oauth");

        using var http = h.NewClient();
        var tailnet = await AsAsync(h, "tailnet");
        var sessionId = await Raw.InitializeAsync(http, login: null, tailnet);
        using var call = Raw.Post($$$$"""
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{{Tool}}}}","arguments":{{{{Arguments}}}},
             "inputResponses":{"{{{{WriteApproval.InputKey}}}}":{"action":"accept","content":{"approve":true}}},"requestState":"{{{{token}}}}"}}
            """, login: null, sessionId);
        tailnet(call);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        // The carried answer is not taken: the owner is asked on this session instead, and nothing was sent.
        var form = await Raw.ReadElicitationAsync(response, cts.Token);
        Assert.Contains($"POST {PostPath}", form.GetProperty("params").GetProperty("message").GetString());
        Assert.Equal(0, Posts(h));
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("(approved by form", StringComparison.Ordinal));
        await cts.CancelAsync();
    }

    // The same email over MRTR on both listeners: the public listener's token does not open on the tailnet.
    [Fact]
    public async Task An_mrtr_answer_from_the_public_listener_is_not_taken_on_the_tailnet_with_the_same_email()
    {
        await using var h = await StartAsync(writes: true);
        h.Unifi.WithSite().Route("POST", PostPath, """{"id":"new"}""", 201);
        var token = await UnspentMrtrTokenAsync(h, "public oauth");

        var forms = 0;
        var swapped = 0;
        await using var client = await MrtrClientAsync(h, "tailnet", p =>
        {
            if (swapped++ == 0) p["requestState"] = token; // the first answer carries the public token
            return true;
        }, () => forms++);
        var r = await client.CallToolAsync(Tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(Arguments)!);

        Assert.False(r.IsError == true);
        Assert.Equal(2, forms); // the carried token did not open; the owner was asked again on the tailnet
        Assert.Equal(1, Posts(h)); // for the tailnet's own form
        Assert.Contains($"{Harness.Login} {Tool} answer did not match its form; asked again", h.Logs.Lines);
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
