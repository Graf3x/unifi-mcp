using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static UnifiMcp.ConsoleJson;

namespace UnifiMcp;

/// <summary>
/// Diagnostics from the console's internal API (the one its own UI uses), which the official API does not cover:
/// the system log, WAN quality, Wi-Fi radio health, a client's signal and switch port, device ports and temperatures,
/// port forwards. Reads only, through <see cref="ConsoleReads"/>, which caches and throttles them; device diagnostics also asks
/// the official API what each port can do. Answers are built
/// from named fields; raw objects are never passed through, because they carry secrets (device keys, a maps API key).
/// </summary>
[McpServerToolType]
public sealed partial class DiagnosticTools(UnifiClient console, ConsoleReads reads, TimeProvider time)
{
    private const int MaxHours = 720;

    [McpServerTool(Name = "system_log", Title = "System log", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Logs] The console's System Log, newest first: client connects, disconnects and roams, blocked threats, admin logins, AP channel changes and radar, WAN packet loss and failover, device alerts. "
                 + "Use it to answer 'what happened' and 'when'. Filters run on the console: category (e.g. CLIENT_DEVICES, UNIFI_DEVICES, SECURITY, INTERNET_AND_WAN, AUDIT), event (e.g. CLIENT_ROAMED, THREAT_BLOCKED), severity (LOW, MEDIUM, HIGH, VERY_HIGH) and search (a name, IP or MAC). "
                 + "Called without filters it also returns counts per category and event for the window, so a second call can filter precisely. Times are in the console's time zone.")]
    [McpMeta("ui", JsonValue = "{\"resourceUri\":\"" + ViewResources.SystemLogUri + "\"}")]
    public Task<CallToolResult> SystemLog(
        [Description("How far back to look, in hours (1 to 720). Default 24.")] int hours = 24,
        [Description("Comma-separated categories, e.g. 'SECURITY' or 'CLIENT_DEVICES,UNIFI_DEVICES'.")] string? category = null,
        [Description("Comma-separated event names, e.g. 'THREAT_BLOCKED' or 'CLIENT_CONNECTED_WIRED,CLIENT_DISCONNECTED_WIRED'.")] string? @event = null,
        [Description("Comma-separated severities: LOW, MEDIUM, HIGH, VERY_HIGH.")] string? severity = null,
        [Description("Text the console matches against each event, e.g. a client name, IP or MAC.")] string? search = null,
        [Description("Events per page (1 to 200). Default 50.")] int limit = 50,
        [Description("Page number, starting at 0.")] long page = 0,
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        [Description("End of the window in Unix milliseconds, for reading more pages of an earlier answer. Omit to end the window at the current time.")] long? until = null,
        CancellationToken ct = default)
    {
        var stamp = ViewResources.Stamp(time);
        LogQueryEcho? echo = null;
        LogView? view = null;
        return Answer.RunAsync(async a =>
        {
            foreach (var (name, value) in new[] { ("category", category), ("event", @event), ("severity", severity), ("search", search), ("siteId", siteId) })
                if (value?.Length > 200) throw new UnifiError($"The {name} argument must be at most 200 characters.");
            var query = LogQuery(hours, limit, page, List(category), List(@event), List(severity), search) with { UntilMs = until };
            echo = new LogQueryEcho(query.Hours, category, @event, severity, search, query.PageSize, query.PageNumber, until, siteId);
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            if (until < now - MaxHours * 3_600_000L || until > now + 300_000)
                throw new UnifiError("The until argument must be within the past 720 hours or at most five minutes ahead.");
            // Every page offset echoed to a JavaScript host must remain an exact integer, including after rescaling.
            if (query.PageNumber >= 9_007_199_254_740_991L / query.PageSize)
                throw new UnifiError("The page number is too large for this page size.");
            var site = await reads.SiteAsync(siteId, ct);
            echo = echo with { SiteId = site.Id };
            var zone = await site.TimeZoneAsync(ct);
            var (result, window) = await site.SystemLogAsync(query, ct);
            var entries = Entries(Items(result, "data").Take(query.PageSize), zone.Zone);
            var reported = Long(result, "total_element_count");
            var offset = query.PageNumber * query.PageSize;
            var total = reported ?? (entries.Count == 0 ? 0 : offset + entries.Count);
            var pages = Long(result, "total_page_count") ?? 1;
            var filters = new[] { ("category", category), ("event", @event), ("severity", severity), ("search", search) }.Where(f => !string.IsNullOrWhiteSpace(f.Item2)).ToList();
            string least = reported is null ? "at least " : "";
            var period = until is null ? $"last {window.Hours} h" : $"{window.Hours} h to {Millis(window.To, zone.Zone)} (console time)";
            a.Write($"# System log: {least}{total} event(s) in the {period}");
            a.Line(filters.Count == 0 ? "" : " matching " + string.Join(", ", filters.Select(f => $"{f.Item1} '{f.Item2}'")));
            a.Line($"Showing {entries.Count} (page {query.PageNumber} of {Math.Max(pages, 1)}, newest first). Times are console local time ({zone.Name}).");
            if (offset + query.PageSize < total || (reported is null && entries.Count == query.PageSize))
                a.Line($"More: call again with page={query.PageNumber + 1} and until={window.To}, or narrow with category, event, severity or search.");
            a.Line().Line(LogTable(entries));

            LogCounts? counts = null;
            if (query.PageNumber == 0 && await a.Step("Counts", () => site.SystemLogCountAsync(window, ct), reportFailure: filters.Count == 0) is { } raw)
            {
                counts = new LogCounts(Counts(raw, "categories"), Counts(raw, "events"));
                if (filters.Count == 0)
                {
                    static string Show(IReadOnlyList<NameCount> list) => string.Join(", ", list.Select(c => $"{c.Name} {c.Count}"));
                    a.Line("## Counts in this window");
                    a.Line("Categories: " + Show(counts.Categories));
                    a.Line("Events: " + Show(counts.Events));
                }
            }
            echo = echo with { Until = window.To };
            view = new(site.Id, stamp.BuiltAt, stamp.Seq, echo, window.Hours, window.From, window.To, query.PageNumber, total,
                pages, zone.Name, entries, counts, reported is null);
        }, caps => view?.Fit(caps), why => new { view = "message", siteId = echo?.SiteId, query = echo, builtAt = stamp.BuiltAt, seq = stamp.Seq, message = ViewText.Clip(why, ViewText.Note) });
    }

    [McpServerTool(Name = "internet_health_faq", Title = "Internet and WAN health", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Composite] Is the internet connection healthy: each WAN link and whether it is active or backup, the ISP and plan, the gateway's availability and latency monitors, "
                 + "5-minute latency and packet-loss history with the worst intervals, outages, the last speed tests, and recent WAN events from the system log. "
                 + "Use for 'is the internet slow or dropping'. Markdown in steps; a failed step does not stop the rest.")]
    public Task<CallToolResult> InternetHealth(
        [Description("History window in hours (1 to 168). Default 24.")] int hours = 24,
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        CancellationToken ct = default) => Answer.RunAsync(async a =>
    {
        var site = await reads.SiteAsync(siteId, ct);
        hours = Math.Clamp(hours, 1, 168);
        var zone = await site.TimeZoneAsync(ct);
        var dash = await a.Step("Dashboard", () => site.DashboardAsync(hours, ct));
        var lb = await a.Step("WAN status", () => site.WanStatusAsync(ct));

        a.Line("## WAN links");
        var details = dash is { } d && d.TryGetProperty("wan", out var wan) ? Items(wan, "wan_details") : [];
        var states = lb is { } l ? Items(l, "wan_interfaces") : [];
        var groups = states.Select(s => Text(s, "wan_networkgroup")).Concat(details.Select(x => Text(x, "network_group"))).Where(g => g.Length > 0).Distinct().ToList();
        a.Line(Answer.Table(["WAN", "Group", "Failover state", "ISP", "Interface", "Link", "Plan down/up (Mbps)", "Service latency (ms)"], groups.Select(g =>
        {
            var s = states.FirstOrDefault(x => Text(x, "wan_networkgroup") == g);
            var x = details.FirstOrDefault(y => Text(y, "network_group") == g);
            var isp = Obj(x, "isp");
            var caps = Obj(isp, "capabilities");
            var status = Obj(x, "status");
            var plan = caps is { } c ? $"{Kbps(c, "download_kilobits_per_second")}/{Kbps(c, "upload_kilobits_per_second")}" : "";
            var latencies = Obj(x, "stats") is { } st ? string.Join(", ", Items(st, "service_latencies").Select(sl => $"{Text(sl, "service_name")} {Text(sl, "latency")}")) : "";
            return new[] { First(Text(s, "name"), Text(x, "network_name")), g, Text(s, "state"), isp is { } i ? Text(i, "name") : "", status is { } t ? Text(t, "interface_name") : "", status is { } u ? Text(u, "state") : "", plan, latencies };
        })));

        var health = await a.Step("Gateway monitors", () => site.HealthAsync(ct));
        if (health is not null)
        {
            var wanHealth = health.FirstOrDefault(h => Text(h, "subsystem") == "wan");
            var www = health.FirstOrDefault(h => Text(h, "subsystem") == "www");
            a.Line("## Gateway monitors");
            if (wanHealth.ValueKind == JsonValueKind.Object)
            {
                a.Line($"WAN IP {Text(wanHealth, "wan_ip")}, ISP {Text(wanHealth, "isp_name")}, status {Text(wanHealth, "status")}.");
                if (Obj(wanHealth, "uptime_stats") is { } us)
                    foreach (var link in us.EnumerateObject())
                    {
                        a.Line($"{link.Name}: availability {Text(link.Value, "availability", 2)} % and average latency {Text(link.Value, "latency_average")} ms over the last {Long(link.Value, "time_period") / 3600 ?? 24} h.");
                        a.Line(Answer.Table(["Target", "Type", "Availability %", "Latency (ms)"], Items(link.Value, "monitors").Select(m =>
                            new[] { Text(m, "target"), Text(m, "type"), Text(m, "availability", 2), Text(m, "latency_average") })));
                    }
            }
            if (www.ValueKind == JsonValueKind.Object)
                a.Line($"Internet check: latency {Text(www, "latency")} ms, {Text(www, "drops")} drop(s), last speed test {Text(www, "xput_down")} down / {Text(www, "xput_up")} up Mbps"
                              + (Long(www, "speedtest_lastrun") is { } run ? $" at {Seconds(run, zone.Zone)}." : "."));
            a.Line();
        }

        if (dash is { } board)
        {
            a.Line($"## Last {hours} h (5-minute samples, times {zone.Name})");
            var groupsActivity = Obj(Obj(board, "wan_activity"), "activity_by_network_group");
            if (groupsActivity is { } ga)
                foreach (var g in ga.EnumerateObject())
                {
                    var samples = Items(g.Value, "history");
                    if (samples.Count == 0) continue;
                    var loss = samples.Select(x => Dbl(x, "avg_packet_loss_pct") ?? 0).ToList();
                    var latency = samples.Select(x => Dbl(x, "avg_latency_ms")).OfType<double>().ToList();
                    a.Line($"**{g.Name}**: {samples.Count} samples. Latency average {Avg(latency)} ms, highest {Max(samples, "max_latency_ms")} ms. "
                                  + $"Packet loss average {Avg(loss)} %, {loss.Count(v => v >= 2)} sample(s) at 2 % or more.");
                    var worst = samples.Where(x => (Dbl(x, "avg_packet_loss_pct") ?? 0) > 0 || (Dbl(x, "max_latency_ms") ?? 0) > 2 * Math.Max(1, latency.DefaultIfEmpty(0).Average()))
                        .OrderByDescending(x => Dbl(x, "avg_packet_loss_pct") ?? 0).ThenByDescending(x => Dbl(x, "max_latency_ms") ?? 0).Take(5).ToList();
                    if (worst.Count > 0)
                        a.Line(Answer.Table(["Worst intervals", "Packet loss %", "Avg latency (ms)", "Max latency (ms)"], worst.Select(x =>
                            new[] { Millis(Long(x, "timestamp"), zone.Zone), Text(x, "avg_packet_loss_pct"), Text(x, "avg_latency_ms"), Text(x, "max_latency_ms") })));
                }
            var outages = Obj(board, "wan_history") is { } wh ? Items(wh, "wan_history_details").SelectMany(x => Items(x, "downtime_history")).ToList() : [];
            a.Line($"{outages.Count} outage(s) recorded in this window.");
            foreach (var o in outages.Take(10))
            {
                var parts = o.ValueKind == JsonValueKind.Object ? o.EnumerateObject().Where(p => p.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                    .Select(p => p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out var ms) && ms > 1_000_000_000_000 ? $"{p.Name} {Millis(ms, zone.Zone)}" : $"{p.Name} {p.Value}") : [];
                a.Line("- " + string.Join(", ", parts));
            }
            a.Line();

            var tests = Obj(board, "speed_test") is { } stt ? Items(stt, "data").Where(x => Long(x, "time") is not null).ToList() : [];
            a.Line("## Speed tests");
            a.Line(tests.Count == 0 ? "None in this window." : Answer.Table(["When", "WAN", "Down (Mbps)", "Up (Mbps)", "Latency (ms)"], tests.Select(x =>
                new[] { Millis(Long(x, "time"), zone.Zone), Text(x, "wan_networkgroup"), Text(x, "download_mbps"), Text(x, "upload_mbps"), Text(x, "latency_ms") })));
        }

        var events = await a.Step("WAN events", () => site.SystemLogAsync(
            LogQuery(hours, 15, 0, ["INTERNET_AND_WAN"], [], [], null), ct));
        if (events?.Json is { } ev)
            a.Line($"## WAN events ({Long(ev, "total_element_count") ?? 0} in the last {hours} h, newest first)").Line(LogTable(Items(ev, "data").Take(15).ToList(), zone.Zone));
    });

    [McpServerTool(Name = "wifi_health_faq", Title = "Wi-Fi health", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Composite] Wi-Fi health per access point and radio: channel, width, transmit power, clients, channel utilisation and interference, retry rate and satisfaction, "
                 + "how many neighbouring networks are strong on the same channel, which APs are offline, and recent channel changes and radar events. "
                 + "Problems are flagged (busy channel, interference, high retries). Use for 'why is Wi-Fi slow' or 'which channel should this AP use'.")]
    [McpMeta("ui", JsonValue = "{\"resourceUri\":\"" + ViewResources.RadiosUri + "\"}")]
    public Task<CallToolResult> WifiHealth(
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        CancellationToken ct = default)
    {
        var stamp = ViewResources.Stamp(time);
        var query = new RadiosQuery(null);
        RadiosView Screen(string kind) => new(kind, query.SiteId, stamp.BuiltAt, stamp.Seq, query);
        Func<ViewCaps, ViewPayload>? build = null;
        return Answer.RunAsync(async a =>
        {
            const int maxArgument = 200;
            if (siteId?.Length > maxArgument) throw new UnifiError($"The siteId argument must be at most {maxArgument} characters.");
            var site = await reads.SiteAsync(siteId, ct);
            query = new RadiosQuery(site.Id);
            var devices = await a.Step("Access points", () => site.DevicesAsync(ct));
            if (devices is null)
            {
                build = _ => new(Screen("message") with { Message = "The access points could not be read, so there are no radios to show." });
                return;
            }
            var aps = devices.Where(DeviceReading.IsAccessPoint).ToList();
            var heard = await a.Step("Neighbouring networks", () => site.RogueApsAsync(ct));

            // The text's table and the view are written from the same radios, flagged in one place (DeviceReading.RadioFlags).
            var online = aps.Where(DeviceReading.IsOnline).ToList();
            var radios = RadiosReading.Read(online, heard);
            a.Line($"## Radios: {online.Count} access point(s) online");
            a.Line(Answer.Table(["AP", "Band", "Channel", "Width (MHz)", "Tx power", "Clients", "Channel use %", "Interference %", "Retries %", "Satisfaction", $"Neighbours on channel (≥ {DeviceReading.StrongNeighbourDbm} dBm)", "Flags"],
                online.SelectMany((ap, i) => Items(ap, "radio_table_stats").Select((r, j) =>
                {
                    var facts = radios[i].Radios[j];
                    return new[] { Text(ap, "name"), Band(Text(r, "radio")), Text(r, "channel"), Text(r, "bw"), Text(r, "tx_power"), Text(r, "num_sta"), Text(r, "cu_total"), Text(r, "cu_interf"),
                        Text(r, "tx_retries_pct"), facts.Satisfaction is not null ? Text(r, "satisfaction") : "", $"{facts.StrongNeighbours ?? 0} neighbour(s)", string.Join(", ", facts.Flags!) };
                }))));
            var offline = aps.Where(a => !DeviceReading.IsOnline(a)).ToList();
            if (offline.Count > 0)
                a.Line($"**Not online ({offline.Count}):** " + string.Join(", ", offline.Select(a => $"{Shown(Text(a, "name"))} ({Text(a, "model")}, {DeviceReading.StateName(a)})"))).Line();

            var zone = await site.TimeZoneAsync(ct);
            var events = await a.Step("Radio events", () => site.SystemLogAsync(
                LogQuery(24, RadiosReading.MaxEvents, 0, [], ["AP_CHANGED_CHANNELS", "AP_DETECTED_RADAR"], [], null), ct));
            List<LogEntry>? entries = null;
            long? eventTotal = null;
            if (events?.Json is { } ev)
            {
                entries = Entries(Items(ev, "data").Take(RadiosReading.MaxEvents), zone.Zone);
                eventTotal = Long(ev, "total_element_count"); // the view keeps an unknown total unknown; the text says 0, as it always has
                a.Line($"## Channel changes and radar, last 24 h ({eventTotal ?? 0})").Line(LogTable(entries));
            }

            var notes = new List<string>();
            if (heard is null) notes.Add("Neighbouring networks could not be read, so no neighbour counts are shown.");
            if (entries is null) notes.Add("Radio events could not be read.");
            var screen = Screen("radios");
            var tiles = offline.Select(DeviceReading.Tile).ToList();
            build = caps => RadiosReading.Fit(screen, radios, tiles, entries, eventTotal, notes, caps);
        }, view: caps => build?.Invoke(caps), onFatal: msg => Screen("message") with { Message = ViewText.Clip(msg, ViewText.Note) });
    }

    [McpServerTool(Name = "client_diagnostics_faq", Title = "Client diagnostics", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Composite] Everything about one client: identity and vendor, its IP and any fixed-IP reservation, how it connects (switch and exact port with link speed, "
                 + "or the AP, SSID, band, channel, signal, noise, rates and retries), its quality score, and its recent system-log events (connects, disconnects, roams). "
                 + "Finds clients that are offline too (seen in the last 30 days). Use for 'why does this device keep dropping' or 'where is this device plugged in'.")]
    public Task<CallToolResult> ClientDiagnostics(
        [Description("Client name or hostname (partial match), IP address or MAC address.")] string client,
        [Description("How far back to read its events, in hours (1 to 720). Default 24.")] int hours = 24,
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        CancellationToken ct = default) => Answer.RunAsync(async a =>
    {
        var site = await reads.SiteAsync(siteId, ct);
        var q = (client ?? "").Trim();
        bool Matches(JsonElement x, params string[] names) =>
            string.Equals(Text(x, "mac"), q, StringComparison.OrdinalIgnoreCase) || Text(x, "ip") == q || Text(x, "last_ip") == q
            || names.Any(n => Text(x, n).Contains(q, StringComparison.OrdinalIgnoreCase) && q.Length > 0);

        var stations = await site.StationsAsync(ct);
        var found = stations.Where(x => Matches(x, "name", "hostname")).ToList();
        var online = found.Count > 0;
        if (!online)
            found = (await site.ClientHistoryAsync(ct))
                .Where(x => Matches(x, "name", "display_name", "hostname")).ToList();
        if (found.Count == 0)
        {
            a.Line($"No client matches '{client}' among connected clients or those seen in the last 30 days.");
            return;
        }
        if (found.Count > 1)
        {
            a.Line($"'{client}' matches {found.Count} clients; use the IP or MAC:").Line(Answer.Table(["Name", "IP", "MAC", "State"],
                found.Select(x => new[] { ClientName(x), First(Text(x, "ip"), Text(x, "last_ip")), Text(x, "mac"), online ? "online" : "offline" })));
            return;
        }

        var zone = await site.TimeZoneAsync(ct);
        var c = found[0];
        a.Line($"## {Shown(ClientName(c))} ({(online ? "online" : "offline")})");
        a.Line($"- MAC {Text(c, "mac")}, vendor {First(Text(c, "oui"), "unknown")}, hostname {First(Shown(Text(c, "hostname")), "none")}.");
        a.Line($"- Network {First(Text(c, "network"), Text(c, "last_connection_network_name"), Text(c, "network_name"))}, IP {First(Text(c, "ip"), Text(c, "last_ip"), "none")}.");
        a.Line(Bool(c, "use_fixedip") ? $"- Fixed IP reservation: {Text(c, "fixed_ip")}." : "- Fixed IP reservation: none.");
        if (online)
            a.Line($"- Connected for {Duration(Long(c, "uptime"))}; satisfaction {First(Text(c, "satisfaction"), "?")} %.");
        else
            a.Line($"- Offline. Last seen {Seconds(Long(c, "last_seen"), zone.Zone)} ({zone.Name}) on {First(Shown(Text(c, "last_uplink_name")), "an unknown device")}.");
        a.Line();

        if (online)
        {
            a.Line("## Connection");
            if (Bool(c, "is_wired"))
                a.Line($"Wired to {First(Shown(Text(c, "last_uplink_name")), "a switch")} port {First(Text(c, "sw_port"), "?")} at {First(Text(c, "wired_rate_mbps"), "?")} Mbps.");
            else
            {
                var signal = Dbl(c, "signal");
                var retries = Dbl(c, "wifi_tx_retries_percentage");
                a.Line($"Wi-Fi '{Text(c, "essid")}' on {Shown(Text(c, "last_uplink_name"))}: {Band(Text(c, "radio"))}, channel {Text(c, "channel")}, {First(Text(c, "channel_width"), "?")} MHz.");
                a.Line($"Signal {Text(c, "signal")} dBm, noise {Text(c, "noise")} dBm; rates {Rate(c, "tx_rate")} tx / {Rate(c, "rx_rate")} rx Mbps; retries {First(Text(c, "wifi_tx_retries_percentage"), "?")} %.");
                if (signal < DeviceReading.WeakSignalDbm) a.Line($"**Weak signal:** below {DeviceReading.WeakSignalDbm} dBm. Move the client or AP closer, or check what is between them.");
                if (retries >= 15) a.Line("**High retries:** 15 % or more of transmissions are repeated, which usually means interference or a weak link.");
            }
            a.Line();
        }

        var events = await a.Step("Events", () => site.SystemLogAsync(
            LogQuery(hours, 15, 0, [], [], [], Text(c, "mac")), ct));
        if (events is { } ev)
            a.Line($"## Its events, last {ev.Window.Hours} h ({Long(ev.Json, "total_element_count") ?? 0}, newest first)").Line(LogTable(Items(ev.Json, "data").Take(15).ToList(), zone.Zone));
    });

    [McpServerTool(Name = "list_port_forwards", Title = "List port forwards", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Firewall] Port forwarding rules (not in the official API): name, enabled, protocol, the WAN port, the internal address and port it forwards to, "
                 + "which sources may use it and on which WAN. Use for 'why can't I reach my server from outside'.")]
    public Task<CallToolResult> PortForwards(
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        CancellationToken ct = default) => Answer.RunAsync(async a =>
    {
        var rules = await (await reads.SiteAsync(siteId, ct)).PortForwardsAsync(ct);
        if (rules.Count == 0)
        {
            a.Write("No port forwards are configured.");
            return;
        }
        a.Write($"## Port forwards: {rules.Count}\n" + Answer.Table(["Name", "State", "Protocol", "WAN port", "Forward to", "Allowed from", "WAN", "Logged"], rules.Select(r => new[]
        {
            Text(r, "name"), Bool(r, "enabled") ? "enabled" : "disabled", Text(r, "proto") == "tcp_udp" ? "TCP/UDP" : Text(r, "proto").ToUpperInvariant(),
            Text(r, "dst_port"), $"{Text(r, "fwd")}:{Text(r, "fwd_port")}", First(Text(r, "src"), "any"), First(Text(r, "pfwd_interface"), "wan"), Bool(r, "log") ? "yes" : "no",
        })));
    });

    // --- the system log ---------------------------------------------------------------------------------------------

    /// <summary>A page over the last <paramref name="hours"/>; <see cref="ConsoleReads"/> sets the window by the host's clock when it asks the console.</summary>
    private static SystemLogQuery LogQuery(int hours, int limit, long page, string[] categories, string[] events, string[] severities, string? search) =>
        new(Math.Clamp(hours, 1, MaxHours), Math.Clamp(limit, 1, 200), Math.Max(page, 0),
            categories.Length == 0 ? null : categories, events.Length == 0 ? null : events, severities.Length == 0 ? null : severities,
            string.IsNullOrWhiteSpace(search) ? null : search.Trim());

    private static string[] List(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => s.ToUpperInvariant().Replace(' ', '_')).ToArray();

    private static List<LogEntry> Entries(IEnumerable<JsonElement> events, TimeZoneInfo zone) => events.Select(e =>
    {
        DateTimeOffset? at = Long(e, "timestamp") is >= -62135596800000 and <= 253402300799999 and var ms
            ? TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(ms), zone) : null;
        return new LogEntry(TextOrNull(e, "id") ?? (NumberText(e, "id") is { Length: > 0 } number ? number : null),
            at?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), at?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "?",
            Text(e, "severity"), Text(e, "category"), First(Text(e, "event"), Text(e, "key")), Message(e));
    }).ToList();

    private static string LogTable(List<JsonElement> events, TimeZoneInfo zone) => LogTable(Entries(events, zone));

    private static string LogTable(List<LogEntry> entries) => entries.Count == 0 ? "No events.\n" :
        Answer.Table(["Time", "Severity", "Category", "Event", "Message"], entries.Select(e => new[] { e.Time, e.Severity, e.Category, e.Event, e.Message }));

    /// <summary>The console stores a template ("{CLIENT} roamed from {DEVICE_FROM}…") and its parameters; this fills it in.</summary>
    internal static string Message(JsonElement e)
    {
        var template = First(Text(e, "message"), Text(e, "message_raw"), Text(e, "title_raw"));
        var parameters = Obj(e, "parameters");
        var text = Placeholder().Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (parameters is { } p && p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object)
                return First(Text(v, "name"), Text(v, "id"), m.Value);
            if (key == "ADMIN" && Obj(e, "admin") is { } admin) return Text(admin, "name");
            if (key == "IP" && Text(e, "ip") is { Length: > 0 } ip) return ip;
            if (key == "PLATFORM" && Text(e, "platform") is { Length: > 0 } platform) return platform.ToLowerInvariant();
            return m.Value;
        });
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    [GeneratedRegex(@"\{([A-Z0-9_]+)\}")]
    private static partial Regex Placeholder();

    private static List<NameCount> Counts(JsonElement counts, string name) => Items(counts, name)
        .Select(c => new NameCount(Text(c, "name"), Long(c, "count") ?? 0)).OrderByDescending(c => c.Count).ToList();

    // --- formatting: values are read by name through ConsoleJson, never by passing an object through ---------------

    private static string First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";

    internal static string Band(string radio) => radio switch { "ng" => "2.4 GHz", "na" => "5 GHz", "6e" => "6 GHz", _ => radio };

    private static string Kbps(JsonElement e, string name) => Dbl(e, name) is { } k ? Math.Round(k / 1000).ToString(CultureInfo.InvariantCulture) : "?";

    private static string Rate(JsonElement e, string name) => Dbl(e, name) is { } k ? Math.Round(k / 1000, 1).ToString(CultureInfo.InvariantCulture) : "?";

    private static string Avg(List<double> values) => values.Count == 0 ? "?" : Math.Round(values.Average(), 1).ToString(CultureInfo.InvariantCulture);

    private static string Max(List<JsonElement> samples, string name) =>
        samples.Select(s => Dbl(s, name)).OfType<double>().DefaultIfEmpty().Max().ToString(CultureInfo.InvariantCulture);

    private static string Millis(long? ms, TimeZoneInfo zone) =>
        ms is { } v ? TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(v), zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "?";

    private static string Seconds(long? s, TimeZoneInfo zone) => s is { } v ? Millis(v * 1000, zone) : "?";

    private static string Duration(long? seconds)
    {
        if (seconds is not { } s || s < 0) return "?";
        var t = TimeSpan.FromSeconds(s);
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{t.Hours} h {t.Minutes} min" : $"{t.Minutes} min";
    }
}
