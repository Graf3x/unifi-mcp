using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnifiMcp;

/// <summary>Onboarding and discovery: how Claude finds its way around before calling the API.</summary>
[McpServerToolType]
/// <remarks>search_operations and describe_operation go by the API document for the console as last read, which can be
/// newer than the one the tool list was built from at startup (<see cref="ConsoleOperations"/>).</remarks>
public sealed class GuideTools(Settings settings, UnifiClient client, ConsoleOperations operations, ConsoleVersion consoleVersion, WaitingChanges waiting)
{
    [McpServerTool(Name = "getting_started", Title = "Getting started", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Start] Read this first: whether the server is configured, whether writes are on, conventions for siteId, filters and paging, and which tools to use. Makes no calls to the console.")]
    public string GettingStarted(RequestContext<CallToolRequestParams> request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# UniFi Network MCP").AppendLine();
        sb.AppendLine(StateLine()).AppendLine();
        if (settings.AllowWrites) sb.AppendLine(FormLine(request.Server, waiting.PageFor(request.User))).AppendLine();
        sb.AppendLine("## Versions");
        foreach (var line in consoleVersion.Lines(consoleVersion.Last)) sb.AppendLine(line);
        sb.AppendLine();
        sb.AppendLine("## Start here");
        sb.AppendLine("- `who_is_on_network_faq`: clients grouped by network.");
        sb.AppendLine("- `client_path_faq`: the device path a client uses to reach the gateway.");
        sb.AppendLine("- `dhcp_reservation_faq`: does a client hold the address you expected.");
        sb.AppendLine("- `network_health_faq`: offline devices, firmware, client counts.");
        sb.AppendLine("- `system_log`: what happened and when (connects, roams, threats, admin logins, WAN loss); filter by category, event, severity or search.");
        sb.AppendLine("- `internet_health_faq`: WAN links, failover, latency and packet-loss history, outages, speed tests.");
        sb.AppendLine("- `wifi_health_faq`: every AP radio's channel, utilisation, interference, retries and neighbours.");
        sb.AppendLine("- `client_diagnostics_faq`: one client's switch port or Wi-Fi signal, fixed IP and recent events, online or not.");
        sb.AppendLine("- `device_diagnostics_faq`: device CPU, memory, temperatures, PoE and per-port errors, drops and flapping.");
        sb.AppendLine("- `list_port_forwards`: port forwarding rules.");
        sb.AppendLine("- `call_read_operation`: run any of the API's read operations by name (e.g. `get_info`, `get_dns_policy_page`); `search_operations` finds one and `describe_operation` shows its parameters and schema.").AppendLine();
        sb.AppendLine("## Conventions");
        sb.AppendLine("- `siteId` is optional; it takes a UUID or site name and defaults to the configured site.");
        sb.AppendLine("- Lists take `offset`, `limit` (max 200) and `filter`, e.g. `name.like('guest*')` or `and(a.eq(1), b.isNotNull())`. The `filter` parameter lists the properties each list supports.");
        sb.AppendLine("- `call_read_operation` and the write tools return the console's JSON; `*_faq` tools return markdown in steps, and a failed step does not stop the rest.");
        sb.AppendLine("- Tool descriptions start with their category, e.g. `[Firewall]`.");
        sb.AppendLine($"- The diagnostics tools (system_log and the last five above) read the console's internal API, which its own UI uses. It is limited to {ConsoleReads.PerMinute} calls a minute (bursts of {ConsoleReads.Burst}) and repeats within {ConsoleReads.CacheFor.TotalSeconds:0} s are served from cache, because heavy polling can destabilise the console. Do not loop on them.").AppendLine();
        sb.AppendLine("## Changes");
        sb.AppendLine(operations.Changes());
        return sb.ToString();
    }

    [McpServerTool(Name = "unifi_status", Title = "Connection status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Start] Configuration and connection status: what is still missing, the server's version, the API document matched to the console and where it came from, and when configured the console's application version (with a warning when no bundled document fits it, or the tool list needs a restart) and the resolved default site.")]
    public async Task<string> Status(CancellationToken ct)
    {
        var sb = new StringBuilder(StateLine()).AppendLine();
        if (settings.Missing().Count > 0)
        {
            foreach (var line in consoleVersion.Lines(ConsoleReading.NoAnswer("the server is not configured yet, so it does not call the console")))
                sb.AppendLine(line);
            return sb.ToString();
        }
        ConsoleReading reading;
        try { reading = await consoleVersion.ReadAsync(ct); }
        catch (Exception e) when (e is UnifiError or UnifiNotConfigured) { reading = ConsoleReading.NoAnswer(e.Message); }
        foreach (var line in consoleVersion.Lines(reading)) sb.AppendLine(line);
        if (!reading.Read) return sb.ToString();
        try
        {
            sb.AppendLine($"- Default site '{settings.Site}': {(await client.FindSiteAsync(null, ct)).Id}");
        }
        catch (Exception e) when (e is UnifiError or UnifiNotConfigured or KeyNotFoundException)
        {
            sb.AppendLine($"- Default site '{settings.Site}': could not find it: {e.Message}");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "search_operations", Title = "Search API operations", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Start] Search all UniFi Network API operations by keyword across name, category and summary, with each one's parameters (required ones starred) and how to run it. Includes write operations that are currently disabled.")]
    public string Search([Description("Keyword, e.g. 'dns', 'firewall', 'port'. Words must all match.")] string query)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = operations.Search(words);
        var hits = found.Matches.Take(40).ToList();
        var later = found.Later;
        var more = later.Count == 0 ? ""
            : $"\n\n{later.Count} more operation{(later.Count == 1 ? "" : "s")} match in newer UniFi Network versions than this console's document ({found.Document}): "
              + string.Join(", ", later.Select(o => $"{o.Tool} (from {o.Since})")) + ".";
        if (hits.Count == 0) return $"No operation matches '{query}'.{more}";
        return Answer.Table(["operation", "method", "category", "summary", "parameters", "run with"], hits.Select(h => new string[]
        {
            h.Name, $"{h.Api.Method}", h.Api.Tag, h.Api.Summary,
            string.Join(", ", h.Api.Params.Where(p => p.Name != "siteId").Select(p => p.Required ? p.Name + "*" : p.Name).Concat(h.Api.HasBody ? ["body*"] : [])),
            RunWith(h),
        })) + more;
    }

    private static string RunWith(ConsoleOperation o) =>
        !o.Api.IsWrite ? $"{ReadOperationTool.ToolName}"
        : o.Disabled is { } why ? $"disabled ({why})"
        : $"its own tool {o.Name} (destructive, needs the owner's approval)";

    [McpServerTool(Name = "describe_operation", Title = "Describe an API operation", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Start] Full detail for one operation: parameters plus the complete request body schema, and for a read its complete response schema, with references inlined. A write names the read that returns its result, or lists the result's fields. Use before composing a write body.")]
    public CallToolResult Describe([Description("Tool name, e.g. 'create_dns_policy'.")] string operation)
    {
        var lookup = operations.Lookup(operation ?? "");
        if (lookup.Found is not { } found)
            return ToolText.Error(lookup.Why ?? $"No operation named '{operation}'. Use search_operations to find one.");
        var op = found.Api;
        var how = op.IsWrite ? RunWith(found) : $"{ReadOperationTool.ToolName} with operation \"{found.Name}\" and its parameters in arguments";
        var state = !op.IsWrite ? "read" : found.Disabled is { } why ? $"disabled ({why})" : "write";
        // The console's own name, for its documentation, when the operation goes by the newer name the schema has.
        var own = found.Name == op.ToolName ? "" : $" The console's API document calls it {op.ToolName}, its name before a rename.";
        return ToolText.Ok($"State: {state}. Run with: {how}.{own}\n\n{found.Describe()}");
    }

    /// <summary>How a write from this client gets the owner's approval. The server knows only what the client declares, so it
    /// does not promise that the form shows.</summary>
    private string FormLine(McpServer server, string? page) =>
        WriteApproval.CanAsk(server)
            ? "This client says it can show the owner's confirmation form: a write asks the owner there, and their ticked approve sends it. "
              + (page is null
                  ? "If the owner sees no form, this client did not show it. " + WriteApproval.NoPage
                  : $"If the owner sees no form, or the call ends with no answer, they can approve the change at {page} for {WriteApproval.Lifetime.TotalMinutes:0} minutes, unless the write's answer says it is not there. "
                    + WriteApproval.ThenCallAgain + " If they don't find it there, the page was full: once they have declined something on it, call the tool again.")
            : settings.AllowConfirmFallback
                ? "This client cannot show the owner's confirmation form (it does not declare form elicitation). The owner turned on the confirm fallback, so a write runs when called with confirm set to the tool's own name: show the owner the preview and wait for their yes first."
                : page is null
                    ? "This client cannot show the owner's confirmation form (it does not declare form elicitation), so every write is refused here."
                    : $"This client cannot show the owner's confirmation form (it does not declare form elicitation), so a write waits for the owner at {page}, unless its answer says it is not there. "
                      + WriteApproval.ThenCallAgain;

    private string StateLine()
    {
        var missing = settings.Missing();
        var state = missing.Count == 0 ? "Configured." : "**The server is not configured**, so it will not call the console. Still needed:\n- " + string.Join("\n- ", missing);
        return $"{state}\n\nConsole: {settings.BaseUrl}. Mode: {(settings.AllowWrites ? "writes enabled" : "read-only")}.";
    }
}
