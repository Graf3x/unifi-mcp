using System.Globalization;
using System.Text.Json;
using static UnifiMcp.ConsoleJson;

namespace UnifiMcp;

/// <summary>What one port can do, from the official API: its top speed (null when unknown) and its connector.</summary>
internal sealed record PortCapability(long? MaxSpeedMbps, string Connector);

/// <summary>
/// The device reading: what the server makes of one device record from the console's internal API. Every rule about a
/// device lives here (whether it is online, what its state is called, its hottest sensor, which ports are flagged and
/// why, what is plugged into each port), and the text answer and the view both render what it returns. It reads
/// nothing itself: the caller passes what it has read, and an empty list for a read that failed.
/// </summary>
internal static class DeviceReading
{
    internal const string SlowLink = "slow link", Errors = "errors", Flapping = "flapping", HalfDuplex = "half duplex", WeakSignal = "weak signal";
    internal const int WeakSignalDbm = -75;
    internal const string BusyChannel = "busy channel", Interference = "interference", HighRetries = "high retries", LowSatisfaction = "low satisfaction";
    /// <summary>A neighbouring network this loud or louder counts as one on the radio's channel.</summary>
    internal const int StrongNeighbourDbm = -80;

    /// <summary>
    /// The one place a radio's flags are decided, from its <c>radio_table_stats</c> entry, in the order wifi_health_faq
    /// has always listed them: the channel 50 % or more in use, 30 % or more of it interference, 15 % or more of frames
    /// retried, and a satisfaction from 0 to 79. A missing reading flags nothing.
    /// </summary>
    public static IReadOnlyList<string> RadioFlags(JsonElement radio)
    {
        var flags = new List<string>();
        if ((Dbl(radio, "cu_total") ?? 0) >= 50) flags.Add(BusyChannel);
        if ((Dbl(radio, "cu_interf") ?? 0) >= 30) flags.Add(Interference);
        if ((Dbl(radio, "tx_retries_pct") ?? 0) >= 15) flags.Add(HighRetries);
        if (Satisfaction(radio) is < 80) flags.Add(LowSatisfaction);
        return flags;
    }

    /// <summary>The radio's satisfaction score, or null when the console has none (it sends a negative number then).</summary>
    public static double? Satisfaction(JsonElement radio) => Dbl(radio, "satisfaction") is >= 0 and var s ? s : null;

    /// <summary>
    /// The neighbouring networks the AP hears on this radio's channel at <see cref="StrongNeighbourDbm"/> or louder, each
    /// BSSID once. A neighbour with no signal reading counts as too weak.
    /// </summary>
    public static int StrongNeighbours(JsonElement ap, JsonElement radio, IReadOnlyList<JsonElement> neighbours) =>
        neighbours.Where(n => Text(n, "ap_mac") == Text(ap, "mac") && Text(n, "channel") == Text(radio, "channel") && (Dbl(n, "signal") ?? -100) >= StrongNeighbourDbm)
            .Select(n => Text(n, "bssid")).Distinct().Count();

    internal static bool? FullDuplex(JsonElement p) => Bool(p, "up")
        ? Text(p, "full_duplex") switch { "true" => true, "false" => false, _ => null } : null;

    private static readonly HashSet<string> Connectors = new(StringComparer.Ordinal) { "RJ45", "SFP", "SFPPLUS", "SFP28", "QSFP28" };

