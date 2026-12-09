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
        var fast = Wired("""{"up":true,"speed":2500,"rx_errors":1}""");
        var wifi = PathReading.Wireless(-79);
        var clean = Wired("""{"up":true,"speed":10,"full_duplex":true}""", 100);
        Assert.Null(PathReading.Weakest([("Client", clean), ("Switch", null)]));
        var path = new (string Name, LinkEvidence? Link)[] { ("Client", wifi), ("AP", fast), ("First", slow), ("Second", slow), ("Gateway", null) };
        var weakest = PathReading.Weakest(path)!;
        Assert.Equal(2, weakest.Link);
        Assert.Contains("First", weakest.Reason);
        Assert.Contains("Second", weakest.Reason);
    }
}
