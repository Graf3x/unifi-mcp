using System.Text.Json;
using static UnifiMcp.ConsoleJson;

namespace UnifiMcp;

/// <summary>
/// The data of the wifi_health_faq view. <see cref="View"/> is <c>radios</c> or <c>message</c>. <see cref="Aps"/> are
/// the online access points in the text's order, each with the radios the text's table lists; <see cref="Total"/> counts
/// every online AP, <see cref="OfflineTotal"/> every AP that is not online, and <see cref="EventTotal"/> every channel
/// change and radar event in the window, not only those this copy holds (null when the console did not say how many).
/// <see cref="Worst"/> are the server's worst radios. <see cref="Events"/> is null when the events could not be read,
/// and <see cref="Notes"/> says what is missing.
/// </summary>
internal sealed record RadiosView(string View, string? SiteId, string BuiltAt, long Seq, RadiosQuery Query, IReadOnlyList<ApRadios>? Aps = null,
    IReadOnlyList<DeviceTile>? Offline = null, IReadOnlyList<WorstRadio>? Worst = null, IReadOnlyList<LogEntry>? Events = null, int Total = 0,
    string? Message = null, int? OfflineTotal = null, long? EventTotal = null, IReadOnlyList<string>? Notes = null);

/// <summary>The site the answer resolved, as a UUID; null until it is resolved.</summary>
internal sealed record RadiosQuery(string? SiteId);

/// <summary>
/// One online access point. In the view's copy <see cref="Mac"/> is a canonical MAC or absent: it is the only field the
/// page may put into a message.
/// </summary>
internal sealed record ApRadios(string Name, string? Mac, string Model, IReadOnlyList<RadioFacts> Radios);

/// <summary>
/// A flagged radio among the worst three. The AP's name and the channel ride along so the summary can name a radio whose
/// AP this copy of the view left out.
/// </summary>
internal sealed record WorstRadio(string? ApMac, string ApName, string Radio, long? Channel, IReadOnlyList<string> Flags);

/// <summary>
/// The radios view's reading: each radio's facts, flags (<see cref="DeviceReading.RadioFlags"/>) and same-channel APs,
/// the worst radios, and the copy that fits a reply. The text's table is written from the same radios.
/// </summary>
internal static class RadiosReading
{
    public const int MaxWorst = 3;
    public const int MaxEvents = 15;
    public const int MaxNotes = 5;
    /// <summary>Radios per AP in the view: real access points have at most four, so a console sending more is odd.</summary>
    public const int MaxRadios = 8;
    private const int BandLength = 16;

    /// <summary>
    /// Every online AP's radios. <paramref name="neighbours"/> is null when they could not be read; then no radio has a
    /// neighbour count. A radio shares its channel with each other online AP that has a radio on the same band and channel;
    /// a radio whose band or channel is unknown has no same-channel count, and is counted by no other radio.
    /// </summary>
    public static List<ApRadios> Read(IReadOnlyList<JsonElement> online, IReadOnlyList<JsonElement>? neighbours)
    {
        var tables = online.Select(ap => Items(ap, "radio_table_stats")).ToList();
        var onAir = tables.Select(t => t.Select(r => (Band: Text(r, "radio"), Channel: Long(r, "channel")))
            .Where(x => Known(x.Band, x.Channel)).ToHashSet()).ToList();
        return online.Select((ap, i) => new ApRadios(Text(ap, "name"), Text(ap, "mac"), Text(ap, "model"), tables[i].Select(r =>
        {
            var band = Text(r, "radio");
            var channel = Long(r, "channel");
            int? same = !Known(band, channel) ? null : onAir.Where((set, j) => j != i && set.Contains((band, channel))).Count();
            return new RadioFacts(band, channel, Long(r, "bw"), Dbl(r, "tx_power"), Long(r, "num_sta"), Dbl(r, "cu_total"), Dbl(r, "cu_interf"),
                Dbl(r, "tx_retries_pct"), DeviceReading.Satisfaction(r), neighbours is null ? null : DeviceReading.StrongNeighbours(ap, r, neighbours),
                DeviceReading.RadioFlags(r), same);
        }).ToList())).ToList();
    }

    private static bool Known(string band, long? channel) => channel is not null && !string.IsNullOrWhiteSpace(band);

    /// <summary>
    /// The flagged radios, worst first: the most flags, then the busier channel (a radio with no channel-use reading
    /// last), then the text's order. Radios with no flag are never among them.
    /// </summary>
    public static List<(ApRadios Ap, RadioFacts Radio)> Worst(IReadOnlyList<ApRadios> aps) => aps
        .SelectMany(ap => ap.Radios.Select(r => (ap, r)))
        .Where(x => x.r.Flags is { Count: > 0 })
        .OrderByDescending(x => x.r.Flags!.Count).ThenByDescending(x => Finite(x.r.ChannelUsePct) ?? double.NegativeInfinity)
        .Take(MaxWorst)
        .ToList();

