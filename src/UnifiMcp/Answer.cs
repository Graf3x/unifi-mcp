using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnifiMcp;

/// <summary>A view and, when it holds only part of a list, the explanation for the text reader.</summary>
internal sealed record ViewPayload(object Model, string? Narrowing = null, ViewCaps? UsedCaps = null, ViewCaps? NextCaps = null);

/// <summary>
/// The answer of a composite tool: markdown written in steps. A step that fails is reported in the answer and the rest
/// still run; a failure outside a step (not configured, an unknown site, a read the tool cannot do without) ends the
/// answer after what was already written, and is a tool error. Exceptions other than the console's are not answers and
/// are not caught.
/// </summary>
/// <remarks>
/// The answer does not look up a site: a tool finds its own, as the first read outside a step. A tool with a view sets
/// <see cref="View"/>; it travels in <c>_meta</c>, not structuredContent, because hosts hand the model structuredContent
/// in place of the text when there is one.
/// </remarks>
internal sealed class Answer
{
    private static readonly JsonSerializerOptions ViewJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public const int ResultBudget = 120_000; // characters of the JSON-RPC response that carries the result, as sent
    public const int ViewLimit = 80 * 1024; // UTF-8 bytes for the view alone
    public const int ViewFloor = 8_000; // includes 1,000 for serialization overhead; the combined wire check charges it exactly

    /// <summary>
    /// What is sent around the result of the tool call this code runs in, set by <see cref="Measured"/>: the JSON-RPC
    /// response with the request's id, and the server's identity, which the SDK adds to the result's <c>_meta</c> with
    /// a <c>resultType</c> after the tool returns.
    /// </summary>
    private sealed record Envelope(RequestId Id, JsonNode ServerInfo);

    private static readonly AsyncLocal<Envelope?> Call = new();

    private readonly StringBuilder _text = new();

    private Answer() { }

    /// <summary>The view's data, serialised with camelCase names and without nulls. Null for no view.</summary>
    public object? View { get; set; }

    /// <summary>
    /// Runs <paramref name="body"/>: one text block, capped at <see cref="ToolText.Limit"/>, and the view if one was set.
    /// When the answer ends early the view is <paramref name="onFatal"/>'s, given the reason.
    /// </summary>
    /// <remarks>
    /// Every read the body makes is charged to one <see cref="UpstreamBudget"/>. When a read was cut short the text starts
    /// with a "Partial answer" line that says why and how to narrow the question, ahead of the cap so it is never cut off.
    /// </remarks>
    public static Task<CallToolResult> RunAsync(Func<Answer, Task> body, Func<string, object>? onFatal = null) =>
        RunAsync(body, view: null, onFatal);

