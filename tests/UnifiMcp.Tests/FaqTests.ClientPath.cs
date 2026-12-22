using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace UnifiMcp.Tests;

public partial class FaqTests
{
    private const string Internal = "/proxy/network/api/s/default/stat/";
    private const string InternalDevices = """
        {"data":[{"name":"Core Switch","mac":"aa:00:00:00:00:ff","port_table":[]},
          {"name":"Different internal name","mac":"00:00:00:00:00:02","uplink":{"type":"wire","uplink_remote_port":4,"uplink_mac":"00:00:00:00:00:01"}},
          {"name":"Gateway","mac":"00:00:00:00:00:01","port_table":[{"port_idx":4,"up":true,"speed":100,"full_duplex":false,"rx_errors":3}],"x_authkey":"secret-marker","category":"PRIVATE_CUSTOMER"}],"meta":{"rc":"ok"}}
        """;

    private static async Task<(JsonNode View, string Text)> PathResult(Harness h, string client, string? site = null)
    {
        var (_, wire) = await h.CallOnWireAsync("client_path_faq", new() { ["client"] = client, ["siteId"] = site });
        Assert.InRange(wire.Length, 1, Answer.ResultBudget); // the whole JSON-RPC response, as the client receives it
        Assert.DoesNotContain("secret-marker", wire);
        var answer = JsonNode.Parse(wire)!["result"]!;
        Assert.Null(answer["structuredContent"]);
        var view = Assert.IsType<JsonObject>(answer["_meta"]?[ViewResources.ViewMetaKey]);
        Assert.NotNull(view["builtAt"]);
        Assert.True((long)view["seq"]! > 0);
        return (view, (string)answer["content"]![0]!["text"]!);
    }