    /// <summary>
    /// The radios screen under <paramref name="caps"/>: the first access points online and not, in the text's order,
    /// names cut to <see cref="ViewText.Name"/> in the view only. What was left out is said in the first note and,
    /// through <see cref="ViewPayload.Narrowing"/>, at the head of the text.
    /// </summary>
    public static ViewPayload Fit(RadiosView screen, IReadOnlyList<ApRadios> aps, IReadOnlyList<DeviceTile> offline, IReadOnlyList<LogEntry>? events,
        long? eventTotal, IReadOnlyList<string> notes, ViewCaps caps)
    {
        var kept = aps.Take(caps.Aps).ToList();
        var keptOffline = offline.Take(caps.Aps).ToList();
        var worst = Worst(aps);
        var parts = new List<string>();
        if (kept.Count < aps.Count)
            parts.Add($"This view has {kept.Count} of {aps.Count} access points online, the first in this text's order.");
        if (kept.Any(a => a.Radios.Count > MaxRadios))
            parts.Add($"This view has at most {MaxRadios} radios per access point, the first in this text's order.");
        if (keptOffline.Count < offline.Count)
            parts.Add($"This view has {keptOffline.Count} of {offline.Count} access points that are not online.");
        if (kept.Any(a => a.Name.Length > ViewText.Name) || keptOffline.Any(d => d.Name.Length > ViewText.Name)
            || worst.Any(w => w.Ap.Name.Length > ViewText.Name))
            parts.Add($"The view cuts names to {ViewText.Name} characters; this text has them in full.");
        var narrowing = parts.Count == 0 ? null : string.Join(" ", parts);
        var all = (narrowing is null ? notes : notes.Prepend(narrowing)).ToList();
        var shown = all.Count <= MaxNotes ? all : [.. all.Take(MaxNotes - 1), $"{all.Count - (MaxNotes - 1)} more notes are in the text of this reply."];
        var model = screen with
        {
            Aps = kept.Select(ForView).ToList(), Offline = keptOffline.Select(ForView).ToList(),
            Worst = worst.Select(w => new WorstRadio(PathReading.NormalizeMac(w.Ap.Mac), ViewText.Clip(w.Ap.Name, ViewText.Name),
                ViewText.Clip(w.Radio.Radio, BandLength), w.Radio.Channel, w.Radio.Flags!)).ToList(),
            Events = events?.Take(MaxEvents).Select(ForView).ToList(), Total = aps.Count, OfflineTotal = offline.Count, EventTotal = eventTotal,
            Notes = shown.Count == 0 ? null : shown.Select(n => ViewText.Clip(n, ViewText.Note)).ToList(),
        };
        return new(model, narrowing, caps with { Aps = Math.Max(kept.Count, keptOffline.Count) });
    }

    /// <summary>The view's copy of an AP: name and model cut, the MAC canonical or dropped, at most <see cref="MaxRadios"/>
    /// radios, every number finite.</summary>
    private static ApRadios ForView(ApRadios ap) => new(ViewText.Clip(ap.Name, ViewText.Name), PathReading.NormalizeMac(ap.Mac),
        ViewText.Clip(ap.Model, ViewText.Name), ap.Radios.Take(MaxRadios).Select(r => r with
        {
            Radio = ViewText.Clip(r.Radio, BandLength), TxPower = Finite(r.TxPower), ChannelUsePct = Finite(r.ChannelUsePct),
            InterferencePct = Finite(r.InterferencePct), RetriesPct = Finite(r.RetriesPct), Satisfaction = Finite(r.Satisfaction),
        }).ToList());

    /// <summary>The view's copy of an AP that is not online, cut the same way.</summary>
    internal static DeviceTile ForView(DeviceTile d) => d with
    {
        Name = ViewText.Clip(d.Name, ViewText.Name), Mac = PathReading.NormalizeMac(d.Mac) ?? "", Model = ViewText.Clip(d.Model, ViewText.Name),
        Type = ViewText.Clip(d.Type, BandLength), State = ViewText.Clip(d.State, ViewText.Name), CpuPct = Finite(d.CpuPct),
        MemoryPct = Finite(d.MemoryPct), TemperatureC = Finite(d.TemperatureC), Firmware = ViewText.Clip(d.Firmware, ViewText.Name),
        UpdateTo = ViewText.Clip(d.UpdateTo, ViewText.Name), Issues = d.Issues.Take(MaxNotes).Select(i => ViewText.Clip(i, ViewText.Note)).ToList(),
    };

    /// <summary>The view's copy of an event: no id (the page has no use for one), the words cut as the log view cuts them.</summary>
    private static LogEntry ForView(LogEntry e) => e with
    {
        Id = null, Severity = ViewText.Clip(e.Severity, ViewText.Name), Category = ViewText.Clip(e.Category, ViewText.Name),
        Event = ViewText.Clip(e.Event, ViewText.Name), Message = ViewText.Clip(e.Message, ViewText.Note),
    };

    // JSON has no NaN or infinity, and a console can send them as text.
    private static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;
}