    public static async Task<CallToolResult> RunAsync(Func<Answer, Task> body, Func<ViewCaps, ViewPayload?>? view, Func<string, object>? onFatal = null)
    {
        var answer = new Answer();
        var budget = UpstreamBudget.Open();
        var fatal = false;
        try
        {
            await body(answer);
        }
        catch (Exception e) when (e is UnifiError or UnifiNotConfigured)
        {
            fatal = true;
            answer.Line(e.Message);
            answer.View = onFatal?.Invoke(e.Message);
            view = null;
        }

        var bodyText = answer.ToString();
        var notes = budget.Notes;
        var reserve = ViewFloor;
        var textOnly = TextResult(bodyText, fatal, notes, reserve: reserve);
        var caps = new ViewCaps();
        var payload = view is null ? (answer.View is { } fixedModel ? new ViewPayload(fixedModel) : null) : view(caps);
        if (payload is null) return TextResult(bodyText, fatal, notes, reserve: 0);

        byte[]? previous = null;
        string? previousNarrowing = null;
        while (payload is not null)
        {
            var json = SerializeView(payload.Model);
            // An attempt the same as the last cannot fit either, so it is not measured again; but a later, smaller one
            // may (names cut to 32 characters can be what they were at 64, and still be cut to 16), so only caps that
            // stop shrinking end the loop.
            var same = previous is not null && json.AsSpan().SequenceEqual(previous) && payload.Narrowing == previousNarrowing;
            var pageFloor = payload.NextCaps == caps;
            if (!same || pageFloor)
            {
                if (Fit(json, payload.Narrowing, out var floorCost, pageFloor) is { } result) return result;
                if (pageFloor && reserve == ViewFloor && floorCost > reserve)
                {
                    // A single event and its exact filter echoes need more than the usual reserve.
                    // Once the text is cut, search again for the largest page the remaining space can hold.
                    reserve = floorCost;
                    textOnly = TextResult(bodyText, fatal, notes, reserve: reserve);
                    previous = null;
                    caps = new ViewCaps();
                    payload = view!(caps);
                    continue;
                }
            }
            // Halve the rows actually present. A sparse list may already be below half the starting cap.
            var next = payload.NextCaps ?? (payload.UsedCaps ?? caps).Halved();
            if (view is null || caps == next) break;
            previous = json;
            previousNarrowing = payload.Narrowing;
            caps = next;
            payload = view(caps);
        }

        const string why = "The view's data was too large to send. Ask about one device, client or network to see it.";
        return onFatal?.Invoke(why) is { } small && Fit(SerializeView(small), why, out _) is { } fallback
            ? fallback : TextResult(bodyText, fatal, notes, why, reserve: 0);

        CallToolResult? Fit(byte[] json, string? reason, out int floorCost, bool pageFloor = false)
        {
            floorCost = 0;
            if (json.Length > ViewLimit) return null;
            var text = reason is null ? textOnly : TextResult(bodyText, fatal, notes, reason, reserve);
            var result = new CallToolResult
            {
                IsError = fatal, Content = text.Content, Meta = new JsonObject { [ViewResources.ViewMetaKey] = JsonNode.Parse(json) },
            };
            var length = WireLength(result);
            if (length <= ResultBudget) return result;
            if (pageFloor) floorCost = length - WireLength(text);
            return null;
        }
    }

    internal static byte[] SerializeView(object model) => JsonSerializer.SerializeToUtf8Bytes(model, model.GetType(), ViewJson);

    /// <summary>
    /// The text block, halved until its response fits the budget less <paramref name="reserve"/> (room kept for a view;
    /// none when the text goes alone). When even an empty text does not fit, the envelope itself is too large to carry
    /// a bounded reply, and the shortest text is sent rather than trying forever.
    /// </summary>
    private static CallToolResult TextResult(string body, bool fatal, IEnumerable<string> notes, string? viewReason = null, int reserve = ViewFloor)
    {
        var reasons = string.Join(" ", notes);
        var text = viewReason is null ? body : $"{viewReason}\n\n{body}";
        if (reasons.Length > 0) text = $"**Partial answer:** {reasons}\n\n{text}";
        var limit = ToolText.Limit;
        while (true)
        {
            var result = new CallToolResult { IsError = fatal, Content = [new TextContentBlock { Text = ToolText.Cap(text, limit) }] };
            if (WireLength(result) <= ResultBudget - reserve || limit == 0) return result;
            limit = Math.Min(limit, text.Length) / 2;
        }
    }

