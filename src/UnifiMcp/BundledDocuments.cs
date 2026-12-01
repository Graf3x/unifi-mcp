using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace UnifiMcp;

/// <summary>
/// openapi/network/manifest.json: where each bundled API document came from, which console versions each one serves,
/// the default, and lists generated from the documents. tools/ApiDocuments writes it and checks it; the server only reads
/// it, and never fetches anything it names.
/// </summary>
public sealed record DocumentManifest
{
    /// <summary>The document used when the console's version is not known: the newest official one.</summary>
    public required string Default { get; init; }

    /// <summary>Every bundled document, oldest first.</summary>
    public required IReadOnlyList<ManifestDocument> Documents { get; init; }

    /// <summary>Every console version a source has published a document for, mapped to the bundled document that serves it.</summary>
    public required IReadOnlyDictionary<string, string> Versions { get; init; }

    /// <summary>Operations whose name changed between documents for the same method and path.</summary>
    public IReadOnlyList<OperationRename> Renames { get; init; } = [];

    /// <summary>Fields a document marks secret that are not, each with the reason it was reviewed and let through.</summary>
    public IReadOnlyList<RedactionException> RedactionExceptions { get; init; } = [];

    public required GeneratedLists Generated { get; init; }
}

/// <summary>One bundled document.</summary>
/// <param name="Version">Its info.version, which is also its file name.</param>
/// <param name="Source"><c>official</c> (Ubiquiti's own site) or <c>community</c> (a copy taken from a console).</param>
/// <param name="Url">Where its exact bytes were fetched; a community copy's URL names the commit.</param>
/// <param name="Commit">The community mirror's commit the copy is pinned to; null for an official one.</param>
/// <param name="Blob">The file's git blob id, as the mirror's contents listing reports it.</param>
/// <param name="Contract">The hash of its operations and schemas without prose: one bundled document per contract.</param>
public sealed record ManifestDocument(string Version, string Source, string Url, string? Commit, string Blob, string Sha256, string Contract, string Retrieved)
{
    public const string Official = "official";
    public const string Community = "community";

    [JsonIgnore] public bool IsOfficial => Source == Official;

    [JsonIgnore] public NetworkVersion Parsed => NetworkVersion.Parse(Version) ?? throw new InvalidOperationException($"'{Version}' is not a version.");

    /// <summary>
    /// Where it came from, in words: "official", or "community copy, owner/repository @ 1a2b3c4" with the mirror taken
    /// from the first two parts of the pinned URL's path (owner/repository/commit/file), so no source file names it.
    /// </summary>
    [JsonIgnore]
    public string SourceText => IsOfficial ? "official"
        : $"community copy, {string.Join('/', new Uri(Url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(2))} @ {Commit?[..Math.Min(7, Commit.Length)]}";
}

public sealed record OperationRename(string From, string To, string At);

public sealed record RedactionException(string Schema, string Field, string Reason);

/// <summary>The lists tools/ApiDocuments generates from the documents; verify recomputes them.</summary>
/// <param name="Operations">Every operation any bundled document has, by tool name.</param>
/// <param name="Secrets">By operationId, the response fields any document marks secret (<see cref="Redaction.Scan"/>), less the exceptions.</param>
public sealed record GeneratedLists(IReadOnlyList<OperationEntry> Operations, IReadOnlyDictionary<string, IReadOnlyList<SecretField>> Secrets);

/// <param name="Since">The first console version whose document has it.</param>
/// <param name="OfficialSince">The first console version whose official document has it; null while only community copies do.</param>
public sealed record OperationEntry(string Tool, string OperationId, string Method, string Path, string Since, string? OfficialSince)
{
    [JsonIgnore] public bool IsWrite => Method != "GET";
}

public sealed record SecretField(string Schema, string Field);

/// <summary>How the document was chosen for a console.</summary>
public enum MatchKind
{
    /// <summary>The console's version is one a source published; its document has the same contract.</summary>
    Exact,
    /// <summary>No source published the console's version; the document is the nearest lower one's.</summary>
    NearestLower,
    /// <summary>The console is newer than every known version: the newest document.</summary>
    Newer,
    /// <summary>The console is older than every known version: the oldest document.</summary>
    Older,
    /// <summary>The console answered, but with no version this server can read: the default document.</summary>
    Unreadable,
    /// <summary>The console's version was not read: the default document.</summary>
    NotRead,
    /// <summary>UNIFI_API_DOCUMENT names the document.</summary>
    Pinned,
}

