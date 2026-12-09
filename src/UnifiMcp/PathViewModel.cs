namespace UnifiMcp;

internal sealed record PathView(string View, string? SiteId, string BuiltAt, long Seq, PathQuery Query, PathClient? Client = null,
    IReadOnlyList<PathHop>? Hops = null, Weakest? Weakest = null, bool Complete = true, string? Note = null,
    string? Message = null, IReadOnlyList<PathCandidate>? Candidates = null, int? Total = null)
{
    public PathTokens Tokens => ViewTokens.Path;
}

internal sealed record PathQuery(string Client, string? SiteId);
internal sealed record PathClient(string Name, string? Id, string? Mac, string? Ip, string Connection,
    LinkEvidence? Link, int? SwitchPort, string? Band, long? Channel);
internal sealed record PathHop(string Name, string? Mac, string Model, string Type, bool Online, bool Joined,
    int? InPort, LinkEvidence? Uplink, bool Unknown = false);
internal sealed record LinkEvidence(bool Wireless, long? SpeedMbps, long? MaxSpeedMbps, bool? FullDuplex, long? RxErrors,
    long? TxErrors, double? SignalDbm, IReadOnlyList<string> Flags)
{
    public string Duplex => FullDuplex switch { true => "full", false => "half", null => "unknown" };
    public string Label => Wireless ? SignalDbm is { } signal ? $"{signal} dBm" : "Wi-Fi · signal unknown"
        : SpeedMbps is null && FullDuplex is null ? "?" : $"{DeviceReading.SpeedLabel(SpeedMbps)} {(FullDuplex is null ? "?" : Duplex)}";
}

internal sealed record Weakest(int Link, string Reason, string Look);
internal sealed record PathCandidate(string Name, string? Ip, string? Mac, string? Id);
