using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnifiMcp.Tests;

/// <summary>
/// SPIKE (Phase 0, step 4 of the Codex plan): what <see cref="HttpServerSessionMode.StatefulForInitializeClients"/> does
/// for a 2025-06-18 client that declares form elicitation (as Codex does), and for a 2026-07-28 (MRTR) client beside it.
/// Not product tests: each one records an SDK behaviour Phase 2 depends on.
/// </summary>
public class CodexSessionSpikeTests
{
    private const string Tool = "create_dns_policy";
    private const string Legacy = "2025-06-18";
    private static readonly string PostPath = $"/v1/sites/{Harness.SiteId}/dns/policies";

    private static async Task<Harness> StartAsync(HttpServerSessionMode mode = HttpServerSessionMode.StatefulForInitializeClients,
        Action<Microsoft.AspNetCore.Builder.WebApplicationBuilder>? configure = null, TimeSpan? keepAlive = null)
    {
        var h = await Harness.StartAsync(writes: true, sessionMode: mode, configure: configure, sseKeepAlive: keepAlive ?? TimeSpan.Zero,
            // The harness's own client connects at the newest revision; it is not used here.
            login: Harness.Login);
        h.Unifi.WithSite().Route("POST", PostPath, """{"id":"new"}""", 201);
        return h;
    }

    private static Dictionary<string, object?> Body() => new() { ["body"] = new { type = "A_RECORD", domain = "x.test" } };

    private static int Posts(Harness h) => h.Unifi.Requests.Count(r => r.Method == "POST");

