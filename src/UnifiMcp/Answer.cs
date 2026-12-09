using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace UnifiMcp;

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
    public const int ViewFloor = 8_000; // room reserved before sizing any view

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

    public static async Task<CallToolResult> RunAsync(Func<Answer, Task> body, Func<ViewCaps, object?>? view, Func<string, object>? onFatal = null)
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
        var textOnly = TextResult(bodyText, fatal, notes, out var textSize);
        var caps = new ViewCaps();
        var model = view is null ? answer.View : view(caps);
        if (model is null) return textOnly;

        string? shrinkNote = null;
        while (model is not null)
        {
            if (Fit(model, shrinkNote) is { } result) return result;
            var next = caps.Halved();
            if (view is null || caps == next) break;
            caps = next;
            shrinkNote = "The view was shortened to fit. Ask about one device, client or network to see more.";
            model = view(caps);
        }

        const string why = "The view's data was too large to send. Ask about one device, client or network to see it.";
        budget.Note(why);
        return onFatal?.Invoke(why) is { } small && Fit(small, why) is { } fallback
            ? fallback : TextResult(bodyText, fatal, notes.Prepend(why), out _);

        CallToolResult? Fit(object candidate, string? reason)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(candidate, candidate.GetType(), ViewJson);
            if (json.Length > ViewLimit) return null;

            var node = JsonNode.Parse(json);
            if (node is JsonObject obj && obj["note"] is JsonValue note && note.TryGetValue<string>(out var narrowing))
                reason = narrowing;
            var size = textSize;
            var text = reason is null ? textOnly : TextResult(bodyText, fatal, notes.Prepend(reason), out size);
            if (json.Length > ResultBudget - size - 1_000) return null;

            var result = new CallToolResult
            {
                IsError = fatal, Content = text.Content, Meta = new JsonObject { [ViewResources.ViewMetaKey] = node },
            };
            if (WireLength(result) > ResultBudget) return null;
            if (reason is not null) budget.Note(reason);
            return result;
        }
    }

    private static CallToolResult TextResult(string body, bool fatal, IEnumerable<string> notes, out int size)
    {
        var reasons = string.Join(" ", notes);
        var text = reasons.Length == 0 ? body : $"**Partial answer:** {reasons}\n\n{body}";
        var limit = ToolText.Limit;
        while (true)
        {
            var result = new CallToolResult { IsError = fatal, Content = [new TextContentBlock { Text = ToolText.Cap(text, limit) }] };
            size = WireLength(result);
            if (size <= ResultBudget - ViewFloor) return result;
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
