using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace UnifiMcp.Tests;

/// <summary>
/// The public listener's cap on request bodies outside <c>/mcp</c>, against Kestrel on a loopback port: a TestServer
/// enforces no body limit, so only the real server shows the 413.
/// </summary>
public sealed class PublicBodyLimitTests
{
    private const int Oversized = 200 * 1024;

    /// <summary>
    /// A body sent chunked: it declares no length for the server to refuse it by. With a pause, the first chunk is on
    /// the wire that long before the rest, so the server reads it while the body is still under the cap.
    /// </summary>
    private sealed class Chunked : HttpContent
    {
        private readonly byte[] _body;
        private readonly TimeSpan _pause;

        public Chunked(HttpContent content, TimeSpan pause = default)
        {
            _body = content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            _pause = pause;
            Headers.ContentType = content.Headers.ContentType;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var sent = 0; sent < _body.Length; sent += 16 * 1024)
            {
                await stream.WriteAsync(_body.AsMemory(sent, Math.Min(16 * 1024, _body.Length - sent)));
                if (sent == 0 && _pause > TimeSpan.Zero)
                {
                    await stream.FlushAsync();
                    await Task.Delay(_pause);
                }
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private static HttpContent Form(string field, int valueLength, bool chunked)
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string> { [field] = new string('a', valueLength) });
        return chunked ? new Chunked(form) : form;
    }

    /// <summary>Nothing reached Kestrel as an unhandled exception, and nothing was logged as an error.</summary>
    private static void AssertNoError(PublicHarness h) =>
        Assert.DoesNotContain(h.Logs.Entries, e => e.Level >= LogLevel.Error || e.Line.Contains("unhandled exception", StringComparison.OrdinalIgnoreCase));

    [Theory]
    [InlineData("/oauth/consent", "request", false)]
    [InlineData("/oauth/consent", "request", true)]
    [InlineData("/oauth/token", "code", false)]
    [InlineData("/oauth/token", "code", true)]
    [InlineData("/oauth/revoke", "token", false)]
    [InlineData("/oauth/revoke", "token", true)]
    [InlineData("/signin-code", "code", false)]
    [InlineData("/signin-code", "code", true)]
    public async Task A_form_over_the_cap_is_answered_413(string path, string field, bool chunked)
    {
        await using var h = await PublicHarness.StartAsync(signIn: SignInMode.Code, kestrel: true);
        using var client = h.NewClient();

        var response = await client.PostAsync(path, Form(field, Oversized, chunked));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        AssertNoError(h);
    }

    // The form reader has limits of its own, and takes at most 1,024 values. A body that passes that in its first chunk
    // is refused by the reader before the server has seen enough bytes to refuse it by the cap.
    [Fact]
    public async Task A_chunked_form_over_the_cap_with_too_many_fields_in_its_first_chunk_is_answered_413()
    {
        await using var h = await PublicHarness.StartAsync(kestrel: true);
        using var client = h.NewClient();
        var form = new FormUrlEncodedContent(Enumerable.Range(0, 20_000).Select(i => KeyValuePair.Create($"f{i}", "a")));
        Assert.True((await form.ReadAsByteArrayAsync()).Length > PublicGate.MaxPublicBodyBytes);

        var response = await client.PostAsync("/oauth/consent", new Chunked(form, pause: TimeSpan.FromSeconds(1)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        AssertNoError(h);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_form_under_the_cap_is_still_read(bool chunked)
    {
        await using var h = await PublicHarness.StartAsync(kestrel: true);
        using var client = h.NewClient();

        // Not a request this server signed, so the consent route itself answers: it read the form.
        var response = await client.PostAsync("/oauth/consent", Form("request", PublicGate.MaxPublicBodyBytes - 1024, chunked));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("This request has expired", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_whole_flow_works_under_the_cap()
    {
        await using var h = await PublicHarness.StartAsync(kestrel: true);
        var clientId = await OAuthFlowTests.RegisterAsync(h);

        var code = await OAuthFlowTests.AuthorizeAsync(h, clientId, expectConsentPage: true);
        var tokens = await OAuthFlowTests.ExchangeAsync(h, clientId, code);

        var (status, _) = await OAuthFlowTests.RefreshAsync(h, clientId, tokens.Refresh);
        Assert.Equal(HttpStatusCode.OK, status);
        AssertNoError(h);
    }

    [Fact]
    public async Task The_mcp_endpoint_keeps_its_own_limit()
    {
        await using var h = await PublicHarness.StartAsync(kestrel: true);
        var clientId = await OAuthFlowTests.RegisterAsync(h);
        var tokens = await OAuthFlowTests.ExchangeAsync(h, clientId, await OAuthFlowTests.AuthorizeAsync(h, clientId));

        var initialize = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = new string('n', Oversized), version = "1" } },
        });
        using var client = h.NewClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(initialize, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.Access);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registration_keeps_its_own_smaller_cap_and_its_own_answer(bool chunked)
    {
        await using var h = await PublicHarness.StartAsync(kestrel: true);
        using var client = h.NewClient();
        var json = JsonContent.Create(new { redirect_uris = new[] { OAuthFlowTests.Callback }, software_id = new string('a', Oversized) });
        await json.LoadIntoBufferAsync();

        var response = await client.PostAsync("/oauth/register", chunked ? new Chunked(json) : json);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("invalid_client_metadata", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        AssertNoError(h);
    }
}
