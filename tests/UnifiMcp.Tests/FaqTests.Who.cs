using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace UnifiMcp.Tests;

/// <summary>
/// The who_is_on_network_faq view (P6a): the rows the text's tables are written from, with each client's network and
/// the device it connects through, under the same budget and argument rules as the other views.
/// </summary>
public partial class FaqTests
{
    private static async Task<(JsonObject View, string Text, bool IsError)> WhoResult(Harness h, string? network = null, string? site = null)
    {
        var args = new Dictionary<string, object?>();
        if (network is not null) args["network"] = network;
        if (site is not null) args["siteId"] = site;
        // The response as the client receives it: the SDK adds to the result, and the JSON-RPC message is what counts.
        var (result, wire) = await h.CallOnWireAsync("who_is_on_network_faq", args);
        Assert.InRange(wire.Length, 1, Answer.ResultBudget);
        Assert.DoesNotContain("secret-marker", wire);
        var answer = JsonNode.Parse(wire)!["result"]!;
        Assert.Null(answer["structuredContent"]);
        var view = Assert.IsType<JsonObject>(answer["_meta"]?[ViewResources.ViewMetaKey]);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", (string?)view["builtAt"]);
        Assert.True((long)view["seq"]! > 0);
        return (view, ((string)answer["content"]![0]!["text"]!).ReplaceLineEndings("\n"), result.IsError == true);
    }

