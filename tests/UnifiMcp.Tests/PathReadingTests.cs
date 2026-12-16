using System.Text.Json;

namespace UnifiMcp.Tests;

public class PathReadingTests
{
    private static LinkEvidence Wired(string json, long? max = null) =>
        PathReading.Wired(JsonDocument.Parse(json).RootElement, max);

    [Theory]
    [InlineData(100, false)] [InlineData(1000, true)] [InlineData(null, true)]
    public void Hop_links_use_the_faceplate_flags_and_respect_native_speed(int? max, bool slow)
    {
        var link = Wired("""{"up":true,"speed":100,"rx_errors":2,"link_down_count":5}""", max);
        Assert.Equal(slow, link.Flags.Contains("slow link"));
        Assert.Contains("errors", link.Flags);
        Assert.Contains("flapping", link.Flags);
        Assert.Null(link.FullDuplex);
        Assert.DoesNotContain("half duplex", link.Flags);
        Assert.Null(link.TxErrors);
    }

    [Theory]
    [InlineData(-75, false)] [InlineData(-76, true)] [InlineData(null, false)]
    public void Wireless_links_use_the_shared_weak_signal_threshold(int? signal, bool weak)
    {
        var link = PathReading.Wireless(signal);
        Assert.Equal(weak, link.Flags.Contains("weak signal"));
        Assert.Null(link.SpeedMbps);
    }

    [Fact]
    public void Weakest_ranks_only_flags_then_known_speed_then_lowest_speed_then_nearest_client()
    {
        var slow = Wired("""{"up":true,"speed":100,"full_duplex":false}""");
        var fast = Wired("""{"up":true,"speed":2500,"full_duplex":false,"rx_errors":1}""");
        var wifi = PathReading.Wireless(-79);
        var clean = Wired("""{"up":true,"speed":10,"full_duplex":true}""", 100);
        Assert.Null(PathReading.Weakest([("Client", clean), ("Switch", null)]));
        var path = new (string Name, LinkEvidence? Link)[] { ("Client", wifi), ("AP", fast), ("First", slow), ("Second", slow), ("Gateway", null) };
        var weakest = PathReading.Weakest(path)!;
        Assert.Equal(2, weakest.Link);
        Assert.Contains("First", weakest.Reason);
        Assert.Contains("Second", weakest.Reason);
    }

    [Theory]
    [InlineData("WIRED", true, null)]
    [InlineData("WIRED", true, "aa:bb:cc:dd:ee:01")]
    [InlineData("WIRELESS", false, null)]
    [InlineData("WIRELESS", false, "aa:bb:cc:dd:ee:01")]
    public void Station_evidence_goes_on_the_first_hop_only_when_its_mac_matches(string type, bool wired, string? mac)
    {
        static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);
        var c = Json(new { type, name = "c", uplinkDeviceId = "d1" });
        var sta = Json(new { is_wired = wired, sw_mac = "aa:bb:cc:dd:ee:01", ap_mac = "aa:bb:cc:dd:ee:01", sw_port = 3, wired_rate_mbps = 1000, signal = -60, channel = 36 });
        var first = new PathDevice(mac is null ? Json(new { id = "d1" }) : Json(new { id = "d1", macAddress = mac }), default, default);
        var endpoint = PathReading.Client(c, sta, first, out var moved);
        Assert.Equal(mac is null, moved);
        Assert.Equal(mac is null, endpoint.Link is null);
        Assert.Equal(wired && mac is not null ? 3 : null, endpoint.SwitchPort);
    }

    [Fact]
    public void Half_duplex_without_a_reported_speed_still_explains_the_flag()
    {
        var link = Wired("""{"up":true,"full_duplex":false}""");
        var weakest = PathReading.Weakest([("Client", link), ("Switch", null)])!;
        Assert.Contains("half duplex", weakest.Reason);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Nonfinite_signal_is_missing(double signal) => Assert.Null(PathReading.Wireless(signal).SignalDbm);

    [Fact]
    public void Weak_signal_outranks_errors_since_boot_and_labels_are_invariant()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
            var wifi = PathReading.Wireless(-88.5);
            var trunk = Wired("""{"up":true,"speed":10000,"rx_errors":1}""");
            Assert.Equal("-88.5 dBm", wifi.Label);
            Assert.Equal("10 GbE", trunk.Label);
            Assert.Equal(0, PathReading.Weakest([("Client", wifi), ("AP", trunk), ("Gateway", null)])!.Link);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }
}