    /// <summary>
    /// The devices a query names: part of a name, an IP address or a MAC address. When none matches, the device's type
    /// or the start of its model, ignoring case, spaces and punctuation, so "udm" or "UDM Pro" finds a UDMPRO.
    /// </summary>
    public static List<JsonElement> Find(IReadOnlyList<JsonElement> devices, string query)
    {
        var q = query.Trim();
        var named = devices.Where(d => string.Equals(Text(d, "mac"), q, StringComparison.OrdinalIgnoreCase) || Text(d, "ip") == q
                                       || Text(d, "name").Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        var key = Squeezed(q);
        if (named.Count > 0 || key.Length == 0) return named;
        return devices.Where(d => Squeezed(Text(d, "type")) == key || Squeezed(Text(d, "model")).StartsWith(key, StringComparison.Ordinal)).ToList();
    }

    /// <summary>Lower-case letters and digits only: "UDM Pro" and "udm-pro" both read "udmpro".</summary>
    private static string Squeezed(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>The console reports the device as connected. Every other state counts as not online.</summary>
    public static bool IsOnline(JsonElement device) => Text(device, "state") == "1";

    /// <summary>
    /// An access point. USP Plugs and the PDU report type "uap" too, but is_access_point false. is_access_point decides
    /// when the console sends it, even for an AP with no radio table yet (one still adopting); without it, a radio table
    /// does; with neither, the type.
    /// </summary>
    public static bool IsAccessPoint(JsonElement device)
    {
        bool Has(string name) => device.ValueKind == JsonValueKind.Object && device.TryGetProperty(name, out _);
        if (Has("is_access_point")) return Bool(device, "is_access_point");
        if (Has("radio_table") || Has("radio_table_stats"))
            return Items(device, "radio_table").Count > 0 || Items(device, "radio_table_stats").Count > 0;
        return Text(device, "type") == "uap";
    }

    /// <summary>The device's state in words: online, offline, upgrading, …</summary>
    public static string StateName(JsonElement device) => Text(device, "state") switch
    {
        "0" => "offline", "1" => "online", "2" => "pending adoption", "4" => "upgrading", "5" => "provisioning",
        "6" => "heartbeat missed", "7" => "adopting", "9" => "adoption failed", "10" or "11" => "isolated", var s => $"state {s}",
    };

    /// <summary>One device at a glance, for the summary.</summary>
    public static DeviceTile Tile(JsonElement d) => new(
        Text(d, "name"), Text(d, "mac"), Text(d, "model"), Text(d, "type"), StateName(d), IsOnline(d), Uptime(d), Stat(d, "cpu"), Stat(d, "mem"),
        Hottest(d), Text(d, "version"), UpdateTo(d), Issues(d).ToList());

    /// <summary>
    /// One device in full, with every port. <paramref name="devices"/> is the site's device list (who is plugged into
    /// whom), <paramref name="stations"/> the site's clients, and <paramref name="capabilities"/> what each port can do,
    /// by port number.
    /// </summary>
    public static DeviceDetail Detail(JsonElement d, IReadOnlyList<JsonElement> devices, IReadOnlyList<JsonElement> stations,
        IReadOnlyDictionary<string, PortCapability> capabilities)
    {
        var ports = Items(d, "port_table");
        var connected = ConnectedDevices(devices, d);
        if (Upstream(devices, d, ports) is { } upstream) Add(connected, upstream.Port, upstream.Device);
        foreach (var c in stations.Where(c => Bool(c, "is_wired") && SameMac(Text(c, "sw_mac"), Text(d, "mac")) && Text(c, "sw_port").Length > 0).OrderBy(ClientName))
            Add(connected, Text(c, "sw_port"), new Connected("client", ClientName(c), Text(c, "mac")));

        var poe = Dbl(d, "total_max_power") is > 0;
        return new(Text(d, "name"), Text(d, "mac"), Text(d, "model"), Text(d, "type"), StateName(d), IsOnline(d), Text(d, "ip"), Text(d, "version"), UpdateTo(d),
            Uptime(d), Stat(d, "cpu"), Stat(d, "mem"), Hottest(d), Bool(d, "overheating"),
            poe ? Dbl(d, "total_used_power") : null, poe ? Dbl(d, "total_max_power") : null,
            Uplink(d),
            ports.Select(p =>
            {
                var idx = Text(p, "port_idx");
                var cap = capabilities.TryGetValue(idx, out var c) ? c : new PortCapability(null, "RJ45");
                return Port(p, connected.TryGetValue(idx, out var on) ? on : [], cap);
            }).ToList(),
            Items(d, "temperatures").Select(t => new Sensor(Text(t, "name"), Dbl(t, "value"))).ToList(),
            Bool(d, "has_fan"), Long(d, "fan_level"),
            Items(d, "storage").Select(s => new StorageUse(Text(s, "name"), Dbl(s, "used") is { } used && Dbl(s, "size") is > 0 and var size ? 100 * used / size : null)).ToList(),
            Items(d, "radio_table_stats").Select(r => new RadioFacts(Text(r, "radio"), Long(r, "channel"), Long(r, "bw"), Dbl(r, "tx_power"), Long(r, "num_sta"),
                Dbl(r, "cu_total"), Dbl(r, "cu_interf"), Dbl(r, "tx_retries_pct"))).ToList());
    }

    /// <summary>The version an update brings when the console does not say which.</summary>
    public const string UnknownVersion = "available";

    /// <summary>What each port can do, by port number, from the official API's device detail. An unknown connector reads as RJ45.</summary>
    public static Dictionary<string, PortCapability> Capabilities(JsonElement officialDetail)
    {
        var capabilities = new Dictionary<string, PortCapability>(StringComparer.Ordinal);
        foreach (var p in Items(Obj(officialDetail, "interfaces"), "ports"))
            capabilities[Text(p, "idx")] = new(Long(p, "maxSpeedMbps"), Connectors.Contains(Text(p, "connector")) ? Text(p, "connector") : "RJ45");
        return capabilities;
    }

    /// <summary>MAC addresses compare by their hex digits: the console writes them lower case, the official API upper.</summary>
    public static bool SameMac(string a, string b)
    {
        static string Hex(string mac) => string.Concat(mac.Where(Uri.IsHexDigit)).ToLowerInvariant();
        return a.Length > 0 && Hex(a) == Hex(b);
    }

    /// <summary>A speed the way people say it: 100 Mb, 1 GbE, 2.5 GbE.</summary>
    internal static string SpeedLabel(long? mbps) => mbps switch
    {
        null => "?",
        < 1000 => $"{mbps} Mb",
        _ => (mbps.Value / 1000.0).ToString(CultureInfo.InvariantCulture) + " GbE",
    };

    /// <summary>One plain sentence for a flagged port, from its flags and, when known, what the port can do. None for a port without flags.</summary>
    internal static string? PortNote(IReadOnlyList<string> flags, long? speed, long? max, long rxErrors, long txErrors, long linkDowns)
    {
        if (flags.Count == 0) return null;
        var parts = new List<string>();
        if (flags.Contains("half duplex") || flags.Contains("slow link"))
            parts.Add($"linked at {SpeedLabel(speed)}{(flags.Contains("half duplex") ? " half duplex" : "")}"
                      + (max > speed ? $" on a port that can do {SpeedLabel(max)}" : ""));
        if (flags.Contains("errors"))
            parts.Add(rxErrors > 0 && txErrors > 0 ? "receive and send errors" : rxErrors > 0 ? "receive errors" : "send errors");
        if (flags.Contains("flapping")) parts.Add($"link dropped {linkDowns} times since the device restarted");
        var cause = flags.Contains("errors") || flags.Contains("half duplex") ? "suspect the cable or the device's network card"
            : flags.Contains("flapping") ? "check the cable and the device's power"
            : "the device or its cable may only support this speed";
        var s = string.Join("; ", parts);
        return char.ToUpperInvariant(s[0]) + s[1..] + ": " + cause + ".";
    }

    // --- ports -------------------------------------------------------------------------------------------------------

    private static PortView Port(JsonElement p, List<Connected> connected, PortCapability cap)
    {
        var up = Bool(p, "up");
        long? speed = up && Long(p, "speed") is > 0 and var s ? s : null;
        var flags = PortFlags(p, cap.MaxSpeedMbps);
        long rx = Long(p, "rx_errors") ?? 0, tx = Long(p, "tx_errors") ?? 0, downs = Long(p, "link_down_count") ?? 0;
        var state = up ? "up" : Bool(p, "enable") ? "down" : "disabled";
        return new((int)(Long(p, "port_idx") ?? 0), Text(p, "name"), state, Look(state, flags), speed, cap.MaxSpeedMbps, cap.Connector,
            FullDuplex(p) switch { true => "full", false => "half", null => null }, Bool(p, "poe_enable") ? Dbl(p, "poe_power") : null, rx, tx,
            (long)((Dbl(p, "rx_dropped") ?? 0) + (Dbl(p, "tx_dropped") ?? 0)), downs, NullIfEmpty(Text(p, "stp_state")), flags,
            PortNote(flags, speed, cap.MaxSpeedMbps, rx, tx, downs), connected.Take(5).ToList(), connected.Count);
    }

    /// <summary>
    /// How the view draws a port: off when it is disabled (nothing to fix on a port turned off), a fault for a flag that
    /// points at the cable or the device, slow for a slow link alone, else up or no link.
    /// </summary>
    private static string Look(string state, List<string> flags) =>
        state == "disabled" ? "off"
        : flags.Any(f => f != SlowLink) ? "fault"
        : flags.Count > 0 ? "slow"
        : state == "up" ? "up" : "nolink";

    /// <summary>
    /// The one place a port's flags are decided. A port at 100 Mb or less is a slow link unless that is all the port can
    /// do (<paramref name="maxSpeedMbps"/>, null when unknown).
    /// </summary>
    internal static List<string> PortFlags(JsonElement p, long? maxSpeedMbps)
    {
        var flags = new List<string>();
        if ((Dbl(p, "rx_errors") ?? 0) + (Dbl(p, "tx_errors") ?? 0) > 0) flags.Add(Errors);
        if ((Dbl(p, "link_down_count") ?? 0) >= 5) flags.Add(Flapping);
        if (FullDuplex(p) == false) flags.Add(HalfDuplex);
        if (Bool(p, "up") && Dbl(p, "speed") is > 0 and <= 100 && maxSpeedMbps is not <= 100) flags.Add(SlowLink);
        return flags;
    }

    /// <summary>
    /// The UniFi devices plugged into this one, by its port number. Every device names its parent and the parent's port
    /// in its own uplink.
    /// </summary>
    private static Dictionary<string, List<Connected>> ConnectedDevices(IReadOnlyList<JsonElement> devices, JsonElement parent)
    {
        var byPort = new Dictionary<string, List<Connected>>(StringComparer.Ordinal);
        string mac = Text(parent, "mac"), name = Text(parent, "name");
        foreach (var d in devices.OrderBy(d => Text(d, "name")))
        {
            if (SameMac(Text(d, "mac"), mac) || Obj(d, "uplink") is not { } up || Text(up, "uplink_remote_port") is not { Length: > 0 } port) continue;
            var isChild = Text(up, "uplink_mac") is { Length: > 0 } parentMac ? SameMac(parentMac, mac) : name.Length > 0 && Text(up, "uplink_device_name") == name;
            if (isChild) Add(byPort, port, new Connected("device", Text(d, "name"), Text(d, "mac")));
        }
        return byPort;
    }

    /// <summary>
    /// The device upstream of this one and the local port it is on, so the uplink port does not read as empty. The far
    /// end comes from the device's own uplink; the local port from the uplink too, else from the one port the console
    /// marks as the uplink. Nothing when either is unknown.
    /// </summary>
    private static (string Port, Connected Device)? Upstream(IReadOnlyList<JsonElement> devices, JsonElement dev, List<JsonElement> ports)
    {
        if (Obj(dev, "uplink") is not { } up) return null;
        string name = Text(up, "uplink_device_name"), mac = Text(up, "uplink_mac");
        var parent = devices.FirstOrDefault(d => mac.Length > 0 ? SameMac(Text(d, "mac"), mac) : name.Length > 0 && Text(d, "name") == name);
        name = First(name, Text(parent, "name"));
        if (name.Length == 0) return null;
        var marked = ports.Where(p => Bool(p, "is_uplink")).Select(p => Text(p, "port_idx")).ToList();
        var port = First(Text(up, "port_idx"), marked.Count == 1 ? marked[0] : "");
        return port.Length == 0 ? null : (port, new Connected("device", name, First(mac, Text(parent, "mac"))));
    }

    private static void Add(Dictionary<string, List<Connected>> byPort, string port, Connected item)
    {
        if (!byPort.TryGetValue(port, out var list)) byPort[port] = list = [];
        list.Add(item);
    }

    // --- the device --------------------------------------------------------------------------------------------------

    private static IEnumerable<string> Issues(JsonElement d)
    {
        if (Bool(d, "overheating")) yield return "overheating";
        // A slow link depends on the port's top speed, which only the detail reads: the summary never flags what the detail clears.
        var bad = Items(d, "port_table").Where(p => PortFlags(p, null).Any(f => f != SlowLink)).Select(p => Text(p, "port_idx")).ToList();
        if (bad.Count > 0) yield return $"port(s) {string.Join(", ", bad)} flagged";
        if (Obj(d, "uplink") is { } up && (Dbl(up, "rx_errors") ?? 0) + (Dbl(up, "tx_errors") ?? 0) > 0) yield return "uplink errors";
    }

    /// <summary>The hottest sensor, else the device's one general reading.</summary>
    private static double? Hottest(JsonElement d)
    {
        var temps = Items(d, "temperatures").Select(t => Dbl(t, "value")).OfType<double>().ToList();
        return temps.Count > 0 ? temps.Max() : Dbl(d, "general_temperature");
    }

    private static UplinkFacts? Uplink(JsonElement d) =>
        Obj(d, "uplink") is { } up && Text(up, "type").Length > 0
            ? new UplinkFacts(Text(up, "type"), NullIfEmpty(Text(up, "uplink_device_name")), NullIfEmpty(Text(up, "uplink_remote_port")), Long(up, "speed"),
                Bool(up, "full_duplex"), Long(up, "rx_errors") ?? 0, Long(up, "tx_errors") ?? 0, NullIfEmpty(First(Text(up, "comment"), Text(up, "name"))))
            : null;

    private static long? Uptime(JsonElement d) => IsOnline(d) ? Long(d, "uptime") : null;

    private static double? Stat(JsonElement d, string name) => Obj(d, "system-stats") is { } s ? Dbl(s, name) : null;

    private static string? UpdateTo(JsonElement d) => Bool(d, "upgradable") ? First(Text(d, "upgrade_to_firmware"), UnknownVersion) : null;

    private static string First(params string[] values) => values.FirstOrDefault(v => v.Length > 0) ?? "";

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