    /// <summary>Measures the code run inside it as a call with this envelope, for tests of an envelope no client sends.</summary>
    internal static IDisposable MeasuredAs(RequestId id, JsonNode serverInfo)
    {
        var before = Call.Value;
        Call.Value = new Envelope(id, serverInfo);
        return new Restore(() => Call.Value = before);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>
    /// The call-tool filter that tells <see cref="RunAsync"/> what is sent around its result, so the budget is charged
    /// for the response as the client receives it.
    /// </summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Measured(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, ct) =>
        {
            // The SDK's own fallback identity when none is configured; this host always configures one.
            var identity = request.Server.ServerOptions.ServerInfo ?? new Implementation
            {
                Name = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "McpServer",
                Version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0",
            };
            Call.Value = new Envelope(request.JsonRpcRequest.Id, JsonSerializer.SerializeToNode(identity, McpJsonUtilities.DefaultOptions)!);
            return await next(request, ct);
        };

    /// <summary>
    /// Characters of the response that carries <paramref name="result"/>, serialized the way the SDK sends it: on the
    /// 2026-07-28 revision it adds <c>resultType</c> and the server's identity to the result once the tool has returned
    /// (McpServerImpl's result-type wrapper and its serverInfo message filter), then wraps it in a JSON-RPC response.
    /// Both additions are charged on every revision, which leaves a client on an older one about 250 characters unused.
    /// Outside a tool call (a test calling <see cref="RunAsync(Func{Answer, Task}, Func{ViewCaps, ViewPayload?}?, Func{string, object}?)"/>
    /// directly) there is no envelope and the result alone is measured.
    /// </summary>
    private static int WireLength(CallToolResult result)
    {
        if (Call.Value is not { } call) return JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions).Length;
        var sent = JsonSerializer.SerializeToNode(result, McpJsonUtilities.DefaultOptions)!.AsObject();
        sent["resultType"] ??= "complete";
        if (sent["_meta"] is not JsonObject meta) sent["_meta"] = meta = new JsonObject();
        meta[MetaKeys.ServerInfo] = call.ServerInfo.DeepClone();
        JsonRpcMessage response = new JsonRpcResponse { Id = call.Id, Result = sent };
        return JsonSerializer.Serialize(response, McpJsonUtilities.DefaultOptions).Length;
    }

    public Answer Write(string text)
    {
        Keep(text);
        return this;
    }

    public Answer Line(string text = "")
    {
        Keep(text);
        Keep(Environment.NewLine);
        return this;
    }

    /// <summary>
    /// Appends what fits in <see cref="ToolText.Limit"/> and one character more: text past the cap is cut off anyway, so
    /// it is not kept, even from one large write, and the one character over is what makes the cap add its marker.
    /// </summary>
    private void Keep(string text)
    {
        var room = ToolText.Limit + 1 - _text.Length;
        if (room > 0) _text.Append(text, 0, Math.Min(room, text.Length));
    }

    /// <summary>
    /// One read; when the console refuses it, or answers in a shape this server does not expect, the answer says so and
    /// null comes back.
    /// </summary>
    public async Task<T?> Step<T>(string name, Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (Exception e) when (Failed(name, e))
        {
            return null;
        }
    }

    /// <inheritdoc cref="Step{T}"/>
    public async Task<JsonElement?> Step(string name, Func<Task<JsonElement>> read, bool reportFailure = true)
    {
        try { return await read(); }
        catch (Exception e) when (Failed(name, e, reportFailure))
        {
            return null;
        }
    }

    public override string ToString() => _text.ToString();

    /// <summary>
    /// A markdown table, with <c>\n</c> line endings. A backslash and a pipe in a header or cell are escaped, the
    /// backslash first so that one before a pipe cannot undo the pipe's escape, and a line break becomes a space, so no
    /// value (a device's name, say) can end a cell or a row.
    /// </summary>
    public static string Table(string[] headers, IEnumerable<string[]> rows)
    {
        static string Row(IEnumerable<string> cells) => $"| {string.Join(" | ", cells.Select(Cell))} |\n";
        static string Cell(string c) => c.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace("\\", "\\\\").Replace("|", "\\|");

        var sb = new StringBuilder(Row(headers)).Append('|').Append(string.Concat(headers.Select(_ => "---|"))).Append('\n');
        foreach (var row in rows) sb.Append(Row(row));
        return sb.ToString();
    }

    /// <summary>
    /// Writes the failure line for the console's refusal or for an answer of the wrong shape (what reading an
    /// unexpected JSON value throws) and says the step is over; any other exception is a bug and is left to escape.
    /// </summary>
    private bool Failed(string name, Exception e, bool report = true)
    {
        var reason = e switch
        {
            UnifiError => e.Message,
            InvalidOperationException or KeyNotFoundException or FormatException => "The console's answer was not what this server expects.",
            _ => null,
        };
        if (reason is null) return false;
        if (report) Line($"**{name} step failed:** {reason}").Line();
        return true;
    }
}
