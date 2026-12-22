using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static UnifiMcp.ConsoleJson;

namespace UnifiMcp;

// device_diagnostics_faq. DeviceReading makes the facts of each device; the text answer below and the view both render
// them, so the two never disagree.
public sealed partial class DiagnosticTools
{
    // The SDK binds int? before entering the tool and hides conversion errors behind a generic invocation error.
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> ValidatePort(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, ct) =>
        {
            if (request.Params is { Name: "device_diagnostics_faq", Arguments: { } args } && args.TryGetValue("port", out var value)
                && value.ValueKind != JsonValueKind.Null && !(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _))
                && !(value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)))
                return ValueTask.FromResult(ToolText.Error("Port must be a whole number from the device's Ports table, for example 5."));
            return next(request, ct);
        };

    [McpServerTool(Name = "device_diagnostics_faq", Title = "Device diagnostics", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Composite] Hardware health of UniFi devices. Without a device: every gateway, switch and AP with state, uptime, CPU, memory, temperature, firmware updates and flagged ports. "
                 + "With a device (name, IP or MAC): its CPU, memory, temperatures, fan, PoE budget, uplink and storage, plus every active port with what is connected to it, speed, duplex, PoE draw, "
                 + "errors, drops, link-down count and STP state, with bad ports flagged. Use for 'is this switch dropping packets', 'which port is flapping' or 'what is on port 5 of the core switch'.")]
    [McpMeta("ui", JsonValue = "{\"resourceUri\":\"" + ViewResources.DeviceDiagnosticsUri + "\"}")]
    // An entry point: Claude can open the view from Claude's Artifacts page, in a new conversation, with no arguments.
    // Every input is optional.
    [McpMeta("openai/ui", JsonValue = "{\"entrypoints\":[{\"type\":\"global\"}]}")]
    public Task<CallToolResult> DeviceDiagnostics(
        [Description("Device name (partial match), IP address or MAC address; when no name matches, a model or type such as 'udm' or 'USW'. Omit for a summary of every device.")] string? device = null,
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        [Description("Whole port number from the device's Ports table. Adds that port's details to the answer and opens the view on it. Ignored without a device.")] int? port = null,
        CancellationToken ct = default)
    {
        var stamp = ViewResources.Stamp(time);
        var query = new DiagnosticsQuery(siteId, device, string.IsNullOrWhiteSpace(device) ? null : port);
        DiagnosticsView Screen(string kind) => new(kind, query.SiteId, stamp.BuiltAt, stamp.Seq, query);
        Func<ViewCaps, ViewPayload>? build = null;
        return Answer.RunAsync(async a =>
        {
            const int maxArgument = 200;
            if (device?.Length > maxArgument || siteId?.Length > maxArgument)
            {
                query = new DiagnosticsQuery(null, null, null);
                throw new UnifiError($"The {(device?.Length > maxArgument ? "device" : "siteId")} argument must be at most {maxArgument} characters.");
            }
            var site = await reads.SiteAsync(siteId, ct);
            query = query with { SiteId = site.Id };
            var devices = await site.DevicesAsync(ct);
            if (string.IsNullOrWhiteSpace(device))
            {
                if (port.HasValue) a.Line($"Port {port} was ignored because no device was specified.");
                var tiles = devices.OrderBy(DeviceReading.IsOnline).ThenBy(d => Text(d, "name")).Select(DeviceReading.Tile).ToList();
                a.Line($"## Devices: {devices.Count}, {devices.Count(d => !DeviceReading.IsOnline(d))} not online");
                a.Line(Answer.Table(["Device", "Model", "Type", "State", "Uptime", "CPU %", "Memory %", "Temp °C", "Firmware", "Issues"],
                    tiles.Select(t => new[]
                    {
                        t.Name, t.Model, t.Type, t.State, t.UptimeSeconds is { } up ? Duration(up) : "", Num(t.CpuPct), Num(t.MemoryPct), Num(t.TemperatureC),
                        t.UpdateTo is { } to ? $"{t.Firmware} → {(to == DeviceReading.UnknownVersion ? "update available" : to)}" : t.Firmware,
                        string.Join(", ", t.Issues),
                    })));
                a.Line("Call again with device set to one name for its ports, PoE and uplink.");
                build = caps =>
                {
                    var visible = tiles.Take(caps.DeviceTiles).Select(t => t with
                    {
                        Name = ViewText.Clip(t.Name, ViewText.Name), Issues = t.Issues.Select(issue => ViewText.Clip(issue, ViewText.Note)).ToArray(),
                    }).ToArray();
                    var note = visible.Length < tiles.Count ? $"This view has {visible.Length} of the site's {tiles.Count} devices, those not online first. Ask about one device for details." : null;
                    return new ViewPayload(Screen("devices") with { Devices = visible, Total = tiles.Count, Note = note }, note, caps with { DeviceTiles = visible.Length });
                };
                return;
            }

            var found = DeviceReading.Find(devices, device);
            if (found.Count == 0)
            {
                var none = $"No device matches '{device}'.";
                a.Line(none);
                if (port.HasValue) a.Line($"Port {port} was ignored because no device matched.");
                a.Line($"Devices: {string.Join(", ", devices.Select(d => Shown(Text(d, "name"))))}.");
                build = _ => new ViewPayload(Screen("message") with { Message = none });
                return;
            }
            if (found.Count > 1)
            {
                var several = $"'{device}' matches {found.Count} devices; use the IP or MAC";
                a.Line(several + ".");
                if (port.HasValue) a.Line($"Port {port} will open if the device you choose has it.");
                a.Line(Answer.Table(["Name", "IP", "MAC"], found.Select(d => new[] { Text(d, "name"), Text(d, "ip"), Text(d, "mac") })));
                build = caps =>
                {
                    var candidates = found.Take(caps.Candidates).Select(d => new Candidate(ViewText.Clip(Text(d, "name"), ViewText.Name), Text(d, "ip"), Text(d, "mac"))).ToArray();
                    var note = candidates.Length < found.Count ? $"This view has {candidates.Length} of {found.Count} matching devices." : null;
                    return new ViewPayload(Screen("message") with { Message = several + ".", Candidates = candidates, Total = found.Count, Note = note }, note, caps with { Candidates = candidates.Length });
                };
                return;
            }

            var dev = found[0];
            var stations = new List<JsonElement>();
            var capabilities = new Dictionary<string, PortCapability>();
            if (Items(dev, "port_table").Count > 0)
            {
                // Two more reads, each a step that may fail without losing the rest: who is on each port, and what each port can do.
                stations = await a.Step("Connected clients", () => site.StationsAsync(ct)) ?? [];
                capabilities = await a.Step("Port capabilities", () => PortCapabilitiesAsync(site.Id, Text(dev, "mac"), ct)) ?? [];
            }
            var d = DeviceReading.Detail(dev, devices, stations, capabilities);
            var selected = d.Ports.FirstOrDefault(p => p.Index == port);
            if (port.HasValue && selected is null) a.Line($"Port {port} is not on {Shown(d.Name)}.");
            DetailText(a, d, selected);
            var mostConnected = d.Ports.Select(p => p.Connected.Count).DefaultIfEmpty().Max();
            build = caps => new ViewPayload(Screen("device") with
            {
                Device = ForView(d, caps), Port = selected?.Index,
                PortSpeedLabel = selected?.SpeedMbps is { } speed ? DeviceReading.SpeedLabel(speed) : null,
            }, DeviceNarrowing(d, caps, mostConnected),
                caps with { ConnectedPerPort = Math.Min(mostConnected, caps.ConnectedPerPort) });
        }, view: caps => build?.Invoke(caps), onFatal: message => Screen("message") with { Message = ViewText.Clip(message, ViewText.Note) });
    }

    /// <summary>One device's text answer, from its reading.</summary>
    private static void DetailText(Answer a, DeviceDetail d, PortView? selected)
    {
        a.Line($"## {Shown(d.Name)} ({d.Model}, {d.Type})");
        a.Line($"- State {d.State}, IP {d.Ip}, MAC {d.Mac}, firmware {d.Firmware}"
               + (d.UpdateTo is { } to ? $" (update to {(to == DeviceReading.UnknownVersion ? "a newer version" : to)} available)." : "."));
        if (d.CpuPct is not null || d.MemoryPct is not null)
            a.Line($"- CPU {Num(d.CpuPct, "?")} %, memory {Num(d.MemoryPct, "?")} %" + (d.UptimeSeconds is { } up ? $", up {Duration(up)}." : "."));
        if (d.Sensors.Count > 0) a.Line("- Temperatures: " + string.Join(", ", d.Sensors.Select(t => $"{t.Name} {Num(t.C, "?")} °C")) + ".");
        else if (d.TemperatureC is { } general) a.Line($"- Temperature {Num(general)} °C.");
        if (d.Overheating) a.Line("- **Overheating.**");
        if (d.HasFan) a.Line($"- Fan level {d.FanLevel?.ToString(CultureInfo.InvariantCulture) ?? "?"}.");
        if (d.PoeBudgetW is { } budget) a.Line($"- PoE: {Num(d.PoeUsedW, "?")} W used of {Num(budget)} W.");
        if (d.Uplink is { } u)
            a.Line($"- Uplink: {u.Type} " + (u.DeviceName is { } upName ? $"to {Shown(upName)} port {u.RemotePort ?? "?"}" : $"on {u.Interface ?? "?"}")
                   + $", {u.SpeedMbps?.ToString(CultureInfo.InvariantCulture) ?? "?"} Mbps" + (u.FullDuplex ? " full duplex" : "") + $", errors rx {u.RxErrors} / tx {u.TxErrors}.");
        foreach (var s in d.Storage) a.Line($"- Storage {s.Name}: {(s.UsedPct is { } pct ? Math.Round(pct).ToString(CultureInfo.InvariantCulture) : "?")} % used.");
        a.Line();

        if (d.Radios.Count > 0)
            a.Line("## Radios").Line(Answer.Table(["Band", "Channel", "Width (MHz)", "Tx power", "Clients", "Channel use %", "Interference %", "Retries %"],
                d.Radios.Select(r => new[] { Band(r.Radio), Num(r.Channel), Num(r.WidthMhz), Num(r.TxPower), Num(r.Clients), Num(r.ChannelUsePct), Num(r.InterferencePct), Num(r.RetriesPct) })));

        if (selected is { } p)
        {
            var title = $"Port {p.Index}";
            a.Line($"## {title}" + (p.Name.Length > 0 && p.Name != title ? $" · {p.Name}" : ""));
            a.Line($"- Link: {p.State}" + (p.SpeedMbps is { } speed ? $", {DeviceReading.SpeedLabel(speed)}, {p.Duplex ?? "?"} duplex" : "")
                + (p.MaxSpeedMbps is { } max ? $" (port can do {DeviceReading.SpeedLabel(max)})." : "."));
            a.Line($"- Connected: {(p.ConnectedCount == 0 ? "nothing seen" : ConnectedCell(p, prose: true))}.");
            a.Line($"- PoE: {(p.PoeW.HasValue ? Num(p.PoeW) + " W" : "off")}.");
            a.Line($"- Since restart: {p.RxErrors} receive errors, {p.TxErrors} send errors, {p.Drops} drops, {p.LinkDowns} link downs.");
            if (p.Note is not null) a.Line(p.Note);
            a.Line();
        }
        if (d.Ports.Count == 0) return;
        a.Line($"## Ports: {d.Ports.Count(p => p.State == "up")} up of {d.Ports.Count}");
        a.Line(Answer.Table(["Port", "Name", "Connected", "Link", "Speed (Mbps)", "Max (Mbps)", "Duplex", "PoE W", "Rx errors", "Tx errors", "Drops", "Link downs", "STP", "Flags"],
            d.Ports.Where(p => p.State == "up" || p.Flags.Count > 0).Select(p => new[]
            {
                Num(p.Index), p.Name, ConnectedCell(p), p.State, Num(p.SpeedMbps), Num(p.MaxSpeedMbps), p.Duplex ?? "", Num(p.PoeW),
                Num(p.RxErrors), Num(p.TxErrors), Num(p.Drops), Num(p.LinkDowns), p.Stp ?? "", string.Join(", ", p.Flags),
            })));
        var idle = d.Ports.Where(p => p.State != "up" && p.Flags.Count == 0).Select(p => Num(p.Index)).ToList();
        if (idle.Count > 0) a.Line($"Down with nothing to report: {string.Join(", ", idle)}.");
    }

    private static string Num(double? value, string none = "") => value?.ToString(CultureInfo.InvariantCulture) ?? none;

    // --- ports ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// What each port can do, by port number, from the official API's device detail (the console's own port table does
    /// not say). A device the official list does not have gives an empty answer.
    /// </summary>
    private async Task<Dictionary<string, PortCapability>> PortCapabilitiesAsync(string siteId, string mac, CancellationToken ct)
    {
        var listed = (await console.GetAllAsync($"/v1/sites/{siteId}/devices", ct)).FirstOrDefault(d => DeviceReading.SameMac(Text(d, "macAddress"), mac));
        if (!Guid.TryParse(Text(listed, "id"), out var id)) return []; // not listed, or an id this server will not put in a path
        return DeviceReading.Capabilities(await console.GetJsonAsync($"/v1/sites/{siteId}/devices/{id}", ct));
    }

    /// <param name="prose">For a line of prose, not a table cell: each name as <see cref="ConsoleJson.Shown"/> gives it.</param>
    private static string ConnectedCell(PortView port, bool prose = false) =>
        string.Join(", ", port.Connected.Select(c => prose ? Shown(c.Name) : c.Name)) + (port.ConnectedCount > port.Connected.Count ? $" +{port.ConnectedCount - port.Connected.Count} more" : "");

    /// <summary>What the device view left out to fit, for the text; null when it holds everything.</summary>
    internal static string? DeviceNarrowing(DeviceDetail d, ViewCaps caps, int mostConnected)
    {
        var parts = new List<string>();
        if (mostConnected > caps.ConnectedPerPort)
            parts.Add($"The view lists up to {caps.ConnectedPerPort} connected {(caps.ConnectedPerPort == 1 ? "name" : "names")} per port.");
        if (caps.PortNames < ViewText.Name && d.Ports.Any(p => p.Name.Length > caps.PortNames || p.Connected.Any(c => c.Name.Length > caps.PortNames)))
            parts.Add($"It cuts port and connected names to {caps.PortNames} characters; this text has them in full.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    private static DeviceDetail ForView(DeviceDetail d, ViewCaps caps) => d with
    {
        Name = ViewText.Clip(d.Name, ViewText.Name),
        Uplink = d.Uplink is { } u ? u with { DeviceName = ViewText.Clip(u.DeviceName, ViewText.Name), Interface = ViewText.Clip(u.Interface, ViewText.Name) } : null,
        Sensors = d.Sensors.Select(s => s with { Name = ViewText.Clip(s.Name, ViewText.Name) }).ToArray(),
        Storage = d.Storage.Select(s => s with { Name = ViewText.Clip(s.Name, ViewText.Name) }).ToArray(),
        Ports = d.Ports.Select(p => p with
        {
            Name = ViewText.Clip(p.Name, caps.PortNames), Note = ViewText.Clip(p.Note, ViewText.Note),
            Connected = p.Connected.Take(caps.ConnectedPerPort).Select(c => c with { Name = ViewText.Clip(c.Name, caps.PortNames) }).ToArray(),
        }).ToArray(),
    };
}