/// <summary>The document chosen for a console version, and why.</summary>
/// <param name="Console">The console's version exactly as it reported it; null when it was not read or not reported.</param>
/// <param name="Via">For <see cref="MatchKind.Exact"/> and <see cref="MatchKind.NearestLower"/>, the known version that led to the document.</param>
/// <param name="Reason">For <see cref="MatchKind.NotRead"/> and <see cref="MatchKind.Unreadable"/>, why there is no version.</param>
/// <param name="Warning">What the owner should know: a console outside the bundle, or a version that cannot be read.</param>
public sealed record DocumentMatch(ManifestDocument Document, MatchKind Kind, string? Console, string? Via, string? Reason, string? Warning)
{
    /// <summary>How the document relates to the console, for the API document line.</summary>
    public string How => Kind switch
    {
        MatchKind.Pinned => "pinned by UNIFI_API_DOCUMENT",
        MatchKind.Exact when NetworkVersion.Parse(Console) is { } c && c.ToString() == Document.Version => "the console's own version",
        MatchKind.Exact => $"the same contract as the console's {Console}",
        MatchKind.NearestLower => $"the nearest lower to the console's {Console} (it serves {Via})",
        MatchKind.Newer => $"the newest bundled, older than the console's {Console}",
        MatchKind.Older => $"the oldest bundled, newer than the console's {Console}",
        MatchKind.Unreadable => $"the default: {Reason}",
        _ => $"the default: the console's version was not read ({Reason})",
    };
}

/// <summary>
/// The API documents bundled in this build (openapi/network/, embedded) and the manifest that lists them. Each document is
/// parsed only when first asked for, then kept. <see cref="Match"/> picks the one that fits a console version.
/// </summary>
public sealed class BundledDocuments
{
    public const string Auto = "auto";
    public const string OfficialOnly = "official";

    /// <summary>The embedded resources' prefix: openapi/network/&lt;version&gt;.json and openapi/network/manifest.json.</summary>
    public const string Prefix = "openapi/network/";

    /// <summary>How the manifest is written and read: camelCase, indented.</summary>
    public static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static readonly Lazy<BundledDocuments> Bundled = new(() =>
    {
        var assembly = typeof(BundledDocuments).Assembly;
        Stream Open(string name) => assembly.GetManifestResourceStream(Prefix + name)
            ?? throw new InvalidOperationException($"The embedded {Prefix}{name} is missing.");
        using var manifest = Open("manifest.json");
        return new BundledDocuments(ReadManifest(manifest), Open);
    });

    /// <summary>The documents built into this server.</summary>
    public static BundledDocuments Embedded => Bundled.Value;

    private readonly Func<string, Stream> _open;
    private readonly ConcurrentDictionary<string, Lazy<OpenApiCatalog>> _catalogs = new(StringComparer.Ordinal);
    private readonly (NetworkVersion Version, string Raw, ManifestDocument Document)[] _known;

    /// <param name="open">Opens a file of the bundle by name: a document's version and .json, or manifest.json.</param>
    public BundledDocuments(DocumentManifest manifest, Func<string, Stream> open)
    {
        Manifest = manifest;
        _open = open;
        Documents = manifest.Documents.OrderBy(d => d.Parsed).ToList();
        var byVersion = Documents.ToDictionary(d => d.Version, StringComparer.Ordinal);
        Default = byVersion[manifest.Default];
        _known = manifest.Versions
            .Select(v => (NetworkVersion.Parse(v.Key) ?? throw new InvalidOperationException($"manifest: '{v.Key}' is not a version."), v.Key, byVersion[v.Value]))
            .OrderBy(v => v.Item1)
            .ToArray();
        CheckForward();
    }

    /// <summary>
    /// The version map moves forward: every version a later document serves is above every version an earlier one serves,
    /// and the oldest known version maps to the oldest document. The tools tell "came in later" from
    /// "not in this document" by comparing an operation's first console version with a document's version, which is
    /// right only then. tools/ApiDocuments verify checks it too; this makes a bad manifest fail at load, not answer wrongly.
    /// </summary>
    /// <exception cref="InvalidOperationException">The map goes back, or does not start at the oldest document.</exception>
    private void CheckForward()
    {
        if (_known.Length == 0) throw new InvalidOperationException("manifest: the versions map is empty.");
        if (_known[0].Document != Documents[0])
            throw new InvalidOperationException(
                $"manifest: the oldest known version, {_known[0].Raw}, maps to {_known[0].Document.Version}, not the oldest document, {Documents[0].Version}.");
        for (var i = 1; i < _known.Length; i++)
            if (_known[i].Document.Parsed < _known[i - 1].Document.Parsed)
                throw new InvalidOperationException(
                    $"manifest: {_known[i].Raw} maps to {_known[i].Document.Version}, older than {_known[i - 1].Raw}'s {_known[i - 1].Document.Version}.");
    }

    /// <summary>The documents in a folder laid out as openapi/network/ is: for tools/ApiDocuments and the tests.</summary>
    public static BundledDocuments FromDirectory(string directory)
    {
        using var manifest = File.OpenRead(Path.Combine(directory, "manifest.json"));
        return new BundledDocuments(ReadManifest(manifest), name => File.OpenRead(Path.Combine(directory, name)));
    }

    public static DocumentManifest ReadManifest(Stream stream) =>
        JsonSerializer.Deserialize<DocumentManifest>(stream, ManifestJson) ?? throw new InvalidOperationException("The manifest is empty.");

    public DocumentManifest Manifest { get; }

    /// <summary>Every document, oldest first.</summary>
    public IReadOnlyList<ManifestDocument> Documents { get; }

    /// <summary>The document for a console whose version is not known: the newest official one.</summary>
    public ManifestDocument Default { get; }

