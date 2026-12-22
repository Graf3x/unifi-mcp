using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static UnifiMcp.ConsoleJson;

namespace UnifiMcp;

/// <summary>
/// Task-oriented composites in the style of Data-Manager's <c>*_faq</c> tools: named steps in markdown, each step
/// protected so one failure is reported and the rest still run. They state plainly what this API version cannot show.
/// </summary>
[McpServerToolType]
public sealed class FaqTools(UnifiClient console, ConsoleReads reads, ConsoleVersion consoleVersion, TimeProvider time)
{
    /// <summary>
    /// A network from the list; <see cref="Details"/> is null when its details could not be read, so its subnet is unknown.
    /// <see cref="Extra"/> holds its additional IPv4 subnets, the ranges it carries besides the primary one, and
    /// <see cref="Unreadable"/> the entries of that list that could not be read, so a client may be on one unseen.
    /// </summary>
    private sealed record Net(string Name, int Vlan, IPAddress? Host, int Prefix, JsonElement? Details, IReadOnlyList<(IPAddress Host, int Prefix)>? Extra = null,
        IReadOnlyList<string>? Unreadable = null)
    {
        /// <summary>"Office's additional subnet x" for each entry that could not be read.</summary>
        public IEnumerable<string> UnreadableText => (Unreadable ?? []).Select(u => $"{Name}'s additional subnet {u}");

        /// <summary>The primary subnet, then any additional ones: "192.0.2.1/24 + 198.51.100.1/24".</summary>
        public string Subnets => string.Join(" + ", (Extra ?? []).Select(e => $"{e.Host}/{e.Prefix}").Prepend($"{Host}/{Prefix}"));
    }

    /// <summary>Which of a network's ranges an address is in; a primary match outranks an additional one.</summary>
    private enum Match { None, Additional, Primary }

    /// <summary>
    /// What is known of the site's networks. <see cref="All"/> is null when the list could not be read, and
    /// <see cref="Listed"/> is false when it was cut short, so a network may be missing from it. A client in no subnet is
    /// outside every network only when <see cref="Complete"/>; otherwise its network is unknown.
    /// </summary>
    private sealed record Networks(List<Net>? All, bool Listed)
    {
        public List<Net> Read => All?.Where(n => n.Details is not null).ToList() ?? [];
        public List<string> Unread => All?.Where(n => n.Details is null).Select(n => n.Name).ToList() ?? [];
        public List<string> UnreadSubnets => Read.SelectMany(n => n.UnreadableText).ToList();
        public bool Complete => All is not null && Listed && Unread.Count == 0 && UnreadSubnets.Count == 0;

        /// <summary>Why a client in no subnet that was read may still be in one.</summary>
        public string Gap
        {
            get
            {
                if (All is null) return "the list of networks could not be read";
                var gaps = new List<string>();
                if (!Listed) gaps.Add("the console has more networks than were listed");
                if (Unread is { Count: > 0 } unread) gaps.Add($"the details of these networks could not be read: {string.Join(", ", unread)}");
                if (UnreadSubnets is { Count: > 0 } subnets) gaps.Add($"{string.Join(", ", subnets)} could not be read");
                return string.Join("; ", gaps);
            }
        }
    }

