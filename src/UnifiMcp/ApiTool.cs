using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnifiMcp;

/// <summary>One MCP tool generated from one API operation. Writes are only created when the flag is on and need the
/// owner's approval (<see cref="WriteApproval"/>).</summary>
public sealed class ApiTool(ApiOperation op, UnifiClient client) : McpServerTool
{
    public override Tool ProtocolTool { get; } = new()
    {
        Name = op.ToolName,
        Title = op.Summary,
        Description = op.ToolDescription(),
        InputSchema = JsonSerializer.SerializeToElement(op.InputSchema()),
        Annotations = new ToolAnnotations
        {
            Title = op.Summary,
            ReadOnlyHint = !op.IsWrite,
            DestructiveHint = op.IsWrite,
            IdempotentHint = op.Method == HttpMethod.Get || op.Method == HttpMethod.Put || op.Method == HttpMethod.Delete,
            OpenWorldHint = false,
        },
        // A write is for the model only: a conforming MCP Apps host refuses an interactive view's call to it. Reads keep
        // the default visibility, model and app, which the views need for their own calls.
        Meta = op.IsWrite ? new JsonObject { ["ui"] = new JsonObject { ["visibility"] = new JsonArray("model") } } : null,
    };

    public override IReadOnlyList<object> Metadata { get; } = [];

    /// <summary>The arguments the schema names; it allows no others.</summary>
    private readonly string[] _known = [.. op.InputSchema()["properties"]!.AsObject().Select(p => p.Key)];

