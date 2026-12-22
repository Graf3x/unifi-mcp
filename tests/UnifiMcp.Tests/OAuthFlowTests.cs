using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace UnifiMcp.Tests;

public sealed partial class OAuthFlowTests
{
    internal const string Base = "https://unifi.example.com";
    internal const string Resource = Base + "/mcp";
    internal const string Callback = "https://claude.ai/api/mcp/auth_callback";
    private const string CimdClientId = "https://claude.ai/oauth/mcp-oauth-client-metadata";
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"; // RFC 7636 appendix B
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    private const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""";

    // ---------------------------------------------------------------------------------------------- helpers

    internal sealed record Tokens(string Access, string Refresh, JsonElement Body);

    internal static async Task<string> RegisterAsync(PublicHarness h, string? ip = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/register")
        {
            Content = JsonContent.Create(new
            {
                client_name = "Claude",
                redirect_uris = new[] { Callback },
                token_endpoint_auth_method = "none",
                grant_types = new[] { "authorization_code", "refresh_token" },
                response_types = new[] { "code" },
            }),
        };
        if (ip is not null) request.Headers.Add("CF-Connecting-IP", ip);
        using var client = h.NewClient();
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    internal static string AuthorizeUrl(string clientId, string challenge = Challenge, string? resource = Resource, string state = "st-1",
        string redirectUri = Callback) =>
        QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["scope"] = "mcp:tools",
            ["state"] = state,
            ["resource"] = resource,
        }.Where(kv => kv.Value is not null));

    /// <summary>The query of a redirect back to Claude's callback. Every one, code or error, names this server as its
    /// issuer (RFC 9207), so a client talking to several servers can tell whose answer it holds.</summary>
    private static Dictionary<string, string> CallbackQuery(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(Callback + "?", location.ToString());
        var q = QueryHelpers.ParseQuery(location.Query).ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        Assert.Equal(Base, q.GetValueOrDefault("iss"));
        return q;
    }

    /// <summary>The browser's part: authorize, sign in with Google if needed, allow on the consent page. Returns the code.</summary>
    /// <param name="expectConsentPage">Fail if a standing consent skips the page.</param>
    internal static async Task<string> AuthorizeAsync(PublicHarness h, string clientId, string challenge = Challenge, bool expectConsentPage = false,
        string redirectUri = Callback, Action<Dictionary<string, string>>? callback = null)
    {
        var url = AuthorizeUrl(clientId, challenge, redirectUri: redirectUri);
        var page = await h.Http.GetAsync(url);
        if (page.StatusCode == HttpStatusCode.Redirect && page.Headers.Location!.ToString().StartsWith(FakeGoogle.AuthorizeEndpoint, StringComparison.Ordinal))
        {
            var signIn = await h.SignInAsync(PublicHarness.GoogleEmail, start: url);
            Assert.Equal(HttpStatusCode.Redirect, signIn.Callback.StatusCode);
            Assert.Equal(url, signIn.Callback.Headers.Location!.OriginalString);
            page = await h.Http.GetAsync(url);
        }
        if (page.StatusCode == HttpStatusCode.Redirect && !expectConsentPage) return CallbackQuery(page)["code"]; // standing consent

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("UniFi Network", html);
        var pending = RequestField().Match(html);
        Assert.True(pending.Success, html);

        using var consent = new HttpRequestMessage(HttpMethod.Post, "/oauth/consent")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["request"] = pending.Groups[1].Value, ["decision"] = "allow" }),
        };
        consent.Headers.Add("Origin", Base);
        var q = CallbackQuery(await h.Http.SendAsync(consent));
        Assert.Equal("st-1", q["state"]);
        callback?.Invoke(q);
        return q["code"];
    }

    [GeneratedRegex("name=\"request\" value=\"([^\"]+)\"")]
    private static partial Regex RequestField();

    private static async Task<(HttpStatusCode Status, JsonElement Body)> TokenAsync(PublicHarness h, Dictionary<string, string> form, string? ip = null)
    {
        using var client = h.NewClient();
        if (ip is not null) client.DefaultRequestHeaders.Add("CF-Connecting-IP", ip);
        var response = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(form));
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    internal static async Task<Tokens> ExchangeAsync(PublicHarness h, string clientId, string code, string verifier = Verifier)
    {
        var (status, body) = await TokenAsync(h, new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code,
            ["code_verifier"] = verifier, ["redirect_uri"] = Callback, ["resource"] = Resource,
        });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal("Bearer", body.GetProperty("token_type").GetString());
        Assert.Equal(3600, body.GetProperty("expires_in").GetInt32());
        Assert.Equal("mcp:tools", body.GetProperty("scope").GetString());
        return new(body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!, body);
    }

    internal static Task<(HttpStatusCode Status, JsonElement Body)> RefreshAsync(PublicHarness h, string clientId, string refresh, string? ip = null) =>
        TokenAsync(h, new() { ["grant_type"] = "refresh_token", ["client_id"] = clientId, ["refresh_token"] = refresh }, ip);

    private static async Task RevokeAsync(PublicHarness h, string refresh)
    {
        using var client = h.NewClient();
        var response = await client.PostAsync("/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refresh }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<Tokens> RefreshOkAsync(PublicHarness h, string clientId, string refresh)
    {
        var (status, body) = await RefreshAsync(h, clientId, refresh);
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return new(body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!, body);
    }

    internal static async Task AssertInvalidGrantAsync(Task<(HttpStatusCode Status, JsonElement Body)> call)
    {
        var (status, body) = await call;
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
    }

    internal static async Task<HttpStatusCode> InitializeAsync(PublicHarness h, string? accessToken)
    {
        using var client = h.NewClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(Initialize, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (accessToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (await client.SendAsync(request)).StatusCode;
    }

    private static async Task<McpClient> McpClientAsync(PublicHarness h, string accessToken)
    {
        var http = h.NewClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(Resource),
            TransportMode = HttpTransportMode.StreamableHttp,
            Name = "claude-as-tested",
        }, http, loggerFactory: null, ownsHttpClient: true));
    }

    /// <summary>
    /// Serves Claude's client metadata document in place of the internet, with the fields Claude's real one at
    /// <see cref="CimdClientId"/> carries (the jwt-bearer grant included, which this server never offers).
    /// </summary>
    private sealed class FakeMetadata : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (request.RequestUri!.ToString() != CimdClientId) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var doc = JsonSerializer.Serialize(new
            {
                client_id = CimdClientId,
                client_name = "Claude",
                client_uri = "https://claude.ai",
                redirect_uris = new[] { Callback },
                grant_types = new[] { "authorization_code", "refresh_token", "urn:ietf:params:oauth:grant-type:jwt-bearer" },
                response_types = new[] { "code" },
                token_endpoint_auth_method = "none",
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(doc, Encoding.UTF8, "application/json") });
        }
    }

    private static Action<WebApplicationBuilder> ServeMetadata(FakeMetadata fake) => b =>
        b.Services.PostConfigure<HttpClientFactoryOptions>(HttpClientMetadataDocuments.HttpClientName,
            o => o.HttpMessageHandlerBuilderActions.Add(x => x.PrimaryHandler = fake));

    private static string Mint(SecurityKey key, DateTime now, string issuer = Base, string audience = Resource) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = now,
            NotBefore = now.AddMinutes(-1),
            Expires = now.AddHours(1),
            TokenType = "at+jwt",
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "google-sub-owner", ["email"] = PublicHarness.GoogleEmail, ["name"] = "Test Owner",
                ["client_id"] = "mcp_test", ["scope"] = "mcp:tools", ["jti"] = Guid.NewGuid().ToString("N"),
            },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        });

    // ---------------------------------------------------------------------------------------------- discovery and bearer

    [Fact]
    public async Task No_token_gets_401_with_resource_metadata()
    {
        await using var h = await PublicHarness.StartAsync();
        using var client = h.NewClient();
        // cloudflared reaches the socket over plain http; the advertised URL is still the public https one.
        foreach (var url in new[] { "/mcp", "http://" + PublicHarness.Host + "/mcp" })
        {
            var response = await client.PostAsync(url, new StringContent(Initialize, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var challenge = response.Headers.WwwAuthenticate.ToString();
            Assert.Contains("Bearer", challenge);
            Assert.Contains("resource_metadata=\"https://unifi.example.com/.well-known/oauth-protected-resource", challenge);
        }

        var metadataUrl = Regex.Match((await client.PostAsync("/mcp", new StringContent(Initialize, Encoding.UTF8, "application/json")))
            .Headers.WwwAuthenticate.ToString(), "resource_metadata=\"([^\"]+)\"").Groups[1].Value;
        var prm = await client.GetFromJsonAsync<JsonElement>(metadataUrl);
        Assert.Equal(Resource, prm.GetProperty("resource").GetString());
        Assert.Equal([Base], prm.GetProperty("authorization_servers").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["mcp:tools"], prm.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("UniFi Network", prm.GetProperty("resource_name").GetString());
    }

    [Fact]
    public async Task Metadata_pins_the_supported_flows()
    {
        await using var h = await PublicHarness.StartAsync();
        using var client = h.NewClient();
        foreach (var path in new[] { "/.well-known/oauth-authorization-server", "/.well-known/openid-configuration" })
        {
            var m = await client.GetFromJsonAsync<JsonElement>(path);
            string[] Strings(string name) => [.. m.GetProperty(name).EnumerateArray().Select(e => e.GetString()!)];
            Assert.Equal(Base, m.GetProperty("issuer").GetString());
            Assert.Equal(Base + "/oauth/authorize", m.GetProperty("authorization_endpoint").GetString());
            Assert.Equal(Base + "/oauth/token", m.GetProperty("token_endpoint").GetString());
            Assert.Equal(Base + "/oauth/register", m.GetProperty("registration_endpoint").GetString());
            Assert.Equal(Base + "/oauth/revoke", m.GetProperty("revocation_endpoint").GetString());
            Assert.Equal(Base + "/oauth/jwks", m.GetProperty("jwks_uri").GetString());
            Assert.Equal(["S256"], Strings("code_challenge_methods_supported"));
            Assert.Equal(["authorization_code", "refresh_token"], Strings("grant_types_supported"));
            Assert.Equal(["none"], Strings("token_endpoint_auth_methods_supported"));
            Assert.Equal(["code"], Strings("response_types_supported"));
            Assert.Equal(["mcp:tools"], Strings("scopes_supported"));
            Assert.True(m.GetProperty("client_id_metadata_document_supported").GetBoolean());
            Assert.True(m.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        }

        var jwks = await client.GetFromJsonAsync<JsonElement>("/oauth/jwks");
        var key = Assert.Single(jwks.GetProperty("keys").EnumerateArray());
        Assert.Equal("RSA", key.GetProperty("kty").GetString());
        Assert.False(key.TryGetProperty("d", out _)); // public half only
    }

    [Fact]
    public async Task Tailnet_has_no_authorization_server_metadata()
    {
        await using var h = await PublicHarness.StartAsync(
            listenerOf: ctx => ctx.Request.Headers.ContainsKey("X-Test-Tailnet") ? Listener.Tailnet : Listener.Public);
        using var tailnet = h.NewClient();
        tailnet.DefaultRequestHeaders.Add("X-Test-Tailnet", "1");
        tailnet.DefaultRequestHeaders.Add(CallerPolicy.LoginHeader, Harness.Login);
        using var internet = h.NewClient();
        foreach (var path in new[] { "/.well-known/oauth-authorization-server", "/.well-known/openid-configuration",
                     "/.well-known/oauth-authorization-server/mcp", "/.well-known/openid-configuration/mcp", "/oauth/jwks", "/oauth/register" })
            Assert.Equal(HttpStatusCode.NotFound, (await tailnet.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await internet.GetAsync("/.well-known/oauth-authorization-server")).StatusCode);
    }

    [Theory]
    [InlineData("wrong-audience")]
    [InlineData("wrong-issuer")]
    [InlineData("other-key")]
    [InlineData("expired")]
    public async Task Bad_tokens_get_401(string kind)
    {
        await using var h = await PublicHarness.StartAsync();
        var issuer = h.App.Services.GetRequiredService<ITokenIssuer>();
        var key = await issuer.GetSigningKeyAsync();
        var now = h.TimeProvider.GetUtcNow().UtcDateTime;
        // The same construction with nothing wrong is accepted, so each case fails for its one reason.
        Assert.Equal(HttpStatusCode.OK, await InitializeAsync(h, Mint(key, now)));

        string token;
        switch (kind)
        {
            case "wrong-audience": token = Mint(key, now, audience: Base + "/other"); break;
            case "wrong-issuer": token = Mint(key, now, issuer: "https://evil.example"); break;
            case "other-key":
                using (var other = RSA.Create(2048)) token = Mint(new RsaSecurityKey(other.ExportParameters(true)) { KeyId = key.KeyId }, now);
                break;
            default:
                token = await issuer.IssueAccessTokenAsync(new OAuthUser { Subject = "s", Email = PublicHarness.GoogleEmail, Name = "n" }, "mcp_x", "mcp:tools");
                Assert.Equal(HttpStatusCode.OK, await InitializeAsync(h, token));
                // One hour plus the two-minute clock skew, plus a minute: the brief's "+61 min" is still inside the skew.
                h.TimeProvider.Advance(TimeSpan.FromMinutes(63));
                break;
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await InitializeAsync(h, token));
    }

    // ---------------------------------------------------------------------------------------------- the flow

    [Fact]
    public async Task Full_flow_with_registered_client()
    {
        await using var h = await PublicHarness.StartAsync(writes: true);
        h.Unifi.WithSite();
        var clientId = await RegisterAsync(h);
        Assert.StartsWith("mcp_", clientId);

        var code = await AuthorizeAsync(h, clientId);
        var tokens = await ExchangeAsync(h, clientId, code);

        await using (var mcp = await McpClientAsync(h, tokens.Access))
        {
            Assert.NotNull(mcp.ServerInfo);
            Assert.Equal("UniFi Network", mcp.ServerInfo.Title);
            Assert.Equal(Base, mcp.ServerInfo.WebsiteUrl);
            Assert.Equal([Base + "/mcp/icon-512.png", Base + "/mcp/icon-180.png", Base + "/mcp/icon-32.png"],
                mcp.ServerInfo.Icons!.Select(i => i.Source));
            var tools = await mcp.ListToolsAsync();
            Assert.Contains(tools, t => t.Name == "create_acl_rule" && t.ProtocolTool.Annotations?.DestructiveHint == true);
            var result = await mcp.CallToolAsync("getting_started");
            Assert.NotEqual(true, result.IsError);
        }

        var refreshed = await RefreshOkAsync(h, clientId, tokens.Refresh);
        Assert.NotEqual(tokens.Refresh, refreshed.Refresh);
        Assert.Equal(HttpStatusCode.OK, await InitializeAsync(h, refreshed.Access));

        using (var client = h.NewClient())
        {
            var revoke = await client.PostAsync("/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string>
                { ["token"] = refreshed.Refresh, ["client_id"] = clientId }));
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        }
        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, refreshed.Refresh));

        Assert.Contains(h.Logs.Lines, l => l.Contains(clientId) && l.Contains("registered"));
        Assert.Contains(h.Logs.Lines, l => l.Contains(clientId) && l.Contains(PublicHarness.GoogleEmail) && l.Contains("issued"));
        Assert.Contains(h.Logs.Lines, l => l.Contains(clientId) && l.Contains("revoked"));
    }

    [Fact]
    public async Task Full_flow_with_cimd_client()
    {
        var metadata = new FakeMetadata();
        await using var h = await PublicHarness.StartAsync(writes: true, configure: ServeMetadata(metadata));

        var code = await AuthorizeAsync(h, CimdClientId);
        var tokens = await ExchangeAsync(h, CimdClientId, code);
        Assert.True(metadata.Calls >= 1);

        await using (var mcp = await McpClientAsync(h, tokens.Access))
            Assert.Contains(await mcp.ListToolsAsync(), t => t.Name == "create_acl_rule");

        var refreshed = await RefreshOkAsync(h, CimdClientId, tokens.Refresh);
        using (var client = h.NewClient())
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/oauth/revoke",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshed.Refresh }))).StatusCode);
        await AssertInvalidGrantAsync(RefreshAsync(h, CimdClientId, refreshed.Refresh));
    }

    [Fact]
    public async Task Consent_page_names_the_metadata_host_and_allows_its_redirect()
    {
        var metadata = new FakeMetadata();
        await using var h = await PublicHarness.StartAsync(configure: ServeMetadata(metadata));
        var url = AuthorizeUrl(CimdClientId);
        await h.SignInAsync(PublicHarness.GoogleEmail, start: url);

        var page = await h.Http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("claude.ai", html);
        Assert.Contains(PublicHarness.GoogleEmail, html);
        // The browser follows the consent POST's redirect to Claude, so the page's form-action must allow that origin.
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("form-action 'self' https://claude.ai", csp);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Consent_page_says_who_approves_each_change(bool writes, bool fallback)
    {
        await using var h = await PublicHarness.StartAsync(writes: writes,
            settings: s => s with { AllowConfirmFallback = fallback });
        var url = AuthorizeUrl(await RegisterAsync(h));
        await h.SignInAsync(PublicHarness.GoogleEmail, start: url);

        var page = await h.Http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        // A preview is not a yes: no copy may promise one comes before every change.
        Assert.DoesNotContain("preview", html);
        if (!writes)
        {
            // The fallback means nothing without writes.
            Assert.Contains("It cannot change anything.", html);
            Assert.DoesNotContain("approves its own changes", html);
        }
        else if (!fallback)
        {
            Assert.Contains("Each change needs an approval on a confirmation form that shows the whole change.", html);
            // The form is the client's to show and to answer (ADR 0003), so the page does not promise the owner's own yes.
            Assert.Contains("The application shows you that form and passes your answer on, so connect only applications you trust to do that.", html);
            Assert.DoesNotContain("You approve each change yourself", html);
            Assert.Contains($"If an application does not show you the form, you approve its changes at {Base}/approvals.", html);
            Assert.DoesNotContain("approves its own changes", html);
        }
        else
        {
            Assert.Contains($"If it can show a confirmation form, you approve each change there, or at {Base}/approvals if no form appears.", html);
            Assert.Contains("the application approves its own changes: nothing waits for your yes.", html);
            Assert.DoesNotContain("cannot change anything", html);
        }
    }

    [Fact]
    public async Task A_redirect_uri_with_its_own_query_keeps_it_and_gets_only_our_answer()
    {
        await using var h = await PublicHarness.StartAsync();
        const string redirect = Callback + "?keep=1&iss=https%3A%2F%2Fevil.example&state=old&code=old&error=old&error_description=old&error_uri=old";
        using var register = h.NewClient();
        var registered = await register.PostAsJsonAsync("/oauth/register", new
        {
            client_name = "Claude", redirect_uris = new[] { redirect }, token_endpoint_auth_method = "none",
            grant_types = new[] { "authorization_code", "refresh_token" }, response_types = new[] { "code" },
        });
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        var clientId = (await registered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;

        Dictionary<string, string>? success = null;
        var code = await AuthorizeAsync(h, clientId, redirectUri: redirect, callback: c => success = c);
        Assert.NotEqual("old", code);
        Assert.Equal("1", success!["keep"]);
        Assert.False(success.ContainsKey("error"));
        Assert.False(success.ContainsKey("error_description"));
        Assert.False(success.ContainsKey("error_uri"));

        // Once the owner has approved the client, a wrong resource redirects with an error, which goes out the same way.
        var q = CallbackQuery(await h.Http.GetAsync(AuthorizeUrl(clientId, resource: "https://evil.example/mcp", redirectUri: redirect)));
        Assert.Equal("1", q["keep"]);
        Assert.Equal("st-1", q["state"]);
        Assert.Equal("invalid_target", q["error"]);
        Assert.False(q.ContainsKey("code"));
        Assert.False(q.ContainsKey("error_uri"));
    }

    [Fact]
    public async Task Declined_consent_redirects_with_access_denied()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var url = AuthorizeUrl(clientId);
        await h.SignInAsync(PublicHarness.GoogleEmail, start: url);
        var html = await (await h.Http.GetAsync(url)).Content.ReadAsStringAsync();
        var pending = RequestField().Match(html);
        Assert.True(pending.Success, html);

        using var consent = new HttpRequestMessage(HttpMethod.Post, "/oauth/consent")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["request"] = pending.Groups[1].Value, ["decision"] = "deny" }),
        };
        consent.Headers.Add("Origin", Base);
        var q = CallbackQuery(await h.Http.SendAsync(consent));
        Assert.Equal("access_denied", q["error"]);
        Assert.Equal("st-1", q["state"]);
        Assert.False(q.ContainsKey("code"));
    }

    [Fact]
    public async Task Second_authorize_skips_consent()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));

        var again = await h.Http.GetAsync(AuthorizeUrl(clientId));
        var q = CallbackQuery(again);
        Assert.Equal("st-1", q["state"]);
        await ExchangeAsync(h, clientId, q["code"]);
    }

    [Fact]
    public async Task Reused_refresh_token_revokes_the_family()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var first = await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));
        var second = await RefreshOkAsync(h, clientId, first.Refresh);

        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, first.Refresh));
        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, second.Refresh));
        Assert.Contains(h.Logs.Lines, l => l.Contains("reuse") && l.Contains(clientId));
    }

    [Fact]
    public async Task Tokens_are_answered_even_when_recording_the_clients_use_fails()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var code = await AuthorizeAsync(h, clientId);
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(h.Settings.DataDir, "oauth.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER fail_touch BEFORE UPDATE ON clients BEGIN SELECT RAISE(ABORT, 'disk full'); END";
            cmd.ExecuteNonQuery();
        }

        var tokens = await ExchangeAsync(h, clientId, code);
        var refreshed = await RefreshOkAsync(h, clientId, tokens.Refresh);

        Assert.Equal(HttpStatusCode.OK, await InitializeAsync(h, refreshed.Access));
        Assert.Equal(2, h.Logs.Entries.Count(e => e.Level == LogLevel.Warning && e.Line.Contains("could not record the use of client", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Removed_address_fails_the_next_refresh()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var tokens = await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));

        File.WriteAllText(h.AllowedGoogleEmailsFile, "");
        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, tokens.Refresh));

        // The family is gone, not just paused: putting the address back does not revive the token.
        File.WriteAllText(h.AllowedGoogleEmailsFile, PublicHarness.GoogleEmail + "\n");
        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, tokens.Refresh));
        Assert.Contains(h.Logs.Lines, l => l.Contains(PublicHarness.GoogleEmail) && l.Contains("NotListed"));
    }

    /// <summary>Opens the consent page as the owner and returns its signed request, without answering it.</summary>
    private static async Task<string> ConsentRequestAsync(PublicHarness h, string clientId)
    {
        var url = AuthorizeUrl(clientId);
        await h.SignInAsync(PublicHarness.GoogleEmail, start: url);
        var page = await h.Http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        return RequestField().Match(await page.Content.ReadAsStringAsync()).Groups[1].Value;
    }

    private static async Task<HttpResponseMessage> AllowAsync(PublicHarness h, string request)
    {
        using var consent = new HttpRequestMessage(HttpMethod.Post, "/oauth/consent")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["request"] = request, ["decision"] = "allow" }),
        };
        consent.Headers.Add("Origin", Base);
        return await h.Http.SendAsync(consent);
    }

    [Fact]
    public async Task Consent_from_another_signed_in_account_is_refused()
    {
        await using var h = await PublicHarness.StartAsync();
        File.WriteAllText(h.AllowedGoogleEmailsFile, PublicHarness.GoogleEmail + "\nsecond@example.test\n");
        var clientId = await RegisterAsync(h);
        var request = await ConsentRequestAsync(h, clientId);

        foreach (Cookie c in h.Cookies.Container.GetCookies(PublicHarness.BaseAddress)) c.Expired = true; // sign the owner out
        await h.SignInAsync("second@example.test");
        var answer = await AllowAsync(h, request);

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Contains("Sign-in changed", await answer.Content.ReadAsStringAsync());
        Assert.Contains(h.Logs.Lines, l => l.Contains("consent refused") && l.Contains("second@example.test"));
    }

    [Fact]
    public async Task Consent_after_the_address_was_removed_is_refused()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var request = await ConsentRequestAsync(h, clientId);

        File.WriteAllText(h.AllowedGoogleEmailsFile, "");
        var answer = await AllowAsync(h, request);

        // The cookie no longer authenticates, so no one is signed in to give the consent.
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Contains("Sign-in changed", await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Removed_address_closes_authorize()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));

        File.WriteAllText(h.AllowedGoogleEmailsFile, "");
        var again = await h.Http.GetAsync(AuthorizeUrl(clientId));
        // The cookie no longer opens authorize: the browser is sent back to Google, and no code is issued.
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.StartsWith(FakeGoogle.AuthorizeEndpoint, again.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Refresh_after_restart_succeeds()
    {
        var dataDir = Directory.CreateTempSubdirectory("unifi-mcp-restart").FullName;
        try
        {
            string clientId;
            Tokens tokens;
            await using (var first = await PublicHarness.StartAsync(dataDir: dataDir))
            {
                clientId = await RegisterAsync(first);
                tokens = await ExchangeAsync(first, clientId, await AuthorizeAsync(first, clientId));
            }

            await using var second = await PublicHarness.StartAsync(dataDir: dataDir);
            // The old access token still validates: same signing key, unwrapped by the same keyring.
            Assert.Equal(HttpStatusCode.OK, await InitializeAsync(second, tokens.Access));
            var refreshed = await RefreshOkAsync(second, clientId, tokens.Refresh);
            Assert.Equal(HttpStatusCode.OK, await InitializeAsync(second, refreshed.Access));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Wrong_resource_is_invalid_target()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);

        // Nobody has approved this client yet, so the error is a page here: anyone may register a redirect of their own.
        var unapproved = await h.Http.GetAsync(AuthorizeUrl(clientId, resource: "https://evil.example/mcp"));
        Assert.Equal(HttpStatusCode.BadRequest, unapproved.StatusCode);
        Assert.Null(unapproved.Headers.Location);
        Assert.Contains("This server issues tokens for its own MCP endpoint only.", await unapproved.Content.ReadAsStringAsync());

        var code = await AuthorizeAsync(h, clientId);
        var (status, body) = await TokenAsync(h, new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code,
            ["code_verifier"] = Verifier, ["resource"] = "https://evil.example/mcp",
        });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_target", body.GetProperty("error").GetString());

        // The owner has approved it now: the client is told at its redirect.
        var q = CallbackQuery(await h.Http.GetAsync(AuthorizeUrl(clientId, resource: "https://evil.example/mcp")));
        Assert.Equal("invalid_target", q["error"]);
        Assert.Equal("st-1", q["state"]);
        Assert.False(q.ContainsKey("code"));
    }

    [Fact]
    public async Task Unknown_client_or_redirect_gets_a_page_not_a_redirect()
    {
        await using var h = await PublicHarness.StartAsync();
        var unknown = await h.Http.GetAsync(AuthorizeUrl("mcp_nobody"));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("text/html", unknown.Content.Headers.ContentType?.MediaType);
        Assert.Contains("UniFi Network", await unknown.Content.ReadAsStringAsync());

        var clientId = await RegisterAsync(h);
        var url = AuthorizeUrl(clientId).Replace(Uri.EscapeDataString(Callback), Uri.EscapeDataString("https://evil.example/cb"));
        var elsewhere = await h.Http.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, elsewhere.StatusCode);
        Assert.Null(elsewhere.Headers.Location);
    }

    [Fact]
    public async Task Register_is_rate_limited_per_client_ip()
    {
        await using var h = await PublicHarness.StartAsync();
        for (var i = 0; i < 10; i++) await RegisterAsync(h, ip: "203.0.113.7");

        using var client = h.NewClient();
        using var eleventh = new HttpRequestMessage(HttpMethod.Post, "/oauth/register")
        {
            Content = JsonContent.Create(new { redirect_uris = new[] { Callback } }),
        };
        eleventh.Headers.Add("CF-Connecting-IP", "203.0.113.7");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(eleventh)).StatusCode);

        await RegisterAsync(h, ip: "203.0.113.8");
    }

    [Fact]
    public async Task Consent_is_rate_limited_per_client_ip()
    {
        // Anyone may post the form, signed in or not; it shares the authorize page's allowance.
        await using var h = await PublicHarness.StartAsync();
        using var client = h.NewClient();
        async Task<HttpStatusCode> PostAsync(string ip)
        {
            using var consent = new HttpRequestMessage(HttpMethod.Post, "/oauth/consent")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["request"] = "not-a-request", ["decision"] = "allow" }),
            };
            consent.Headers.Add("CF-Connecting-IP", ip);
            return (await client.SendAsync(consent)).StatusCode;
        }

        for (var i = 0; i < 30; i++) Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("203.0.113.7"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await PostAsync("203.0.113.7"));
        Assert.Contains(h.Logs.Lines, l => l.StartsWith("Rate limit exceeded for 203.0.113.7 on /oauth/consent", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("203.0.113.8"));
    }

    private static HttpRequestMessage Registration() => new(HttpMethod.Post, "/oauth/register")
    {
        Content = JsonContent.Create(new { redirect_uris = new[] { Callback } }),
    };

    [Fact]
    public async Task Under_funnel_register_is_rate_limited_per_forwarded_address()
    {
        // tailscaled overwrites X-Forwarded-For with the internet source; CF-Connecting-IP is the client's own, so it
        // must not pick the bucket.
        await using var h = await PublicHarness.StartAsync(publicBaseUrl: PublicHarness.FunnelAddress);
        using var client = h.NewClient();
        for (var i = 0; i < 10; i++)
        {
            using var request = PublicHarness.ThroughFunnel(Registration(), "203.0.113.7");
            request.Headers.Add("CF-Connecting-IP", $"198.51.100.{i}");
            Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
        }

        using var eleventh = PublicHarness.ThroughFunnel(Registration(), "203.0.113.7");
        eleventh.Headers.Add("CF-Connecting-IP", "198.51.100.99");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(eleventh)).StatusCode);
        Assert.Contains(h.Logs.Lines, l => l.StartsWith("Rate limit exceeded for 203.0.113.7 on /oauth/register", StringComparison.Ordinal));

        using var other = PublicHarness.ThroughFunnel(Registration(), "203.0.113.8");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(other)).StatusCode);
    }

    [Fact]
    public async Task Under_funnel_a_tailnet_request_without_the_marker_is_limited_per_forwarded_address()
    {
        // tailscaled sets X-Forwarded-For on every request it proxies, Funnel or tailnet; the marker gates nothing.
        await using var h = await PublicHarness.StartAsync(publicBaseUrl: PublicHarness.FunnelAddress);
        using var client = h.NewClient();
        for (var i = 0; i < 10; i++)
        {
            using var request = PublicHarness.ThroughFunnel(Registration(), "100.64.0.7", funnelHeader: false);
            Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
        }
        using var eleventh = PublicHarness.ThroughFunnel(Registration(), "100.64.0.7", funnelHeader: false);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(eleventh)).StatusCode);
        Assert.Contains(h.Logs.Lines, l => l.StartsWith("Rate limit exceeded for 100.64.0.7 on /oauth/register", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Under_funnel_an_unreadable_forwarded_address_shares_the_unverified_bucket()
    {
        await using var h = await PublicHarness.StartAsync(publicBaseUrl: PublicHarness.FunnelAddress);
        using var client = h.NewClient();
        for (var i = 0; i < 10; i++)
        {
            using var request = PublicHarness.ThroughFunnel(Registration(), $"not-an-address-{i}");
            Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
        }
        using var eleventh = PublicHarness.ThroughFunnel(Registration(), "still-not-one");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(eleventh)).StatusCode);
        Assert.Contains(h.Logs.Lines, l => l.StartsWith("Rate limit exceeded for unverified on /oauth/register", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_the_cloudflare_route_anything_but_one_address_shares_the_unverified_bucket()
    {
        // A repeated header arrives comma-joined, and garbage is not an address: neither buys a bucket of its own.
        await using var h = await PublicHarness.StartAsync();
        using var client = h.NewClient();
        for (var i = 0; i < 10; i++)
        {
            using var request = Registration();
            if (i % 2 == 0) request.Headers.Add("CF-Connecting-IP", $"garbage-{i}");
            else request.Headers.Add("CF-Connecting-IP", ["203.0.113.7", $"198.51.100.{i}"]);
            Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
        }
        using var eleventh = Registration();
        eleventh.Headers.Add("CF-Connecting-IP", "203.0.113.7, 198.51.100.99");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(eleventh)).StatusCode);
        Assert.Contains(h.Logs.Lines, l => l.StartsWith("Rate limit exceeded for unverified on /oauth/register", StringComparison.Ordinal));

        // One address, however it is written, is its own caller, named canonically.
        for (var i = 0; i < 10; i++)
        {
            using var request = Registration();
            request.Headers.Add("CF-Connecting-IP", i % 2 == 0 ? "2001:DB8:0:0::1" : "2001:db8::1");
            Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
        }
        using var twentyFirst = Registration();
        twentyFirst.Headers.Add("CF-Connecting-IP", "2001:0db8::0001");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(twentyFirst)).StatusCode);
        Assert.Contains(h.Logs.Lines, l => l.StartsWith("Rate limit exceeded for 2001:db8::1 on /oauth/register", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_the_cloudflare_route_forwarding_headers_do_not_pick_the_bucket()
    {
        await using var h = await PublicHarness.StartAsync();
        using var client = h.NewClient();
        for (var i = 0; i < 11; i++)
        {
            using var request = PublicHarness.ThroughFunnel(Registration(), $"198.51.100.{i}", forwardedHost: PublicHarness.Host);
            request.Headers.Host = PublicHarness.Host;
            request.Headers.Add("CF-Connecting-IP", "203.0.113.7");
            Assert.Equal(i < 10 ? HttpStatusCode.Created : HttpStatusCode.TooManyRequests, (await client.SendAsync(request)).StatusCode);
        }
        Assert.Contains(h.Logs.Lines, l => l.StartsWith("Rate limit exceeded for 203.0.113.7 on /oauth/register", StringComparison.Ordinal));
    }

    /// <summary>A registration from <paramref name="ip"/>, as Cloudflare or (with <paramref name="funnel"/>) Funnel delivers it.</summary>
    private static async Task<HttpStatusCode> RegisterFromAsync(HttpClient client, string ip, bool funnel)
    {
        using var request = funnel ? PublicHarness.ThroughFunnel(Registration(), ip) : Registration();
        if (!funnel) request.Headers.Add("CF-Connecting-IP", ip);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ipv6_caller_is_limited_by_its_slash_64(bool funnel)
    {
        // A caller usually holds a whole /64, so a fresh address per request must not buy a fresh bucket; the log still
        // names the address it came from.
        await using var h = await PublicHarness.StartAsync(publicBaseUrl: funnel ? PublicHarness.FunnelAddress : null);
        using var client = h.NewClient();
        for (var i = 1; i <= 10; i++)
            Assert.Equal(HttpStatusCode.Created, await RegisterFromAsync(client, $"2001:db8:1:2::{i:x}", funnel));

        Assert.Equal(HttpStatusCode.TooManyRequests, await RegisterFromAsync(client, "2001:db8:1:2:ffff:ffff:ffff:ffff", funnel));
        Assert.Contains(h.Logs.Lines, l => l.StartsWith("Rate limit exceeded for 2001:db8:1:2:ffff:ffff:ffff:ffff on /oauth/register", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.Created, await RegisterFromAsync(client, "2001:db8:1:3::1", funnel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ipv4_mapped_caller_shares_its_ipv4_address_s_limit(bool funnel)
    {
        await using var h = await PublicHarness.StartAsync(publicBaseUrl: funnel ? PublicHarness.FunnelAddress : null);
        using var client = h.NewClient();
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.Created, await RegisterFromAsync(client, "203.0.113.7", funnel));

        Assert.Equal(HttpStatusCode.TooManyRequests, await RegisterFromAsync(client, "::ffff:203.0.113.7", funnel));
        // IPv4 stays per address, not per prefix: the next address over has its own bucket.
        Assert.Equal(HttpStatusCode.Created, await RegisterFromAsync(client, "203.0.113.8", funnel));
        Assert.Equal(HttpStatusCode.Created, await RegisterFromAsync(client, "::ffff:203.0.113.9", funnel));
    }

    /// <summary>The rules are the Client module's (OAuthClientsTests); this is how each kind of refusal is answered.</summary>
    [Fact]
    public async Task Register_answers_a_refusal_with_its_oauth_error()
    {
        await using var h = await PublicHarness.StartAsync();
        using var client = h.NewClient();
        async Task<(HttpStatusCode, string?, string?)> Register(object request)
        {
            var response = await client.PostAsJsonAsync("/oauth/register", request);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return (response.StatusCode, body.GetProperty("error").GetString(), body.GetProperty("error_description").GetString());
        }

        Assert.Equal((HttpStatusCode.BadRequest, "invalid_redirect_uri", "redirect_uri 'http://claude.ai/cb' must use https."),
            await Register(new { redirect_uris = new[] { "http://claude.ai/cb" } }));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_client_metadata", "client_name must be at most 200 characters."),
            await Register(new { client_name = new string('n', 201), redirect_uris = new[] { Callback } }));
    }

    /// <summary>Counts the request body bytes the app reads, ahead of all of its middleware.</summary>
    private sealed class BodyReadCounter : IStartupFilter
    {
        public long Read;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, n) =>
            {
                ctx.Request.Body = new CountingStream(ctx.Request.Body, this);
                await n(ctx);
            });
            next(app);
        };

        private sealed class CountingStream(Stream inner, BodyReadCounter counter) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Count(await inner.ReadAsync(buffer, ct));
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            private int Count(int n)
            {
                Interlocked.Add(ref counter.Read, n);
                return n;
            }
        }
    }

    /// <summary>A JSON client_name that never ends, sent chunked (no Content-Length): <paramref name="total"/> bytes in all.</summary>
    private sealed class EndlessJson(long total) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var head = Encoding.UTF8.GetBytes("{\"redirect_uris\":[\"" + Callback + "\"],\"client_name\":\"");
            await stream.WriteAsync(head);
            var chunk = Enumerable.Repeat((byte)'a', 64 * 1024).ToArray();
            for (long written = head.Length; written < total; written += chunk.Length)
                await stream.WriteAsync(chunk);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    [Fact]
    public async Task Register_refuses_a_body_over_16_kb()
    {
        await using var h = await PublicHarness.StartAsync();
        using var client = h.NewClient();
        var body = JsonSerializer.Serialize(new { redirect_uris = new[] { Callback }, software_id = new string('a', 16 * 1024) });
        var response = await client.PostAsync("/oauth/register", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("invalid_client_metadata", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        // Just under the cap still registers.
        var fits = JsonSerializer.Serialize(new { redirect_uris = new[] { Callback }, software_id = new string('a', 15 * 1024) });
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/oauth/register", new StringContent(fits, Encoding.UTF8, "application/json"))).StatusCode);
    }

    [Fact]
    public async Task Register_stops_reading_a_chunked_body_at_the_cap()
    {
        var counter = new BodyReadCounter();
        await using var h = await PublicHarness.StartAsync(configure: b => b.Services.AddSingleton<IStartupFilter>(counter));
        using var client = h.NewClient();
        using var content = new EndlessJson(30L * 1024 * 1024);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var response = await client.PostAsync("/oauth/register", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.True(Interlocked.Read(ref counter.Read) < 256 * 1024, $"read {Interlocked.Read(ref counter.Read)} bytes");
    }

    [Fact]
    public async Task Client_supplied_values_are_logged_on_one_line()
    {
        await using var h = await PublicHarness.StartAsync();
        using var client = h.NewClient();
        var registered = await client.PostAsJsonAsync("/oauth/register",
            new { client_name = "Evil\r\nFAKE entry\u2028\u0085\u001b[31m", redirect_uris = new[] { Callback } });
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        await AssertInvalidClientAsync(TokenAsync(h, new() { ["grant_type"] = "refresh_token", ["client_id"] = "mcp_x\r\nFAKE refusal\u2029", ["refresh_token"] = "t" }));

        static bool Unsafe(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';
        var registration = Assert.Single(h.Logs.Lines, l => l.Contains("registered"));
        Assert.Contains("EvilFAKE entry[31m", registration);
        Assert.DoesNotContain(registration, Unsafe);
        var refusal = Assert.Single(h.Logs.Lines, l => l.Contains("token request refused"));
        Assert.Contains("mcp_xFAKE refusal", refusal);
        Assert.DoesNotContain(refusal, Unsafe);
    }

    private static async Task AssertInvalidClientAsync(Task<(HttpStatusCode Status, JsonElement Body)> call)
    {
        var (status, body) = await call;
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("invalid_client", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Full_flow_logs_hold_no_secret_values()
    {
        await using var h = await PublicHarness.StartAsync(writes: true, configure: b => b.Logging.SetMinimumLevel(LogLevel.Trace));
        h.Unifi.WithSite();
        var clientId = await RegisterAsync(h);
        var code = await AuthorizeAsync(h, clientId);
        var tokens = await ExchangeAsync(h, clientId, code);
        await using (var mcp = await McpClientAsync(h, tokens.Access))
        {
            await mcp.ListToolsAsync();
            await mcp.CallToolAsync("call_read_operation", new Dictionary<string, object?> { ["operation"] = "get_info" });
        }
        var refreshed = await RefreshOkAsync(h, clientId, tokens.Refresh);
        using (var client = h.NewClient())
            await client.PostAsync("/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshed.Refresh }));
        await RefreshAsync(h, clientId, tokens.Refresh); // reuse: logged as a warning

        Assert.Contains(h.Unifi.Requests, r => r.ApiKey == Harness.ApiKey); // the key was really used
        Assert.Contains(h.Logs.Lines, l => l.Contains("issued"));
        var cookie = h.Cookies.Get(PublicHarness.BaseAddress, GoogleSignIn.CookieScheme)!.Value;
        string[] secrets =
        [
            code, tokens.Access, tokens.Refresh, refreshed.Access, refreshed.Refresh, cookie,
            h.Google.ClientSecret, PublicHarness.DataKey, Harness.ApiKey, .. h.Google.Issued,
            // A token's signature alone is enough to spot one cut into a log line.
            tokens.Access.Split('.')[2],
        ];
        foreach (var (secret, i) in secrets.Select((s, i) => (s, i)))
        {
            var leak = h.Logs.Lines.FirstOrDefault(l => l.Contains(secret, StringComparison.Ordinal));
            Assert.True(leak is null, $"secret #{i} in the log: {leak}");
        }
    }

    // ---------------------------------------------------------------------------------------------- reconnecting after a revoke

    /// <summary>After the family is gone, connecting again must ask again and then give a refresh token that works.</summary>
    private static async Task ReconnectWorksAsync(PublicHarness h, string clientId)
    {
        var code = await AuthorizeAsync(h, clientId, expectConsentPage: true);
        var tokens = await ExchangeAsync(h, clientId, code);
        var refreshed = await RefreshOkAsync(h, clientId, tokens.Refresh);
        Assert.Equal(HttpStatusCode.OK, await InitializeAsync(h, refreshed.Access));
        await RefreshOkAsync(h, clientId, refreshed.Refresh);
    }

    [Fact]
    public async Task Reconnect_after_revoke_asks_again_and_refresh_works()
    {
        var metadata = new FakeMetadata();
        await using var h = await PublicHarness.StartAsync(configure: ServeMetadata(metadata));
        // CIMD clients such as Claude keep one consent key for good, so they are the ones a stale family would trap.
        var tokens = await ExchangeAsync(h, CimdClientId, await AuthorizeAsync(h, CimdClientId));
        await RevokeAsync(h, tokens.Refresh);
        await ReconnectWorksAsync(h, CimdClientId);
    }

    [Fact]
    public async Task Reconnect_after_reuse_detection_asks_again_and_refresh_works()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var first = await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));
        await RefreshOkAsync(h, clientId, first.Refresh);
        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, first.Refresh)); // a benign retry looks the same
        await ReconnectWorksAsync(h, clientId);
    }

    [Fact]
    public async Task Reconnect_after_the_address_is_restored_asks_again_and_refresh_works()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var tokens = await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));
        File.WriteAllText(h.AllowedGoogleEmailsFile, "");
        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, tokens.Refresh));
        File.WriteAllText(h.AllowedGoogleEmailsFile, PublicHarness.GoogleEmail + "\n");
        await ReconnectWorksAsync(h, clientId);
    }

    [Fact]
    public async Task Refresh_with_wrong_resource_is_invalid_target()
    {
        await using var h = await PublicHarness.StartAsync();
        var clientId = await RegisterAsync(h);
        var tokens = await ExchangeAsync(h, clientId, await AuthorizeAsync(h, clientId));

        var (status, body) = await TokenAsync(h, new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = clientId, ["refresh_token"] = tokens.Refresh, ["resource"] = "https://evil.example/mcp",
        });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_target", body.GetProperty("error").GetString());

        // The token was not spent: the right resource (or none) still refreshes.
        var (ok, okBody) = await TokenAsync(h, new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = clientId, ["refresh_token"] = tokens.Refresh, ["resource"] = Resource,
        });
        Assert.True(ok == HttpStatusCode.OK, okBody.ToString());
    }

    [Fact]
    public async Task Token_refusals_are_logged_with_reason_and_ip_and_no_secrets()
    {
        const string ip = "203.0.113.9";
        await using var h = await PublicHarness.StartAsync(configure: b => b.Logging.SetMinimumLevel(LogLevel.Trace));
        var clientId = await RegisterAsync(h);
        var wrongVerifier = Verifier.Replace('d', 'e');

        var badPkceCode = await AuthorizeAsync(h, clientId);
        await AssertInvalidGrantAsync(TokenAsync(h, new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = badPkceCode, ["code_verifier"] = wrongVerifier,
        }, ip));
        await AssertInvalidGrantAsync(TokenAsync(h, new() // the code was spent by the failed attempt
        {
            ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = badPkceCode, ["code_verifier"] = Verifier,
        }, ip));

        var code = await AuthorizeAsync(h, clientId);
        var tokens = await ExchangeAsync(h, clientId, code);
        await TokenAsync(h, new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = clientId, ["refresh_token"] = tokens.Refresh, ["resource"] = "https://evil.example/mcp",
        }, ip);
        var refreshed = await RefreshOkAsync(h, clientId, tokens.Refresh);
        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, tokens.Refresh, ip)); // reuse
        await AssertInvalidGrantAsync(RefreshAsync(h, clientId, "not-a-token-" + Guid.NewGuid(), ip)); // unknown

        string Line(string reason) => Assert.Single(h.Logs.Lines,
            l => l.Contains("refused") && l.Contains(reason, StringComparison.OrdinalIgnoreCase) && l.Contains(clientId) && l.Contains(ip));
        Line("PKCE");
        Line("code is invalid, expired or already used");
        Line("invalid_target");
        Line("reuse");
        Line("refresh token is invalid or expired");

        string[] secrets = [badPkceCode, code, Verifier, wrongVerifier, tokens.Access, tokens.Refresh, refreshed.Access, refreshed.Refresh];
        foreach (var (secret, i) in secrets.Select((s, i) => (s, i)))
        {
            var leak = h.Logs.Lines.FirstOrDefault(l => l.Contains(secret, StringComparison.Ordinal));
            Assert.True(leak is null, $"secret #{i} in the log: {leak}");
        }
    }

    // ---------------------------------------------------------------------------------------------- broken keyring

    [Fact]
    public async Task Lost_keyring_with_a_stored_signing_key_answers_503()
    {
        var dataDir = Directory.CreateTempSubdirectory("unifi-mcp-lostkeys").FullName;
        try
        {
            await using (var first = await PublicHarness.StartAsync(dataDir: dataDir))
            using (var client = first.NewClient())
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/oauth/jwks")).StatusCode); // generates and stores the key
            Directory.Delete(Path.Combine(dataDir, "keys"), recursive: true);

            // Same data key, empty keyring: the keyring check passes, but the stored signing key cannot be unwrapped.
            await using var second = await PublicHarness.StartAsync(dataDir: dataDir,
                listenerOf: ctx => ctx.Request.Headers.ContainsKey("X-Test-Tailnet") ? Listener.Tailnet : Listener.Public);
            using var internet = second.NewClient();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await internet.GetAsync("/oauth/jwks")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await internet.PostAsync("/mcp", new StringContent(Initialize, Encoding.UTF8, "application/json"))).StatusCode);
            Assert.Equal("signing key cannot be unprotected with the current keyring", second.App.Services.GetRequiredService<ConnectorState>().Reason);

            using var tailnet = second.NewClient();
            tailnet.DefaultRequestHeaders.Add("X-Test-Tailnet", "1");
            Assert.Equal("ok", await tailnet.GetStringAsync("/healthz"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Unreadable_signing_key_found_while_serving_answers_503_not_500()
    {
        await using var h = await PublicHarness.StartAsync();
        // No key at startup; one appears that this keyring did not wrap.
        await new SqliteOAuthStore(Path.Combine(h.Settings.DataDir, "oauth.db"), System.TimeProvider.System)
            .SaveSigningKeyIfAbsentAsync(new SigningKey { KeyId = "k1", ProtectedPrivateKey = "CfDJ8not-a-real-payload" });

        using var client = h.NewClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/oauth/jwks")).StatusCode);
        Assert.Equal("signing key cannot be unprotected with the current keyring", h.App.Services.GetRequiredService<ConnectorState>().Reason);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/.well-known/oauth-authorization-server")).StatusCode);
    }
}
