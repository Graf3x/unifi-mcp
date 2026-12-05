using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnifiMcp.Tests;

/// <summary>
/// Sessions for clients that use the initialize handshake (docs/adr/0003): a 2025-06-18 client that declares form
/// elicitation, as Codex does, gets the owner's form as <c>elicitation/create</c>, while a 2026-07-28 client (Claude) on the
/// same host stays stateless and gets it as "input required". Also what a session is bound to, how a stale one is
/// answered, the keep-alive on the held stream, and what happens when that stream is cut.
/// </summary>
public class SessionTests
{
    private const string Tool = "create_dns_policy";
    internal const string Legacy = "2025-06-18";
    private static readonly string PostPath = $"/v1/sites/{Harness.SiteId}/dns/policies";

    private static async Task<Harness> StartAsync(HttpServerSessionMode? mode = null,
        Action<Microsoft.AspNetCore.Builder.WebApplicationBuilder>? configure = null, TimeSpan? keepAlive = null, bool confirmFallback = false)
    {
        var h = await Harness.StartAsync(writes: true, sessionMode: mode, configure: configure, sseKeepAlive: keepAlive ?? TimeSpan.Zero,
            confirmFallback: confirmFallback);
        h.Unifi.WithSite().Route("POST", PostPath, """{"id":"new"}""", 201);
        return h;
    }

    private static Dictionary<string, object?> Body() => new() { ["body"] = new { type = "A_RECORD", domain = "x.test" } };

    private static int Posts(Harness h) => h.Unifi.Requests.Count(r => r.Method == "POST");

