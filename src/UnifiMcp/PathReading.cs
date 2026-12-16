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
    public string? Mac => PathReading.Mac(Listed, "macAddress") ?? PathReading.Mac(Detail, "macAddress");
}

internal static partial class PathReading
{
    [GeneratedRegex(@"\A[0-9a-fA-F]{2}(?:([:-][0-9a-fA-F]{2}){5}|[0-9a-fA-F]{10})\z")]
    private static partial Regex MacPattern();
    internal static string? Mac(JsonElement e, string field) => NormalizeMac(TextOrNull(e, field));
    internal static string? NormalizeMac(string? value)
    {
        if (value is null || !MacPattern().IsMatch(value)) return null;
        var hex = value.Replace(":", "").Replace("-", "").ToLowerInvariant();
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }
    internal static string? Id(JsonElement e) => Guid.TryParseExact(TextOrNull(e, "id"), "D", out var id) ? id.ToString() : null;
    private static int? Port(JsonElement e, string field) =>
        int.TryParse(Text(e, field), out var p) && p > 0 ? p : null;

    public static PathDevice Join(string id, JsonElement detail, IReadOnlyList<JsonElement> listed) =>
        new(detail, listed.FirstOrDefault(d => string.Equals(TextOrNull(d, "id"), id, StringComparison.OrdinalIgnoreCase)), default);

    /// <summary>The internal record of the device with this MAC, or an undefined element.</summary>
    public static JsonElement Record(string? mac, IReadOnlyList<JsonElement> devices) => mac is null ? default
        : devices.FirstOrDefault(d => Mac(d, "mac") is { } local && DeviceReading.SameMac(local, mac));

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
        // The path runs through this port, so a record that has it down is from another moment.
        if (p.ValueKind != JsonValueKind.Object || Text(p, "up") == "false") return null;
        DeviceReading.Capabilities(parent.Detail).TryGetValue(Text(p, "port_idx"), out var cap);
        return Wired(p, cap?.MaxSpeedMbps);
    }

    public static (int? Port, LinkEvidence? Link) Uplink(PathDevice child, PathDevice parent)
    {
        if (!child.Joined || !parent.Joined || Obj(child.Record, "uplink") is not { } up) return default;
        if (Text(up, "uplink_mac").Length > 0 && !(Mac(up, "uplink_mac") is { } mac && DeviceReading.SameMac(mac, parent.Mac!))) return default;
        if (Text(up, "type") is "wireless" or "wifi") return (null, Wireless(Dbl(up, "signal")));
        // A port number means nothing without the device it is on.
        var port = Text(up, "uplink_mac").Length > 0 ? Port(up, "uplink_remote_port") : null;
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

    /// <param name="moved">The station names a device that is not known to be the first hop: another one, or the first hop
    /// has no MAC to tell. Its port or signal then says nothing about this path.</param>
    public static PathClient Client(JsonElement c, JsonElement sta, PathDevice? first, out bool moved)
    {
        string connection = Text(c, "type") switch { "VPN" or "TELEPORT" => "vpn", "WIRED" => "wired", "WIRELESS" => "wifi", _ => "unknown" };
        if (connection != "vpn")
            connection = Text(c, "uplinkDeviceId").Length == 0 ? "unknown"
                : Text(sta, "is_wired") switch { "true" => "wired", "false" => "wifi", _ => connection };
        // The station and official path can be snapshots of different attachments.
        var parent = connection == "wifi" ? "ap_mac" : "sw_mac";
        var named = Text(sta, parent).Length > 0;
        moved = connection is "wired" or "wifi" && named &&
            !(first?.Mac is { } mac && Mac(sta, parent) is { } stationParent && DeviceReading.SameMac(stationParent, mac));
        var port = connection == "wired" && named && !moved ? Port(sta, "sw_port") : null;
        var wifi = connection == "wifi" && !moved;
        LinkEvidence? link = null;
        if (connection == "wired" && !moved && sta.ValueKind == JsonValueKind.Object)
        {
            var physical = first is null ? null : PortLink(first, port);
            var stationSpeed = Long(sta, "wired_rate_mbps") is > 0 and var rate ? rate : (long?)null;
            // The station and device lists are separate snapshots. A different negotiated rate cannot explain
            // the station's link with the port's duplex, counters or flags from that other reading.
            if (stationSpeed is not null && physical?.SpeedMbps is { } portSpeed && portSpeed != stationSpeed) physical = null;
            link = (physical ?? Wired(default, null)) with { SpeedMbps = stationSpeed ?? physical?.SpeedMbps };
        }
        if (wifi && sta.ValueKind == JsonValueKind.Object) link = Wireless(Dbl(sta, "signal"));
        return new(TextOrNull(c, "name") ?? "?", Id(c), Mac(c, "macAddress"), TextOrNull(c, "ipAddress"), connection, link, port,
            wifi && TextOrNull(sta, "radio") is { } radio ? DiagnosticTools.Band(radio) : null,
            wifi ? Long(sta, "channel") : null);
    }

    public static Weakest? Weakest(IReadOnlyList<(string Name, LinkEvidence? Link)> chain)
    {
        var first = chain.Select((endpoint, index) => (endpoint.Link, Index: index))
            .Where(x => x.Link?.Flags.Count > 0).OrderByDescending(x => x.Link!.Flags.Any(f =>
                f is DeviceReading.WeakSignal or DeviceReading.HalfDuplex or DeviceReading.SlowLink))
            .ThenBy(x => x.Link!.SpeedMbps is null).ThenBy(x => x.Link!.SpeedMbps).FirstOrDefault();
        if (first.Link is not { } link) return null;
        var ends = first.Index + 1 < chain.Count ? $" between {chain[first.Index].Name} and {chain[first.Index + 1].Name}" : "";
        var flags = link.Flags.Where(f => f != DeviceReading.HalfDuplex || link.SpeedMbps is null || link.FullDuplex != false).ToArray();
        var qualification = flags.Length == 0 ? "" : $" ({string.Join(", ", flags)})";
        var reading = link.Wireless ? $"Signal {link.Label}" : link.SpeedMbps.HasValue ? $"Linked at {link.Label}" : "Link flagged";
        return new(first.Index, $"{reading}{ends}{qualification}.", link.Look!);
    }
}