    public ManifestDocument? Find(string version) => Documents.FirstOrDefault(d => d.Version == version);

    /// <summary>The console versions a document serves, oldest first.</summary>
    public IReadOnlyList<string> Serves(ManifestDocument document) =>
        _known.Where(k => k.Document == document).Select(k => k.Raw).ToList();

    /// <summary>The document's operations, parsed the first time it is asked for and kept.</summary>
    public OpenApiCatalog Catalog(ManifestDocument document) =>
        _catalogs.GetOrAdd(document.Version, v => new Lazy<OpenApiCatalog>(() =>
        {
            using var stream = _open(v + ".json");
            return OpenApiCatalog.Parse(stream);
        })).Value;

    /// <summary>The operation entry for a tool name in any bundled document, or null.</summary>
    public OperationEntry? Operation(string tool) => Manifest.Generated.Operations.FirstOrDefault(o => o.Tool == tool);

    /// <summary>
    /// Why <paramref name="catalog"/>, the document for the console, lacks a name another bundled document has: renamed
    /// since, or added in a later version. Null when no bundled document has it either.
    /// </summary>
    public string? Elsewhere(OpenApiCatalog catalog, string tool)
    {
        if (Manifest.Renames.FirstOrDefault(r => r.From == tool && catalog.Find(r.To) is not null) is { } rename)
            return $"{tool} was renamed {rename.To} in UniFi Network {rename.At}: use {rename.To}.";
        if (Operation(tool) is not { } entry) return null;
        return NetworkVersion.Parse(entry.Since) > NetworkVersion.Parse(catalog.Version)
            ? $"{tool} came in with UniFi Network {entry.Since}. API document {catalog.Version}, the one for this console, does not have it, so the console may not either."
            : $"{tool} is not in API document {catalog.Version}, the one for this console.";
    }

    /// <summary>
    /// Why <paramref name="setting"/> is not a value UNIFI_API_DOCUMENT takes, or null when it is: <c>auto</c>,
    /// <c>official</c> or the exact version of a bundled document.
    /// </summary>
    public string? CheckSetting(string setting) =>
        setting is Auto or OfficialOnly || Find(setting) is not null
            ? null
            : $"UNIFI_API_DOCUMENT takes auto, official or a bundled document's exact version, not '{setting}'. "
              + $"The bundled documents are: {string.Join(", ", Documents.Select(d => d.Version))}.";

    /// <summary>
    /// The document for a console. With a readable version: the document of that exact version, else of the nearest
    /// lower known version, else the newest (a console newer than all of them) or the oldest (older than all), each of
    /// those two with a warning. With no reading or no readable version: <see cref="Default"/>, with the reason.
    /// <c>official</c> does the same over the official documents only; a version pins its document.
    /// </summary>
    public DocumentMatch Match(ConsoleReading? reading, string setting)
    {
        if (setting is not (Auto or OfficialOnly))
            return new(Find(setting) ?? throw new ArgumentException(CheckSetting(setting)), MatchKind.Pinned, reading?.Version, null, null, null);
        if (reading is null)
            return new(Default, MatchKind.NotRead, null, null, "the server has not asked the console yet", null);
        if (!reading.Read)
            return new(Default, MatchKind.NotRead, null, null, reading.Failure, null);
        if (reading.Version is not { } raw)
            return new(Default, MatchKind.Unreadable, null, null, "the console did not report its version",
                $"The console did not report its UniFi Network version, so this server uses API document {Default.Version}.");
        if (NetworkVersion.Parse(raw) is not { } version)
            return new(Default, MatchKind.Unreadable, raw, null, $"the console's version '{raw}' is not major.minor.patch",
                $"UniFi Network reported its version as '{raw}', which this server cannot read as major.minor.patch, so it uses API document {Default.Version}.");

        var known = setting == OfficialOnly ? _known.Where(k => k.Document.IsOfficial).ToArray() : _known;
        var exact = known.FirstOrDefault(k => k.Version == version);
        if (exact.Document is not null) return new(exact.Document, MatchKind.Exact, raw, exact.Raw, null, null);
        var newest = known[^1];
        if (version > newest.Version)
            return new(newest.Document, MatchKind.Newer, raw, newest.Raw, null,
                setting == OfficialOnly
                    ? $"UniFi Network {raw} is newer than every official API document in this release, so this server uses {newest.Document.Version}. UNIFI_API_DOCUMENT=official leaves out the community copies, which may cover it."
                    : $"UniFi Network {raw} is newer than every API document in this release, so this server uses the newest, {newest.Document.Version}. Operations and fields added since are missing: look for a newer unifi-mcp release.");
        var oldest = known[0];
        if (version < oldest.Version)
            return new(oldest.Document, MatchKind.Older, raw, oldest.Raw, null,
                $"UniFi Network {raw} is older than every API document in this release, so this server uses the oldest, {oldest.Document.Version}. Operations it lists that your console does not have fail with 404.");
        var lower = known.Last(k => k.Version < version);
        return new(lower.Document, MatchKind.NearestLower, raw, lower.Raw, null, null);
    }
}