    [Fact]
    public async Task Client_path_view_joins_hops_by_official_list_mac_and_names_the_same_weakest_link_as_the_faceplate()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", Internal + "sta", NasStation);
        h.Unifi.Route("GET", Internal + "device", InternalDevices);
        var (v, text) = await PathResult(h, "nas");
        Assert.Equal("path", (string?)v["view"]);
        var hops = v["hops"]!.AsArray();
        Assert.Equal(["Core Switch", "UDM"], hops.Select(x => (string?)x!["name"]));
        Assert.All(hops, x => Assert.True((bool)x!["joined"]!));
        Assert.Equal(7, (int)hops[0]!["inPort"]!);
        Assert.Equal(4, (int)hops[1]!["inPort"]!);
        var link = hops[0]!["uplink"]!;
        Assert.Equal(100, (int)link["speedMbps"]!);
        Assert.Equal(3, (int)link["rxErrors"]!);
        Assert.Null(link["txErrors"]);
        Assert.Equal(1, (int)v["weakest"]!["link"]!);
        Assert.Contains((string)v["weakest"]!["reason"]!, text);
        Assert.Contains("100 Mb half", text);
        Assert.Contains("Core Switch", text);
        Assert.Contains("UDM", text);
        Assert.Matches(@"UDM[^\n]*—", text);
        Assert.Matches(@"\| 100 Mb half duplex \([^)\n]*errors[^)\n]*\) \|", text);
        Assert.DoesNotMatch(@"\([^)]*half duplex[^)]*\)", (string)v["weakest"]!["reason"]!);
        var device = await h.CallRawAsync("device_diagnostics_faq", new() { ["device"] = "00:00:00:00:00:01", ["port"] = 4 });
        var faceplate = device.Meta![ViewResources.ViewMetaKey]!;
        Assert.Equal("100 Mb", (string?)faceplate["portSpeedLabel"]);
        var flags = faceplate["device"]!["ports"]![0]!["flags"];
        Assert.True(JsonNode.DeepEquals(flags, link["flags"]));
        Assert.Contains("half duplex", link["flags"]!.ToJsonString());
        Assert.Equal(new[] { "errors", "flapping", "half duplex", "slow link", "weak signal" }, v["tokens"]!["flag"]!.AsArray().Select(f => (string)f!).Order());
    }

    [Fact]
    public async Task A_station_failure_adds_only_one_failure_and_keeps_the_official_connection()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var (v, text) = await PathResult(h, "bulb");
        Assert.Single(text.Split("step failed:").Skip(1));
        Assert.Contains("No link measurements were reported", text);
        Assert.Equal("No link measurements were reported.", (string?)v["linkSummary"]);
        Assert.Contains("Wi-Fi", text);
        Assert.Equal("wifi", (string?)v["client"]!["connection"]);
        Assert.False((bool)v["hops"]![0]!["joined"]!);
        Assert.Null(v["hops"]![0]!["uplink"]);
        Assert.Contains("did not report", (string?)v["note"]);
    }

    [Theory]
    [InlineData("TELEPORT", "vpn", "VPN or Teleport")]
    [InlineData("VPN", "vpn", "VPN or Teleport")]
    [InlineData("WIRED", "unknown", "The console reports no uplink device")]
    public async Task Clients_without_uplinks_keep_their_distinct_cases(string type, string connection, string wording)
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page($$"""{"id":"{{Lan}}","type":"{{type}}","name":"test"}"""));
        var (v, text) = await PathResult(h, Lan);
        Assert.Equal(connection, (string?)v["client"]!["connection"]);
        Assert.Null(v["client"]!["mac"]);
        Assert.Empty(v["hops"]!.AsArray());
        Assert.Contains(wording, (string?)v["note"]);
        Assert.Contains(wording, text);
    }

    [Fact]
    public async Task Client_path_view_marks_a_failed_detail_and_a_missing_join()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", Internal + "sta", NasStation);
        h.Unifi.Route("GET", Internal + "device", InternalDevices);
        h.Unifi.Route("GET", $"{Site}/devices", FakeUnifi.Page());
        h.Unifi.Route("GET", $"{Site}/devices/{Gateway}", "{}", 503);
        var (v, _) = await PathResult(h, "nas");
        Assert.False((bool)v["complete"]!);
        Assert.False((bool)v["hops"]![0]!["joined"]!);
        Assert.Null(v["hops"]![0]!["uplink"]);
        Assert.True((bool)v["hops"]![1]!["unknown"]!);
    }

    [Fact]
    public async Task Wifi_client_has_station_band_channel_and_signal()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", Internal + "sta", """{"meta":{"rc":"ok"},"data":[{"mac":"aa:bb:cc:00:00:02","is_wired":false,"radio":"na","channel":36,"signal":-78}]}""");
        h.Unifi.Route("GET", Internal + "device", InternalDevices);
        var (v, _) = await PathResult(h, "bulb");
        Assert.Equal("5 GHz", (string?)v["client"]!["band"]);
        Assert.Equal(36, (int)v["client"]!["channel"]!);
        Assert.Equal(-78, (int)v["client"]!["link"]!["signalDbm"]!);
        Assert.Equal("weak signal", (string?)v["client"]!["link"]!["flags"]![0]);
    }

    [Theory]
    [InlineData("00:00:00:00:00:01", true)] [InlineData("aa:00:00:00:00:99", false)]
    public async Task Wireless_uplink_requires_the_same_parent_and_stops_at_the_gateway(string parentMac, bool sameParent)
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", Internal + "sta", NasStation);
        h.Unifi.Route("GET", Internal + "device", $$"""
            {"meta":{"rc":"ok"},"data":[{"mac":"00:00:00:00:00:02","uplink":{"type":"wireless","signal":-79,"uplink_mac":"{{parentMac}}"} },
              {"mac":"00:00:00:00:00:01","type":"udm"}]}
            """);
        h.Unifi.Route("GET", $"{Site}/devices/{Gateway}", $$"""{"id":"{{Gateway}}","name":"UDM","uplink":{"deviceId":"{{Lan}}"} }""");
        var (v, _) = await PathResult(h, "nas");
        Assert.True((bool)v["complete"]!);
        Assert.Equal(2, v["hops"]!.AsArray().Count);
        Assert.DoesNotContain(h.Unifi.Requests, r => r.Path == $"{Site}/devices/{Lan}");
        if (sameParent)
        {
            Assert.Equal(-79, (int)v["hops"]![0]!["uplink"]!["signalDbm"]!);
            Assert.Equal("weak signal", (string?)v["hops"]![0]!["uplink"]!["flags"]![0]);
            Assert.Equal(1, (int)v["weakest"]!["link"]!);
            Assert.Null(v["hops"]![1]!["inPort"]);
        }
        else
        {
            Assert.Null(v["hops"]![0]!["uplink"]);
            Assert.Null(v["weakest"]);
        }
    }

    [Fact]
    public async Task An_exact_candidate_id_wins_over_a_name_containing_it()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page($$"""{"id":"{{Lan}}","type":"VPN","name":"Selected"}""",
            $$"""{"id":"{{Iot}}","type":"VPN","name":"See {{Lan}}"}"""));
        var (v, _) = await PathResult(h, Lan);
        Assert.Equal(Lan, (string?)v["client"]!["id"]);
    }

    [Fact]
    public async Task Several_matches_on_a_second_site_keep_ids_total_and_site_under_budget()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        const string branch = "22222222-2222-2222-2222-222222222222";
        h.Unifi.Route("GET", "/v1/sites", FakeUnifi.Page($$"""{"id":"{{Harness.SiteId}}","name":"Default","internalReference":"default"}""",
            $$"""{"id":"{{branch}}","name":"Branch","internalReference":"branch"}"""));
        var name = "branch" + new string('<', 2100);
        h.Unifi.Route("GET", $"/v1/sites/{branch}/clients", FakeUnifi.Page(Enumerable.Range(0, 40)
            .Select(i => $$"""{"name":"{{name}}","id":"aaaaaaaa-0000-0000-0000-{{i:D12}}","macAddress":"AA-BB-CC-00-00-{{i:X2}}"}""").ToArray()));
        var (v, text) = await PathResult(h, "branch", "Branch");
        Assert.Equal(branch, (string?)v["siteId"]);
        Assert.Equal(branch, (string?)v["query"]!["siteId"]);
        Assert.Equal("branch", (string?)v["query"]!["client"]);
        Assert.Equal(40, (int)v["total"]!);
        Assert.InRange(v["candidates"]!.AsArray().Count, 10, 20);
        Assert.All(v["candidates"]!.AsArray(), c => Assert.True(Guid.TryParse((string?)c!["id"], out _)));
        Assert.All(v["candidates"]!.AsArray(), c => Assert.Matches("^[0-9a-f]{2}(:[0-9a-f]{2}){5}$", (string?)c!["mac"]));
        Assert.StartsWith($"This view has {v["candidates"]!.AsArray().Count} of 40 matching clients.", (string?)v["note"]);
        Assert.Contains((string)v["note"]!, text);
        var (missing, line) = await PathResult(h, "absent", "Branch");
        Assert.Contains((string)missing["message"]!, line);
    }

    [Theory]
    [InlineData(2, true)] [InlineData(11, false)]
    public async Task Cycle_and_ten_hop_limit_stop_the_walk_and_keep_a_usable_path(int length, bool cycle)
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var name = new string('<', 4100);
        string Id(int i) => i == 0 ? Switch : $"aaaaaaaa-0000-0000-0001-{i:D12}";
        for (int i = 0; i < length; i++)
            h.Unifi.Route("GET", $"{Site}/devices/{Id(i)}", $$"""{"id":"{{Id(i)}}","name":"{{name}}","uplink":{"deviceId":"{{(cycle && i == length - 1 ? Switch.ToUpperInvariant() : Id(i + 1))}}"} }""");
        var (v, text) = await PathResult(h, "nas");
        Assert.Equal("path", (string?)v["view"]);
        Assert.False((bool)v["complete"]!);
        Assert.Equal(Math.Min(10, length), v["hops"]!.AsArray().Count);
        Assert.Contains((string)v["note"]!, text);
    }

    [Theory]
    [InlineData("client")]
    [InlineData("siteId")]
    public async Task Oversized_path_arguments_return_a_small_message_before_reads(string argument)
    {
        await using var h = await Harness.StartAsync();
        var large = new string('é', 20000);
        var (v, text) = await PathResult(h, argument == "client" ? large : "nas", argument == "siteId" ? large : null);
        Assert.Equal("message", (string?)v["view"]);
        Assert.Contains($"{argument} argument must be at most 200 characters", text);
        Assert.Contains((string)v["message"]!, text);
        Assert.Null(v["query"]!["client"]);
        Assert.Null(v["query"]!["siteId"]);
        Assert.Empty(h.Unifi.Requests);
    }

    [Theory]
    [InlineData("00:00:00:00:00:02", 100, true)]
    [InlineData("00:00:00:00:00:02", 1000, false)]
    [InlineData("00:00:00:00:00:99", 100, false)]
    public async Task Client_link_uses_only_the_matching_station_switch_and_speed(string stationSwitch, int speed, bool matchesPort)
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        var name = "nas" + new string('x', 350);
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page($$"""{"name":"{{name}}","type":"WIRED","macAddress":"AABBCC000001","uplinkDeviceId":"{{Switch}}"}"""));
        h.Unifi.Route("GET", Internal + "sta", $$"""
            {"meta":{"rc":"ok"},"data":[{"mac":"aa:bb:cc:00:00:99","sw_port":99},
              {"mac":"aa:bb:cc:00:00:01","is_wired":true,"sw_mac":"{{stationSwitch}}","sw_port":7,"wired_rate_mbps":{{speed}}}]}
            """);
        h.Unifi.Route("GET", Internal + "device", """
            {"meta":{"rc":"ok"},"data":[{"mac":"00:00:00:00:00:02","port_table":[{"port_idx":7,"up":true,"speed":100,"full_duplex":false,"rx_errors":9}]}]}
            """);
        var (v, text) = await PathResult(h, "aa:bb:cc:00:00:01");
        var client = v["client"]!;
        Assert.Equal(ViewText.Clip(name, ViewText.Name), (string?)client["name"]);
        if (stationSwitch.EndsWith("99"))
        {
            Assert.Null(client["link"]);
            Assert.Null(v["hops"]![0]!["inPort"]);
            Assert.Contains("another device", text);
            Assert.Contains("another device", (string?)v["note"]);
            return;
        }
        Assert.Equal(7, (int)v["hops"]![0]!["inPort"]!);
        Assert.Equal(speed, (int)client["link"]!["speedMbps"]!);
        if (matchesPort)
        {
            var device = await h.CallRawAsync("device_diagnostics_faq", new() { ["device"] = stationSwitch, ["port"] = 7 });
            var flags = device.Meta![ViewResources.ViewMetaKey]!["device"]!["ports"]![0]!["flags"];
            Assert.True(JsonNode.DeepEquals(flags, client["link"]!["flags"]));
            Assert.Equal(0, (int)v["weakest"]!["link"]!);
            Assert.Equal(ViewText.Note, ((string)v["weakest"]!["reason"]!).Length);
            // The answer's own sentence names the client as its prose shows names: one line, cut.
            Assert.Contains($" between {ConsoleJson.Shown(name)} and ", text);
            Assert.DoesNotContain(name, text[text.IndexOf("**Weakest link:**", StringComparison.Ordinal)..]);
        }
        else
        {
            Assert.Empty(client["link"]!["flags"]!.AsArray());
            Assert.Null(client["link"]!["rxErrors"]);
            Assert.Null(v["weakest"]);
            Assert.Contains("1 reported link", text);
        }
    }

    [Theory]
    [InlineData("aa:bb:cc:00:00:01")] [InlineData("not-a-mac")]
    public async Task A_path_to_the_gateway_is_complete_without_the_internal_api(string clientMac)
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page($$"""{"name":"nas","type":"WIRED","macAddress":"{{clientMac}}","uplinkDeviceId":"{{Switch}}"}"""));
        var (v, text) = await PathResult(h, "nas");
        Assert.True((bool)v["complete"]!);
        Assert.DoesNotContain("no uplink", text);
    }

    [Fact]
    public async Task A_path_that_ends_before_a_gateway_is_not_called_complete()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", $"{Site}/devices/{Switch}", $$"""{"id":"{{Switch}}","name":"Core Switch"}""");
        var (v, text) = await PathResult(h, "nas");
        Assert.Single(v["hops"]!.AsArray());
        Assert.False((bool)v["complete"]!);
        Assert.Contains("no uplink", (string?)v["note"]);
        Assert.Contains("no uplink", text);
        Assert.DoesNotMatch(@"Core Switch[^\n]*—", text);
    }

    [Theory]
    [InlineData("00:00:00:00:00:02", false)] [InlineData("00:00:00:00:00:99", true)]
    public async Task A_roamed_clients_signal_is_not_put_on_the_old_access_point(string accessPoint, bool roamed)
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", Internal + "sta", $$"""{"meta":{"rc":"ok"},"data":[{"mac":"aa:bb:cc:00:00:02","is_wired":false,"ap_mac":"{{accessPoint}}","last_uplink_name":"New AP","radio":"na","channel":36,"signal":-78}]}""");
        h.Unifi.Route("GET", Internal + "device", """{"meta":{"rc":"ok"},"data":[]}""");
        var (v, text) = await PathResult(h, "bulb");
        var client = v["client"]!;
        Assert.Equal("wifi", (string?)client["connection"]);
        Assert.Equal(roamed, client["link"] is null);
        Assert.Equal(roamed, client["band"] is null);
        Assert.Equal(roamed, client["channel"] is null);
        Assert.Equal(roamed, !text.Contains("Signal -78 dBm between bulb and Core Switch"));
        Assert.Equal(roamed, text.Contains("another device (New AP)"));
        Assert.Equal(roamed, ((string?)v["note"] ?? "").Contains("Its signal on this path is unknown."));
    }

    [Theory]
    [InlineData("true", true)] [InlineData("false", false)]
    public async Task A_port_reported_down_lends_no_errors_to_a_connected_client(string up, bool errors)
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", Internal + "sta", NasStation);
        h.Unifi.Route("GET", Internal + "device", $$"""{"meta":{"rc":"ok"},"data":[{"mac":"00:00:00:00:00:02","port_table":[{"port_idx":7,"up":{{up}},"speed":1000,"rx_errors":9}]}]}""");
        var (v, _) = await PathResult(h, "nas");
        Assert.Equal(1000, (int)v["client"]!["link"]!["speedMbps"]!);
        Assert.Equal(errors, v["client"]!["link"]!["rxErrors"] is not null);
        Assert.Equal(errors, v["weakest"] is not null);
    }

    [Fact]
    public async Task A_port_without_its_devices_mac_is_not_put_on_a_hop()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", Internal + "sta", NasStation.Replace("\"sw_mac\":\"00:00:00:00:00:02\",", ""));
        h.Unifi.Route("GET", Internal + "device", InternalDevices.Replace(",\"uplink_mac\":\"00:00:00:00:00:01\"", ""));
        var (v, text) = await PathResult(h, "nas");
        Assert.Null(v["hops"]![0]!["inPort"]);
        Assert.Null(v["hops"]![1]!["inPort"]);
        Assert.Null(v["hops"]![0]!["uplink"]);
        Assert.Equal(1000, (int)v["client"]!["link"]!["speedMbps"]!); // the client's own reading
        Assert.Contains("plugged into Core Switch port 7", text); // the record names its switch itself
    }

    [Theory]
    [InlineData("00:00:00:00:00:02", false)] [InlineData("00:00:00:00:00:99", true)]
    public async Task Without_the_device_list_the_details_still_identify_each_hop(string stationSwitch, bool elsewhere)
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", $"{Site}/devices", "{}", 503);
        h.Unifi.Route("GET", $"{Site}/devices/{Switch}", $$"""{"id":"{{Switch}}","name":"Core Switch","macAddress":"00:00:00:00:00:02","uplink":{"deviceId":"{{Gateway}}"} }""");
        h.Unifi.Route("GET", $"{Site}/devices/{Gateway}", $$"""{"id":"{{Gateway}}","name":"UDM","macAddress":"00:00:00:00:00:01"}""");
        h.Unifi.Route("GET", Internal + "sta", NasStation.Replace("00:00:00:00:00:02", stationSwitch));
        h.Unifi.Route("GET", Internal + "device", InternalDevices.Replace("\"name\":\"Gateway\"", "\"name\":\"Gateway\",\"type\":\"udm\""));
        var (v, text) = await PathResult(h, "nas");
        Assert.True((bool)v["complete"]!, text);
        Assert.Equal(4, (int)v["hops"]![1]!["inPort"]!);
        Assert.Equal(elsewhere, v["hops"]![0]!["inPort"] is null);
        Assert.Equal(elsewhere, ((string?)v["note"] ?? "").Contains("another device"));
    }

    [Fact]
    public async Task Link_data_too_large_to_read_does_not_cost_the_path()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Streamed = true; // no length to refuse it by, so the reads use the budget up
        var pad = new string(' ', 15 * 1024 * 1024); // under the limit for one answer; with the clients, over the call's
        h.Unifi.Route("GET", $"{Site}/clients", FakeUnifi.Page($$"""{"name":"nas","type":"WIRED","macAddress":"aa:bb:cc:00:00:01","uplinkDeviceId":"{{Switch}}"}""") + new string(' ', 4 * 1024 * 1024));
        h.Unifi.Route("GET", Internal + "sta", NasStation + pad);
        h.Unifi.Route("GET", Internal + "device", InternalDevices + pad);
        var (v, text) = await PathResult(h, "nas");
        Assert.Equal(["Core Switch", "UDM"], v["hops"]!.AsArray().Select(x => (string?)x!["name"]));
        Assert.True((bool)v["complete"]!);
        Assert.Contains("**Link speeds step failed:**", text);
    }

    [Fact]
    public async Task First_hop_with_the_wrong_detail_id_has_no_in_port()
    {
        await using var h = await Harness.StartAsync();
        Seed(h.Unifi);
        h.Unifi.Route("GET", Internal + "sta", NasStation);
        h.Unifi.Route("GET", Internal + "device", InternalDevices);
        h.Unifi.Route("GET", $"{Site}/devices/{Switch}", $$"""{"id":"{{Gateway}}","name":"Other device"}""");
        var (v, text) = await PathResult(h, "nas");
        Assert.True((bool)v["hops"]![0]!["unknown"]!);
        Assert.Null(v["hops"]![0]!["inPort"]);
        Assert.DoesNotContain("Other device", text);
    }
}
