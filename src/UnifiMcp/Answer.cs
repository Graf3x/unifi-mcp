using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace UnifiMcp;

/// <summary>A view and, when it holds only part of a list, the explanation for the text reader.</summary>
internal sealed record ViewPayload(object Model, string? Narrowing = null, ViewCaps? UsedCaps = null);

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

    public const int ResultBudget = 120_000; // characters of the SDK-serialized result
    public const int ViewLimit = 80 * 1024; // UTF-8 bytes for the view alone
    public const int ViewFloor = 8_000; // includes 1,000 for serialization overhead; the combined wire check charges it exactly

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
        var textOnly = TextResult(bodyText, fatal, notes);
        var caps = new ViewCaps();
        var payload = view is null ? (answer.View is { } fixedModel ? new ViewPayload(fixedModel) : null) : view(caps);
        if (payload is null) return textOnly;

        byte[]? previous = null;
        string? previousNarrowing = null;
        while (payload is not null)
        {
            var json = SerializeView(payload.Model);
            // An attempt the same as the last cannot fit either, so it is not measured again; but a later, smaller one
            // may (names cut to 32 characters can be what they were at 64, and still be cut to 16), so only caps that
            // stop shrinking end the loop.
            var same = previous is not null && json.AsSpan().SequenceEqual(previous) && payload.Narrowing == previousNarrowing;
            if (!same && Fit(json, payload.Narrowing) is { } result) return result;
            // Halve the rows actually present. A sparse list may already be below half the starting cap.
            var next = (payload.UsedCaps ?? caps).Halved();
            if (view is null || caps == next) break;
            previous = json;
            previousNarrowing = payload.Narrowing;
            caps = next;
            payload = view(caps);
        }

        const string why = "The view's data was too large to send. Ask about one device, client or network to see it.";
        return onFatal?.Invoke(why) is { } small && Fit(SerializeView(small), why) is { } fallback
            ? fallback : TextResult(bodyText, fatal, notes, why);

        CallToolResult? Fit(byte[] json, string? reason)
        {
            if (json.Length > ViewLimit) return null;
            var text = reason is null ? textOnly : TextResult(bodyText, fatal, notes, reason);
            var result = new CallToolResult
            {
                IsError = fatal, Content = text.Content, Meta = new JsonObject { [ViewResources.ViewMetaKey] = JsonNode.Parse(json) },
            };
            return WireLength(result) <= ResultBudget ? result : null;
        }
    }

    private static byte[] SerializeView(object model) => JsonSerializer.SerializeToUtf8Bytes(model, model.GetType(), ViewJson);

    private static CallToolResult TextResult(string body, bool fatal, IEnumerable<string> notes, string? viewReason = null)
    {
        var reasons = string.Join(" ", notes);
        var text = viewReason is null ? body : $"{viewReason}\n\n{body}";
        if (reasons.Length > 0) text = $"**Partial answer:** {reasons}\n\n{text}";
        var limit = ToolText.Limit;
        while (true)
        {
            var result = new CallToolResult { IsError = fatal, Content = [new TextContentBlock { Text = ToolText.Cap(text, limit) }] };
            if (WireLength(result) <= ResultBudget - ViewFloor) return result;
            limit = Math.Min(limit, text.Length) / 2;
        }
    }

    private static int WireLength(CallToolResult result) => JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions).Length;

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
    public async Task<JsonElement?> Step(string name, Func<Task<JsonElement>> read)
    {
        try { return await read(); }
        catch (Exception e) when (Failed(name, e))
        {
            return null;
        }
    }

    public override string ToString() => _text.ToString();

    /// <summary>
    /// A markdown table, with <c>\n</c> line endings. A pipe in a header or cell is escaped and a line break becomes a
    /// space, so no value (a device's name, say) can end a cell or a row.
    /// </summary>
    public static string Table(string[] headers, IEnumerable<string[]> rows)
    {
        static string Row(IEnumerable<string> cells) => $"| {string.Join(" | ", cells.Select(Cell))} |\n";
        static string Cell(string c) => c.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace("|", "\\|");

        var sb = new StringBuilder(Row(headers)).Append('|').Append(string.Concat(headers.Select(_ => "---|"))).Append('\n');
        foreach (var row in rows) sb.Append(Row(row));
        return sb.ToString();
    }

    /// <summary>
    /// Writes the failure line for the console's refusal or for an answer of the wrong shape (what reading an
    /// unexpected JSON value throws) and says the step is over; any other exception is a bug and is left to escape.
    /// </summary>
    private bool Failed(string name, Exception e)
    {
        var reason = e switch
        {
            UnifiError => e.Message,
            InvalidOperationException or KeyNotFoundException or FormatException => "The console's answer was not what this server expects.",
            _ => null,
        };
        if (reason is null) return false;
        Line($"**{name} step failed:** {reason}").Line();
        return true;
    }
}