    public override ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var args = request.Params?.Arguments ?? new Dictionary<string, JsonElement>();
        // Refused before anything else: an argument the request never uses would still be shown on the owner's form.
        var unknown = args.Keys.Where(k => !_known.Contains(k, StringComparer.Ordinal)).ToList();
        if (unknown.Count > 0)
            return new(ToolText.Error($"{op.ToolName} has no parameter {string.Join(", ", unknown.Select(u => $"'{u}'"))}. "
                                      + $"It takes: {string.Join(", ", _known)}."));
        return new(RunAsync(op, client, args, request, cancellationToken));
    }

    /// <summary>One operation with its arguments: the write's approval, path and query, the call, the audit line.</summary>
    internal static async Task<CallToolResult> RunAsync(ApiOperation op, UnifiClient client, IDictionary<string, JsonElement> args,
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken)
    {
        var body = args.TryGetValue("body", out var b) ? b.GetRawText() : null;
        // The HTTP request this call came in on. A write whose request ends before it is handed to the HTTP client is not
        // sent: nobody would see its result (the SDK's token for the call may outlive the request on a session). One that
        // ends after, while the connection to the console opens or once it has the write, no longer stops it.
        var requestEnded = request.Services?.GetService<IHttpContextAccessor>()?.HttpContext?.RequestAborted ?? CancellationToken.None;
        string? approval = null;
        string? path = null;
        try
        {
            // The request is built and checked first, so the owner approves the path that will be sent, and never a call
            // that would then be refused for a missing argument.
            if (op.HasBody && body is null) throw new UnifiError("body is required.");
            if (op.HasBody && Redaction.Carries(b))
                throw new UnifiError($"Nothing was sent: the body carries {Redaction.Mark}, a secret hidden from you when it was read, and "
                                     + "sending it would set that secret to the mark itself. Give the real value, or ask the owner to make "
                                     + "this change in the UniFi app.");
            path = await BuildPathAsync(op, client, args, cancellationToken);
            // A null for a path or query argument is "not given" (some clients send one for an optional argument they
            // leave empty), so it is left off the owner's form, as it is left out of the request.
            if (op.IsWrite && op.Params.Any(p => args.TryGetValue(p.Name, out var given) && given.ValueKind == JsonValueKind.Null))
                args = args.Where(a => a.Value.ValueKind != JsonValueKind.Null || op.Params.All(p => p.Name != a.Key)).ToDictionary(StringComparer.Ordinal);
            if (op.IsWrite)
                switch (await WriteApproval.DecideAsync(op, path, args, request, cancellationToken))
                {
                    case WriteApproval.Stop stop: return stop.Result;
                    case WriteApproval.Run run: approval = run.How; break;
                }
            var response = await client.SendAsync(op.Method, path, op.HasBody ? body : null, cancellationToken,
                op.IsWrite ? requestEnded : CancellationToken.None);
            Log(op, request, path, response.Status.ToString(System.Globalization.CultureInfo.InvariantCulture), approval);
            // Secrets in the answer are redacted before it leaves (Redaction), errors and echoed writes alike.
            if (!response.Ok) return ToolText.Error($"The console answered {response.Status} to {op.Method} {path.Split('?')[0]}: {Redaction.Error(response.Body)}");
            if (response.Body.Length == 0) return ToolText.Ok($"Done ({response.Status}, no content).");
            return Redaction.Answer(op, response.Body, client.Settings) is { } shown ? ToolText.Ok(shown)
                : ToolText.Error($"The console answered {response.Status} to {op.Method} {path.Split('?')[0]}, but its answer was not JSON, so it is not shown.");
        }
        // An approved write whose request ended while it waited for its turn never reached the console.
        catch (UnifiNotSent) when (approval is not null)
        {
            Log(op, request, path!, "not sent: its request had ended", approval);
            return ToolText.Error($"Nothing was sent ({op.Method} {path!.Split('?')[0]}): the request that carried the owner's approval "
                                  + "ended before the change reached the console. If the owner still wants it, call the tool again; they will be asked again.");
        }
        // An approved write that got no answer, or whose caller gave up waiting, may still have reached the console, so it
        // keeps its approval on record.
        catch (Exception e) when (e is UnifiError or UnifiNotConfigured)
        {
            if (approval is not null) Log(op, request, path!, "no answer", approval);
            return ToolText.Error(e.Message);
        }
        catch (OperationCanceledException) when (approval is not null)
        {
            Log(op, request, path!, "cancelled", approval);
            throw;
        }
    }

    internal static async Task<string> BuildPathAsync(ApiOperation op, UnifiClient client, IDictionary<string, JsonElement> args, CancellationToken ct)
    {
        // Every value is read and checked before the site is looked up, so a call refused for one sends nothing at all.
        var values = op.Params.Select(p => PathValue(p, Value(args, p.Name))).ToList();
        var path = op.Path;
        var query = new List<string>();
        foreach (var (p, given) in op.Params.Zip(values))
        {
            var value = given;
            if (p.In == "path")
            {
                if (p.Name == "siteId") value = (await client.FindSiteAsync(value, op.IsWrite, ct)).Id;
                if (string.IsNullOrWhiteSpace(value)) throw new UnifiError($"{p.Name} is required.");
                path = path.Replace("{" + p.Name + "}", Uri.EscapeDataString(value), StringComparison.Ordinal);
            }
            else if (!string.IsNullOrWhiteSpace(value))
            {
                query.Add($"{p.Name}={Uri.EscapeDataString(value)}");
            }
            else if (p.Required)
            {
                throw new UnifiError($"{p.Name} is required.");
            }
        }
        return query.Count == 0 ? path : path + "?" + string.Join('&', query);
    }

    /// <summary>
    /// A path value of the caller's, held to what the API document declares for it, so it names one resource under this
    /// operation's path and nothing else: not the path's static sibling ("ordering" beside /acl-rules/{aclRuleId} is
    /// another operation, and another tool, which the owner may have left out of UNIFI_WRITE_TOOLS), and not another
    /// path once something further on decodes it. The site is not checked here: the id that goes in the path is the
    /// console's own, from its list of sites. Query values are not checked either: they are escaped, and the console's
    /// to judge.
    /// </summary>
    private static string? PathValue(ApiParam p, string? value)
    {
        if (p.In != "path" || p.Name == "siteId" || string.IsNullOrWhiteSpace(value)) return value;
        if (Keyword(p, "format") == "uuid")
            return value.Length == 36 && value.All(c => c == '-' || char.IsAsciiHexDigit(c)) && Guid.TryParseExact(value, "D", out _) ? value
                : throw new UnifiError($"{p.Name} must be a UUID: the id field from the matching list or get tool.");
        // Sent as the number reads, whatever the parse let through around it.
        if (Keyword(p, "type") == "integer")
            return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number.ToString(CultureInfo.InvariantCulture)
                : throw new UnifiError($"{p.Name} must be a whole number.");
        // Neither declared: EscapeDataString leaves dots alone, and "." or ".." would change which resource the path
        // names; a slash, a backslash or a percent sign would once whatever reads the path next decodes or folds it.
        if (value is "." or ".." || value.AsSpan().IndexOfAny('/', '\\', '%') >= 0) throw new UnifiError($"{p.Name} is not a valid value.");
        return value;
    }

    private static string? Keyword(ApiParam p, string name) => p.Schema[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    /// <summary>
    /// A path or query argument as text; null when it is not given, or given as null. An array or object is refused,
    /// not ignored: the owner's form shows every argument as it was given, so it would name a site, or a flag, the
    /// request does not go by.
    /// </summary>
    private static string? Value(IDictionary<string, JsonElement> args, string name) =>
        !args.TryGetValue(name, out var v) ? null
        : v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
            JsonValueKind.Array or JsonValueKind.Object => throw new UnifiError($"{name} must be a string, number or boolean."),
            _ => null,
        };

    /// <summary>What was sent to the console: method, path and status only, never the body or arguments, and for a write
    /// how it was approved. <see cref="Audit.Calls"/> adds the call's outcome.</summary>
    private static void Log(ApiOperation op, RequestContext<CallToolRequestParams> request, string path, string status, string? approval)
    {
        var logger = Audit.Logger(request.Services);
        if (approval is null)
            logger?.Log(Audit.Level(op.IsWrite), "{Login} {Tool} {Method} {Path} -> {Status}",
                Audit.Login(request.User), op.ToolName, op.Method, path.Split('?')[0], status);
        else
            logger?.Log(Audit.Level(op.IsWrite), "{Login} {Tool} {Method} {Path} -> {Status} ({Approval})",
                Audit.Login(request.User), op.ToolName, op.Method, path.Split('?')[0], status, approval);
    }
}

