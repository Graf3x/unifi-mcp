using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnifiMcp;

/// <summary>List sizes for one attempt to fit a view. Rebuilds use the same facts and make no console reads.</summary>
internal sealed record ViewCaps(int DeviceTiles = 150, int Candidates = 20, int ConnectedPerPort = 5, int PortNames = ViewText.Name,
    int Clients = 300, int Networks = 60, int ClientNames = ViewText.Name, int LogLimit = 200, int LogCounts = 50, int Aps = 100)
{
    /// <summary>
    /// The next, smaller attempt. Port and connected names stop at 16 characters, so one name per port survives. The
    /// client table gives up rows first: its names are cut only once it is down to ten rows, and stop at 16 characters too.
    /// The radios view gives up access points, down to ten.
    /// </summary>
    public ViewCaps Halved() => new(Math.Max(10, DeviceTiles / 2), Math.Max(10, Candidates / 2), Math.Max(1, ConnectedPerPort / 2), Math.Max(16, PortNames / 2),
        Math.Max(10, Clients / 2), Math.Max(10, Networks / 2), Clients > 10 ? ClientNames : Math.Max(16, ClientNames / 2), Aps: Math.Max(10, Aps / 2));
}

internal sealed record PathTokens(IReadOnlyList<string> Flag, IReadOnlyList<string> Duplex);

internal static class ViewTokens
{
    internal static readonly LogTokens Log = new(
        ["CLIENT_DEVICES", "UNIFI_DEVICES", "SECURITY", "INTERNET_AND_WAN", "AUDIT"],
        ["CLIENT_ROAMED", "THREAT_BLOCKED", "CLIENT_CONNECTED_WIRED", "CLIENT_DISCONNECTED_WIRED", "ISP_PACKET_LOSS", "AP_CHANGED_CHANNELS", "AP_DETECTED_RADAR"],
        ["LOW", "MEDIUM", "HIGH", "VERY_HIGH"]);
    internal static readonly PathTokens Path = new(
        [DeviceReading.Errors, DeviceReading.Flapping, DeviceReading.HalfDuplex, DeviceReading.SlowLink, DeviceReading.WeakSignal],
        ["full", "half", "unknown"]);
}

internal static class ViewText
{
    public const int Name = 64;
    public const int Note = 300;

    /// <summary>The view's last note when it holds only some of them. The user reads it, and Claude has the rest in the text.</summary>
    public static string MoreNotes(int left) => $"{left} more notes are not shown here; ask Claude for them.";

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? Clip(string? text, int limit) =>
        text is null || text.Length <= limit ? text : Prefix(text, limit - 1) + "…";

    // A cut between the halves of a surrogate pair would leave an invalid UTF-16 string.
    internal static string Prefix(string text, int length) =>
        text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
}

/// <summary>
/// Interactive views (MCP Apps, extension io.modelcontextprotocol/ui). A view is one HTML file embedded in the assembly
/// and served as a static resource, with the shared bridge (<see cref="BridgeName"/>) spliced in once at startup so the
/// host still receives one self-contained document; the tool that owns it names the URI in its
/// <c>_meta.ui.resourceUri</c>. Serving a view makes no console call, and a view declares no CSP domain, no permission
/// and no origin of its own: it loads nothing from the network. All it asks of the host is no border around it.
/// </summary>
public static class ViewResources
{
    public const string DeviceDiagnosticsUri = "ui://unifi-network/device-diagnostics.html";
    public const string ClientPathUri = "ui://unifi-network/client-path.html";
    public const string SystemLogUri = "ui://unifi-network/system-log.html";
    public const string ClientsUri = "ui://unifi-network/clients.html";
    public const string RadiosUri = "ui://unifi-network/radios.html";
    public const string MimeType = "text/html;profile=mcp-app";
    /// <summary>The key in a tool result's _meta that carries the view's data, where the model never sees it.</summary>
    public const string ViewMetaKey = "unifi-network/view";

    private static long _sequence;

    /// <summary>The invocation's election key, taken before its first console read and shared by all answer paths.</summary>
    internal static (string BuiltAt, long Seq) Stamp(TimeProvider time) =>
        (time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
         Interlocked.Increment(ref _sequence));

    /// <summary>An embedded file's text as it is (a view's page or the bridge), by the logical name given in the project file.</summary>
    internal static string Embedded(string logicalName)
    {
        using var stream = typeof(ViewResources).Assembly.GetManifestResourceStream(logicalName)
                           ?? throw new InvalidOperationException($"The embedded file '{logicalName}' is missing from the assembly.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>The one line in a view's source that the shared bridge replaces: the first statement of its only script.</summary>
    internal const string BridgeMarker = "/* mcp-app bridge: spliced in at serve time (ViewResources) */";
    /// <summary>The bridge every view shares: its side of MCP Apps (JSON-RPC over postMessage), knowing nothing of UniFi.</summary>
    internal const string BridgeName = "views/mcp-app-bridge.js";

    /// <summary>One row per view: its URI, resource name and title, and the logical name of its embedded page.</summary>
    internal static IReadOnlyList<(string Uri, string Name, string Title, string LogicalName)> Views { get; } =
        [(DeviceDiagnosticsUri, "device-diagnostics", "Device diagnostics view", "views/device-diagnostics.html"),
         (ClientPathUri, "client-path", "Client path view", "views/client-path.html"),
         (ClientsUri, "clients", "Who is on the network view", "views/clients.html"),
         (SystemLogUri, "system-log", "System log view", "views/system-log.html"),
         (RadiosUri, "radios", "Wi-Fi radios view", "views/radios.html")];

    /// <summary>A view's page as a host receives it: one document, the shared bridge spliced in where its marker was.</summary>
    internal static string Page(string logicalName) => Splice(Embedded(logicalName), Embedded(BridgeName));

    /// <summary>
    /// The page with its one marker replaced by the bridge, a plain single replace (the development host does the same).
    /// A page with no marker or with more than one is refused, which fails startup rather than serving a page without a
    /// bridge or with two.
    /// </summary>
    internal static string Splice(string page, string bridge)
    {
        var markers = page.Split(BridgeMarker).Length - 1;
        if (markers != 1)
            throw new InvalidOperationException($"A view must hold exactly one bridge marker; this one holds {markers} bridge markers.");
        return page.Replace(BridgeMarker, bridge, StringComparison.Ordinal);
    }

    /// <summary>
    /// A static resource at <paramref name="uri"/> that answers with the served page, spliced once; each read gets a
    /// content item of its own (<see cref="Contents"/>).
    /// </summary>
    internal static McpServerResource Create(string uri, string name, string title, string logicalName)
    {
        var html = Page(logicalName);
        return McpServerResource.Create(() => Contents(uri, html),
            new McpServerResourceCreateOptions { UriTemplate = uri, Name = name, Title = title, MimeType = MimeType });
    }

    /// <summary>
    /// One answer's content item for a view. Its <c>_meta.ui</c> is exactly <c>{"prefersBorder": false}</c>: the page
    /// blends into the chat under the host's colours and draws its own surfaces, so a host's card around it would be a
    /// second frame. The <c>_meta</c> is built anew each time, so nothing that touches one answer's reaches another's.
    /// </summary>
    internal static TextResourceContents Contents(string uri, string html) => new()
    {
        Uri = uri, MimeType = MimeType, Text = html,
        Meta = new JsonObject { ["ui"] = new JsonObject { ["prefersBorder"] = false } },
    };

    internal static IEnumerable<McpServerResource> All() => Views.Select(v => Create(v.Uri, v.Name, v.Title, v.LogicalName));
}
