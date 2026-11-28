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
    /// <summary>This server's version, from the assembly the csproj Version stamps.</summary>
    public static string Server { get; } = typeof(Versions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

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
/// The console's version as tools last read it, for getting_started (which never calls the console), and the one
/// warning in the log the first time it is newer than the API document.
/// </summary>
public sealed class ConsoleVersion(OpenApiCatalog catalog, ILogger<ConsoleVersion> log)
{
    private int _warned;

    /// <summary>The pinned API document's version.</summary>
    public string Document => catalog.Version;

    /// <summary>The version last read from /v1/info, or null before any tool has read it.</summary>
    public string? Seen { get; private set; }

    /// <summary>Records a version read from /v1/info and returns the warning when it is too new for the document.</summary>
    public string? Observe(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        Seen = version;
        var newer = Versions.ConsoleNewer(catalog.Version, version);
        if (newer is not null && Interlocked.Exchange(ref _warned, 1) == 0)
            log.LogWarning("{Warning}", newer);
        return newer;
    }

    /// <summary>The three versions as markdown list items, with a Warn item when the console is too new.</summary>
    public IEnumerable<string> Lines(string? console)
    {
        yield return $"- Server: unifi-mcp {Versions.Server}";
        yield return $"- API document: UniFi Network API {catalog.Version}";
        yield return console is null ? "- Console: not read yet (unifi_status reads it)" : $"- Console: UniFi Network {console}";
        if (Versions.ConsoleNewer(catalog.Version, console) is { } newer) yield return $"- Warn: {newer}";
    }
}