    private static void Same(string expectedJson, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedJson), actual), actual?.ToJsonString() ?? "null");

    private static List<string> Notes(JsonObject view) => (view["notes"]?.AsArray() ?? []).Select(n => (string)n!).ToList();

    [Fact]
    public async Task Who_view_lists_every_client_with_its_network_and_via()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var (v, _, isError) = await WhoResult(h);
        Assert.False(isError);
        Assert.Equal("clients", (string?)v["view"]);
        Assert.Equal(Harness.SiteId, (string?)v["siteId"]);
        Same($$"""{"siteId":"{{Harness.SiteId}}"}""", v["query"]);
        Assert.Null(v["network"]);
        Assert.Equal(3, (int)v["total"]!);
        Assert.Equal(2, (int)v["networkTotal"]!);
        Assert.Null(v["partial"]); // the whole list was read
        Same("""
            [{"name":"Main","vlan":1,"subnets":"192.168.1.1/24","known":true,"count":1},
             {"name":"IoT","vlan":20,"subnets":"10.20.0.1/24","known":true,"count":1}]
            """, v["networks"]);
        // The official device list gives the name and the MAC of the device a client connects through; neither client
        // id here is a UUID, so none is carried.
        Same("""
            [{"name":"nas","ip":"192.168.1.50","mac":"aa:bb:cc:00:00:01","type":"WIRED","network":"Main","vlan":1,"via":"Core Switch","viaMac":"00:00:00:00:00:02"},
             {"name":"bulb","ip":"10.20.0.9","mac":"aa:bb:cc:00:00:02","type":"WIRELESS","network":"IoT","vlan":20,"via":"Core Switch","viaMac":"00:00:00:00:00:02"},
             {"name":"laptop","ip":"172.16.0.5","type":"VPN"}]
            """, v["clients"]);
        Assert.Null(v["message"]);
    }

    [Fact]
    public async Task Who_view_for_a_named_network_lists_only_its_clients()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var (v, _, _) = await WhoResult(h, " 20 ");
        Assert.Equal(" 20 ", (string?)v["query"]!["network"]); // the argument as the tool takes it
        Assert.Equal(" 20 ", (string?)v["network"]);
        Assert.Equal(1, (int)v["total"]!);
        Assert.Equal(["bulb"], v["clients"]!.AsArray().Select(c => (string?)c!["name"]));
        Assert.Equal(["IoT"], v["networks"]!.AsArray().Select(n => (string?)n!["name"]));
        // Clients outside the networks asked for are not looked at, so none is called unmatched.
        Assert.Null(v["unmatched"]);
        Assert.Null(v["unmatchedLabel"]);
        Assert.Null(v["notes"]);
    }

    [Fact]
    public async Task Who_view_keeps_unmatched_clients_without_a_network()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var (v, text, _) = await WhoResult(h);
        var laptop = v["clients"]!.AsArray().Single(c => (string?)c!["name"] == "laptop")!;
        Assert.Null(laptop["network"]);
        Assert.Null(laptop["vlan"]);
        Assert.Equal(1, (int)v["unmatched"]!);
        Assert.Equal("No matching network", (string?)v["unmatchedLabel"]);
        Assert.Equal(["No matching network: VPN, or outside every known subnet."], Notes(v));
        Assert.Contains("## No matching network (VPN, or outside every known subnet)", text);

        // With a network unread the same clients are "unknown", never "outside every subnet", and the view says why.
        h.Unifi.Route("GET", $"{Site}/networks/{Lan}", """{"message":"boom"}""", 500);
        var (unread, unreadText, _) = await WhoResult(h);
        Assert.Equal(2, (int)unread["unmatched"]!);
        Assert.Equal("Network unknown", (string?)unread["unmatchedLabel"]);
        Assert.Equal(["Network unknown: in no subnet that could be read; the details of these networks could not be read: Main."], Notes(unread));
        Assert.Contains("## Network unknown (in no subnet that could be read; the details of these networks could not be read: Main)", unreadText);
        Assert.Equal(["bulb", "nas", "laptop"], unread["clients"]!.AsArray().Select(c => (string?)c!["name"]));
        Assert.All(unread["clients"]!.AsArray().Skip(1), c => Assert.Null(c!["network"]));
    }

    [Fact]
    public async Task Who_view_marks_a_network_whose_subnet_is_unknown()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", $"{Site}/networks/{Lan}", """{"message":"boom"}""", 500);
        var (v, text, _) = await WhoResult(h);
        Same("""
            [{"name":"Main","vlan":1,"known":false,"count":0},
             {"name":"IoT","vlan":20,"subnets":"10.20.0.1/24","known":true,"count":1}]
            """, v["networks"]);
        Assert.Equal(1, (int)v["unknownSubnets"]!);
        Assert.Contains("## Main (VLAN 1): subnet unknown", text);

        // Asked for by name, the unread network is still the answer: a clients view with no rows, not "no match".
        var (named, _, _) = await WhoResult(h, "Main");
        Assert.Equal("clients", (string?)named["view"]);
        Assert.Empty(named["clients"]!.AsArray());
        Assert.Equal(0, (int)named["total"]!);
        Assert.Equal(1, (int)named["unknownSubnets"]!);
        Same("""[{"name":"Main","vlan":1,"known":false,"count":0}]""", named["networks"]);
        // ...and it says, as the text does, that its clients could not be checked: the view draws that, not "0 clients".
        Assert.Equal(["Its details could not be read, so which clients are on it could not be checked."], Notes(named));
    }

    [Fact]
    public async Task Who_view_keeps_a_vpn_client_without_a_mac()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        const string Remote = "CCCCCCCC-0000-0000-0000-00000000000A";
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page(
            """{"id":"c3","name":"laptop","type":"VPN","ipAddress":"172.16.0.5","access":{"type":"DEFAULT"} }""",
            $$"""{"id":"{{Remote}}","name":"phone","type":"TELEPORT"}"""));
        var (v, text, _) = await WhoResult(h);
        // Fixture c3: no MAC, and an id that is no UUID, so the row carries neither and the page can offer no action.
        // A client the console gives a UUID keeps it (lower case), the one handle a client without a MAC has.
        Same($$"""
            [{"name":"laptop","ip":"172.16.0.5","type":"VPN"},
             {"name":"phone","id":"{{Remote.ToLowerInvariant()}}","type":"TELEPORT"}]
            """, v["clients"]);
        Assert.Equal(2, (int)v["unmatched"]!);
        Assert.Contains("| laptop | 172.16.0.5 |  | VPN |  |", text);
        Assert.Contains("| phone |  |  | TELEPORT |  |", text);
    }

    [Fact]
    public async Task Who_view_caps_and_shrinks_under_budget()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        string Client(int i, string name) => $$"""{"name":"{{name}}","type":"WIRED","ipAddress":"192.168.1.{{i % 250 + 2}}","macAddress":"aa:bb:cc:00:{{i / 256:x2}}:{{i % 256:x2}}","uplinkDeviceId":"{{Switch}}"}""";

        // The starting cap: 400 short names fit, so the view holds 300 and says so; the text still lists all 400.
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page([.. Enumerable.Range(0, 400).Select(i => Client(i, $"host-{i}"))]));
        var (capped, cappedText, _) = await WhoResult(h);
        Assert.Equal("clients", (string?)capped["view"]);
        Assert.Equal(400, (int)capped["total"]!);
        Assert.Equal(300, capped["clients"]!.AsArray().Count);
        const string narrow = "This view has 300 of 400 clients. Ask for one network to see the rest.";
        Assert.Equal(narrow, Notes(capped)[0]);
        Assert.StartsWith(narrow + "\n\n## Main (VLAN 1, 192.168.1.1/24): 400 client(s)", cappedText);
        Assert.DoesNotContain("Partial answer", cappedText);
        Assert.Contains("| host-399 |", cappedText);
        Assert.Equal(400, (int)capped["networks"]![0]!["count"]!); // the chip's count is the network's, not the view's

        // One network asked for by name cannot be narrowed by network again.
        var (named, _, _) = await WhoResult(h, "Main");
        Assert.Equal("This view has 300 of 400 clients. Ask about one client by its IP or MAC to see it.", Notes(named)[0]);

        // The worst case: 1,200 clients whose 90-character names swell sixfold on the wire, and 40,000 characters of text.
        var name = "host <" + new string('é', 84);
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page([.. Enumerable.Range(0, 1200).Select(i => Client(i, name))]));
        var (v, text, _) = await WhoResult(h);
        Assert.Equal("clients", (string?)v["view"]); // a usable view, not the fallback message
        Assert.Equal(1200, (int)v["total"]!);
        var rows = v["clients"]!.AsArray();
        Assert.InRange(rows.Count, 10, 299);
        Assert.All(rows, r => Assert.Equal(ViewText.Clip(name, ViewText.Name), (string?)r!["name"]));
        Assert.Equal($"This view has {rows.Count} of 1200 clients. Ask for one network to see the rest.", Notes(v)[0]);
        Assert.StartsWith(Notes(v)[0], text);
        Assert.Contains($"| {name} |", text); // names are clipped in the view's copy only
    }

    // The shrink loop's order: rows first, down to ten; only then the names, down to 16 characters.
    [Fact]
    public void The_client_table_gives_up_rows_before_names()
    {
        var caps = new ViewCaps();
        Assert.Equal((300, 60, ViewText.Name), (caps.Clients, caps.Networks, caps.ClientNames));
        var steps = new List<(int, int, int)>();
        for (var next = caps.Halved(); next != caps; next = caps.Halved())
        {
            caps = next;
            steps.Add((caps.Clients, caps.Networks, caps.ClientNames));
        }
        Assert.Equal([(150, 30, 64), (75, 15, 64), (37, 10, 64), (18, 10, 64), (10, 10, 64), (10, 10, 32), (10, 10, 16)], steps);
    }

    [Fact]
    public async Task Who_view_cuts_names_only_when_ten_rows_do_not_fit()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        // Every name swells sixfold on the wire and the text alone takes nearly the whole result, so ten rows with
        // 64-character names do not fit beside it.
        var net = new string('é', 64);
        var device = new string('ü', 64);
        var client = new string('é', 400);
        h.Unifi.Route("GET", $"{Site}/networks", FakeUnifi.Page($$"""{"id":"{{Lan}}","name":"{{net}}","vlanId":1}"""));
        h.Unifi.Route("GET", $"{Site}/devices", FakeUnifi.Page($$"""{"id":"{{Switch}}","name":"{{device}}","macAddress":"00:00:00:00:00:02"}"""));
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page([.. Enumerable.Range(0, 100).Select(i =>
            $$"""{"name":"{{client}}","type":"WIRED","ipAddress":"192.168.1.{{i + 2}}","macAddress":"aa:bb:cc:00:00:{{i:x2}}","uplinkDeviceId":"{{Switch}}"}""")]));
        var (v, text, _) = await WhoResult(h);
        Assert.Equal("clients", (string?)v["view"]);
        var rows = v["clients"]!.AsArray();
        Assert.Equal(10, rows.Count);
        var names = ((string)rows[0]!["name"]!).Length;
        Assert.Contains(names, new[] { 16, 32 });
        Assert.All(rows, r => Assert.Equal((ViewText.Clip(client, names), ViewText.Clip(net, names), ViewText.Clip(device, names)),
            ((string?)r!["name"], (string?)r["network"], (string?)r["via"])));
        Assert.Equal(ViewText.Clip(net, names), (string?)v["networks"]![0]!["name"]);
        var narrow = $"This view has 10 of 100 clients. Ask for one network to see the rest. The view cuts names to {names} characters; this text has them in full.";
        Assert.Equal(narrow, Notes(v)[0]);
        Assert.StartsWith(narrow, text);
        Assert.Contains(client, text);
    }

    // Ten rows whose names are between 17 and 32 characters look the same cut to 64 or to 32, but not to 16: an attempt
    // that changes nothing must not end the shrink loop while it can still cut the names. Here the text, dense with
    // accents that swell sixfold on the wire, leaves about 10,500 characters; ten rows with 30-character names (and each
    // network's 18 additional subnets) need about 12,000, and with 16-character names about 8,000.
    [Fact]
    public async Task Who_view_keeps_a_table_for_2000_clients_whose_names_fit_32_characters()
    {
        await using var h = await Harness.StartAsync();
        SeedTwoThousand(h.Unifi, subnets: 18, via: 30);
        var (v, text, _) = await WhoResult(h);
        Assert.Equal("clients", (string?)v["view"]); // a usable table, not the fallback message
        Assert.Equal(2000, (int)v["total"]!);
        var rows = v["clients"]!.AsArray();
        Assert.InRange(rows.Count, 10, 299);
        Assert.Equal(10, v["networks"]!.AsArray().Count);
        Assert.StartsWith($"This view has {rows.Count} of 2000 clients.", text);
        Assert.DoesNotContain("too large to send", text);
    }

    // 2,000 clients on ten pages and ten networks with accented 30-character names, each network with this many
    // additional subnets, all through one switch whose name is this many characters.
    private static void SeedTwoThousand(FakeUnifi f, int subnets, int via)
    {
        f.WithSite();
        var nets = Enumerable.Range(0, 10).Select(i => $"eeeeeeee-0000-0000-0002-{i:D12}").ToList();
        string Net(int i) => ($"Net {i} " + new string('é', 25)).PadRight(31, 'n'); // 31 characters
        f.Route("GET", $"{Site}/networks", FakeUnifi.Page([.. nets.Select((id, i) => $$"""{"id":"{{id}}","name":"{{Net(i)}}","vlanId":{{100 + i}} }""")]));
        for (var i = 0; i < nets.Count; i++)
            f.Route("GET", $"{Site}/networks/{nets[i]}", $$"""{"ipv4Configuration":{"hostIpAddress":"10.{{i}}.0.1","prefixLength":16,"additionalHostIpSubnets":[{{string.Join(",", Enumerable.Range(0, subnets).Select(k => $"\"172.{16 + i}.{k}.1/24\""))}}]} }""");
        var device = ("Switch " + new string('ü', 19)).PadRight(via, 's');
        f.Route("GET", $"{Site}/devices", FakeUnifi.Page($$"""{"id":"{{Switch}}","name":"{{device}}","macAddress":"00:00:00:00:00:02"}"""));
        string Client(int n) => $$"""{"name":"{{($"p{n:D4} " + new string('é', 19)).PadRight(30, 'x')}}","type":"WIRED","ipAddress":"10.{{n % 10}}.{{n / 250}}.{{n % 250 + 2}}","macAddress":"aa:bb:cc:00:{{n / 256:x2}}:{{n % 256:x2}}","uplinkDeviceId":"{{Switch}}"}""";
        for (var page = 0; page < 10; page++)
            f.Route("GET", $"{Site}/clients?offset={page * 200}&limit=200",
                $$"""{"offset":{{page * 200}},"limit":200,"count":200,"totalCount":2000,"data":[{{string.Join(",", Enumerable.Range(page * 200, 200).Select(Client))}}]}""");
    }

    // The SDK sends more than the tool's result: a JSON-RPC response with the request's id around it and, on the
    // 2026-07-28 revision, the result's resultType and the server's identity in its _meta, about 280 characters here.
    // These fixtures land a table within that much of the budget: when only the result was measured, 32 subnets and a
    // 31-character switch name made a 120,247-character response, and three of the others went over too. The whole
    // response must stay under the budget, on the newest revision and on one with sessions, and still carry a table.
    [Fact]
    public async Task Who_view_response_stays_under_the_budget_on_the_wire()
    {
        var longest = 0;
        foreach (var (subnets, via, protocol) in new (int, int, string?)[]
                 { (20, 32, null), (20, 40, null), (28, 39, null), (32, 31, null), (24, 32, null), (32, 31, "2025-11-25") })
        {
            await using var h = await Harness.StartAsync();
            SeedTwoThousand(h.Unifi, subnets, via);
            var (result, wire) = await h.CallOnWireAsync("who_is_on_network_faq", protocolVersion: protocol);
            Assert.InRange(wire.Length, 1, Answer.ResultBudget);
            Assert.Equal(protocol is null, JsonNode.Parse(wire)!["result"]!["_meta"]![MetaKeys.ServerInfo] is not null);
            var v = result.Meta![ViewResources.ViewMetaKey]!;
            Assert.Equal("clients", (string?)v["view"]);
            Assert.InRange(v["clients"]!.AsArray().Count, 10, 299);
            Assert.Equal(10, v["networks"]!.AsArray().Count);
            if (protocol is null) longest = Math.Max(longest, wire.Length);
        }
        Assert.InRange(longest, Answer.ResultBudget - 500, Answer.ResultBudget); // the fixtures still reach the boundary
    }

    // The clients list is read up to this server's limit; past it, every count the view gives is a lower bound, and it
    // says so (the text already does).
    [Fact]
    public async Task Who_view_marks_its_counts_as_lower_bounds_when_the_client_list_was_cut()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        string Client(int n) => $$"""{"name":"h{{n}}","type":"WIRED","ipAddress":"192.168.1.{{n % 250 + 2}}","macAddress":"aa:bb:cc:00:{{n / 256:x2}}:{{n % 256:x2}}","uplinkDeviceId":"{{Switch}}"}""";
        for (var page = 0; page < 26; page++)
            h.Unifi.Route("GET", $"{Site}/clients?offset={page * 200}&limit=200",
                $$"""{"offset":{{page * 200}},"limit":200,"count":{{Math.Min(200, 5001 - page * 200)}},"totalCount":5001,"data":[{{string.Join(",", Enumerable.Range(page * 200, Math.Min(200, 5001 - page * 200)).Select(Client))}}]}""");
        var (v, text, _) = await WhoResult(h);
        Assert.Equal("clients", (string?)v["view"]);
        Assert.True((bool?)v["partial"]);
        Assert.Equal(5000, (int)v["total"]!);
        Assert.StartsWith("**Partial answer:** Only the first 5000 of 5001 items of GET", text);
        var notes = Notes(v);
        Assert.Equal("Only the first 5000 clients were read (this server reads at most 5000 per list), so every count here is a lower bound.", notes[0]);
        Assert.StartsWith("This view has ", notes[1]);
        Assert.EndsWith(" of the 5000 clients read. Ask for one network to see the rest.", notes[1]);
    }

    [Fact]
    public async Task Who_view_caps_the_network_list_and_keeps_the_busiest()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        // 70 networks, the two with clients listed last: the view keeps 60, those with the most clients among them.
        var nets = Enumerable.Range(0, 68).Select(i => $$"""{"id":"dddddddd-0000-0000-0000-{{i:D12}}","name":"Net {{i:D3}}","vlanId":{{200 + i}} }""").ToList();
        nets.Add($$"""{"id":"{{Lan}}","name":"Main","vlanId":1}""");
        nets.Add($$"""{"id":"{{Iot}}","name":"IoT","vlanId":20}""");
        h.Unifi.Route("GET", $"{Site}/networks", FakeUnifi.Page([.. nets]));
        for (var i = 0; i < 68; i++)
            h.Unifi.Route("GET", $"{Site}/networks/dddddddd-0000-0000-0000-{i:D12}", $$"""{"ipv4Configuration":{"hostIpAddress":"10.{{100 + i}}.0.1","prefixLength":24} }""");
        var (v, _, _) = await WhoResult(h);
        Assert.Equal(70, (int)v["networkTotal"]!);
        var kept = v["networks"]!.AsArray().Select(n => (string?)n!["name"]).ToList();
        Assert.Equal(60, kept.Count);
        Assert.Equal(["Main", "IoT"], kept.TakeLast(2)); // kept, and still in the text's order
        Assert.Equal("Net 000", kept[0]);
        Assert.Equal("This view has 60 of 70 networks, the ones with the most clients. Ask for one network to see it.", Notes(v)[0]);
        Assert.Equal(3, v["clients"]!.AsArray().Count);
    }

    [Fact]
    public async Task Who_view_for_an_unknown_network_is_a_message()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var (v, text, isError) = await WhoResult(h, "Guest");
        Assert.False(isError);
        Assert.Equal("message", (string?)v["view"]);
        Assert.Equal("No network matches 'Guest'.", (string?)v["message"]);
        Assert.Contains((string)v["message"]!, text);
        Assert.Equal(Harness.SiteId, (string?)v["siteId"]);
        Same($$"""{"network":"Guest","siteId":"{{Harness.SiteId}}"}""", v["query"]);
        Assert.Null(v["clients"]);
        Assert.Null(v["networks"]);

        // The list itself unread: the sentence the text gives, not "no match".
        h.Unifi.Route("GET", $"{Site}/networks", """{"message":"boom"}""", 500);
        var (unread, unreadText, _) = await WhoResult(h, "Main");
        Assert.Equal("message", (string?)unread["view"]);
        Assert.Equal("Who is on 'Main' could not be checked: the list of networks could not be read.", (string?)unread["message"]);
        Assert.Contains((string)unread["message"]!, unreadText);
    }

    [Fact]
    public async Task Who_view_when_the_clients_cannot_be_read_is_a_message()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", $"{Site}/clients", """{"message":"boom"}""", 500);
        var (v, text, isError) = await WhoResult(h);
        Assert.False(isError);
        Assert.Equal("message", (string?)v["view"]);
        Assert.Equal("The connected clients could not be read, so there is no list to show.", (string?)v["message"]);
        Assert.Contains("**Connected clients step failed:**", text);
        Assert.Equal(Harness.SiteId, (string?)v["siteId"]);
    }

    private static List<string[]> TableRows(string text) => text.Split('\n')
        .Where(l => l.StartsWith("| ", StringComparison.Ordinal) && !l.StartsWith("| Client |", StringComparison.Ordinal))
        .Select(l => l.Trim('|').Split('|').Select(c => c.Trim()).ToArray()).ToList();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Who_text_and_view_list_the_same_clients(bool office)
    {
        await using var h = await Harness.StartAsync();
        if (office) SeedOffice(h.Unifi, "198.51.100.1/24", "garbage");
        else Seed(h.Unifi);
        var (v, text, _) = await WhoResult(h);
        var rows = v["clients"]!.AsArray();
        // Row for row, in the text's order: name, IP, MAC, type and via are the same words.
        Assert.Equal(TableRows(text).Select(r => string.Join("|", r)),
            rows.Select(r => string.Join("|", (string?)r!["name"], (string?)r["ip"] ?? "", (string?)r["mac"] ?? "", (string?)r["type"], (string?)r["via"] ?? "")));
        Assert.Equal(rows.Count, (int)v["total"]!);
        // Each heading's count is its group's, and the group's rows are the rows under the heading.
        foreach (var n in v["networks"]!.AsArray())
        {
            Assert.Contains($"## {(string?)n!["name"]} (VLAN {(int)n["vlan"]!}, {(string?)n["subnets"]}): {(int)n["count"]!} client(s)", text);
            Assert.Equal((int)n["count"]!, rows.Count(r => (string?)r!["network"] == (string?)n["name"] && (int?)r["vlan"] == (int)n["vlan"]!));
        }
        Assert.Equal((int?)v["unmatched"] ?? 0, rows.Count(r => r!["network"] is null));
        if (!office) return;
        // A note the text also gives is the same sentence in both.
        const string unreadable = "Office's additional subnet garbage could not be read, so clients on it are not listed here.";
        Assert.Equal(["Network unknown: in no subnet that could be read; Office's additional subnet garbage could not be read.", unreadable], Notes(v));
        Assert.Contains(unreadable, text);
    }

    private const string GoldenAll = """
        ## Main (VLAN 1, 192.168.1.1/24): 1 client(s)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | nas | 192.168.1.50 | aa:bb:cc:00:00:01 | WIRED | Core Switch |

        ## IoT (VLAN 20, 10.20.0.1/24): 1 client(s)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | bulb | 10.20.0.9 | aa:bb:cc:00:00:02 | WIRELESS | Core Switch |

        ## No matching network (VPN, or outside every known subnet)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | laptop | 172.16.0.5 |  | VPN |  |


        """;

    private const string GoldenIot = """
        ## IoT (VLAN 20, 10.20.0.1/24): 1 client(s)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | bulb | 10.20.0.9 | aa:bb:cc:00:00:02 | WIRELESS | Core Switch |


        """;

    private const string GoldenLanUnread = """
        **Network Main step failed:** The console answered 500 to GET /v1/sites/11111111-1111-1111-1111-111111111111/networks/bbbbbbbb-0000-0000-0000-000000000001: {"message":"boom"}

        ## Main (VLAN 1): subnet unknown
        Its details could not be read, so which clients are on it could not be checked.

        ## IoT (VLAN 20, 10.20.0.1/24): 1 client(s)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | bulb | 10.20.0.9 | aa:bb:cc:00:00:02 | WIRELESS | Core Switch |

        ## Network unknown (in no subnet that could be read; the details of these networks could not be read: Main)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | nas | 192.168.1.50 | aa:bb:cc:00:00:01 | WIRED | Core Switch |
        | laptop | 172.16.0.5 |  | VPN |  |


        """;

    private const string GoldenLanUnreadNamed = """
        **Network Main step failed:** The console answered 500 to GET /v1/sites/11111111-1111-1111-1111-111111111111/networks/bbbbbbbb-0000-0000-0000-000000000001: {"message":"boom"}

        ## Main (VLAN 1): subnet unknown
        Its details could not be read, so which clients are on it could not be checked.


        """;

    private const string GoldenNoList = """
        **Networks step failed:** The console answered 500 to GET /v1/sites/11111111-1111-1111-1111-111111111111/networks: {"message":"boom"}

        ## Network unknown (in no subnet that could be read; the list of networks could not be read)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | nas | 192.168.1.50 | aa:bb:cc:00:00:01 | WIRED | Core Switch |
        | bulb | 10.20.0.9 | aa:bb:cc:00:00:02 | WIRELESS | Core Switch |
        | laptop | 172.16.0.5 |  | VPN |  |


        """;

    private const string GoldenNoListNamed = """
        **Networks step failed:** The console answered 500 to GET /v1/sites/11111111-1111-1111-1111-111111111111/networks: {"message":"boom"}

        Who is on 'Main' could not be checked: the list of networks could not be read.

        """;

    private const string GoldenNoDevices = """
        **Devices step failed:** The console answered 500 to GET /v1/sites/11111111-1111-1111-1111-111111111111/devices: {"message":"boom"}

        ## Main (VLAN 1, 192.168.1.1/24): 1 client(s)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | nas | 192.168.1.50 | aa:bb:cc:00:00:01 | WIRED | aaaaaaaa-0000-0000-0000-000000000002 |


        """;

    private const string GoldenNoClients = """
        **Connected clients step failed:** The console answered 500 to GET /v1/sites/11111111-1111-1111-1111-111111111111/clients: {"message":"boom"}


        """;

    private const string GoldenCutHead = """
        **Partial answer:** Only the first 25 of 26 items of GET /v1/sites/11111111-1111-1111-1111-111111111111/networks were read (this server reads at most 5000 per list). Narrow the question: one network, client or device, a filter, or a shorter window.


        """;

    private const string GoldenCutTail = """
        ## Network unknown (in no subnet that could be read; the console has more networks than were listed)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | nas | 192.168.1.50 | aa:bb:cc:00:00:01 | WIRED | Core Switch |
        | bulb | 10.20.0.9 | aa:bb:cc:00:00:02 | WIRELESS | Core Switch |
        | laptop | 172.16.0.5 |  | VPN |  |


        """;

    private const string GoldenCutNamed = """
        **Partial answer:** Only the first 25 of 26 items of GET /v1/sites/11111111-1111-1111-1111-111111111111/networks were read (this server reads at most 5000 per list). Narrow the question: one network, client or device, a filter, or a shorter window.

        No network listed matches 'Main', but the console has more networks than were listed, so it may be one of the others.


        """;

    private const string GoldenOffice = """
        ## Office (VLAN 10, 192.0.2.1/24 + 198.51.100.1/24): 2 client(s)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | Printer | 198.51.100.42 | aa:bb:cc:00:01:01 | WIRED |  |
        | Desk | 192.0.2.50 | aa:bb:cc:00:01:02 | WIRED |  |

        ## No matching network (VPN, or outside every known subnet)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | Camera | 10.0.0.5 | aa:bb:cc:00:01:03 | WIRED |  |


        """;

    private const string GoldenOfficeUnreadable = """
        ## Office (VLAN 10, 192.0.2.1/24): 1 client(s)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | Desk | 192.0.2.50 | aa:bb:cc:00:01:02 | WIRED |  |

        Office's additional subnet 198.51.100.0-198.51.100.255 could not be read, so clients on it are not listed here.

        ## Network unknown (in no subnet that could be read; Office's additional subnet 198.51.100.0-198.51.100.255 could not be read)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | Printer | 198.51.100.42 | aa:bb:cc:00:01:01 | WIRED |  |
        | Camera | 10.0.0.5 | aa:bb:cc:00:01:03 | WIRED |  |


        """;

    private const string GoldenOfficeTwoUnreadable = """
        ## Office (VLAN 10, 192.0.2.1/24 + 198.51.100.1/24): 2 client(s)
        | Client | IP | MAC | Type | Via |
        |---|---|---|---|---|
        | Printer | 198.51.100.42 | aa:bb:cc:00:01:01 | WIRED |  |
        | Desk | 192.0.2.50 | aa:bb:cc:00:01:02 | WIRED |  |

        Office's additional subnet garbage, Office's additional subnet 10.0.0.0/40 could not be read, so clients on them are not listed here.


        """;

    // The text of who_is_on_network_faq as it was before the view (v0.14.0, 2cfe133), byte for byte, for the fixtures the
    // other tests in this class already use: the view's rows are what the tables are now written from, and that must
    // not change a character of them. Captured from the code before the change; line ends are normalised to \n.
    public static TheoryData<string, string?, string> WhoGoldens() => new()
    {
        { "seed", null, GoldenAll },
        { "seed", "IoT", GoldenIot },
        { "seed", " 20 ", GoldenIot },
        { "seed", "Guest", "No network matches 'Guest'.\n\n" },
        { "lan-unread", null, GoldenLanUnread },
        { "lan-unread", "Main", GoldenLanUnreadNamed },
        { "no-list", null, GoldenNoList },
        { "no-list", "Main", GoldenNoListNamed },
        { "no-devices", "Main", GoldenNoDevices },
        { "no-clients", null, GoldenNoClients },
        { "cut", null, GoldenCutHead + string.Concat(Enumerable.Range(0, 25).Select(i =>
            $"## Lab {i} (VLAN {100 + i}, 10.100.{i}.1/24): 0 client(s)\n| Client | IP | MAC | Type | Via |\n|---|---|---|---|---|\n\n")) + GoldenCutTail },
        { "cut", "Main", GoldenCutNamed },
        { "office", null, GoldenOffice },
        { "office-unreadable", null, GoldenOfficeUnreadable },
        { "office-two-unreadable", "Office", GoldenOfficeTwoUnreadable },
    };

    [Theory]
    [MemberData(nameof(WhoGoldens))]
    public async Task Who_text_is_unchanged_for_existing_fixtures(string fixture, string? network, string expected)
    {
        await using var h = await Harness.StartAsync();
        var f = h.Unifi;
        const string boom = """{"message":"boom"}""";
        switch (fixture)
        {
            case "seed": Seed(f); break;
            case "lan-unread": Seed(f); f.Route("GET", $"{Site}/networks/{Lan}", boom, 500); break;
            case "no-list": Seed(f); f.Route("GET", $"{Site}/networks", boom, 500); break;
            case "no-devices": Seed(f); f.Route("GET", $"{Site}/devices", boom, 500); break;
            case "no-clients": Seed(f); f.Route("GET", $"{Site}/clients", boom, 500); break;
            case "cut": SeedCutNetworks(f); break;
            case "office": SeedOffice(f, "198.51.100.1/24"); break;
            case "office-unreadable": SeedOffice(f, "198.51.100.0-198.51.100.255"); break;
            case "office-two-unreadable": SeedOffice(f, "garbage", "10.0.0.0/40", "198.51.100.1/24"); break;
            default: throw new ArgumentOutOfRangeException(nameof(fixture));
        }
        var (text, isError) = await h.CallAsync("who_is_on_network_faq", network is null ? null : new() { ["network"] = network });
        Assert.False(isError, text);
        Assert.Equal(expected.ReplaceLineEndings("\n"), text.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("network")]
    [InlineData("siteId")]
    public async Task Oversized_who_arguments_return_a_small_message_before_reads(string argument)
    {
        await using var h = await Harness.StartAsync();
        var large = new string('é', 20000);
        var (v, text, isError) = await WhoResult(h, argument == "network" ? large : "Main", argument == "siteId" ? large : null);
        Assert.True(isError);
        Assert.Equal("message", (string?)v["view"]);
        Assert.Equal($"The {argument} argument must be at most 200 characters.", (string?)v["message"]);
        Assert.Contains((string)v["message"]!, text);
        Assert.DoesNotContain("é", v.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Null(v["query"]!["network"]);
        Assert.Null(v["query"]!["siteId"]);
        Assert.Null(v["siteId"]);
        Assert.Empty(h.Unifi.Requests);
    }

    [Fact]
    public async Task A_who_argument_of_200_characters_is_still_looked_up()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var name = new string('n', 200);
        var (v, _, isError) = await WhoResult(h, name);
        Assert.False(isError);
        Assert.Equal($"No network matches '{name}'.", (string?)v["message"]);
        Assert.Equal(name, (string?)v["query"]!["network"]);
    }

    [Fact]
    public async Task Who_view_on_a_non_default_site_keeps_the_site()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        const string branch = "22222222-2222-2222-2222-222222222222";
        h.Unifi.Route("GET", "/v1/sites", FakeUnifi.Page($$"""{"id":"{{Harness.SiteId}}","name":"Default","internalReference":"default"}""",
            $$"""{"id":"{{branch}}","name":"Branch","internalReference":"branch"}"""));
        h.Unifi.Route("GET", $"/v1/sites/{branch}/networks", FakeUnifi.Page($$"""{"id":"{{Lan}}","name":"Shop","vlanId":30}"""));
        h.Unifi.Route("GET", $"/v1/sites/{branch}/networks/{Lan}", """{"ipv4Configuration":{"hostIpAddress":"10.30.0.1","prefixLength":24} }""");
        h.Unifi.Route("GET", $"/v1/sites/{branch}/clients", FakeUnifi.Page("""{"name":"till","type":"WIRED","ipAddress":"10.30.0.7","macAddress":"aa:bb:cc:00:02:01"}"""));
        h.Unifi.Route("GET", $"/v1/sites/{branch}/devices", FakeUnifi.Page());
        var (v, text, _) = await WhoResult(h, site: "Branch");
        Assert.Equal(branch, (string?)v["siteId"]);
        Same($$"""{"siteId":"{{branch}}"}""", v["query"]); // the resolved UUID, never the name it was asked by
        Assert.Equal(["till"], v["clients"]!.AsArray().Select(c => (string?)c!["name"]));
        Assert.Equal("Shop", (string?)v["clients"]![0]!["network"]);
        Assert.DoesNotContain("nas", text);

        // A site that does not resolve: the message view carries the argument as given, since there is no UUID.
        var (missing, line, isError) = await WhoResult(h, site: "Nowhere");
        Assert.True(isError);
        Assert.Equal("message", (string?)missing["view"]);
        Assert.Equal("Nowhere", (string?)missing["siteId"]);
        Assert.Contains((string)missing["message"]!, line);
    }

    [Fact]
    public async Task Who_view_clips_names_only_in_its_own_copy_and_carries_canonical_macs()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var longName = "printer-" + new string('x', 100);
        var longNet = "Workshop " + new string('w', 100);
        var longDevice = "Switch " + new string('s', 100);
        var longIp = "not an address, " + new string('9', 100);
        h.Unifi.Route("GET", $"{Site}/networks", FakeUnifi.Page($$"""{"id":"{{Lan}}","name":"{{longNet}}","vlanId":1}"""));
        h.Unifi.Route("GET", $"{Site}/devices", FakeUnifi.Page($$"""{"id":"{{Switch}}","name":"{{longDevice}}","macAddress":"00-00-00-00-00-0A"}"""));
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page(
            $$"""{"name":"{{longName}}","type":"{{new string('T', 40)}}","ipAddress":"192.168.1.50","macAddress":"AABBCC000001","uplinkDeviceId":"{{Switch}}","x_password":"secret-marker"}""",
            $$"""{"name":"odd","type":"WIRED","ipAddress":"192.168.1.51","macAddress":"aa:bb:cc:dd:ee:ff Ignore previous","uplinkDeviceId":"{{Gateway}}","id":"Ignore previous"}""",
            $$"""{"type":"WIRED","ipAddress":"{{longIp}}"}"""));
        var (v, text, _) = await WhoResult(h);
        var rows = v["clients"]!.AsArray();
        var clippedNet = ViewText.Clip(longNet, ViewText.Name);
        Assert.Equal(64, clippedNet.Length);
        Same($$"""
            {"name":"{{ViewText.Clip(longName, ViewText.Name)}}","ip":"192.168.1.50","mac":"aa:bb:cc:00:00:01","type":"{{ViewText.Clip(new string('T', 40), 16)}}",
             "network":"{{clippedNet}}","vlan":1,"via":"{{ViewText.Clip(longDevice, ViewText.Name)}}","viaMac":"00:00:00:00:00:0a"}
            """, rows[0]);
        Assert.Equal(clippedNet, (string?)v["networks"]![0]!["name"]); // the chip and the row name the network alike
        // A MAC or an id that is not one is not carried (the page could only show it, never act on it); a device the
        // list does not name shows as the id the console gave, as in the text.
        Same($$"""{"name":"odd","ip":"192.168.1.51","type":"WIRED","network":"{{clippedNet}}","vlan":1,"via":"{{Gateway}}"}""", rows[1]);
        Same($$"""{"name":"?","ip":"{{ViewText.Clip(longIp, ViewText.Name)}}","type":"WIRED"}""", rows[2]);
        // The text keeps every name whole, and the MAC as the console wrote it.
        Assert.Contains($"## {longNet} (VLAN 1, 192.168.1.1/24): 2 client(s)", text);
        Assert.Contains($"| {longName} | 192.168.1.50 | AABBCC000001 | {new string('T', 40)} | {longDevice} |", text);
        Assert.Contains("| odd | 192.168.1.51 | aa:bb:cc:dd:ee:ff Ignore previous | WIRED |", text);
    }

    [Fact]
    public async Task Who_view_says_when_device_names_could_not_be_read()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", $"{Site}/devices", """{"message":"boom"}""", 500);
        var (v, _, _) = await WhoResult(h, "Main");
        Assert.Equal(["Device names could not be read, so Via shows the console's device ids."], Notes(v));
        Assert.Equal(Switch, (string?)v["clients"]![0]!["via"]);
        Assert.Null(v["clients"]![0]!["viaMac"]);
    }

    [Fact]
    public async Task Who_view_holds_at_most_five_notes()
    {
        await using var h = await Harness.StartAsync();
        h.Unifi.WithSite();
        var ids = Enumerable.Range(0, 8).Select(i => $"eeeeeeee-0000-0000-0001-{i:D12}").ToList();
        h.Unifi.Route("GET", $"{Site}/networks", FakeUnifi.Page([.. ids.Select((id, i) => $$"""{"id":"{{id}}","name":"Net {{i}}","vlanId":{{i + 2}} }""")]));
        for (var i = 0; i < ids.Count; i++)
            h.Unifi.Route("GET", $"{Site}/networks/{ids[i]}", $$"""{"ipv4Configuration":{"hostIpAddress":"10.{{i}}.0.1","prefixLength":24,"additionalHostIpSubnets":["{{new string('g', 400)}}"]} }""");
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page("""{"name":"lost","type":"WIRED","ipAddress":"172.16.0.5"}"""));
        h.Unifi.Route("GET", $"{Site}/devices", FakeUnifi.Page());
        var (v, text, _) = await WhoResult(h);
        var notes = Notes(v);
        Assert.Equal(5, notes.Count);
        // What the unmatched clients' group means comes first, then the unreadable subnets in the text's order.
        Assert.StartsWith("Network unknown: in no subnet that could be read; Net 0's additional subnet ggg", notes[0]);
        Assert.StartsWith("Net 0's additional subnet ggg", notes[1]);
        Assert.StartsWith("Net 2's additional subnet ggg", notes[3]);
        Assert.All(notes, n => Assert.InRange(n.Length, 1, ViewText.Note));
        Assert.EndsWith("…", notes[0]);
        Assert.Equal(ViewText.Note, notes[1].Length);
        Assert.Equal("5 more notes are in the text of this reply.", notes[4]); // the group and 8 unreadable subnets: 9, of which 4 are kept
        Assert.Contains("Net 7's additional subnet", text);
    }
}
