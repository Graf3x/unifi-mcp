using System.Text.Json;
using System.Text.RegularExpressions;

namespace UnifiMcp;

/// <summary>
/// The three versions that say whether this server fits the console: the server's own (the Version in UnifiMcp.csproj,
/// its only home), the pinned API document's (its info.version) and the console's (the Network application's, from
/// /v1/info). A console whose major.minor is newer than the document's has operations and fields the server does not
/// know; a newer patch does not count.
/// </summary>
public static partial class Versions
{
    /// <summary>
    /// This server's version as the csproj Version writes it, prerelease suffix included: the informational version, less
    /// the build metadata (+commit) the SDK appends. The assembly version cannot hold a suffix such as -rc.1.
    /// </summary>
    public static string Server { get; } = Of(typeof(Versions).Assembly);

    private static string Of(System.Reflection.Assembly assembly) =>
        assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute { InformationalVersion: { Length: > 0 } info }, ..]
            ? info.Split('+')[0]
            : assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>
    /// The warning when <paramref name="console"/> is a newer major.minor than <paramref name="document"/>, naming both;
    /// null otherwise, and for a version that cannot be read.
    /// </summary>
    public static string? ConsoleNewer(string document, string? console)
    {
        if (MajorMinor(document) is not { } doc || MajorMinor(console) is not { } seen) return null;
        if (seen.CompareTo(doc) <= 0) return null;
        return $"UniFi Network {console} is newer than the API document this server is built on ({document}). "
               + "Operations and fields added since are missing, and a changed one may fail: look for a newer unifi-mcp release.";
    }

    private static (int, int)? MajorMinor(string? version) =>
        version is not null && LeadingMajorMinor().Match(version) is { Success: true } m
            && int.TryParse(m.Groups[1].Value, out var major) && int.TryParse(m.Groups[2].Value, out var minor)
            ? (major, minor)
            : null;

    [GeneratedRegex(@"^\s*v?(\d+)\.(\d+)")]
    private static partial Regex LeadingMajorMinor();
}

/// <summary>
/// One read of the console's version from /v1/info. <see cref="Read"/> when the console answered with JSON, even one
/// without a usable version; otherwise <see cref="Failure"/> says why, in words the setup page shows as they are.
/// </summary>
/// <param name="Status">The HTTP status of the answer, or 0 for <see cref="NoAnswer"/>.</param>
/// <param name="Version">The application version, or null when the answer named none.</param>
/// <param name="Warning">The warning when the version is a newer major.minor than the API document's.</param>
/// <param name="Failure">Why there is no version, or null for a read.</param>
public sealed record ConsoleReading(int Status, string? Version, string? Warning, string? Failure)
{
    public bool Read => Failure is null;

    /// <summary>The console refused the API key.</summary>
    public bool Refused => Status is 401 or 403;

    /// <summary>A reading for a caller that caught the <see cref="UnifiError"/> of a request that got no answer.</summary>
    public static ConsoleReading NoAnswer(string reason) => new(0, null, null, reason);
}

/// <summary>
/// The console version: reads /v1/info for every tool and the setup page, keeps the last good reading for
/// getting_started (which never calls the console), logs one warning for each console version newer than the API
/// document, and writes the version lines the tools show.
/// </summary>
public sealed class ConsoleVersion(UnifiClient client, OpenApiCatalog catalog, ILogger<ConsoleVersion> log)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _warned = new(StringComparer.Ordinal);

    /// <summary>The pinned API document's version.</summary>
    public string Document => catalog.Version;

    /// <summary>The last good reading, or null before any has been made. A failed read leaves it in place.</summary>
    public ConsoleReading? Last { get; private set; }

    /// <summary>
    /// Reads /v1/info. Any answer is one reading; a request that gets no answer (certificate, timeout, unreachable)
    /// throws <see cref="UnifiError"/>, as every read does.
    /// </summary>
    public async Task<ConsoleReading> ReadAsync(CancellationToken ct)
    {
        var r = await client.SendAsync(HttpMethod.Get, "/v1/info", null, ct);
        if (r.Status is 401 or 403) return new(r.Status, null, null, $"The console refused the key ({r.Status}).");
        if (!r.Ok) return new(r.Status, null, null, $"The console answered {r.Status} to /v1/info.");
        JsonElement root;
        try { root = JsonDocument.Parse(r.Body).RootElement; }
        catch (JsonException) { return new(r.Status, null, null, "The console's answer to /v1/info was not JSON."); }

        var version = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("applicationVersion", out var v)
                      && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;
        var newer = Versions.ConsoleNewer(catalog.Version, version);
        if (newer is not null && _warned.TryAdd(version!, true)) log.LogWarning("{Warning}", newer);
        var reading = new ConsoleReading(r.Status, version, newer, null);
        Last = reading;
        return reading;
    }

    /// <summary>The server's, the API document's and the console's versions as markdown list items; null is not read yet.</summary>
    public IEnumerable<string> Lines(ConsoleReading? reading)
    {
        yield return $"- Server: unifi-mcp {Versions.Server}";
        yield return $"- API document: UniFi Network API {catalog.Version}";
        foreach (var line in ConsoleLines(reading)) yield return line;
    }

    /// <summary>The console's line alone, with a Warn line when it is newer than the API document.</summary>
    public IEnumerable<string> ConsoleLines(ConsoleReading? reading)
    {
        yield return reading switch
        {
            null => "- Console: not read yet (unifi_status reads it)",
            { Read: false } => $"- Console: could not read it: {reading.Failure}",
            { Version: null } => "- Console: UniFi Network (version not reported)",
            _ => $"- Console: UniFi Network {reading.Version}",
        };
        if (reading?.Warning is { } newer) yield return $"- Warn: {newer}";
    }
}
