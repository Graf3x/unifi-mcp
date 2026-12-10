using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;

namespace UnifiMcp.Tests;

public partial class DiagnosticTests
{
    // An AP whose radios sit on, and just under, every flag threshold, and a second AP on the same 2.4 GHz channel.
    private const string AtticAp = """
        {"_id":"d9","mac":"aa:00:00:00:00:09","type":"uap","model":"U6L","name":"Attic | AP","state":1,"is_access_point":true,
         "radio_table_stats":[
           {"name":"wifi0","radio":"ng","channel":1,"bw":20,"tx_power":10,"num_sta":3,"cu_total":50,"cu_interf":30,"tx_retries_pct":15,"satisfaction":79},
           {"name":"wifi1","radio":"na","channel":44,"bw":40,"tx_power":17,"num_sta":1,"cu_total":49.9,"cu_interf":29.9,"tx_retries_pct":14.9,"satisfaction":80},
           {"name":"wifi2","radio":"6e","channel":37,"satisfaction":-1},
           {"name":"wifi3","radio":"na","channel":149,"bw":80,"num_sta":0,"satisfaction":0}]}
        """;

    private const string LoftAp = """
        {"_id":"d10","mac":"aa:00:00:00:00:0a","type":"uap","model":"U6P","name":"Loft AP","state":1,
         "radio_table_stats":[
           {"name":"wifi0","radio":"ng","channel":1,"bw":20,"tx_power":12,"num_sta":6,"cu_total":64,"cu_interf":12,"tx_retries_pct":8,"satisfaction":91},
           {"name":"wifi1","radio":"na","channel":44,"bw":80,"tx_power":20,"num_sta":2,"cu_total":5,"cu_interf":1,"tx_retries_pct":2,"satisfaction":98}]}
        """;

    private const string Plug = """{"_id":"d5","mac":"aa:00:00:00:00:05","type":"uap","model":"UP1","name":"Desk Plug","state":0,"is_access_point":false}""";
    private const string OnlinePlug = """{"_id":"d6","mac":"aa:00:00:00:00:06","type":"uap","model":"UP1","name":"Shelf Plug","state":1,"is_access_point":false,"radio_table":[]}""";
    private const string Bare = """{"_id":"d7","mac":"aa:00:00:00:00:07","type":"uap","model":"UAP","name":"Old AP","state":0}""";
    private const string Adopting = """{"_id":"d8","mac":"aa:00:00:00:00:08","type":"uap","model":"U7P","name":"New AP","state":0,"is_access_point":true}""";

