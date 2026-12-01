using System.Text.Json;
using System.Text.RegularExpressions;

namespace UnifiMcp;

/// <summary>
/// The three versions that say whether this server fits the console: the server's own (the Version in UnifiMcp.csproj,
/// its only home), the API document's (the bundled document chosen for the console, <see cref="BundledDocuments"/>) and
/// the console's (the Network application's, from /v1/info).
/// </summary>
public static class Versions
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
}

/// <summary>
/// A UniFi Network version, major.minor.patch, compared by number. Contracts change inside a patch series, so all three
/// parts count.
/// </summary>
public readonly partial record struct NetworkVersion(int Major, int Minor, int Patch) : IComparable<NetworkVersion>
{
    /// <summary>
    /// The leading major.minor.patch of <paramref name="text"/> (a leading v is allowed), ignoring whatever follows it
    /// (-beta, +build, a fourth part); null when it has no patch number or no version at all. A version without a patch is
    /// unreadable, not .0: 11.1 could be any 11.1 build.
    /// </summary>
    public static NetworkVersion? Parse(string? text) =>
        text is not null && Leading().Match(text) is { Success: true } m
            && int.TryParse(m.Groups[1].Value, out var major) && int.TryParse(m.Groups[2].Value, out var minor) && int.TryParse(m.Groups[3].Value, out var patch)
            ? new NetworkVersion(major, minor, patch)
            : null;

    [GeneratedRegex(@"^\s*v?(\d+)\.(\d+)\.(\d+)(?!\d)")]
    private static partial Regex Leading();

    public int CompareTo(NetworkVersion other) =>
        Major != other.Major ? Major.CompareTo(other.Major) : Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);

    public static bool operator <(NetworkVersion a, NetworkVersion b) => a.CompareTo(b) < 0;
    public static bool operator >(NetworkVersion a, NetworkVersion b) => a.CompareTo(b) > 0;
    public static bool operator <=(NetworkVersion a, NetworkVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(NetworkVersion a, NetworkVersion b) => a.CompareTo(b) >= 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}

/// <summary>
/// One read of the console's version from /v1/info. <see cref="Read"/> when the console answered with JSON, even one
/// without a usable version; otherwise <see cref="Failure"/> says why, in words the setup page shows as they are.
/// </summary>
/// <param name="Status">The HTTP status of the answer, or 0 for <see cref="NoAnswer"/>.</param>
/// <param name="Version">The application version, or null when the answer named none.</param>
/// <param name="Warning">What the owner should know about this version: a console outside the bundled documents, an
/// unreadable version, or write tools chosen at startup for another document.</param>
/// <param name="Failure">Why there is no version, or null for a read.</param>
public sealed record ConsoleReading(int Status, string? Version, string? Warning, string? Failure)
{
    public bool Read => Failure is null;

    /// <summary>The console refused the API key.</summary>
    public bool Refused => Status is 401 or 403;

    /// <summary>A reading for a caller that caught the <see cref="UnifiError"/> of a request that got no answer.</summary>
    public static ConsoleReading NoAnswer(string reason) => new(0, null, null, reason);
}