/// <summary>
/// The audit log (category <see cref="Category"/>): who ran what, writes at Information and reads at Debug. It holds the
/// login, tool, method, path, status and outcome only, never a body or arguments, because those can carry secrets.
/// </summary>
public static class Audit
{
    public const string Category = "UnifiMcp.Audit";

    /// <summary>Who called: the name claim, or the subject for a code sign-in's token, which has no email.</summary>
    public static string Login(ClaimsPrincipal? user) =>
        user?.Identity?.Name is { Length: > 0 } name ? name : user?.FindFirst("sub")?.Value ?? "?";

    public static ILogger? Logger(IServiceProvider? services) => services?.GetService<ILoggerFactory>()?.CreateLogger(Category);

    public static LogLevel Level(bool write) => write ? LogLevel.Information : LogLevel.Debug;

    /// <summary>
    /// The call-tool filter: one line per call of any tool, "{Login} {Tool} -> ok", "error" (isError), "asked (via mrtr, client …)" (it
    /// stopped to ask the owner over MRTR, see <see cref="WriteApproval"/>) or "failed" (it threw). On a session the form is asked within
    /// the call, so that call logs only its outcome. A tool not marked read-only counts as a write.
    /// </summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Calls(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, ct) =>
        {
            var tool = (request.MatchedPrimitive as McpServerTool)?.ProtocolTool;
            var outcome = "failed";
            try
            {
                // No tool has this name, and it is not shaped like one: refused here, as the SDK refuses any unknown
                // tool, but with nothing of the name in the error. The SDK's own log lines repeat the error, and the
                // name the request carries, so that is replaced by the cleaned one first.
                if (tool is null && !WellFormed(request.Params?.Name))
                {
                    if (request.Params is { } call) call.Name = Unmatched(call.Name);
                    throw new McpProtocolException("Unknown tool.", McpErrorCode.InvalidParams);
                }
                var result = await next(request, ct);
                outcome = result.IsError == true ? "error" : "ok";
                return result;
            }
            catch (InputRequiredException)
            {
                outcome = $"asked ({WriteApproval.Via(request.Server)})";
                throw;
            }
            finally
            {
                Logger(request.Services)?.Log(Level(tool?.Annotations?.ReadOnlyHint != true), "{Login} {Tool} -> {Outcome}",
                    Login(request.User), tool?.Name ?? Unmatched(request.Params?.Name), outcome);
            }
        };

    /// <summary>A name no tool has, for one log line: the caller's own text, so cleaned and cut.</summary>
    private static string Unmatched(string? name) => Pages.Short(LogText.Clean(name ?? "")) is { Length: > 0 } shown ? shown : "?";

    /// <summary>Whether a name is shaped as a tool's is: up to 128 letters, digits, underscores, dots and hyphens.</summary>
    private static bool WellFormed(string? name) =>
        name is { Length: >= 1 and <= 128 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');
}

public static class ToolText
{
    /// <summary>Below Claude Code's 50,000-character point where a tool result is written to a file instead, and about 10-15k tokens.</summary>
    public const int Limit = 40_000;

    public static CallToolResult Ok(string text) => Result(text, false);
    public static CallToolResult Error(string text) => Result(text, true);

    private static CallToolResult Result(string text, bool isError) => new()
    {
        IsError = isError,
        Content = [new TextContentBlock { Text = Cap(text) }],
    };

    internal static string Cap(string text, int limit = Limit) => text.Length <= limit
        ? text
        : ViewText.Prefix(text, limit) + "\n\n[truncated: the answer was too long. Narrow it: filter, limit and offset on list tools, or a network, client, device or shorter window on the others.]";
}