    /// <summary>The Wi-Fi fixtures the text goldens were captured on.</summary>
    private static void SeedWifi(FakeUnifi f, string fixture)
    {
        const string boom = """{"message":"boom"}""";
        Seed(f);
        switch (fixture)
        {
            case "seed": break;
            case "plugs": f.Route("GET", $"{Classic}/stat/device", Ok(Ap, OfflineAp, Plug, OnlinePlug, Bare, Adopting, Switch, Gateway)); break;
            case "no-neighbours": f.Route("GET", $"{Classic}/stat/rogueap", boom, 500); break;
            case "no-events": f.Route("POST", $"{V2}/system-log/all", boom, 500); break;
            case "no-devices": f.Route("GET", $"{Classic}/stat/device", boom, 500); break;
            case "no-aps": f.Route("GET", $"{Classic}/stat/device", Ok(Switch, Gateway)); break;
            case "boundary":
                f.Route("GET", $"{Classic}/stat/device", Ok(Ap, AtticAp, LoftAp, OfflineAp, Switch, Gateway));
                f.Route("GET", $"{Classic}/stat/rogueap", Ok(
                    """{"bssid":"ee:00:00:00:00:11","essid":"Edge","band":"ng","channel":1,"signal":-80,"ap_mac":"aa:00:00:00:00:09"}""",
                    """{"bssid":"ee:00:00:00:00:11","essid":"Edge","band":"ng","channel":1,"signal":-62,"ap_mac":"aa:00:00:00:00:09"}""",
                    """{"bssid":"ee:00:00:00:00:12","essid":"Quiet","band":"ng","channel":1,"ap_mac":"aa:00:00:00:00:09"}""",
                    """{"bssid":"ee:00:00:00:00:13","essid":"Under","band":"ng","channel":1,"signal":-81,"ap_mac":"aa:00:00:00:00:09"}""",
                    """{"bssid":"ee:00:00:00:00:14","essid":"Loft side","band":"na","channel":44,"signal":-79,"ap_mac":"aa:00:00:00:00:0a"}""",
                    """{"bssid":"ee:00:00:00:00:01","essid":"Neighbour1","band":"ng","channel":6,"signal":-60,"ap_mac":"aa:00:00:00:00:01"}"""));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(fixture));
        }
    }

    private static async Task<(JsonElement View, string Text)> RadiosAsync(Harness h, Dictionary<string, object?>? args = null, bool error = false)
    {
        var (result, wire) = await h.CallOnWireAsync("wifi_health_faq", args);
        Assert.InRange(wire.Length, 1, Answer.ResultBudget); // the whole JSON-RPC response, as the client receives it
        Assert.Equal(error, result.IsError == true);
        Assert.Null(result.StructuredContent);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        var raw = result.Meta!["unifi-network/view"]!.ToJsonString();
        NoSecrets(raw);
        return (JsonDocument.Parse(raw).RootElement, text);
    }

    private static async Task<(JsonElement View, string Text)> RadiosAsync(string fixture)
    {
        await using var h = await Harness.StartAsync();
        SeedWifi(h.Unifi, fixture);
        return await RadiosAsync(h);
    }

    // The radio table's rows as the text wrote them, cell by cell: an escaped bar is part of a name.
    private static List<string[]> TextRadioRows(string text) => text.ReplaceLineEndings("\n").Split('\n')
        .SkipWhile(l => !l.StartsWith("| AP | Band |", StringComparison.Ordinal)).Skip(2).TakeWhile(l => l.StartsWith('|'))
        .Select(l => Regex.Split(l, @"(?<!\\)\|").Skip(1).SkipLast(1).Select(c => c.Trim()).ToArray()).ToList();

    private static List<(JsonElement Ap, JsonElement Radio)> ViewRadios(JsonElement view) =>
        view.GetProperty("aps").EnumerateArray().SelectMany(ap => ap.GetProperty("radios").EnumerateArray().Select(r => (ap, r))).ToList();

    private static string[] Strings(JsonElement list) => list.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static double? Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetDouble() : null;

    [Fact]
    public async Task Radios_view_flags_match_the_text()
    {
        var (view, text) = await RadiosAsync("boundary");
        Assert.Equal("radios", view.GetProperty("view").GetString());
        Assert.Equal(Harness.SiteId, view.GetProperty("siteId").GetString());
        Assert.Equal(Harness.SiteId, view.GetProperty("query").GetProperty("siteId").GetString());
        Assert.Equal(3, view.GetProperty("total").GetInt32());
        var rows = TextRadioRows(text);
        var radios = ViewRadios(view);
        Assert.Equal(8, rows.Count);
        Assert.Equal(rows.Count, radios.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var (ap, r) = radios[i];
            Assert.Equal(rows[i][0].Replace("\\|", "|"), ap.GetProperty("name").GetString());
            Assert.Equal(rows[i][11], string.Join(", ", Strings(r.GetProperty("flags"))));
            Assert.Equal(rows[i][2], r.TryGetProperty("channel", out var ch) ? ch.GetInt64().ToString() : "");
            Assert.Equal(rows[i][9], Number(r, "satisfaction")?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
            Assert.Equal(rows[i][10], $"{r.GetProperty("strongNeighbours").GetInt32()} neighbour(s)");
        }
        // On the threshold is flagged; a tenth under is not; a satisfaction below 0 is no reading at all.
        Assert.Equal(["busy channel", "interference", "high retries", "low satisfaction"], Strings(radios[2].Radio.GetProperty("flags")));
        Assert.Empty(Strings(radios[3].Radio.GetProperty("flags")));
        Assert.False(radios[4].Radio.TryGetProperty("satisfaction", out _));
        Assert.Equal(["low satisfaction"], Strings(radios[5].Radio.GetProperty("flags")));
        Assert.Equal("aa:00:00:00:00:09", radios[2].Ap.GetProperty("mac").GetString());
        Assert.Equal("ng", radios[2].Radio.GetProperty("radio").GetString());
    }

    [Fact]
    public async Task Radios_view_counts_same_channel_aps()
    {
        // A third AP on channel 1, but offline: it is not on the air, so it shares no channel.
        const string OfflineLoft = """
            {"_id":"d11","mac":"aa:00:00:00:00:0b","type":"uap","model":"U6P","name":"Shed AP","state":0,
             "radio_table_stats":[{"radio":"ng","channel":1,"bw":20,"cu_total":90}]}
            """;
        await using var h = await StartAsync();
        h.Unifi.Route("GET", $"{Classic}/stat/device", Ok(Ap, AtticAp, LoftAp.Replace("\"radio_table_stats\":[", "\"radio_table_stats\":[{\"radio\":\"6e\",\"channel\":6,\"bw\":160},{\"radio\":\"na\",\"bw\":80},"),
            OfflineLoft, Switch, Gateway));
        var (view, _) = await RadiosAsync(h);
        int? Same(string apName, string band, long channel) => ViewRadios(view)
            .Where(x => x.Ap.GetProperty("name").GetString() == apName && x.Radio.GetProperty("radio").GetString() == band
                        && x.Radio.GetProperty("channel").GetInt64() == channel)
            .Select(x => x.Radio.TryGetProperty("sameChannel", out var s) ? s.GetInt32() : (int?)null).Single();
        Assert.Equal(1, Same("Attic | AP", "ng", 1));   // Loft AP
        Assert.Equal(1, Same("Loft AP", "ng", 1));      // Attic AP; Shed AP is offline
        Assert.Equal(1, Same("Attic | AP", "na", 44));  // the same channel number on the same band
        Assert.Equal(0, Same("Hall AP", "ng", 6));
        Assert.Equal(0, Same("Attic | AP", "6e", 37));
        Assert.Equal(0, Same("Attic | AP", "na", 149));
        // Channel 6 on 6 GHz is not channel 6 on 2.4 GHz, and a radio with no channel shares none.
        Assert.Equal(0, Same("Hall AP", "na", 36));
        Assert.Equal(0, Same("Loft AP", "6e", 6));
        var noChannel = ViewRadios(view).Single(x => x.Ap.GetProperty("name").GetString() == "Loft AP" && !x.Radio.TryGetProperty("channel", out _)).Radio;
        Assert.False(noChannel.TryGetProperty("sameChannel", out _));
    }

    [Fact]
    public async Task Radios_view_claims_no_shared_channel_without_a_band_or_a_channel()
    {
        // Three APs on channel 11 that leave out the band: the readings cannot say the radios are on one band, so none
        // claims to share its channel. Two that name the band still do, and a band with no channel shares nothing.
        static string Bandless(int i, string radio) => $$"""
            {"_id":"b{{i}}","mac":"aa:00:00:00:00:b{{i}}","type":"uap","model":"U6L","name":"Bandless {{i}}","state":1,
             "radio_table_stats":[{{radio}}]}
            """;
        await using var h = await StartAsync();
        h.Unifi.Route("GET", $"{Classic}/stat/device", Ok(
            Bandless(1, """{"channel":11,"bw":20}"""), Bandless(2, """{"radio":"","channel":11,"bw":20}"""), Bandless(3, """{"radio":" ","channel":11}"""),
            Bandless(4, """{"radio":"ng","channel":11}"""), Bandless(5, """{"radio":"ng","channel":11}"""), Bandless(6, """{"radio":"ng"}"""), Switch, Gateway));
        var (view, _) = await RadiosAsync(h);
        int? Same(int i) => ViewRadios(view).Where(x => x.Ap.GetProperty("name").GetString() == $"Bandless {i}")
            .Select(x => x.Radio.TryGetProperty("sameChannel", out var s) ? s.GetInt32() : (int?)null).Single();
        Assert.Equal([null, null, null, 1, 1, null], Enumerable.Range(1, 6).Select(Same));
    }

    [Fact]
    public async Task Radios_view_keeps_an_unknown_event_total_unknown()
    {
        // A console that leaves out total_element_count: the view says nothing of a total, and the text keeps its zero.
        await using var h = await StartAsync();
        h.Unifi.Route("POST", $"{V2}/system-log/all", $$"""{"data":[{{Roam}},{{Threat}}],"page_number":0}""");
        var (view, text) = await RadiosAsync(h);
        Assert.Equal(2, view.GetProperty("events").GetArrayLength());
        Assert.False(view.TryGetProperty("eventTotal", out _));
        Assert.Contains("## Channel changes and radar, last 24 h (0)" + Environment.NewLine, text);

        var (counted, countedText) = await RadiosAsync("seed");
        Assert.Equal(3, counted.GetProperty("eventTotal").GetInt64());
        Assert.Contains("## Channel changes and radar, last 24 h (3)" + Environment.NewLine, countedText);
    }

    [Fact]
    public async Task Radios_view_lists_offline_aps()
    {
        var (view, text) = await RadiosAsync("plugs");
        var offline = view.GetProperty("offline").EnumerateArray().ToList();
        Assert.Equal(["Garage AP", "Old AP", "New AP"], offline.Select(d => d.GetProperty("name").GetString()));
        Assert.Equal(["U6M", "UAP", "U7P"], offline.Select(d => d.GetProperty("model").GetString()));
        Assert.All(offline, d => Assert.Equal("offline", d.GetProperty("state").GetString()));
        Assert.All(offline, d => Assert.False(d.GetProperty("online").GetBoolean()));
        Assert.Equal("aa:00:00:00:00:02", offline[0].GetProperty("mac").GetString());
        Assert.Equal(3, view.GetProperty("offlineTotal").GetInt32());
        Assert.Equal(1, view.GetProperty("total").GetInt32());
        Assert.Equal(["Hall AP"], view.GetProperty("aps").EnumerateArray().Select(a => a.GetProperty("name").GetString()));
        Assert.DoesNotContain("Plug", view.GetRawText());
        Assert.Contains("**Not online (3):** Garage AP (U6M, offline), Old AP (UAP, offline), New AP (U7P, offline)", text);
    }

    [Fact]
    public async Task Radios_view_ranks_the_worst_three()
    {
        var (view, _) = await RadiosAsync("boundary");
        var worst = view.GetProperty("worst").EnumerateArray().ToList();
        // Most flags first; then the busier channel; a radio with no channel-use reading ranks below one with any.
        Assert.Equal(["Attic | AP", "Hall AP", "Loft AP"], worst.Select(w => w.GetProperty("apName").GetString()));
        Assert.Equal(["aa:00:00:00:00:09", "aa:00:00:00:00:01", "aa:00:00:00:00:0a"], worst.Select(w => w.GetProperty("apMac").GetString()));
        Assert.Equal(["ng", "ng", "ng"], worst.Select(w => w.GetProperty("radio").GetString()));
        Assert.Equal([1L, 6L, 1L], worst.Select(w => w.GetProperty("channel").GetInt64()));
        Assert.Equal(["busy channel", "interference", "high retries", "low satisfaction"], Strings(worst[0].GetProperty("flags")));
        Assert.Equal(["busy channel"], Strings(worst[2].GetProperty("flags")));

        // A quiet site has no worst radios at all: only flagged radios are ranked.
        await using var h = await StartAsync();
        h.Unifi.Route("GET", $"{Classic}/stat/device", Ok(LoftAp.Replace("\"cu_total\":64", "\"cu_total\":20")));
        var (quiet, _) = await RadiosAsync(h);
        Assert.Empty(quiet.GetProperty("worst").EnumerateArray());
    }

    [Fact]
    public void Radios_view_breaks_a_full_tie_by_the_texts_order()
    {
        static ApRadios Ap(string name, double? use, int flags) => new(name, null, "U7", [new RadioFacts("ng", 6, 20, null, 1, use, null, null,
            Flags: new[] { "busy channel", "interference", "high retries" }.Take(flags).ToList())]);
        // B and C tie with A on flag count and channel use; D has fewer flags; E ties on both but comes last.
        var aps = new[] { Ap("A", 70, 2), Ap("B", 70, 2), Ap("C", 70, 2), Ap("D", 90, 1), Ap("E", 70, 2) };
        Assert.Equal(["A", "B", "C"], RadiosReading.Worst(aps).Select(w => w.Ap.Name));
        Assert.Equal(["E", "A", "B"], RadiosReading.Worst(new[] { aps[4], aps[0], aps[1] }).Select(w => w.Ap.Name));
    }

    [Fact]
    public void Radios_view_keeps_at_most_eight_radios_per_ap_and_says_so()
    {
        var radios = Enumerable.Range(1, 3000).Select(i => new RadioFacts("ng", i, 20, null, 1, 10, null, null, Flags: [])).ToList();
        var aps = Enumerable.Range(1, 20).Select(i => new ApRadios($"AP {i}", $"aa:00:00:00:00:{i:x2}", "U7", radios)).ToList();
        var screen = new RadiosView("radios", Harness.SiteId, "2026-12-08T10:00:00.000Z", 1, new RadiosQuery(Harness.SiteId));
        var fit = RadiosReading.Fit(screen, aps, [], [], 0, [], new ViewCaps());
        var model = (RadiosView)fit.Model;
        Assert.All(model.Aps!, a => Assert.Equal(RadiosReading.MaxRadios, a.Radios.Count));
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L, 7L, 8L], model.Aps![0].Radios.Select(r => r.Channel!.Value));
        Assert.Contains("This view has at most 8 radios per access point, the first in this text's order.", fit.Narrowing);

        var real = RadiosReading.Fit(screen, [new ApRadios("AP", null, "U7", radios.Take(4).ToList())], [], [], 0, [], new ViewCaps());
        Assert.Null(real.Narrowing);
    }

    [Fact]
    public async Task Radios_view_says_why_it_has_no_radios()
    {
        var (view, text) = await RadiosAsync("no-devices");
        Assert.Equal("message", view.GetProperty("view").GetString());
        Assert.Equal(Harness.SiteId, view.GetProperty("siteId").GetString());
        Assert.Equal("The access points could not be read, so there are no radios to show.", view.GetProperty("message").GetString());
        Assert.Contains("**Access points step failed:**", text);

        var (partial, _) = await RadiosAsync("no-neighbours");
        Assert.Equal("radios", partial.GetProperty("view").GetString());
        Assert.All(ViewRadios(partial), x => Assert.False(x.Radio.TryGetProperty("strongNeighbours", out _)));
        Assert.Contains("Neighbouring networks could not be read, so no neighbour counts are shown.", Strings(partial.GetProperty("notes")));

        var (noEvents, _) = await RadiosAsync("no-events");
        Assert.False(noEvents.TryGetProperty("events", out _));
        Assert.Contains("Radio events could not be read.", Strings(noEvents.GetProperty("notes")));
        var (seed, _) = await RadiosAsync("seed");
        Assert.Equal(3, seed.GetProperty("events").GetArrayLength());
        Assert.Equal(3, seed.GetProperty("eventTotal").GetInt64());
        Assert.False(seed.TryGetProperty("notes", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_radio_arguments_return_a_small_message_before_reads(bool fatalLater)
    {
        await using var h = await Harness.StartAsync();
        if (fatalLater)
        {
            // An unknown site is a fatal error after the stamp: the message keeps the stamp and names no site.
            h.Unifi.WithSite();
            var (unknown, unknownText) = await RadiosAsync(h, new() { ["siteId"] = "Nowhere" }, error: true);
            Assert.Equal("message", unknown.GetProperty("view").GetString());
            Assert.False(unknown.TryGetProperty("siteId", out _));
            Assert.Contains(unknown.GetProperty("message").GetString()!, unknownText);
            return;
        }
        var (v, text) = await RadiosAsync(h, new() { ["siteId"] = new string('é', 20000) }, error: true);
        Assert.Equal("message", v.GetProperty("view").GetString());
        Assert.Equal("The siteId argument must be at most 200 characters.", v.GetProperty("message").GetString());
        Assert.Contains("The siteId argument must be at most 200 characters.", text);
        Assert.DoesNotContain("é", v.GetRawText());
        Assert.False(v.TryGetProperty("siteId", out _));
        Assert.True(v.GetProperty("seq").GetInt64() > 0);
        Assert.Empty(h.Unifi.Requests);
    }

    [Fact]
    public async Task Radios_view_stays_under_budget()
    {
        // A large mesh with long names: 400 APs of three radios each, and 600 radio events. The text is cut at its own
        // limit, and the view keeps the first access points and says how many, with names cut in the view only.
        var name = string.Concat(Enumerable.Repeat("Wireless access point é ", 12));
        var aps = Enumerable.Range(0, 400).Select(i => $$"""
            {"_id":"m{{i}}","mac":"aa:00:00:00:{{i / 256:x2}}:{{i % 256:x2}}","type":"uap","model":"U6-Enterprise-In-Wall","name":"{{name}}{{i}}","state":1,
             "radio_table_stats":[
               {"radio":"ng","channel":{{1 + i % 3 * 5}},"bw":20,"tx_power":12,"num_sta":{{i % 30}},"cu_total":{{40 + i % 50}},"cu_interf":{{i % 40}},"tx_retries_pct":{{i % 20}}.5,"satisfaction":{{60 + i % 40}}},
               {"radio":"na","channel":{{36 + i % 4 * 4}},"bw":80,"tx_power":20,"num_sta":{{i % 50}},"cu_total":{{i % 60}},"cu_interf":{{i % 10}},"tx_retries_pct":{{i % 9}},"satisfaction":{{70 + i % 30}}},
               {"radio":"6e","channel":{{37 + i % 6 * 16}},"bw":160,"tx_power":23,"num_sta":{{i % 12}},"cu_total":{{i % 30}},"cu_interf":1,"tx_retries_pct":1,"satisfaction":99}]}
            """).ToArray();
        var offline = Enumerable.Range(0, 300).Select(i =>
            $$"""{"_id":"o{{i}}","mac":"aa:00:00:01:{{i / 256:x2}}:{{i % 256:x2}}","type":"uap","model":"U6-Mesh","name":"{{name}}offline {{i}}","state":0,"is_access_point":true}""").ToArray();
        var events = Enumerable.Range(0, 600).Select(i =>
            LogEvent("AP_CHANGED_CHANNELS", "UNIFI_DEVICES", "LOW", 1794899000000 - i * 1000L, "{DEVICE} changed channels " + new string('x', 400), "{}")).ToArray();
        await using var h = await StartAsync();
        h.Unifi.Route("GET", $"{Classic}/stat/device", Ok([.. aps, .. offline]));
        h.Unifi.Route("POST", $"{V2}/system-log/all", LogPage(600, events));
        var (view, text) = await RadiosAsync(h);
        Assert.Equal("radios", view.GetProperty("view").GetString());
        var kept = view.GetProperty("aps").GetArrayLength();
        Assert.InRange(kept, 10, 399);
        Assert.Equal(400, view.GetProperty("total").GetInt32());
        Assert.Contains($"This view has {kept} of 400 access points", text);
        Assert.Contains("The view cuts names to 64 characters; this text has them in full.", text);
        Assert.Contains(name + "0", text);
        Assert.All(view.GetProperty("aps").EnumerateArray(), a => Assert.True(a.GetProperty("name").GetString()!.Length <= 64));
        Assert.All(view.GetProperty("offline").EnumerateArray(), a => Assert.True(a.GetProperty("name").GetString()!.Length <= 64));
        Assert.True(view.GetProperty("offline").GetArrayLength() <= view.GetProperty("offlineTotal").GetInt32());
        Assert.Equal(300, view.GetProperty("offlineTotal").GetInt32());
        Assert.InRange(view.GetProperty("events").GetArrayLength(), 1, 15);
        Assert.InRange(view.GetProperty("worst").GetArrayLength(), 1, 3);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(view.GetRawText()), 1, Answer.ViewLimit);
    }

    // The text of wifi_health_faq as it was before the view (v0.14.0 + P6c, 9371582), byte for byte, for the fixtures the
    // other Wi-Fi tests use and one that sits on every flag threshold: the flags moved into DeviceReading.RadioFlags, and
    // that must not change a character. Captured from the code before the change. AppendLine's line ends are the
    // platform's (captured as \r\n on Windows) and a table's are \n, so only the former follow Environment.NewLine.
    public static TheoryData<string, string> WifiGoldens() => new()
    {
        { "seed", WifiSeed },
        { "plugs", WifiPlugs },
        { "no-neighbours", WifiNoNeighbours },
        { "no-events", WifiNoEvents },
        { "no-devices", WifiNoDevices },
        { "no-aps", WifiNoAps },
        { "boundary", WifiBoundary },
    };

    [Theory]
    [MemberData(nameof(WifiGoldens))]
    public async Task Wifi_text_is_unchanged_for_existing_fixtures(string fixture, string expected)
    {
        await using var h = await Harness.StartAsync();
        SeedWifi(h.Unifi, fixture);
        var (text, isError) = await h.CallAsync("wifi_health_faq");
        Assert.False(isError, text);
        Assert.Equal(expected.Replace("\r\n", Environment.NewLine), text);
    }

    private const string WifiSeed =
        "## Radios: 1 access point(s) online\r\n" +
        "| AP | Band | Channel | Width (MHz) | Tx power | Clients | Channel use % | Interference % | Retries % | Satisfaction | Neighbours on channel (\u2265 -80 dBm) | Flags |\n" +
        "|---|---|---|---|---|---|---|---|---|---|---|---|\n" +
        "| Hall AP | 2.4 GHz | 6 | 20 | 12 | 4 | 71 | 55 | 22.5 | 80 | 2 neighbour(s) | busy channel, interference, high retries |\n" +
        "| Hall AP | 5 GHz | 36 | 80 | 20 | 9 | 12 | 3 | 4.1 | 99 | 0 neighbour(s) |  |\n" +
        "\r\n" +
        "**Not online (1):** Garage AP (U6M, offline)\r\n" +
        "\r\n" +
        "## Channel changes and radar, last 24 h (3)\r\n" +
        "| Time | Severity | Category | Event | Message |\n" +
        "|---|---|---|---|---|\n" +
        "| 2026-11-16 23:03:20 | LOW | CLIENT_DEVICES | CLIENT_ROAMED | phone roamed from Hall AP to Den AP. |\n" +
        "| 2026-11-16 22:46:40 | HIGH | SECURITY | THREAT_BLOCKED | A network intrusion attempt from 203.0.113.9 to 192.168.1.50 has been detected and blocked. |\n" +
        "| 2026-11-16 22:30:00 | MEDIUM | INTERNET_AND_WAN | ISP_PACKET_LOSS | Internet connection WAN1 Example ISP on port 10 is experiencing packet loss. |\n" +
        "\r\n";

    private const string WifiPlugs =
        "## Radios: 1 access point(s) online\r\n" +
        "| AP | Band | Channel | Width (MHz) | Tx power | Clients | Channel use % | Interference % | Retries % | Satisfaction | Neighbours on channel (\u2265 -80 dBm) | Flags |\n" +
        "|---|---|---|---|---|---|---|---|---|---|---|---|\n" +
        "| Hall AP | 2.4 GHz | 6 | 20 | 12 | 4 | 71 | 55 | 22.5 | 80 | 2 neighbour(s) | busy channel, interference, high retries |\n" +
        "| Hall AP | 5 GHz | 36 | 80 | 20 | 9 | 12 | 3 | 4.1 | 99 | 0 neighbour(s) |  |\n" +
        "\r\n" +
        "**Not online (3):** Garage AP (U6M, offline), Old AP (UAP, offline), New AP (U7P, offline)\r\n" +
        "\r\n" +
        "## Channel changes and radar, last 24 h (3)\r\n" +
        "| Time | Severity | Category | Event | Message |\n" +
        "|---|---|---|---|---|\n" +
        "| 2026-11-16 23:03:20 | LOW | CLIENT_DEVICES | CLIENT_ROAMED | phone roamed from Hall AP to Den AP. |\n" +
        "| 2026-11-16 22:46:40 | HIGH | SECURITY | THREAT_BLOCKED | A network intrusion attempt from 203.0.113.9 to 192.168.1.50 has been detected and blocked. |\n" +
        "| 2026-11-16 22:30:00 | MEDIUM | INTERNET_AND_WAN | ISP_PACKET_LOSS | Internet connection WAN1 Example ISP on port 10 is experiencing packet loss. |\n" +
        "\r\n";

    private const string WifiNoNeighbours =
        "**Neighbouring networks step failed:** The console answered 500 to GET /api/s/default/stat/rogueap: {\"message\":\"boom\"}\r\n" +
        "\r\n" +
        "## Radios: 1 access point(s) online\r\n" +
        "| AP | Band | Channel | Width (MHz) | Tx power | Clients | Channel use % | Interference % | Retries % | Satisfaction | Neighbours on channel (\u2265 -80 dBm) | Flags |\n" +
        "|---|---|---|---|---|---|---|---|---|---|---|---|\n" +
        "| Hall AP | 2.4 GHz | 6 | 20 | 12 | 4 | 71 | 55 | 22.5 | 80 | 0 neighbour(s) | busy channel, interference, high retries |\n" +
        "| Hall AP | 5 GHz | 36 | 80 | 20 | 9 | 12 | 3 | 4.1 | 99 | 0 neighbour(s) |  |\n" +
        "\r\n" +
        "**Not online (1):** Garage AP (U6M, offline)\r\n" +
        "\r\n" +
        "## Channel changes and radar, last 24 h (3)\r\n" +
        "| Time | Severity | Category | Event | Message |\n" +
        "|---|---|---|---|---|\n" +
        "| 2026-11-16 23:03:20 | LOW | CLIENT_DEVICES | CLIENT_ROAMED | phone roamed from Hall AP to Den AP. |\n" +
        "| 2026-11-16 22:46:40 | HIGH | SECURITY | THREAT_BLOCKED | A network intrusion attempt from 203.0.113.9 to 192.168.1.50 has been detected and blocked. |\n" +
        "| 2026-11-16 22:30:00 | MEDIUM | INTERNET_AND_WAN | ISP_PACKET_LOSS | Internet connection WAN1 Example ISP on port 10 is experiencing packet loss. |\n" +
        "\r\n";

    private const string WifiNoEvents =
        "## Radios: 1 access point(s) online\r\n" +
        "| AP | Band | Channel | Width (MHz) | Tx power | Clients | Channel use % | Interference % | Retries % | Satisfaction | Neighbours on channel (\u2265 -80 dBm) | Flags |\n" +
        "|---|---|---|---|---|---|---|---|---|---|---|---|\n" +
        "| Hall AP | 2.4 GHz | 6 | 20 | 12 | 4 | 71 | 55 | 22.5 | 80 | 2 neighbour(s) | busy channel, interference, high retries |\n" +
        "| Hall AP | 5 GHz | 36 | 80 | 20 | 9 | 12 | 3 | 4.1 | 99 | 0 neighbour(s) |  |\n" +
        "\r\n" +
        "**Not online (1):** Garage AP (U6M, offline)\r\n" +
        "\r\n" +
        "**Radio events step failed:** The console answered 500 to POST /v2/api/site/default/system-log/all: {\"message\":\"boom\"}\r\n" +
        "\r\n";

    private const string WifiNoDevices =
        "**Access points step failed:** The console answered 500 to GET /api/s/default/stat/device: {\"message\":\"boom\"}\r\n" +
        "\r\n";

    private const string WifiNoAps =
        "## Radios: 0 access point(s) online\r\n" +
        "| AP | Band | Channel | Width (MHz) | Tx power | Clients | Channel use % | Interference % | Retries % | Satisfaction | Neighbours on channel (\u2265 -80 dBm) | Flags |\n" +
        "|---|---|---|---|---|---|---|---|---|---|---|---|\n" +
        "\r\n" +
        "## Channel changes and radar, last 24 h (3)\r\n" +
        "| Time | Severity | Category | Event | Message |\n" +
        "|---|---|---|---|---|\n" +
        "| 2026-11-16 23:03:20 | LOW | CLIENT_DEVICES | CLIENT_ROAMED | phone roamed from Hall AP to Den AP. |\n" +
        "| 2026-11-16 22:46:40 | HIGH | SECURITY | THREAT_BLOCKED | A network intrusion attempt from 203.0.113.9 to 192.168.1.50 has been detected and blocked. |\n" +
        "| 2026-11-16 22:30:00 | MEDIUM | INTERNET_AND_WAN | ISP_PACKET_LOSS | Internet connection WAN1 Example ISP on port 10 is experiencing packet loss. |\n" +
        "\r\n";

    private const string WifiBoundary =
        "## Radios: 3 access point(s) online\r\n" +
        "| AP | Band | Channel | Width (MHz) | Tx power | Clients | Channel use % | Interference % | Retries % | Satisfaction | Neighbours on channel (\u2265 -80 dBm) | Flags |\n" +
        "|---|---|---|---|---|---|---|---|---|---|---|---|\n" +
        "| Hall AP | 2.4 GHz | 6 | 20 | 12 | 4 | 71 | 55 | 22.5 | 80 | 1 neighbour(s) | busy channel, interference, high retries |\n" +
        "| Hall AP | 5 GHz | 36 | 80 | 20 | 9 | 12 | 3 | 4.1 | 99 | 0 neighbour(s) |  |\n" +
        "| Attic \\| AP | 2.4 GHz | 1 | 20 | 10 | 3 | 50 | 30 | 15 | 79 | 1 neighbour(s) | busy channel, interference, high retries, low satisfaction |\n" +
        "| Attic \\| AP | 5 GHz | 44 | 40 | 17 | 1 | 49.9 | 29.9 | 14.9 | 80 | 0 neighbour(s) |  |\n" +
        "| Attic \\| AP | 6 GHz | 37 |  |  |  |  |  |  |  | 0 neighbour(s) |  |\n" +
        "| Attic \\| AP | 5 GHz | 149 | 80 |  | 0 |  |  |  | 0 | 0 neighbour(s) | low satisfaction |\n" +
        "| Loft AP | 2.4 GHz | 1 | 20 | 12 | 6 | 64 | 12 | 8 | 91 | 0 neighbour(s) | busy channel |\n" +
        "| Loft AP | 5 GHz | 44 | 80 | 20 | 2 | 5 | 1 | 2 | 98 | 1 neighbour(s) |  |\n" +
        "\r\n" +
        "**Not online (1):** Garage AP (U6M, offline)\r\n" +
        "\r\n" +
        "## Channel changes and radar, last 24 h (3)\r\n" +
        "| Time | Severity | Category | Event | Message |\n" +
        "|---|---|---|---|---|\n" +
        "| 2026-11-16 23:03:20 | LOW | CLIENT_DEVICES | CLIENT_ROAMED | phone roamed from Hall AP to Den AP. |\n" +
        "| 2026-11-16 22:46:40 | HIGH | SECURITY | THREAT_BLOCKED | A network intrusion attempt from 203.0.113.9 to 192.168.1.50 has been detected and blocked. |\n" +
        "| 2026-11-16 22:30:00 | MEDIUM | INTERNET_AND_WAN | ISP_PACKET_LOSS | Internet connection WAN1 Example ISP on port 10 is experiencing packet loss. |\n" +
        "\r\n";
}
