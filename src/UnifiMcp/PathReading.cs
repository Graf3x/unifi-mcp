using System.Text.Json;
using System.Text.RegularExpressions;
using static UnifiMcp.ConsoleJson;

namespace UnifiMcp;

/// <summary>One official hop and the two records that identify its internal counterpart. Names never take part in the join.</summary>
internal sealed record PathDevice(JsonElement Detail, JsonElement Listed, JsonElement Record)
{
    public bool Joined => Record.ValueKind == JsonValueKind.Object;
    public bool Gateway => Text(Record, "type") is "udm" or "ugw" or "uxg" || Obj(Obj(Detail, "features"), "gateway") is not null
        || Items(Listed, "features").Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == "gateway");
    public string? Mac => PathReading.Mac(Listed, "macAddress");
}

internal static partial class PathReading
{
    [GeneratedRegex(@"\A[0-9a-fA-F]{2}([:-][0-9a-fA-F]{2}){5}\z")]
    private static partial Regex MacPattern();
    internal static string? Mac(JsonElement e, string field) => TextOrNull(e, field) is { } s && MacPattern().IsMatch(s) ? s : null;
    internal static string? Id(JsonElement e) => Guid.TryParseExact(TextOrNull(e, "id"), "D", out var id) ? id.ToString() : null;
    private static int? Port(JsonElement e, string field) =>
        int.TryParse(Text(e, field), out var p) && p > 0 ? p : null;

    public static PathDevice Join(string id, JsonElement detail, IReadOnlyList<JsonElement> listed, IReadOnlyList<JsonElement> devices)
    {
        var official = listed.FirstOrDefault(d => string.Equals(TextOrNull(d, "id"), id, StringComparison.OrdinalIgnoreCase));
        var record = Mac(official, "macAddress") is { } mac
            ? devices.FirstOrDefault(d => Mac(d, "mac") is { } local && DeviceReading.SameMac(local, mac)) : default;
        return new(detail, official, record);
    }

    public static LinkEvidence Wired(JsonElement p, long? max) =>
        new(false, Bool(p, "up") && Long(p, "speed") is > 0 and var speed ? speed : null, max, DeviceReading.FullDuplex(p),
            Long(p, "rx_errors"), Long(p, "tx_errors"), null, DeviceReading.PortFlags(p, max));

    public static LinkEvidence Wireless(double? signal)
    {
        if (signal is { } dbm && !double.IsFinite(dbm)) signal = null;
        return new(true, null, null, null, null, null, signal, signal < DeviceReading.WeakSignalDbm ? [DeviceReading.WeakSignal] : []);
    }

    private static LinkEvidence? PortLink(PathDevice parent, int? port)
    {
        if (!parent.Joined || port is null) return null;
        var p = Items(parent.Record, "port_table").FirstOrDefault(p => Port(p, "port_idx") == port);
        if (p.ValueKind != JsonValueKind.Object) return null;
        DeviceReading.Capabilities(parent.Detail).TryGetValue(Text(p, "port_idx"), out var cap);
        return Wired(p, cap?.MaxSpeedMbps);
    }

    public static (int? Port, LinkEvidence? Link) Uplink(PathDevice child, PathDevice parent)
    {
        if (!child.Joined || !parent.Joined || Obj(child.Record, "uplink") is not { } up) return default;
        if (Text(up, "uplink_mac").Length > 0 && !(Mac(up, "uplink_mac") is { } mac && DeviceReading.SameMac(mac, parent.Mac!))) return default;
        if (Text(up, "type") is "wireless" or "wifi") return (null, Wireless(Dbl(up, "signal")));
        var port = Port(up, "uplink_remote_port");
        return (port, PortLink(parent, port));
    }

    public static List<PathHop> Hops(IReadOnlyList<PathDevice> path, int? inPort)
    {
        var hops = new List<PathHop>();
        for (var i = 0; i < path.Count; i++)
        {
            var d = path[i];
            var unknown = d.Detail.ValueKind != JsonValueKind.Object;
            var (remotePort, uplink) = i + 1 < path.Count && !unknown && path[i + 1].Detail.ValueKind == JsonValueKind.Object
                ? PathReading.Uplink(d, path[i + 1]) : default;
            hops.Add(new(TextOrNull(d.Detail, "name") ?? "Unknown device", d.Mac, TextOrNull(d.Detail, "model") ?? "?",
                Text(d.Record, "type"), Text(d.Detail, "state") == "ONLINE", !unknown && d.Joined, unknown ? null : inPort, uplink, unknown));
            inPort = remotePort;
        }
        return hops;
    }

    public static PathClient Client(JsonElement c, JsonElement sta, PathDevice? first)
    {
        string connection = Text(c, "type") switch { "VPN" => "vpn", "WIRED" => "wired", "WIRELESS" => "wifi", _ => "unknown" };
        if (connection != "vpn")
            connection = Text(c, "uplinkDeviceId").Length == 0 ? "unknown"
                : Text(sta, "is_wired") switch { "true" => "wired", "false" => "wifi", _ => connection };
        var port = connection == "wired" ? Port(sta, "sw_port") : null;
        LinkEvidence? link = null;
        if (connection == "wired" && sta.ValueKind == JsonValueKind.Object)
        {
            // A station may have moved between reads. Do not attribute a different switch's port to this path.
            if (first?.Mac is { } mac && Text(sta, "sw_mac").Length > 0 &&
                !(Mac(sta, "sw_mac") is { } stationSwitch && DeviceReading.SameMac(stationSwitch, mac))) port = null;
            var physical = first is null ? null : PortLink(first, port);
            var stationSpeed = Long(sta, "wired_rate_mbps") is > 0 and var rate ? rate : (long?)null;
            // The station and device lists are separate snapshots. A different negotiated rate cannot explain
            // the station's link with the port's duplex, counters or flags from that other reading.
            if (stationSpeed is not null && physical?.SpeedMbps is { } portSpeed && portSpeed != stationSpeed) physical = null;
            link = (physical ?? Wired(default, null)) with { SpeedMbps = stationSpeed ?? physical?.SpeedMbps };
        }
        if (connection == "wifi" && sta.ValueKind == JsonValueKind.Object) link = Wireless(Dbl(sta, "signal"));
        return new(TextOrNull(c, "name") ?? "?", Id(c), Mac(c, "macAddress"), TextOrNull(c, "ipAddress"), connection, link, port,
            connection == "wifi" && TextOrNull(sta, "radio") is { } radio ? DiagnosticTools.Band(radio) : null,
            connection == "wifi" ? Long(sta, "channel") : null);
    }

    public static Weakest? Weakest(IReadOnlyList<(string Name, LinkEvidence? Link)> chain)
    {
        var first = chain.Select((endpoint, index) => (endpoint.Link, Index: index))
            .Where(x => x.Link?.Flags.Count > 0).OrderBy(x => x.Link!.SpeedMbps is null).ThenBy(x => x.Link!.SpeedMbps).FirstOrDefault();
        if (first.Link is not { } link) return null;
        var ends = first.Index + 1 < chain.Count ? $" between {chain[first.Index].Name} and {chain[first.Index + 1].Name}" : "";
        var reason = $"{(link.Wireless ? "Signal" : "Linked at")} {link.Label}{ends} ({string.Join(", ", link.Flags)}).";
        return new(first.Index, reason, link.Flags.All(f => f == DeviceReading.SlowLink) ? "slow" : "fault");
    }
}
