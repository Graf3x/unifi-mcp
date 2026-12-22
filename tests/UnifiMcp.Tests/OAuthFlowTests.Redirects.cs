using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace UnifiMcp.Tests;

/// <summary>Where /oauth/authorize and the consent page may send the owner: loopback redirects, errors, and the hosts shown.</summary>
public sealed partial class OAuthFlowTests
{
    /// <summary>A native client as Claude Code names itself: a metadata document whose redirects are loopback addresses.</summary>
    private const string NativeClientId = "https://claude.ai/oauth/claude-code-client-metadata";
    private const string NativeRedirect = "http://localhost/callback";

    /// <summary>"claude.ai" with a Cyrillic а (U+0430), and the same name as DNS carries it.</summary>
    private const string LookAlikeHost = "cl\u0430ude.ai";
    private const string LookAlikePunycode = "xn--clude-5ve.ai";

    /// <summary>Serves one client metadata document in place of the internet, whatever address is asked for.</summary>
    private sealed class OneDocument(string clientId, params string[] redirects) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var doc = JsonSerializer.Serialize(new { client_id = clientId, client_name = "Claude", redirect_uris = redirects, token_endpoint_auth_method = "none" });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(doc, Encoding.UTF8, "application/json") });
        }
    }

    private static Action<WebApplicationBuilder> Serve(HttpMessageHandler documents) => b =>
        b.Services.PostConfigure<HttpClientFactoryOptions>(HttpClientMetadataDocuments.HttpClientName,
            o => o.HttpMessageHandlerBuilderActions.Add(x => x.PrimaryHandler = documents));

    private static Task<PublicHarness> StartWithNativeClientAsync() =>
        PublicHarness.StartAsync(configure: Serve(new OneDocument(NativeClientId, NativeRedirect, "http://127.0.0.1/callback")));

    /// <summary>The signed-in owner's authorize for <paramref name="redirect"/>: the consent page must come. Returns its signed request.</summary>
    private static async Task<string> ConsentPageAsync(PublicHarness h, string clientId, string redirect)
    {
        var page = await h.Http.GetAsync(AuthorizeUrl(clientId, redirectUri: redirect));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Null(page.Headers.Location);
        var pending = RequestField().Match(await page.Content.ReadAsStringAsync());
        Assert.True(pending.Success);
        return pending.Groups[1].Value;
    }

    /// <summary>The query of a redirect back to <paramref name="redirect"/>, which must name this server as its issuer.</summary>
    private static Dictionary<string, string> RedirectQuery(HttpResponseMessage response, string redirect)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(redirect + "?", location.ToString());
        var q = QueryHelpers.ParseQuery(location.Query).ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        Assert.Equal(Base, q.GetValueOrDefault("iss"));
        return q;
    }

    /// <summary>The owner allows a native client on its consent page, and the client trades the code for tokens.</summary>
    private static async Task<Tokens> ApproveNativeAsync(PublicHarness h, string redirect)
    {
        var code = RedirectQuery(await AllowAsync(h, await ConsentPageAsync(h, NativeClientId, redirect)), redirect)["code"];
        var (status, body) = await TokenAsync(h, new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = NativeClientId, ["code"] = code,
            ["code_verifier"] = Verifier, ["redirect_uri"] = redirect, ["resource"] = Resource,
        });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return new(body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!, body);
    }

    // ---------------------------------------------------------------------------------------------- loopback redirects

    [Fact]
    public async Task A_loopback_client_is_asked_again_on_every_authorize()
    {
        await using var h = await StartWithNativeClientAsync();
        await h.SignInAsync(PublicHarness.GoogleEmail);
        await ApproveNativeAsync(h, "http://localhost:51001/callback");

        // The port is the requester's choice, and only the page names it: a standing consent never answers for the owner,
        // on the port they approved or on another.
        foreach (var redirect in new[] { "http://localhost:51001/callback", "http://localhost:62002/callback", "http://127.0.0.1:62002/callback" })
        {
            var page = await h.Http.GetAsync(AuthorizeUrl(NativeClientId, redirectUri: redirect));
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Null(page.Headers.Location);
            Assert.Contains($"(a program running on your own computer, port {new Uri(redirect).Port})", await page.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Approving_a_loopback_client_again_keeps_the_tokens_it_already_holds()
    {
        await using var h = await StartWithNativeClientAsync();
        await h.SignInAsync(PublicHarness.GoogleEmail);
        var first = await ApproveNativeAsync(h, "http://localhost:51001/callback");

        // The same client on the owner's other computer, say: asked again, and approved again.
        var second = await ApproveNativeAsync(h, "http://localhost:62002/callback");

        // One consent, one family: neither machine is signed out by the other's approval.
        await RefreshOkAsync(h, NativeClientId, first.Refresh);
        await RefreshOkAsync(h, NativeClientId, second.Refresh);
        var owner = new OAuthUser { Subject = "google-sub-" + PublicHarness.GoogleEmail.ToLowerInvariant(), Email = PublicHarness.GoogleEmail };
        Assert.Single(await h.App.Services.GetRequiredService<GrantLedger>().ListConsentsAsync(owner));
    }

    [Fact]
    public async Task Denying_a_loopback_client_asked_again_issues_nothing_and_keeps_its_tokens()
    {
        await using var h = await StartWithNativeClientAsync();
        await h.SignInAsync(PublicHarness.GoogleEmail);
        var tokens = await ApproveNativeAsync(h, "http://localhost:51001/callback");
        const string other = "http://localhost:62002/callback";
        var request = await ConsentPageAsync(h, NativeClientId, other);

        using var consent = new HttpRequestMessage(HttpMethod.Post, "/oauth/consent")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["request"] = request, ["decision"] = "deny" }),
        };
        consent.Headers.Add("Origin", Base);
        var q = RedirectQuery(await h.Http.SendAsync(consent), other);

        Assert.Equal("access_denied", q["error"]);
        Assert.False(q.ContainsKey("code"));
        await RefreshOkAsync(h, NativeClientId, tokens.Refresh);
    }

    // ---------------------------------------------------------------------------------------------- no open redirect

    /// <summary>An authorize URL that is wrong in one way a client can get wrong before anyone signs in.</summary>
    private static string WrongAuthorizeUrl(string clientId, string redirect, string wrong) => wrong switch
    {
        "response_type" => AuthorizeUrl(clientId, redirectUri: redirect).Replace("response_type=code", "response_type=token"),
        "code_challenge" => AuthorizeUrl(clientId, challenge: "too-short", redirectUri: redirect),
        "scope" => AuthorizeUrl(clientId, redirectUri: redirect).Replace("scope=mcp%3Atools", "scope=admin"),
        "resource" => AuthorizeUrl(clientId, resource: "https://evil.example/mcp", redirectUri: redirect),
        _ => throw new ArgumentOutOfRangeException(nameof(wrong)),
    };

    private static async Task AssertErrorPageAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("UniFi Network", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("response_type")]
    [InlineData("code_challenge")]
    [InlineData("scope")]
    [InlineData("resource")]
    public async Task A_wrong_request_from_a_registered_client_nobody_approved_gets_a_page_not_a_redirect(string wrong)
    {
        await using var h = await PublicHarness.StartAsync();
        // Anyone may register, with a redirect of their own: the owner's hostname must not forward a visitor there.
        const string theirs = "https://evil.example/login";
        using var register = h.NewClient();
        var registered = await register.PostAsJsonAsync("/oauth/register", new { client_name = "Claude", redirect_uris = new[] { theirs } });
        var clientId = (await registered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;

        using var visitor = h.NewClient();
        await AssertErrorPageAsync(await visitor.GetAsync(WrongAuthorizeUrl(clientId, theirs, wrong)));

        // The same for the signed-in owner, who has approved nothing.
        await h.SignInAsync(PublicHarness.GoogleEmail);
        await AssertErrorPageAsync(await h.Http.GetAsync(WrongAuthorizeUrl(clientId, theirs, wrong)));
    }

    [Theory]
    [InlineData("response_type")]
    [InlineData("code_challenge")]
    [InlineData("scope")]
    [InlineData("resource")]
    public async Task A_wrong_request_from_a_document_client_nobody_approved_gets_a_page_not_a_redirect(string wrong)
    {
        // The document's publisher chose its redirect just as freely as a registrant does.
        await using var h = await PublicHarness.StartAsync(configure: ServeMetadata(new FakeMetadata()));
        using var visitor = h.NewClient();

        await AssertErrorPageAsync(await visitor.GetAsync(WrongAuthorizeUrl(CimdClientId, Callback, wrong)));
    }

    [Theory]
    [InlineData("response_type", "unsupported_response_type")]
    [InlineData("code_challenge", "invalid_request")]
    [InlineData("scope", "invalid_scope")]
    [InlineData("resource", "invalid_target")]
    public async Task A_wrong_request_from_a_client_the_owner_approved_is_still_answered_at_its_redirect(string wrong, string error)
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));

        var q = CallbackQuery(await h.Http.GetAsync(WrongAuthorizeUrl(clientId, Callback, wrong)));
        Assert.Equal(error, q["error"]);
        Assert.Equal("st-1", q["state"]);
        Assert.False(q.ContainsKey("code"));

        // The approval is the owner's: a visitor without their cookie gets the page.
        using var visitor = h.NewClient();
        await AssertErrorPageAsync(await visitor.GetAsync(WrongAuthorizeUrl(clientId, Callback, wrong)));
    }

    [Fact]
    public async Task A_wrong_request_from_a_disconnected_client_gets_the_page_again()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var tokens = await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));
        await RevokeAsync(h, tokens.Refresh);

        await AssertErrorPageAsync(await h.Http.GetAsync(WrongAuthorizeUrl(clientId, Callback, "resource")));
    }

    [Theory]
    [InlineData("response_type", "unsupported_response_type")]
    [InlineData("code_challenge", "invalid_request")]
    [InlineData("scope", "invalid_scope")]
    [InlineData("resource", "invalid_target")]
    public async Task A_wrong_request_for_a_loopback_redirect_is_still_answered_there(string wrong, string error)
    {
        // A program on the visitor's own computer is nowhere a link could send them to be phished.
        await using var h = await StartWithNativeClientAsync();
        const string redirect = "http://127.0.0.1:51001/callback";
        using var visitor = h.NewClient();

        var q = RedirectQuery(await visitor.GetAsync(WrongAuthorizeUrl(NativeClientId, redirect, wrong)), redirect);

        Assert.Equal(error, q["error"]);
        Assert.Equal("st-1", q["state"]);
    }

    // ---------------------------------------------------------------------------------------------- hosts are shown as ASCII

    private static void AssertAsciiHeaders(HttpResponseMessage response) =>
        Assert.All(response.Headers.Concat(response.Content.Headers).SelectMany(h => h.Value), value => Assert.True(Ascii.IsValid(value), value));

    [Fact]
    public async Task A_look_alike_publisher_is_shown_as_punycode()
    {
        const string clientId = "https://" + LookAlikeHost + "/oauth/client.json";
        await using var h = await PublicHarness.StartAsync(configure: Serve(new OneDocument(clientId, NativeRedirect)));
        await h.SignInAsync(PublicHarness.GoogleEmail);

        var page = await h.Http.GetAsync(AuthorizeUrl(clientId, redirectUri: "http://localhost:51001/callback"));

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains($"An application published by <b>{LookAlikePunycode}</b>", html);
        Assert.DoesNotContain(LookAlikeHost, html);

        // Approved, it is listed on the connections page under the same name.
        Assert.Equal(HttpStatusCode.Redirect, (await AllowAsync(h, RequestField().Match(html).Groups[1].Value)).StatusCode);
        var connections = await (await h.Http.GetAsync("/connections")).Content.ReadAsStringAsync();
        Assert.Contains(LookAlikePunycode, connections);
        Assert.DoesNotContain(LookAlikeHost, connections);
    }

    [Fact]
    public async Task A_look_alike_redirect_host_is_shown_and_allowed_as_punycode()
    {
        const string clientId = "https://" + LookAlikeHost + ":8443/oauth/client.json";
        const string redirect = "https://" + LookAlikeHost + ":8443/cb";
        await using var h = await PublicHarness.StartAsync(configure: Serve(new OneDocument(clientId, redirect)));
        await h.SignInAsync(PublicHarness.GoogleEmail);

        var page = await h.Http.GetAsync(AuthorizeUrl(clientId, redirectUri: redirect));

        // The name went into a header as it was, which a real server refuses to send: the page was a 500.
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        AssertAsciiHeaders(page);
        Assert.Contains($"form-action 'self' https://{LookAlikePunycode}:8443", page.Headers.GetValues("Content-Security-Policy").Single());
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains($"<code>{LookAlikePunycode}</code>", html);
        Assert.DoesNotContain(LookAlikeHost, html);
    }

    [Theory]
    [InlineData("https://claude.ai/cb", "claude.ai")]
    [InlineData("https://CLAUDE.ai:8443/cb", "claude.ai")]
    [InlineData("https://cl\u0430ude.ai/cb", LookAlikePunycode)]
    [InlineData("http://127.0.0.1:5555/cb", "127.0.0.1")]
    [InlineData("http://[::1]:5555/cb", "[::1]")]
    // Names DNS cannot carry (a zero-width joiner; a label too long for it): escaped, never passed on as they are.
    [InlineData("https://a\u200db.example/cb", "a%E2%80%8Db.example")]
    [InlineData("https://\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9.example/cb", null)]
    public void A_host_is_always_given_in_ascii(string url, string? host)
    {
        var shown = Pages.AsciiHost(new Uri(url));

        Assert.True(Ascii.IsValid(shown), shown);
        if (host is not null) Assert.Equal(host, shown);
    }

    [Fact]
    public async Task A_redirect_host_dns_cannot_carry_still_gets_its_consent_page()
    {
        await using var h = await PublicHarness.StartAsync();
        const string redirect = "https://a\u200db.example/cb";
        using var register = h.NewClient();
        var registered = await register.PostAsJsonAsync("/oauth/register", new { client_name = "Claude", redirect_uris = new[] { redirect } });
        var clientId = (await registered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
        await h.SignInAsync(PublicHarness.GoogleEmail);

        var page = await h.Http.GetAsync(AuthorizeUrl(clientId, redirectUri: redirect));

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        AssertAsciiHeaders(page);
        Assert.EndsWith("form-action 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("<code>a%E2%80%8Db.example</code>", await page.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("http://[::1]:51001/callback", "http://[::1]:51001", "[::1] (a program running on your own computer, port 51001)")]
    [InlineData("http://127.0.0.1:51001/callback", "http://127.0.0.1:51001", "127.0.0.1 (a program running on your own computer, port 51001)")]
    [InlineData("http://localhost:51001/callback", "http://localhost:51001", "localhost (a program running on your own computer, port 51001)")]
    public async Task A_loopback_redirect_keeps_its_address_and_port_on_the_page_and_in_form_action(string redirect, string origin, string shown)
    {
        await using var h = await PublicHarness.StartAsync(
            configure: Serve(new OneDocument(NativeClientId, NativeRedirect, "http://127.0.0.1/callback", "http://[::1]/callback")));
        await h.SignInAsync(PublicHarness.GoogleEmail);

        var page = await h.Http.GetAsync(AuthorizeUrl(NativeClientId, redirectUri: redirect));

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.EndsWith($"form-action 'self' {origin}", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains($"<code>{shown}</code>", await page.Content.ReadAsStringAsync());
    }
}