    [McpServerTool(Name = "who_is_on_network_faq", Title = "Who is on this network", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Composite] Who is on a network: connected clients grouped by network (matched by IPv4 subnet) with IP, MAC, type and the device they connect through. Omit network for all of them.")]
    [McpMeta("ui", JsonValue = "{\"resourceUri\":\"" + ViewResources.ClientsUri + "\"}")]
    public Task<CallToolResult> WhoIsOnNetwork(
        [Description("Network name (partial match) or VLAN number. Omit for every network.")] string? network = null,
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        CancellationToken ct = default)
    {
        var stamp = ViewResources.Stamp(time);
        var query = new ClientsQuery(network, siteId);
        ClientsView Screen(string kind) => new(kind, query.SiteId, stamp.BuiltAt, stamp.Seq, query, ViewText.Clip(query.Network, ViewText.Name));
        Func<ViewCaps, ViewPayload>? build = null;
        return Answer.RunAsync(async a =>
        {
            const int maxArgument = 200;
            if (network?.Length > maxArgument || siteId?.Length > maxArgument)
            {
                query = new ClientsQuery(null, null);
                throw new UnifiError($"The {(network?.Length > maxArgument ? "network" : "siteId")} argument must be at most {maxArgument} characters.");
            }
            var id = (await console.FindSiteAsync(siteId, ct)).Id;
            query = query with { SiteId = id };
            void Say(string message) => build = _ => new(Screen("message") with { Message = ViewText.Clip(message, ViewText.Note) });
            // What the answer needs comes first, within the answer's budget: the clients, then only the networks asked for,
            // and the device names (which only label the table) last.
            var list = await a.Step("Connected clients", () => console.GetListAsync($"/v1/sites/{id}/clients", ct));
            if (list is null)
            {
                Say("The connected clients could not be read, so there is no list to show.");
                return;
            }
            var clients = list.Items;
            var nets = await NetworksAsync(a, id, ct, (name, vlan) =>
                network is null || name.Contains(network, StringComparison.OrdinalIgnoreCase) || vlan.ToString() == network.Trim());
            var devices = await a.Step("Devices", () => DevicesAsync(id, ct));

            if (nets.All is null && network is not null)
            {
                var unread = $"Who is on '{network}' could not be checked: {nets.Gap}.";
                a.Line(unread);
                Say(unread);
                return;
            }
            var shown = nets.All ?? [];
            var read = nets.Read;
            if (network is not null && shown.Count == 0)
            {
                var none = nets.Listed ? $"No network matches '{network}'." : $"No network listed matches '{network}', but {nets.Gap}, so it may be one of the others.";
                a.Line(none).Line();
                Say(none);
                return;
            }
            // Each client is on one network, ranked as dhcp_reservation_faq ranks them, so an address in one network's
            // additional subnet and another's primary one is listed and counted once. The text's tables and the view are
            // written from the same rows, in the same order.
            var homes = clients.Select(c => (Row: Row(c, devices), Home: Home(Ip(c), read).Net)).ToList();
            var groups = new List<NetworkGroup>();
            var rows = new List<ClientRow>();
            var unreadable = new List<string>();
            const string notChecked = "Its details could not be read, so which clients are on it could not be checked.";
            foreach (var n in shown)
            {
                if (n.Details is null)
                {
                    a.Line($"## {n.Name} (VLAN {n.Vlan}): subnet unknown").Line(notChecked).Line();
                    groups.Add(new NetworkGroup(n.Name, n.Vlan, false, 0));
                    continue;
                }
                var members = homes.Where(c => ReferenceEquals(c.Home, n)).Select(c => c.Row with { Network = n.Name, Vlan = n.Vlan }).ToList();
                a.Line($"## {n.Name} (VLAN {n.Vlan}, {n.Subnets}): {members.Count} client(s)");
                a.Line(ClientTable(members));
                groups.Add(new NetworkGroup(n.Name, n.Vlan, true, members.Count));
                rows.AddRange(members);
                if (n.Unreadable is { Count: > 0 })
                {
                    var gap = $"{string.Join(", ", n.UnreadableText)} could not be read, so clients on {(n.Unreadable.Count == 1 ? "it" : "them")} are not listed here.";
                    a.Line(gap).Line();
                    unreadable.Add(gap);
                }
            }

            // The view's notes, most telling first: what the group of clients in no network means, then what the table
            // could not show, then the subnets that could not be read.
            var notes = new List<string>();
            var screen = Screen("clients");
            // Asked for networks none of whose details could be read: no client of them was checked, and the view says
            // so in place of a count, in the text's words.
            if (network is not null && shown.All(n => n.Details is null))
                notes.Add(shown.Count == 1 ? notChecked : "Their details could not be read, so which clients are on them could not be checked.");
            // A list cut at this server's limit leaves every count a lower bound: the view says so first, and marks them.
            if (!list.Complete)
            {
                notes.Add($"Only the first {clients.Count} clients were read (this server reads at most {UnifiClient.MaxItems} per list), so every count here is a lower bound.");
                screen = screen with { Partial = true };
            }
            var unmatched = network is null ? homes.Where(c => c.Home is null).Select(c => c.Row).ToList() : [];
            if (unmatched.Count > 0)
            {
                var (label, why) = nets.Complete
                    ? ("No matching network", "VPN, or outside every known subnet")
                    : ("Network unknown", $"in no subnet that could be read; {nets.Gap}");
                a.Line($"## {label} ({why})").Line(ClientTable(unmatched));
                rows.AddRange(unmatched);
                notes.Add($"{label}: {why}.");
                screen = screen with { Unmatched = unmatched.Count, UnmatchedLabel = label };
            }
            if (devices is null) notes.Add("Device names could not be read, so Via shows the console's device ids.");
            notes.AddRange(unreadable);
            build = caps => ClientsReading.Fit(screen, groups, rows, notes, network is not null, caps);
        }, view: caps => build?.Invoke(caps), onFatal: msg => Screen("message") with { Message = ViewText.Clip(msg, ViewText.Note) });
    }

    [McpServerTool(Name = "client_path_faq", Title = "Client network path", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Composite] What path a client takes: finds the client by name, IP or MAC and walks its uplinks device by device to the gateway, then names the switch and port it is plugged into (or its AP, on Wi-Fi), with each reported link speed and duplex and the weakest link.")]
    [McpMeta("ui", JsonValue = "{\"resourceUri\":\"" + ViewResources.ClientPathUri + "\"}")]
    public Task<CallToolResult> ClientPath(
        [Description("Client name (partial match), IP address, MAC address or client UUID.")] string client,
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        CancellationToken ct = default)
    {
        var stamp = ViewResources.Stamp(time);
        var query = new PathQuery(client, siteId);
        PathView Screen(string kind) => new(kind, query.SiteId, stamp.BuiltAt, stamp.Seq, query);
        Func<ViewCaps, ViewPayload>? build = null;
        return Answer.RunAsync(async a =>
        {
            const int maxArgument = 200;
            if (client.Length > maxArgument || siteId?.Length > maxArgument)
            {
                query = new PathQuery(null, null);
                throw new UnifiError($"The {(client.Length > maxArgument ? "client" : "siteId")} argument must be at most {maxArgument} characters.");
            }
            var resolved = await console.FindSiteAsync(siteId, ct);
            var id = resolved.Id;
            query = query with { SiteId = id };
            var matches = await FindClientsAsync(id, client, ct, a);
            if (matches.Count != 1)
            {
                var message = matches.Count == 0 ? ClientMatchMessage(client, 0) : $"'{client}' matches {matches.Count} clients. Pick one.";
                build = caps =>
                {
                    var candidates = matches.Take(caps.Candidates).Select(c => new PathCandidate(ViewText.Clip(Text(c, "name"), ViewText.Name),
                        ViewText.Clip(Ip(c), ViewText.Name), PathReading.Mac(c, "macAddress"), PathReading.Id(c))).ToList();
                    var note = candidates.Count < matches.Count ? $"This view has {candidates.Count} of {matches.Count} matching clients. Ask about one IP or MAC." : null;
                    return new(Screen("message") with { Message = ViewText.Clip(message, ViewText.Note), Candidates = candidates, Total = matches.Count, Note = note }, note,
                        caps with { Candidates = candidates.Count });
                };
                return;
            }

            var c = matches[0];
            a.Line($"## Client\nName: {Shown(TextOrNull(c, "name"))} ({TextOrNull(c, "type")}), IP {Ip(c) ?? "?"}, MAC {TextOrNull(c, "macAddress") ?? "?"}").Line();
            var next = TextOrNull(c, "uplinkDeviceId");
            var vpn = Text(c, "type") is "VPN" or "TELEPORT";
            var path = new List<PathDevice>();
            string? stopped = null;
            var station = default(JsonElement);
            if (vpn || string.IsNullOrWhiteSpace(next))
            {
                var note = vpn ? "VPN or Teleport connection: no path through your devices." : "The console reports no uplink device for this client.";
                a.Line(vpn ? "This client has no uplink device (VPN or Teleport connection)." : note);
                var endpoint = PathReading.Client(c, station, null, out _);
                build = _ => new(Screen("path") with { Client = ForPathView(endpoint), Hops = [], Note = note });
                return;
            }

            a.Line("## Path to the gateway");
            // Only the list says which device is a gateway. It and the path are small; the client and device records,
            // read last, can use up what one answer may read.
            var listed = await a.Step("Devices", () => console.GetAllAsync($"/v1/sites/{id}/devices", ct)) ?? [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (next is not null)
            {
                if (!seen.Add(next)) { stopped = "The console reports a cycle in the path."; break; }
                if (path.Count == 10) { stopped = "Showing the first 10 hops. Ask about the last device to trace farther."; break; }
                var detail = await a.Step($"Device {next}", () => console.GetJsonAsync($"/v1/sites/{id}/devices/{Uri.EscapeDataString(next)}", ct));
                if (detail is { } reply && (reply.ValueKind != JsonValueKind.Object || TextOrNull(reply, "id") is { } returned &&
                    !string.Equals(returned, next, StringComparison.OrdinalIgnoreCase))) detail = null;
                var device = PathReading.Join(next, detail ?? default, listed);
                path.Add(device);
                if (detail is null) { stopped = "The console did not report the next device's details."; break; }
                next = !device.Gateway && Obj(detail, "uplink") is { } uplink ? TextOrNull(uplink, "deviceId") : null;
            }

            List<JsonElement> records = [];
            if (PathReading.Mac(c, "macAddress") is { } mac)
            {
                ConsoleSite? site = null;
                var stations = await a.Step("Console client record", async () =>
                {
                    site = reads.ForSite(resolved);
                    return await site.StationsAsync(ct);
                });
                if (stations is not null)
                {
                    station = stations.FirstOrDefault(s => PathReading.Mac(s, "mac") is { } local && DeviceReading.SameMac(local, mac));
                    records = await a.Step("Link speeds", () => site!.DevicesAsync(ct)) ?? [];
                }
            }
            path = path.Select(d => d with { Record = PathReading.Record(d.Mac, records) }).ToList();
            if (stopped is null && !path[^1].Gateway) stopped = "The console reports no uplink for the last device, so the path may go on past it.";

            var endpointInfo = PathReading.Client(c, station, path.FirstOrDefault(), out var moved);
            var hops = PathReading.Hops(path, endpointInfo.SwitchPort);
            var chain = hops.Select(h => (h.Name, Link: h.Uplink)).Prepend((Name: endpointInfo.Name, Link: endpointInfo.Link)).ToList();
            var weakest = PathReading.Weakest(chain);
            // The answer's sentence names the two ends as its prose shows names; the view keeps them as read.
            var said = PathReading.Weakest(chain.Select(x => (Name: Shown(x.Name), x.Link)).ToList());
            var measured = chain.Count(x => x.Link?.HasMeasurement == true);
            var summary = measured switch
            {
                0 => "No link measurements were reported.",
                1 => "No weak link found (1 reported link).",
                _ => $"No weak link among the {measured} reported links.",
            };
            var now = TextOrNull(station, "last_uplink_name") is { } uplinkName ? $" ({ViewText.Clip(Shown(uplinkName), ViewText.Name)})" : "";
            var movedNote = (path[0].Mac is null
                    ? $"The console gave no MAC address for the first device, so it can't be matched to the one in this client's record{now}."
                    : $"The console's client record places this client on another device{now}.")
                + $" Its {(endpointInfo.Connection == "wifi" ? "signal" : "port")} on this path is unknown.";
            a.Line(Answer.Table(["Hop", "Device", "Model", "State", "IP", "In port", "Link to next"],
                hops.Select((h, i) => new[] { (i + 1).ToString(), h.Name, h.Model, TextOrNull(path[i].Detail, "state") ?? "?",
                    Text(path[i].Detail, "ipAddress"), h.InPort?.ToString() ?? (i == 0 && endpointInfo.Connection == "wifi" ? "Wi-Fi" : "?"),
                    h.Uplink is { } up ? up.Label + (up.Flags.Count > 0 ? $" ({string.Join(", ", up.Flags)})" : "") : i == hops.Count - 1 && stopped is null ? "—" : "?" })));
            a.Line(said is not null ? $"**Weakest link:** {said.Reason}" : summary);
            const string noStation = "The console did not report the switch port for this client, only the device it uplinks through.";
            if (moved) a.Line(movedNote);
            else if (station.ValueKind == JsonValueKind.Object)
                a.Line(endpointInfo.Connection == "wired"
                    ? $"**Which port:** plugged into {Shown(Text(station, "last_uplink_name"))} port {(Text(station, "sw_port") is { Length: > 0 } port ? port : "?")} at {endpointInfo.Link?.SpeedMbps?.ToString() ?? "?"} Mbps."
                    : $"**Which port:** none, it is on Wi-Fi '{Text(station, "essid")}' via {Shown(Text(station, "last_uplink_name"))} (client_diagnostics_faq shows its signal).");
            else
            {
                a.Line("**Which port:** the console did not report the switch port for this client, only the device it uplinks through.");
                var first = path.FirstOrDefault()?.Detail;
                if (Obj(first, "interfaces") is { } interfaces && interfaces.TryGetProperty("ports", out var ports) && ports.ValueKind == JsonValueKind.Array)
                {
                    a.Line().Line($"Ports that are up on {Shown(hops[0].Name)}:");
                    a.Line(Answer.Table(["Port", "State", "Speed (Mbps)"], ports.EnumerateArray().Where(p => TextOrNull(p, "state") == "UP")
                        .Select(p => new[] { NumberText(p, "idx"), "UP", NumberText(p, "speedMbps") })));
                }
            }
            build = _ => new(Screen("path") with
            {
                Client = ForPathView(endpointInfo), Hops = hops.Select(h => h with { Name = ViewText.Clip(h.Name, ViewText.Name),
                    Model = ViewText.Clip(h.Model, ViewText.Name), Type = ViewText.Clip(h.Type, ViewText.Name) }).ToList(),
                Weakest = weakest is null ? null : weakest with { Reason = ViewText.Clip(weakest.Reason, ViewText.Note) },
                LinkSummary = weakest is null ? summary : null, Complete = stopped is null,
                Note = moved && stopped is not null ? $"{stopped} {movedNote}"
                    : stopped ?? (moved ? movedNote : station.ValueKind != JsonValueKind.Object ? noStation : null),
            }, stopped);
        }, view: caps => build?.Invoke(caps), onFatal: msg => Screen("message") with { Message = ViewText.Clip(msg, ViewText.Note) });
    }

    private static PathClient ForPathView(PathClient c) => c with
    {
        Name = ViewText.Clip(c.Name, ViewText.Name), Ip = ViewText.Clip(c.Ip, ViewText.Name), Band = ViewText.Clip(c.Band, ViewText.Name),
    };

    [McpServerTool(Name = "dhcp_reservation_faq", Title = "Is a DHCP reservation honoured", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Composite] Is a DHCP reservation honoured: compares a client's current IP with the address you expected and shows whether it sits inside the network's DHCP pool, and reads the client's fixed-IP reservation from the console. Without expected_ip it checks the address against the reservation.")]
    public Task<CallToolResult> DhcpReservation(
        [Description("Client name (partial match), IP address or MAC address.")] string client,
        [Description("The address the reservation should give it.")] string? expected_ip = null,
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        CancellationToken ct = default) => Answer.RunAsync(async a =>
    {
        var id = (await console.FindSiteAsync(siteId, ct)).Id;
        var matches = await FindClientsAsync(id, client, ct, a);
        if (matches.Count != 1) return;
        var ip = Ip(matches[0]);
        a.Line($"## Client\nName: {Shown(TextOrNull(matches[0], "name"))}, current IP {ip ?? "unknown"}, MAC {TextOrNull(matches[0], "macAddress") ?? "?"}").Line();

        var nets = await NetworksAsync(a, id, ct);
        var (net, match) = Home(ip, nets.Read);
        a.Line("## Network");
        if (net is not null) a.Line(DescribePool(net, ip, match)).Line();
        else if (nets.Complete) a.Line("The client's address is in no known subnet.").Line();
        else a.Line($"Which network the client's address is in is unknown, so its DHCP pool was not checked: it is in no subnet that could be read, and {nets.Gap}.").Line();

        var sta = await StationAsync(a, siteId, TextOrNull(matches[0], "macAddress"), ct);
        var reserved = sta is { } s && Text(s, "use_fixedip") == "true" ? Text(s, "fixed_ip") : null;
        a.Line("## Reservation");
        a.Line(sta is null ? "The console did not report this client's reservation, so whether one exists has to be checked in the UniFi app (the client's Settings, Fixed IP)."
            : reserved is null ? "No fixed IP reservation is set for this client." : $"Fixed IP reservation: {reserved}.").Line();

        a.Line("## Verdict");
        var expected = expected_ip?.Trim() ?? reserved;
        if (expected is not null)
            a.Line(string.Equals(ip, expected, StringComparison.Ordinal)
                ? $"The client's current address matches the expected {expected}."
                : $"**NOT honoured:** the client holds {ip ?? "no address"}, expected {expected}. It may need to renew its lease.");
        if (expected_ip is not null && reserved is not null && expected_ip.Trim() != reserved)
            a.Line($"Note: the reservation itself is {reserved}, not {expected_ip}.");
    });

    [McpServerTool(Name = "network_health_faq", Title = "Network health summary", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("[Composite] Network health at a glance: console version, every device's state with offline devices and pending firmware called out, and connected client counts by type.")]
    public Task<CallToolResult> NetworkHealth(
        [Description("Site UUID or name. Omit for the configured site.")] string? siteId = null,
        CancellationToken ct = default) => Answer.RunAsync(async a =>
    {
        var id = (await console.FindSiteAsync(siteId, ct)).Id;
        if (await a.Step("Console", () => consoleVersion.ReadAsync(ct)) is { } reading)
        {
            foreach (var line in consoleVersion.ConsoleLines(reading)) a.Line(line);
            a.Line();
        }

        var devices = await a.Step("Devices", () => console.GetAllAsync($"/v1/sites/{id}/devices", ct));
        if (devices is not null)
        {
            var offline = devices.Where(d => TextOrNull(d, "state") != "ONLINE").ToList();
            a.Line($"## Devices: {devices.Count}, {offline.Count} not online");
            a.Line(Answer.Table(["Device", "Model", "State", "IP", "Firmware update"], devices.Select(d => new[]
            {
                TextOrNull(d, "name") ?? "?", TextOrNull(d, "model") ?? "?", TextOrNull(d, "state") ?? "?", TextOrNull(d, "ipAddress") ?? "",
                d.TryGetProperty("firmwareUpdatable", out var f) && f.ValueKind == JsonValueKind.True ? "available" : "",
            })));
        }

        var clients = await a.Step("Clients", () => console.GetAllAsync($"/v1/sites/{id}/clients", ct));
        if (clients is not null)
            a.Line($"## Clients: {clients.Count}").Line(string.Join(", ", clients.GroupBy(c => TextOrNull(c, "type") ?? "?").OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count()}")));
    });

    private static string ClientMatchMessage(string query, int count) => count == 0
        ? $"No connected client matches '{query}'. The API lists connected clients only."
        : $"'{query}' matches {count} clients; use the IP or MAC:";

    private async Task<List<JsonElement>> FindClientsAsync(string site, string query, CancellationToken ct, Answer a)
    {
        var q = query.Trim();
        var clients = await console.GetAllAsync($"/v1/sites/{site}/clients", ct);
        var mac = PathReading.NormalizeMac(q);
        var matches = clients.Where(c =>
            string.Equals(TextOrNull(c, "id"), q, StringComparison.OrdinalIgnoreCase)
            || (mac is not null && PathReading.Mac(c, "macAddress") == mac)).ToList();
        if (matches.Count == 0)
            matches = clients.Where(c => Ip(c) == q || Text(c, "name").Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) a.Line(ClientMatchMessage(query, 0));
        else if (matches.Count > 1)
            a.Line(ClientMatchMessage(query, matches.Count)).Line(Answer.Table(["Name", "IP", "MAC"], matches.Select(c => new[] { TextOrNull(c, "name") ?? "?", Ip(c) ?? "", TextOrNull(c, "macAddress") ?? "" })));
        return matches;
    }

    /// <summary>
    /// The console's own record of a connected client (switch port, fixed IP), or null when it has none. The internal API
    /// is optional here, so reading it is a step: when it fails the answer says why, then what it could not check.
    /// </summary>
    private async Task<JsonElement?> StationAsync(Answer a, string? site, string? mac, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(mac)) return null;
        var stations = await a.Step("Console client record", async () => await (await reads.SiteAsync(site, ct)).StationsAsync(ct));
        foreach (var s in stations ?? [])
            if (string.Equals(Text(s, "mac"), mac, StringComparison.OrdinalIgnoreCase)) return s;
        return null;
    }

    /// <summary>
    /// The site's networks, the list and then the details of each one <paramref name="wanted"/> keeps (every one when
    /// null), every read a step. A network whose details fail is kept with its subnet unknown, and the others are still read.
    /// </summary>
    private async Task<Networks> NetworksAsync(Answer a, string site, CancellationToken ct, Func<string, int, bool>? wanted = null)
    {
        var list = await a.Step("Networks", () => console.GetListAsync($"/v1/sites/{site}/networks", ct));
        if (list is null) return new Networks(null, false);
        var result = new List<Net>();
        var stopped = false;
        foreach (var n in list.Items)
        {
            var name = TextOrNull(n, "name") ?? "?";
            var vlan = n.ValueKind == JsonValueKind.Object && n.TryGetProperty("vlanId", out var vl) && vl.TryGetInt32(out var v) ? v : 0;
            if (wanted is not null && !wanted(name, vlan)) continue;
            if (stopped)
            {
                result.Add(new Net(name, vlan, null, 0, null));
                continue;
            }
            var net = await a.Step($"Network {name}", async () =>
            {
                var d = await console.GetJsonAsync($"/v1/sites/{site}/networks/{TextOrNull(n, "id")}", ct);
                IPAddress? host = null;
                var prefix = 0;
                List<(IPAddress, int)> extra = [];
                List<string> unreadable = [];
                if (d.TryGetProperty("ipv4Configuration", out var v4) && v4.ValueKind == JsonValueKind.Object)
                {
                    if (IPAddress.TryParse(TextOrNull(v4, "hostIpAddress"), out var parsed)) host = parsed;
                    if (v4.TryGetProperty("prefixLength", out var p) && p.TryGetInt32(out var bits)) prefix = bits;
                    if (v4.TryGetProperty("additionalHostIpSubnets", out var more) && more.ValueKind == JsonValueKind.Array)
                        foreach (var e in more.EnumerateArray())
                        {
                            var text = e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : e.GetRawText();
                            if (ParseSubnet(text) is { } subnet) extra.Add(subnet);
                            // An IPv6 subnet is readable, just not one an IPv4 client can be on: skipped, not unknown.
                            else if (IsIpv6Subnet(text)) continue;
                            else if (text.Length > 0) unreadable.Add(text);
                        }
                }
                return new Net(name, vlan, host, prefix, d, extra.Count > 0 ? extra : null, unreadable.Count > 0 ? unreadable : null);
            });
            // Once the answer's console budget is spent every further read would fail alike, so the rest stay unread
            // (subnet unknown) with one failure line, not one each.
            stopped = net is null && UpstreamBudget.Current?.Exhausted == true;
            result.Add(net ?? new Net(name, vlan, null, 0, null));
        }
        return new Networks(result, list.Complete);
    }

    /// <summary>The site's devices by id: the name that labels a client's Via.</summary>
    private async Task<Dictionary<string, string>> DevicesAsync(string site, CancellationToken ct) =>
        (await console.GetAllAsync($"/v1/sites/{site}/devices", ct)).ToDictionary(d => TextOrNull(d, "id") ?? "",
            d => TextOrNull(d, "name") ?? "?");

    private static string DescribePool(Net net, string? ip, Match match)
    {
        var header = $"{net.Name} (VLAN {net.Vlan}, {net.Subnets}). ";
        if (net.Details is not { } details || !details.TryGetProperty("ipv4Configuration", out var v4) || !v4.TryGetProperty("dhcpConfiguration", out var dhcp) || dhcp.ValueKind != JsonValueKind.Object)
            return header + "No DHCP on this network.";
        if (TextOrNull(dhcp, "mode") != "SERVER" || !dhcp.TryGetProperty("ipAddressRange", out var range))
            return header + $"DHCP mode {TextOrNull(dhcp, "mode")}: addresses come from elsewhere.";
        var start = TextOrNull(range, "start");
        var stop = TextOrNull(range, "stop");
        // A network has one DHCP pool, on its primary subnet, so an address on an additional subnet is never in it and
        // "outside the pool" would read as a misconfiguration.
        if (match == Match.Additional)
            return header + $"The client's address is on an additional subnet of {net.Name}; the network's DHCP server pool {start} to {stop} serves its primary subnet {net.Host}/{net.Prefix} instead.";
        var inside = ToUInt(ip) is { } a && ToUInt(start) is { } s && ToUInt(stop) is { } e && a >= s && a <= e;
        return header + $"DHCP server pool {start} to {stop}. The client's address is {(inside ? "inside" : "outside")} the pool.";
    }

    /// <summary>
    /// A client as the console wrote it, with the device it connects through: the device's name, or the id the console
    /// gave when the device list does not name it (or could not be read). The caller sets its network.
    /// </summary>
    private static ClientRow Row(JsonElement c, Dictionary<string, string>? devices)
    {
        var via = TextOrNull(c, "uplinkDeviceId");
        return new(TextOrNull(c, "name") ?? "?", PathReading.Id(c), Ip(c), TextOrNull(c, "macAddress"), TextOrNull(c, "type") ?? "?", null, null,
            via is null ? null : devices?.GetValueOrDefault(via) ?? via);
    }

    private static string ClientTable(IEnumerable<ClientRow> rows) =>
        Answer.Table(["Client", "IP", "MAC", "Type", "Via"], rows.Select(r => new[] { r.Name, r.Ip ?? "", r.Mac ?? "", r.Type, r.Via ?? "" }));

    /// <summary>
    /// The network an address is on: one it is in by its primary subnet comes before one it is in by an additional
    /// subnet, then the first listed. Null when it is in none of <paramref name="nets"/>.
    /// </summary>
    private static (Net? Net, Match Match) Home(string? ip, IEnumerable<Net> nets) =>
        nets.Select(n => (n, MatchSubnet(ip, n))).Where(m => m.Item2 != Match.None).OrderByDescending(m => m.Item2).FirstOrDefault();

    private static Match MatchSubnet(string? ip, Net net)
    {
        if (ToUInt(ip) is not { } a) return Match.None;
        if (InRange(a, net.Host, net.Prefix)) return Match.Primary;
        return net.Extra?.Any(e => InRange(a, e.Host, e.Prefix)) == true ? Match.Additional : Match.None;
    }

    private static bool InRange(uint a, IPAddress? host, int prefix)
    {
        if (host is null || prefix is < 1 or > 32 || ToUInt(host.ToString()) is not { } h) return false;
        var mask = uint.MaxValue << (32 - prefix);
        return (a & mask) == (h & mask);
    }

    /// <summary>
    /// An additional subnet, "a.b.c.d/nn" or "a.b.c.d/255.255.255.0": IPv4, prefix 1 to 32, host bits allowed (the field
    /// holds host subnets, like hostIpAddress, and <see cref="IPNetwork.TryParse(string, out IPNetwork)"/> would reject
    /// "198.51.100.1/24"), with spaces around it trimmed first. The API documents give no format, so anything else is kept
    /// as unreadable rather than failing the network, and the answers say a client may be on it.
    /// </summary>
    private static (IPAddress, int)? ParseSubnet(string? text) =>
        text?.Split('/') is [var address, var bits] && ToUInt(address) is not null && Prefix(bits) is { } prefix
            ? (IPAddress.Parse(address), prefix)
            : null;

    private static bool IsIpv6Subnet(string text) =>
        text.Split('/') is [var address, var bits] && int.TryParse(bits, out var n) && n is >= 0 and <= 128
        && IPAddress.TryParse(address, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;

    /// <summary>A prefix length 1 to 32, written as a number or as a contiguous dotted mask.</summary>
    private static int? Prefix(string bits)
    {
        if (int.TryParse(bits, out var n)) return n is >= 1 and <= 32 ? n : null;
        if (!bits.Contains('.') || ToUInt(bits) is not { } mask) return null;
        var length = System.Numerics.BitOperations.PopCount(mask);
        return length >= 1 && mask == uint.MaxValue << (32 - length) ? length : null;
    }

    private static uint? ToUInt(string? ip)
    {
        if (!IPAddress.TryParse(ip, out var a) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
        var b = a.GetAddressBytes();
        return (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3];
    }

    private static string? Ip(JsonElement c) => TextOrNull(c, "ipAddress");
}