    /// <summary>A client like Codex: pins 2025-06-18 (initialize handshake) and declares form elicitation.</summary>
    private static Task<McpClient> ConnectLegacyAsync(Harness h, Recorder recorder, Func<ElicitRequestParams, ElicitResult>? answer,
        string protocolVersion = Legacy)
    {
        var options = new McpClientOptions { ProtocolVersion = protocolVersion };
        if (answer is not null)
        {
            options.Capabilities = new() { Elicitation = new() { Form = new() } };
            options.Handlers.ElicitationHandler = (p, _) => new ValueTask<ElicitResult>(answer(p!));
        }
        var http = new HttpClient(recorder.Wrap(h.App)) { BaseAddress = h.Http.BaseAddress };
        http.DefaultRequestHeaders.Add(CallerPolicy.LoginHeader, Harness.Login);
        return McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(h.Http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            Name = "codex-like",
        }, http, loggerFactory: null, ownsHttpClient: true), options);
    }

    private static ElicitResult Approve(ElicitRequestParams _) =>
        new() { Action = "accept", Content = new Dictionary<string, JsonElement> { ["approve"] = JsonSerializer.SerializeToElement(true) } };

    // Q1 + Q2 + Q5: the end-to-end proof.
    [Fact]
    public async Task A_2025_06_18_client_with_form_elicitation_gets_a_session_and_an_elicitation_create_and_the_write_runs_once()
    {
        await using var h = await StartAsync();
        var recorder = new Recorder();
        var asked = new List<ElicitRequestParams>();
        await using var codex = await ConnectLegacyAsync(h, recorder, p => { asked.Add(p); return Approve(p); });

        Assert.Equal(Legacy, codex.NegotiatedProtocolVersion);
        var r = await codex.CallToolAsync(Tool, Body());
        var text = string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text));

        Assert.False(r.IsError == true, text);
        Assert.Contains("new", text);
        var form = Assert.Single(asked);
        Assert.Contains($"POST {PostPath}", form.Message);
        Assert.Equal(1, Posts(h));
        Assert.Contains($"{Harness.Login} {Tool} POST {PostPath} -> 201 (approved by form)", h.Logs.Lines);

        // The initialize answer minted a session, and every later request carried it.
        var init = recorder.Exchanges.First(e => e.RequestBody.Contains("\"initialize\""));
        Assert.False(string.IsNullOrEmpty(init.ResponseSessionId));
        Assert.All(recorder.Exchanges.Skip(1), e => Assert.Equal(init.ResponseSessionId, e.RequestSessionId));
        // The form went out as an ordinary JSON-RPC request on the tools/call POST's own SSE stream, not as an
        // InputRequiredResult, and the owner's answer came back on a POST of its own.
        var call = recorder.Exchanges.Single(e => e.RequestBody.Contains("\"tools/call\""));
        Assert.Equal("text/event-stream", call.ResponseContentType);
        Assert.Contains("\"method\":\"elicitation/create\"", call.ResponseBody);
        Assert.DoesNotContain("input_required", call.ResponseBody);
        Assert.Contains(recorder.Exchanges, e => e.RequestBody.Contains("\"approve\":true") && e.Status == HttpStatusCode.Accepted);
    }

    // Q1: Claude is not pushed off MRTR.
    [Fact]
    public async Task A_2026_07_28_client_on_the_same_host_stays_stateless_and_still_gets_the_form_as_input_required()
    {
        await using var h = await StartAsync();
        var recorder = new Recorder();
        var http = new HttpClient(recorder.Wrap(h.App)) { BaseAddress = h.Http.BaseAddress };
        http.DefaultRequestHeaders.Add(CallerPolicy.LoginHeader, Harness.Login);
        var options = new McpClientOptions();
        options.Handlers.ElicitationHandler = (p, _) => new ValueTask<ElicitResult>(new ElicitResult { Action = "accept" });
        await using var claude = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(h.Http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            Name = "claude-like",
        }, http, loggerFactory: null, ownsHttpClient: true), options);

        Assert.Equal("2026-07-28", claude.NegotiatedProtocolVersion);
        var r = await claude.CallToolAsync(Tool, Body());

        Assert.False(r.IsError == true);
        Assert.Equal(1, Posts(h));
        Assert.All(recorder.Exchanges, e => Assert.Null(e.ResponseSessionId));
        // The form rides inside the input_required result; the client never answers a server-to-client request.
        Assert.DoesNotContain(recorder.Exchanges, e => e.RequestBody.Contains("\"result\":"));
        Assert.Contains(recorder.Exchanges, e => e.ResponseBody.Contains("input_required"));
    }

    // Today's behaviour, for contrast: stateless refuses the same client.
    [Fact]
    public async Task On_todays_stateless_host_the_same_2025_06_18_client_is_refused()
    {
        await using var h = await StartAsync(HttpServerSessionMode.Stateless);
        var recorder = new Recorder();
        var asked = 0;
        await using var codex = await ConnectLegacyAsync(h, recorder, p => { asked++; return Approve(p); });

        var r = await codex.CallToolAsync(Tool, Body());

        Assert.True(r.IsError == true);
        Assert.Equal(0, asked);
        Assert.Equal(0, Posts(h));
        Assert.All(recorder.Exchanges, e => Assert.Null(e.ResponseSessionId));
    }

    [Fact]
    public async Task A_2025_06_18_client_without_elicitation_is_still_refused_on_the_hybrid_host()
    {
        await using var h = await StartAsync();
        await using var codex = await ConnectLegacyAsync(h, new Recorder(), answer: null);

        var r = await codex.CallToolAsync(Tool, Body());

        Assert.True(r.IsError == true);
        Assert.Contains("cannot show one", string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        Assert.Equal(0, Posts(h));
    }

    // Q3: nothing is written on the held tools/call stream while the owner reads the form.
    [Fact]
    public async Task Nothing_is_written_on_the_held_stream_while_the_form_is_open()
    {
        await using var h = await StartAsync();
        var recorder = new Recorder();
        var wait = TimeSpan.FromSeconds(3);
        await using var codex = await ConnectLegacyAsync(h, recorder, p => { Thread.Sleep(wait); return Approve(p); });

        var r = await codex.CallToolAsync(Tool, Body());

        Assert.False(r.IsError == true);
        var call = recorder.Exchanges.Single(e => e.RequestBody.Contains("\"tools/call\""));
        // Chunks as the client read them: the elicitation/create event, then nothing until the result.
        var elicit = call.Chunks.FindIndex(c => c.Text.Contains("elicitation/create"));
        var result = call.Chunks.FindIndex(c => c.Text.Contains("\"result\""));
        Assert.True(elicit >= 0 && result > elicit, string.Join(" | ", call.Chunks.Select(c => $"{c.At.TotalMilliseconds:F0}ms {c.Text.Length}b")));
        Assert.Equal(elicit + 1, result);
        Assert.True(call.Chunks[result].At - call.Chunks[elicit].At >= wait - TimeSpan.FromMilliseconds(200));
    }

    // Q3, the fix: the spike's SseKeepAliveStream fills the silence with SSE comments, and the client never notices.
    [Fact]
    public async Task With_the_keep_alive_on_comments_fill_the_held_stream_and_the_write_still_runs_once()
    {
        await using var h = await StartAsync(keepAlive: TimeSpan.FromMilliseconds(500));
        var recorder = new Recorder();
        await using var codex = await ConnectLegacyAsync(h, recorder, p => { Thread.Sleep(TimeSpan.FromSeconds(3)); return Approve(p); });

        var r = await codex.CallToolAsync(Tool, Body());

        Assert.False(r.IsError == true);
        Assert.Equal(1, Posts(h));
        var call = recorder.Exchanges.Single(e => e.RequestBody.Contains("\"tools/call\""));
        var elicit = call.Chunks.FindIndex(c => c.Text.Contains("elicitation/create"));
        var result = call.Chunks.FindIndex(c => c.Text.Contains("\"result\""));
        var between = call.Chunks.Skip(elicit + 1).Take(result - elicit - 1).ToList();
        Assert.InRange(between.Count, 3, 8); // about one every 500 ms over 3 s
        Assert.All(between, c => Assert.Equal(": keep-alive\n\n", c.Text));
    }

    // Q3, the risk: the tool runs on the session's token, not the POST's. When a proxy cuts the held stream after the
    // form went out, the tool keeps waiting; if the owner then accepts, the answer arrives on a POST of its own and the
    // write RUNS, while its result has nowhere to go. "A cut stream sends nothing" does not hold in stateful mode.
    [Fact]
    public async Task A_form_accepted_after_its_stream_was_cut_still_runs_the_write()
    {
        await using var h = await StartAsync();
        var sessionId = await InitializeAsync(h, Harness.Login);
        using (var initialized = Post("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Harness.Login, sessionId))
            Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(initialized)).StatusCode);

        var args = JsonSerializer.Serialize(Body());
        using var call = Post($$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{Tool}}}","arguments":{{{args}}}}}""", Harness.Login, sessionId);
        using var cut = new CancellationTokenSource();
        var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cut.Token);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cut.Token));
        string? line;
        JsonElement request = default;
        while ((line = await reader.ReadLineAsync(cut.Token)) is not null)
            if (line.StartsWith("data: ", StringComparison.Ordinal) && line.Contains("elicitation/create"))
            {
                request = JsonDocument.Parse(line[6..]).RootElement.Clone();
                break;
            }
        Assert.Equal("elicitation/create", request.GetProperty("method").GetString());
        // The proxy cuts the held stream.
        await cut.CancelAsync();
        response.Dispose();
        Assert.Equal(0, Posts(h));

        // The form was still on screen; the owner accepts.
        var id = request.GetProperty("id").GetRawText();
        using var answer = Post($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"action":"accept","content":{"approve":true}}}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(answer)).StatusCode);

        for (var i = 0; i < 50 && Posts(h) == 0; i++) await Task.Delay(100);
        Assert.Equal(1, Posts(h));
        Assert.Contains($"{Harness.Login} {Tool} POST {PostPath} -> 201 (approved by form)", h.Logs.Lines);
    }

    // Q4: a stale or unknown session id.
    [Fact]
    public async Task An_unknown_session_id_gets_404_with_code_32001()
    {
        await using var h = await StartAsync();
        using var req = Post("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Harness.Login, sessionId: "not-a-session");

        using var resp = await h.Http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Contains("-32001", body);
        Assert.Contains("Session not found", body);
    }

    [Fact]
    public async Task A_non_initialize_request_with_no_session_id_gets_400_at_2025_06_18()
    {
        await using var h = await StartAsync();
        using var req = Post("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Harness.Login);

        using var resp = await h.Http.SendAsync(req);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("A new session can only be created by an initialize request", await resp.Content.ReadAsStringAsync());
    }

    // Q4: user binding. The session remembers the first of NameIdentifier, sub, Upn (type, value and issuer).
    [Fact]
    public async Task A_session_is_refused_to_another_login()
    {
        await using var h = await StartAsync();
        const string other = "other@example.test";
        await File.AppendAllTextAsync(Path.Combine(h.Dir, "logins"), other + "\n");
        var sessionId = await InitializeAsync(h, Harness.Login);

        using var mine = Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Harness.Login, sessionId);
        using var theirs = Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", other, sessionId);
        using var ok = await h.Http.SendAsync(mine);
        using var refused = await h.Http.SendAsync(theirs);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("does not match the user who initiated the session", await refused.Content.ReadAsStringAsync());
    }

    // Q2 detail: the SDK's backcompat resolver hands the tool the whole ElicitResult, content included, and applies
    // schema defaults to an accept that left a field out (ElicitResult.WithDefaults). A required boolean for D3 must
    // therefore carry no default, or "accept, {}" arrives as approve:true.
    [Theory]
    [InlineData(false, "{}", "accept {}")]
    [InlineData(true, "{}", "accept {\"approve\":true}")]
    [InlineData(false, "{\"approve\":true}", "accept {\"approve\":true}")]
    [InlineData(false, "{\"approve\":\"true\"}", "accept {\"approve\":\"true\"}")]
    public async Task The_tool_sees_the_answers_content_and_schema_defaults_are_filled_in_server_side(bool withDefault, string sent, string seen)
    {
        await using var h = await StartAsync(configure: b => b.Services.AddSingleton<McpServerTool>(new EchoTool(withDefault)));
        var content = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(sent)!;
        await using var codex = await ConnectLegacyAsync(h, new Recorder(), _ => new ElicitResult { Action = "accept", Content = content });

        var r = await codex.CallToolAsync(EchoTool.Name, new Dictionary<string, object?>());

        Assert.Equal(seen, Assert.IsType<TextContentBlock>(Assert.Single(r.Content)).Text);
    }

    private static async Task<string> InitializeAsync(Harness h, string login)
    {
        using var req = Post($$$$"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"{{{{Legacy}}}}","capabilities":{"elicitation":{}},"clientInfo":{"name":"raw","version":"1"}}}""", login);
        using var resp = await h.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return resp.Headers.GetValues("Mcp-Session-Id").Single();
    }

    private static HttpRequestMessage Post(string json, string login, string? sessionId = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.Add("MCP-Protocol-Version", Legacy);
        req.Headers.Add(CallerPolicy.LoginHeader, login);
        if (sessionId is not null) req.Headers.Add("Mcp-Session-Id", sessionId);
        return req;
    }

    /// <summary>Throws for a form, then answers with what came back, as "action content".</summary>
    private sealed class EchoTool(bool withDefault) : McpServerTool
    {
        public const string Name = "spike_echo";
        public override Tool ProtocolTool { get; } = new() { Name = Name, InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) };
        public override IReadOnlyList<object> Metadata { get; } = [];

        public override ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
        {
            if (request.Params?.InputResponses?.TryGetValue("approve", out var response) == true && response is not null)
            {
                var answer = response.Deserialize(InputResponse.ElicitResultJsonTypeInfo)!;
                var content = answer.Content is null ? "null" : JsonSerializer.Serialize(answer.Content);
                return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = $"{answer.Action} {content}" }] });
            }
            var schema = new ElicitRequestParams.RequestSchema
            {
                Properties = { ["approve"] = new ElicitRequestParams.BooleanSchema { Default = withDefault ? true : null } },
                Required = ["approve"],
            };
            throw new InputRequiredException(
                new Dictionary<string, InputRequest> { ["approve"] = InputRequest.ForElicitation(new() { Message = "ok?", RequestedSchema = schema }) },
                "state");
        }
    }

    /// <summary>Records every exchange the client makes: headers, bodies, and the response read as it arrived.</summary>
    private sealed class Recorder
    {
        public sealed record Chunk(TimeSpan At, string Text);

        public sealed class Exchange
        {
            public required string RequestBody { get; init; }
            public string? RequestSessionId { get; init; }
            public HttpStatusCode Status { get; set; }
            public string? ResponseSessionId { get; set; }
            public string? ResponseContentType { get; set; }
            public List<Chunk> Chunks { get; } = [];
            public string ResponseBody => string.Concat(Chunks.Select(c => c.Text));
        }

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        public List<Exchange> Exchanges { get; } = [];

        public HttpMessageHandler Wrap(Microsoft.AspNetCore.Builder.WebApplication app) =>
            new Handler(this, app.GetTestServer().CreateHandler());

        private sealed class Handler(Recorder recorder, HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                var exchange = new Exchange
                {
                    RequestBody = body,
                    RequestSessionId = request.Headers.TryGetValues("Mcp-Session-Id", out var s) ? s.Single() : null,
                };
                lock (recorder.Exchanges) recorder.Exchanges.Add(exchange);
                var response = await base.SendAsync(request, cancellationToken);
                exchange.Status = response.StatusCode;
                exchange.ResponseSessionId = response.Headers.TryGetValues("Mcp-Session-Id", out var r) ? r.Single() : null;
                exchange.ResponseContentType = response.Content.Headers.ContentType?.MediaType;
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var content = new StreamContent(new Tap(stream, recorder._clock, exchange));
                foreach (var header in response.Content.Headers) content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = content;
                return response;
            }
        }

        private sealed class Tap(Stream inner, Stopwatch clock, Exchange exchange) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var n = await inner.ReadAsync(buffer, cancellationToken);
                if (n > 0) lock (exchange.Chunks) exchange.Chunks.Add(new(clock.Elapsed, Encoding.UTF8.GetString(buffer.Span[..n])));
                return n;
            }

            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        }
    }
}