    /// <summary>A client like Codex: pins 2025-06-18 (the initialize handshake) and declares form elicitation.</summary>
    private static Task<McpClient> ConnectLegacyAsync(Harness h, Recorder recorder, Func<ElicitRequestParams, ElicitResult>? answer)
    {
        var options = new McpClientOptions { ProtocolVersion = Legacy, ClientInfo = new Implementation { Name = "codex-like", Version = "0.174.0" } };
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

    private static ElicitResult Approve(ElicitRequestParams _) => Harness.Owner("accept");

    private static void AssertTheForm(ElicitRequestParams form)
    {
        Assert.Contains($"POST {PostPath}", form.Message);
        var schema = form.RequestedSchema!;
        var approve = Assert.IsType<ElicitRequestParams.BooleanSchema>(Assert.Single(schema.Properties, p => p.Key == "approve").Value);
        Assert.Null(approve.Default); // the SDK would copy a default into an accept that left the field out
        Assert.Equal(["approve"], schema.Required);
    }

    [Fact]
    public void The_host_keeps_sessions_for_initialize_clients_only() =>
        Assert.Equal(HttpServerSessionMode.StatefulForInitializeClients, McpHost.SessionMode);

    [Fact]
    public async Task A_2025_06_18_client_with_form_elicitation_gets_the_form_and_approve_true_sends_the_write_once()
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
        AssertTheForm(Assert.Single(asked));
        Assert.Equal(1, Posts(h));
        Assert.Contains($"{Harness.Login} {Tool} POST {PostPath} -> 201 (approved by form via elicit, client codex-like 0.174.0)", h.Logs.Lines);

        // The initialize answer opened a session, and every later request carried it.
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

    [Fact]
    public async Task A_2026_07_28_client_on_the_same_host_stays_stateless_and_gets_the_form_as_input_required_with_a_sealed_token()
    {
        await using var h = await StartAsync();
        var recorder = new Recorder();
        var http = new HttpClient(recorder.Wrap(h.App)) { BaseAddress = h.Http.BaseAddress };
        http.DefaultRequestHeaders.Add(CallerPolicy.LoginHeader, Harness.Login);
        var options = new McpClientOptions();
        var asked = new List<ElicitRequestParams>();
        options.Handlers.ElicitationHandler = (p, _) => { asked.Add(p!); return new ValueTask<ElicitResult>(Approve(p!)); };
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
        AssertTheForm(Assert.Single(asked));
        Assert.All(recorder.Exchanges, e => Assert.Null(e.ResponseSessionId));
        // The form rides inside the input_required result with the sealed token; the client never answers a
        // server-to-client request, and sends the token back with the owner's answer.
        Assert.DoesNotContain(recorder.Exchanges, e => e.RequestBody.Contains("\"result\":"));
        var input = Assert.Single(recorder.Exchanges, e => e.ResponseBody.Contains("input_required"));
        using var result = JsonDocument.Parse(input.ResponseBody[(input.ResponseBody.IndexOf('{'))..].Split('\n')[0]);
        var state = result.RootElement.GetProperty("result").GetProperty("requestState").GetString();
        Assert.False(string.IsNullOrEmpty(state));
        Assert.Contains(recorder.Exchanges, e => e.RequestBody.Contains(state!) && e.RequestBody.Contains("\"approve\":true"));
        Assert.Contains(h.Logs.Lines, l => l.StartsWith($"{Harness.Login} {Tool} POST {PostPath} -> 201 (approved by form via mrtr, client ", StringComparison.Ordinal));
    }

    // The tool waits on the session, not on the request. Once the stream that showed the form is gone, an answer that
    // still arrives (the client kept the form on screen) sends nothing: nobody would see the result.
    [Fact]
    public async Task A_form_approved_after_its_stream_was_cut_sends_nothing()
    {
        await using var h = await StartAsync();
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        var args = JsonSerializer.Serialize(Body());
        using var call = Raw.Post($$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{Tool}}}","arguments":{{{args}}}}}""", Harness.Login, sessionId);
        using var cut = new CancellationTokenSource();
        var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cut.Token);
        var request = await Raw.ReadElicitationAsync(response, cut.Token);
        // The proxy cuts the held stream.
        await cut.CancelAsync();
        response.Dispose();

        // The form was still on screen; the owner approves it.
        var id = request.GetProperty("id").GetRawText();
        using var answer = Raw.Post($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"action":"accept","content":{"approve":true}}}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(answer)).StatusCode);

        const string NotSent = $"{Harness.Login} {Tool} not sent: approved by form after its request was gone (via elicit, client raw 1)";
        for (var i = 0; i < 100 && !h.Logs.Lines.Contains(NotSent); i++) await Task.Delay(50);
        Assert.Contains(NotSent, h.Logs.Lines);
        Assert.Equal(0, Posts(h));
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("(approved by form", StringComparison.Ordinal));
    }

    // The same exchange with the stream left open runs the write, so the refusal above is the cut's.
    [Fact]
    public async Task A_form_approved_while_its_stream_is_open_sends_the_write_once()
    {
        await using var h = await StartAsync();
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        var args = JsonSerializer.Serialize(Body());
        using var call = Raw.Post($$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{Tool}}}","arguments":{{{args}}}}}""", Harness.Login, sessionId);
        using var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead);
        var request = await Raw.ReadElicitationAsync(response, CancellationToken.None);

        var id = request.GetProperty("id").GetRawText();
        using var answer = Raw.Post($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"action":"accept","content":{"approve":true}}}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(answer)).StatusCode);
        var rest = await new StreamReader(await response.Content.ReadAsStreamAsync()).ReadToEndAsync();

        Assert.Contains("\"id\":7", rest);
        Assert.Equal(1, Posts(h));
        Assert.Contains($"{Harness.Login} {Tool} POST {PostPath} -> 201 (approved by form via elicit, client raw 1)", h.Logs.Lines);
    }

    // An approved write waits for a turn at the console (ConsoleTransport.MaxInFlight at once, from every call). If the
    // request that carried the approval ends while it waits, nothing is sent: nobody would see the result, and the model
    // could retry a change the owner approved once.
    [Fact]
    public async Task An_approved_write_whose_request_ends_while_it_waits_for_the_console_is_not_sent()
    {
        await using var h = await StartAsync();
        var busyPath = $"/v1/sites/{Harness.SiteId}/devices";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Unifi.Hold = r => r.Path == busyPath ? gate.Task : null;
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        // The site named by its id is looked up once, with the form, so the approved write needs the console only to send.
        var body = Body();
        body["siteId"] = Harness.SiteId;
        var args = JsonSerializer.Serialize(body);
        using var call = Raw.Post($$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{Tool}}}","arguments":{{{args}}}}}""", Harness.Login, sessionId);
        using var cut = new CancellationTokenSource();
        var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cut.Token);
        var request = await Raw.ReadElicitationAsync(response, cut.Token);

        // Other calls take every turn at the console while the owner reads the form.
        var client = h.App.Services.GetRequiredService<UnifiClient>();
        var busy = Enumerable.Range(0, ConsoleTransport.MaxInFlight)
            .Select(_ => client.SendAsync(HttpMethod.Get, busyPath, null, CancellationToken.None)).ToList();
        for (var i = 0; i < 100 && h.Unifi.Requests.Count(r => r.Path == busyPath) < ConsoleTransport.MaxInFlight; i++) await Task.Delay(20);
        Assert.Equal(ConsoleTransport.MaxInFlight, h.Unifi.Requests.Count(r => r.Path == busyPath));

        // The owner approves while the stream is open, so the write goes to wait for a turn.
        var id = request.GetProperty("id").GetRawText();
        using var answer = Raw.Post($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"action":"accept","content":{"approve":true}}}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(answer)).StatusCode);
        await Task.Delay(500);
        Assert.Equal(0, Posts(h));

        // The proxy cuts the stream while the write waits. The wait itself ends at once, before any turn frees: the
        // write is not left to be caught by the last check before sending (ConsoleTransportTests covers that one alone).
        await cut.CancelAsync();
        response.Dispose();
        var notSent = $"{Harness.Login} {Tool} POST {PostPath} -> not sent: its request had ended (approved by form via elicit, client raw 1)";
        for (var i = 0; i < 100 && !h.Logs.Lines.Contains(notSent); i++) await Task.Delay(50);
        Assert.True(h.Logs.Lines.Contains(notSent), string.Join(" | ", h.Logs.Lines.Where(l => l.Contains(Tool, StringComparison.Ordinal))));

        // Then the console frees its turns, and the write still does not go.
        gate.SetResult();
        await Task.WhenAll(busy);
        await Task.Delay(200);
        Assert.Equal(0, Posts(h));
    }

    private static string Call() =>
        $$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{Tool}}}","arguments":{{{JsonSerializer.Serialize(Body())}}}}}""";

    /// <summary>Reads a held tools/call stream up to its result (id 7), or up to another form, whichever comes first.</summary>
    private static async Task<List<string>> ReadToResultAsync(StreamReader reader, CancellationToken ct)
    {
        var lines = new List<string>();
        Assert.True(await Raw.ReadUntilAsync(reader, l =>
        {
            if (l.StartsWith("data: ", StringComparison.Ordinal)) lines.Add(l[6..]);
            return l.Contains("\"id\":7", StringComparison.Ordinal) || l.Contains("elicitation/create", StringComparison.Ordinal);
        }, ct), "the stream ended first");
        Assert.DoesNotContain("elicitation/create", lines[^1]); // the call ended, it did not ask again
        return lines;
    }

    /// <summary>The text of a tool result's data line, and whether it is an error.</summary>
    private static (string Text, bool IsError) Result(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var r = doc.RootElement.GetProperty("result");
        return (r.GetProperty("content")[0].GetProperty("text").GetString()!, r.TryGetProperty("isError", out var e) && e.GetBoolean());
    }

    // A form nobody answers is withdrawn after its lifetime: the SDK cancels it on the stream that showed it, and the
    // call ends, sending nothing. Without the bound the call would wait as long as the session lasts.
    [Fact]
    public async Task An_unanswered_form_is_withdrawn_after_ten_minutes_and_the_call_ends_with_nothing_sent()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero));
        await using var h = await StartAsync(configure: b => b.Services.AddSingleton<TimeProvider>(time));
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var call = Raw.Post(Call(), Harness.Login, sessionId);
        using var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var form = await Raw.ReadElicitationAsync(reader, cts.Token);

        time.Advance(WriteApproval.Lifetime - TimeSpan.FromSeconds(1));
        await Task.Delay(200);
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("not sent", StringComparison.Ordinal)); // still open
        time.Advance(TimeSpan.FromSeconds(2));
        var lines = await ReadToResultAsync(reader, cts.Token);

        var cancelled = Assert.Single(lines, l => l.Contains("notifications/cancelled", StringComparison.Ordinal));
        using (var notice = JsonDocument.Parse(cancelled))
            Assert.Equal(form.GetProperty("id").GetString(), notice.RootElement.GetProperty("params").GetProperty("requestId").GetString());
        var (text, isError) = Result(lines[^1]);
        Assert.True(isError);
        Assert.Contains("the owner's form was not answered within 10 minutes, so it was withdrawn", text);
        Assert.Contains($"{Harness.Login} {Tool} not sent: no answer to its form in time (via elicit, client raw 1)", h.Logs.Lines);
        Assert.Equal(0, Posts(h));
    }

    // The reviewer's case: the stream is cut while the form is open, ten minutes pass, then the owner approves. The call
    // has already ended at ten minutes; the approval matches nothing and is not asked again on the dead stream.
    [Fact]
    public async Task A_form_left_open_on_a_cut_stream_ends_the_call_at_ten_minutes_and_a_later_approval_sends_nothing()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero));
        await using var h = await StartAsync(configure: b => b.Services.AddSingleton<TimeProvider>(time));
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);
        using var call = Raw.Post(Call(), Harness.Login, sessionId);
        using var cut = new CancellationTokenSource();
        var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cut.Token);
        var form = await Raw.ReadElicitationAsync(response, cut.Token);
        await cut.CancelAsync();
        response.Dispose();

        time.Advance(TimeSpan.FromMinutes(11));
        var id = form.GetProperty("id").GetRawText();
        using var answer = Raw.Post($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"action":"accept","content":{"approve":true}}}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(answer)).StatusCode);

        var ended = $"{Harness.Login} {Tool} -> error";
        for (var i = 0; i < 100 && !h.Logs.Lines.Contains(ended); i++) await Task.Delay(50);
        Assert.Contains(ended, h.Logs.Lines);
        Assert.Contains($"{Harness.Login} {Tool} not sent: no answer to its form in time (via elicit, client raw 1)", h.Logs.Lines);
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("asked again", StringComparison.Ordinal));
        Assert.Equal(0, Posts(h));
    }

    // An answer that is no ElicitResult is not taken as a lapse, and is not asked again: the call says what happened.
    [Fact]
    public async Task An_unreadable_answer_to_a_sessions_form_ends_the_call_and_says_it_could_not_be_read()
    {
        await using var h = await StartAsync();
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var call = Raw.Post(Call(), Harness.Login, sessionId);
        using var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var id = (await Raw.ReadElicitationAsync(reader, cts.Token)).GetProperty("id").GetRawText();

        using var answer = Raw.Post($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"action":42}}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(answer, cts.Token)).StatusCode);
        var (text, isError) = Result((await ReadToResultAsync(reader, cts.Token))[^1]);

        Assert.True(isError);
        Assert.Contains("the client's answer to the owner's confirmation form could not be read", text);
        Assert.DoesNotContain("within 10 minutes", text);
        Assert.Contains($"{Harness.Login} {Tool} not sent: the answer to its form could not be read (via elicit, client raw 1)", h.Logs.Lines);
        Assert.Equal(0, Posts(h));
    }

    // A client that answers the form with a JSON-RPC error gets a tool result that says nothing was sent, not a protocol
    // error of the server's own.
    [Fact]
    public async Task An_error_answer_to_a_sessions_form_ends_the_call_with_a_result_saying_nothing_was_sent()
    {
        await using var h = await StartAsync();
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var call = Raw.Post(Call(), Harness.Login, sessionId);
        using var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var id = (await Raw.ReadElicitationAsync(reader, cts.Token)).GetProperty("id").GetRawText();

        using var answer = Raw.Post($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32603,"message":"the form broke"}}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(answer, cts.Token)).StatusCode);
        var line = (await ReadToResultAsync(reader, cts.Token))[^1];

        using (var doc = JsonDocument.Parse(line)) Assert.False(doc.RootElement.TryGetProperty("error", out _));
        var (text, isError) = Result(line);
        Assert.True(isError);
        Assert.Contains("the client answered the owner's confirmation form with an error", text);
        Assert.Contains($"{Harness.Login} {Tool} not sent: its form was answered with an error, code -32603 (via elicit, client raw 1)", h.Logs.Lines);
        // The audit line names the code only; the client's own message is not the audit's to repeat.
        Assert.DoesNotContain(h.Logs.Lines, l => l.StartsWith(Harness.Login, StringComparison.Ordinal) && l.Contains("the form broke", StringComparison.Ordinal));
        Assert.Equal(0, Posts(h));
    }

    // SDK 2.4.0 numbers a session's own requests from 1, so the first form on every session would have the same id. A
    // client that carries the owner's answer to change A into a new session, where change B's form is waiting, must not
    // approve B with it. The server gives each form an id of its own, so the old answer matches nothing.
    [Fact]
    public async Task An_answer_carried_into_a_new_session_does_not_approve_that_sessions_form()
    {
        await using var h = await StartAsync();
        static string Call(string domain) => $$$$$"""
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{{{Tool}}}}}","arguments":{"body":{"type":"A_RECORD","domain":"{{{{{domain}}}}}"}}}}
            """;
        static string Accept(string id) => $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"action":"accept","content":{"approve":true}}}""";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Session one shows the form for change A; the client loses that session before the owner answers.
        var one = await Raw.InitializeAsync(h.Http, Harness.Login);
        using var callA = Raw.Post(Call("a.test"), Harness.Login, one);
        using var streamA = await h.Http.SendAsync(callA, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var formA = await Raw.ReadElicitationAsync(streamA, cts.Token);
        Assert.Contains("a.test", formA.GetProperty("params").GetProperty("message").GetString());

        // Session two shows the form for change B.
        var two = await Raw.InitializeAsync(h.Http, Harness.Login);
        using var callB = Raw.Post(Call("b.test"), Harness.Login, two);
        using var streamB = await h.Http.SendAsync(callB, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var readerB = new StreamReader(await streamB.Content.ReadAsStreamAsync(cts.Token));
        string? lineB = null;
        Assert.True(await Raw.ReadUntilAsync(readerB, l => (lineB = l).StartsWith("data: ", StringComparison.Ordinal) && l.Contains("elicitation/create"), cts.Token));
        var formB = JsonDocument.Parse(lineB![6..]).RootElement.Clone();
        Assert.Contains("b.test", formB.GetProperty("params").GetProperty("message").GetString());

        // The owner's answer to A arrives late, on session two.
        var idA = formA.GetProperty("id").GetRawText();
        var idB = formB.GetProperty("id").GetRawText();
        using (var late = Raw.Post(Accept(idA), Harness.Login, two))
            await h.Http.SendAsync(late, cts.Token);
        await Task.Delay(500);

        Assert.Equal(0, Posts(h)); // B was not approved by A's answer
        Assert.NotEqual(idA, idB);

        // B's own form is still waiting, and its own answer sends B, once.
        using (var answerB = Raw.Post(Accept(idB), Harness.Login, two))
            Assert.Equal(HttpStatusCode.Accepted, (await h.Http.SendAsync(answerB, cts.Token)).StatusCode);
        Assert.True(await Raw.ReadUntilAsync(readerB, l => l.Contains("\"id\":7"), cts.Token));
        var post = Assert.Single(h.Unifi.Requests, r => r.Method == "POST");
        Assert.Contains("b.test", post.Body);
        await cts.CancelAsync();
    }

    // Without the keep-alive the SDK writes nothing on the held stream while the owner reads the form.
    [Fact]
    public async Task Without_the_keep_alive_nothing_is_written_on_the_held_stream_while_the_form_is_open()
    {
        await using var h = await StartAsync();
        var recorder = new Recorder();
        var wait = TimeSpan.FromSeconds(3);
        await using var codex = await ConnectLegacyAsync(h, recorder, p => { Thread.Sleep(wait); return Approve(p); });

        var r = await codex.CallToolAsync(Tool, Body());

        Assert.False(r.IsError == true);
        var call = recorder.Exchanges.Single(e => e.RequestBody.Contains("\"tools/call\""));
        // The events as the client read them: the elicitation/create event, then nothing until the result.
        var events = call.Events;
        var elicit = events.FindIndex(e => e.Text.Contains("elicitation/create"));
        var result = events.FindIndex(e => e.Text.Contains("\"result\""));
        Assert.True(elicit >= 0 && result > elicit, string.Join(" | ", events.Select(e => $"{e.At.TotalMilliseconds:F0}ms {e.Text.Length}b")));
        Assert.Equal(elicit + 1, result);
        Assert.True(events[result].At - events[elicit].At >= wait - TimeSpan.FromMilliseconds(200));
    }

    // The two tests around this one read events, not reads: a read can join two events or end inside one.
    [Fact]
    public void A_recorded_stream_is_read_as_whole_events_however_its_reads_fall()
    {
        var exchange = new Recorder.Exchange { RequestBody = "" };
        exchange.Chunks.AddRange([
            new(TimeSpan.FromMilliseconds(1), "event: message\ndata: {\"method\":\"elicitation/create\"}\n\n: keep-"),
            new(TimeSpan.FromMilliseconds(2), "alive\n"),
            new(TimeSpan.FromMilliseconds(3), "\n: keep-alive\n\ndata: {\"result\":{}}\n\n"),
        ]);

        Assert.Equal(
            [
                new Recorder.Chunk(TimeSpan.FromMilliseconds(1), "event: message\ndata: {\"method\":\"elicitation/create\"}\n\n"),
                new Recorder.Chunk(TimeSpan.FromMilliseconds(3), ": keep-alive\n\n"),
                new Recorder.Chunk(TimeSpan.FromMilliseconds(3), ": keep-alive\n\n"),
                new Recorder.Chunk(TimeSpan.FromMilliseconds(3), "data: {\"result\":{}}\n\n"),
            ],
            exchange.Events);
    }

    [Fact]
    public async Task With_the_keep_alive_comments_fill_the_held_stream_and_the_write_still_runs_once()
    {
        await using var h = await StartAsync(keepAlive: TimeSpan.FromMilliseconds(500));
        var recorder = new Recorder();
        await using var codex = await ConnectLegacyAsync(h, recorder, p => { Thread.Sleep(TimeSpan.FromSeconds(3)); return Approve(p); });

        var r = await codex.CallToolAsync(Tool, Body());

        Assert.False(r.IsError == true);
        Assert.Equal(1, Posts(h));
        var call = recorder.Exchanges.Single(e => e.RequestBody.Contains("\"tools/call\""));
        var events = call.Events;
        var elicit = events.FindIndex(e => e.Text.Contains("elicitation/create"));
        var result = events.FindIndex(e => e.Text.Contains("\"result\""));
        Assert.True(elicit >= 0 && result > elicit);
        var between = events.Skip(elicit + 1).Take(result - elicit - 1).ToList();
        Assert.InRange(between.Count, 3, 8); // about one every 500 ms over 3 s
        Assert.All(between, e => Assert.Equal(": keep-alive\n\n", e.Text));
    }

    // The MCP route answers /mcp, /mcp/ and any case of either, so the keep-alive must cover every spelling.
    [Theory]
    [InlineData("/mcp")]
    [InlineData("/mcp/")]
    [InlineData("/MCP/")]
    [InlineData("/Mcp")]
    public async Task The_keep_alive_fills_a_held_form_stream_on_every_spelling_of_the_path(string path)
    {
        await using var h = await StartAsync(keepAlive: TimeSpan.FromMilliseconds(300));
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        var args = JsonSerializer.Serialize(Body());
        using var call = Raw.Post($$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{Tool}}}","arguments":{{{args}}}}}""", Harness.Login, sessionId);
        call.RequestUri = new Uri(path, UriKind.Relative);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await h.Http.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await Raw.ReadUntilAsync(reader, l => l.Contains("elicitation/create"), cts.Token), "no form");
        Assert.True(await Raw.ReadUntilAsync(reader, l => l == ": keep-alive", cts.Token), "no keep-alive after the form");
        await cts.CancelAsync();
    }

    // The SDK (2.4.0) lets a session open its GET stream once: a cut GET cannot be opened again, and the client must start a
    // new session. So the GET stream gets the keep-alive too, on every spelling of the path.
    [Theory]
    [InlineData("/mcp")]
    [InlineData("/mcp/")]
    [InlineData("/MCP/")]
    public async Task The_keep_alive_fills_a_quiet_get_stream(string path)
    {
        await using var h = await StartAsync(keepAlive: TimeSpan.FromMilliseconds(300));
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        using var get = Raw.Get(Harness.Login, sessionId);
        get.RequestUri = new Uri(path, UriKind.Relative);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await h.Http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await Raw.ReadUntilAsync(reader, l => l == ": keep-alive", cts.Token), "no keep-alive on the GET stream");
        await cts.CancelAsync();
    }

    // What the keep-alive protects: once a session's GET stream is gone, the SDK refuses every later GET on that session.
    [Fact]
    public async Task A_session_whose_get_stream_was_cut_cannot_open_another()
    {
        await using var h = await StartAsync();
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        using (var cts = new CancellationTokenSource())
        using (var first = Raw.Get(Harness.Login, sessionId))
        using (var stream = await h.Http.SendAsync(first, HttpCompletionOption.ResponseHeadersRead, cts.Token))
        {
            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
            await cts.CancelAsync();
        }
        using var again = Raw.Get(Harness.Login, sessionId);
        using var refused = await h.Http.SendAsync(again, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("does not support multiple GET requests", await refused.Content.ReadAsStringAsync());
    }


    [Fact]
    public void The_keep_alive_comes_well_inside_a_proxys_100_second_idle_cut() =>
        Assert.InRange(McpHost.KeepAlive, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(50));

    // A restart empties the store, so after a deploy every session client gets this, and must initialize again.
    [Fact]
    public async Task A_stale_session_id_gets_404_with_code_32001()
    {
        await using var h = await StartAsync();
        using var req = Raw.Post("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Harness.Login, sessionId: "not-a-session");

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
        using var req = Raw.Post("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Harness.Login);

        using var resp = await h.Http.SendAsync(req);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("A new session can only be created by an initialize request", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_session_is_refused_to_another_login()
    {
        await using var h = await StartAsync();
        const string other = "other@example.test";
        await File.AppendAllTextAsync(Path.Combine(h.Dir, "logins"), other + "\n");
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        using var mine = Raw.Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Harness.Login, sessionId);
        using var theirs = Raw.Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", other, sessionId);
        using var ok = await h.Http.SendAsync(mine);
        using var refused = await h.Http.SendAsync(theirs);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("does not match the user who initiated the session", await refused.Content.ReadAsStringAsync());
    }

    // The login is matched ignoring case, and so is the session it opens.
    [Fact]
    public async Task A_session_follows_its_login_in_any_case()
    {
        await using var h = await StartAsync();
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        using var shouted = Raw.Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Harness.Login.ToUpperInvariant(), sessionId);
        using var ok = await h.Http.SendAsync(shouted);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task A_session_client_opens_its_stream_with_get_and_ends_the_session_with_delete()
    {
        await using var h = await StartAsync();
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        using (var cts = new CancellationTokenSource())
        using (var get = Raw.Get(Harness.Login, sessionId))
        using (var stream = await h.Http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, cts.Token))
        {
            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
            Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
            await cts.CancelAsync();
        }
        using (var delete = Raw.Delete(Harness.Login, sessionId))
            Assert.Equal(HttpStatusCode.OK, (await h.Http.SendAsync(delete)).StatusCode);
        using var after = Raw.Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.SendAsync(after)).StatusCode);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    [InlineData("POST")]
    public async Task Another_login_can_neither_read_nor_end_a_session(string method)
    {
        await using var h = await StartAsync();
        const string other = "other@example.test";
        await File.AppendAllTextAsync(Path.Combine(h.Dir, "logins"), other + "\n");
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        using var req = method switch
        {
            "GET" => Raw.Get(other, sessionId),
            "DELETE" => Raw.Delete(other, sessionId),
            _ => Raw.Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", other, sessionId),
        };
        using var resp = await h.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        using var mine = Raw.Post("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""", Harness.Login, sessionId);
        Assert.Equal(HttpStatusCode.OK, (await h.Http.SendAsync(mine)).StatusCode); // still there
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    [InlineData("POST")]
    public async Task A_browser_origin_is_still_refused_on_a_session(string method)
    {
        await using var h = await StartAsync();
        var sessionId = await Raw.InitializeAsync(h.Http, Harness.Login);

        using var req = method switch
        {
            "GET" => Raw.Get(Harness.Login, sessionId),
            "DELETE" => Raw.Delete(Harness.Login, sessionId),
            _ => Raw.Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Harness.Login, sessionId),
        };
        req.Headers.Add("Origin", "https://evil.example");
        using var resp = await h.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    // The SDK's legacy resolver hands the tool the whole ElicitResult, content included, and copies a schema default
    // into an accept that left the field out (ElicitResult.WithDefaults). So the approve field must carry no default,
    // or "accept, {}" would arrive as approve:true.
    [Theory]
    [InlineData(false, "{}", "accept {}")]
    [InlineData(true, "{}", "accept {\"approve\":true}")]
    [InlineData(false, "{\"approve\":true}", "accept {\"approve\":true}")]
    [InlineData(false, "{\"approve\":\"true\"}", "accept {\"approve\":\"true\"}")]
    public async Task The_SDK_copies_a_schema_default_into_an_accept_so_the_form_has_none(bool withDefault, string sent, string seen)
    {
        await using var h = await StartAsync(configure: b => b.Services.AddSingleton<McpServerTool>(new EchoTool(withDefault)));
        var content = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(sent)!;
        await using var codex = await ConnectLegacyAsync(h, new Recorder(), _ => new ElicitResult { Action = "accept", Content = content });

        var r = await codex.CallToolAsync(EchoTool.Name, new Dictionary<string, object?>());

        Assert.Equal(seen, Assert.IsType<TextContentBlock>(Assert.Single(r.Content)).Text);
        Assert.All(WriteApproval.Schema().Properties.Values, p => Assert.Null(Assert.IsType<ElicitRequestParams.BooleanSchema>(p).Default));
    }

    /// <summary>Throws for a form, then answers with what came back, as "action content".</summary>
    private sealed class EchoTool(bool withDefault) : McpServerTool
    {
        public const string Name = "echo_answer";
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

            /// <summary>
            /// The response as server-sent events, each with the time its last byte was read: a read can carry several
            /// events, or part of one, so the reads themselves say nothing about how the server wrote them.
            /// </summary>
            public List<Chunk> Events
            {
                get
                {
                    var events = new List<Chunk>();
                    var pending = "";
                    foreach (var chunk in Chunks)
                    {
                        pending += chunk.Text;
                        for (int end; (end = pending.IndexOf("\n\n", StringComparison.Ordinal)) >= 0; pending = pending[(end + 2)..])
                            events.Add(new Chunk(chunk.At, pending[..(end + 2)]));
                    }
                    return events;
                }
            }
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

/// <summary>Raw MCP requests at 2025-06-18, as a session client sends them, for what the SDK client does not show.</summary>
internal static class Raw
{
    /// <param name="login">The tailnet login header, or null for none.</param>
    /// <param name="change">Applied to each request: another listener's credential, for one.</param>
    public static async Task<string> InitializeAsync(HttpClient http, string? login, Action<HttpRequestMessage>? change = null)
    {
        using var req = Post($$$$"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"{{{{SessionTests.Legacy}}}}","capabilities":{"elicitation":{}},"clientInfo":{"name":"raw","version":"1"}}}""", login);
        change?.Invoke(req);
        using var resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var sessionId = resp.Headers.GetValues("Mcp-Session-Id").Single();
        using var initialized = Post("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", login, sessionId);
        change?.Invoke(initialized);
        Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(initialized)).StatusCode);
        return sessionId;
    }

    /// <param name="login">The tailnet login header, or null for none.</param>
    public static HttpRequestMessage Post(string json, string? login, string? sessionId = null) =>
        Message(HttpMethod.Post, login, sessionId, new StringContent(json, Encoding.UTF8, "application/json"));

    public static HttpRequestMessage Get(string? login, string sessionId) => Message(HttpMethod.Get, login, sessionId);

    public static HttpRequestMessage Delete(string? login, string sessionId) => Message(HttpMethod.Delete, login, sessionId);

    private static HttpRequestMessage Message(HttpMethod method, string? login, string? sessionId, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, "/mcp") { Content = content };
        if (method != HttpMethod.Delete) req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (method == HttpMethod.Post) req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("MCP-Protocol-Version", SessionTests.Legacy);
        if (login is not null) req.Headers.Add(CallerPolicy.LoginHeader, login);
        if (sessionId is not null) req.Headers.Add("Mcp-Session-Id", sessionId);
        return req;
    }

    /// <summary>Reads lines until one matches; false when the stream ends first.</summary>
    public static async Task<bool> ReadUntilAsync(StreamReader reader, Func<string, bool> match, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
            if (match(line)) return true;
        return false;
    }

    /// <summary>Reads a held tools/call stream up to the server's elicitation/create request.</summary>
    public static async Task<JsonElement> ReadElicitationAsync(HttpResponseMessage response, CancellationToken ct) =>
        await ReadElicitationAsync(new StreamReader(await response.Content.ReadAsStreamAsync(ct)), ct);

    /// <summary>Reads a held tools/call stream up to the server's elicitation/create request, leaving the reader there.</summary>
    public static async Task<JsonElement> ReadElicitationAsync(StreamReader reader, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
            if (line.StartsWith("data: ", StringComparison.Ordinal) && line.Contains("elicitation/create"))
                return JsonDocument.Parse(line[6..]).RootElement.Clone();
        throw new InvalidOperationException("The stream ended without a form.");
    }
}
