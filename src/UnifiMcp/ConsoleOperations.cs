namespace UnifiMcp;

/// <summary>Where an operation stands under the current settings.</summary>
public enum WriteState
{
    /// <summary>A read: always on, run through <see cref="ReadOperationTool"/>.</summary>
    Read,
    /// <summary>A write, with UNIFI_ALLOW_WRITES off.</summary>
    WritesOff,
    /// <summary>A write, with writes on but left out of UNIFI_WRITE_TOOLS.</summary>
    NotListed,
    /// <summary>
    /// A write only community copies of the API document have so far, with writes on and UNIFI_WRITE_TOOLS unset: off until
    /// the owner names it, or an official document has it.
    /// </summary>
    CommunityOnly,
    /// <summary>A write the document chosen at startup does not have (the console has moved on since): a restart picks it up.</summary>
    NotAtStartup,
    /// <summary>An enabled write: it has its own tool.</summary>
    Enabled,
}

/// <summary>Why the document for the console now has no operation of a name.</summary>
public enum Absence
{
    /// <summary>A bundled document has it under its old name; the document now has the new one.</summary>
    Renamed,
    /// <summary>It came in with a later UniFi Network version than the document now.</summary>
    Later,
    /// <summary>A bundled document has it, but not this one, and it did not come in later.</summary>
    NotInDocument,
    /// <summary>No bundled document has it.</summary>
    Unknown,
}

/// <summary>An operation of the document for the console now, with where it stands.</summary>
public sealed class ConsoleOperation
{
    private readonly OpenApiCatalog _document;

    internal ConsoleOperation(OpenApiCatalog document, ApiOperation api, string name, WriteState state, string? disabled)
    {
        _document = document;
        Api = api;
        Name = name;
        State = state;
        Disabled = disabled;
    }

    /// <summary>The operation as the document for the console now has it, under the console's own name.</summary>
    public ApiOperation Api { get; }

    /// <summary>
    /// The name to give the client: the console's own, unless call_read_operation's schema lacks it and has the name a
    /// rename gave it (the console fits an older document than the version read at startup), and then that one, which
    /// runs it.
    /// </summary>
    public string Name { get; }

    public WriteState State { get; }

    /// <summary>Why a write has no tool, as one phrase every tool uses; null for a read or an enabled write.</summary>
    public string? Disabled { get; }

    /// <summary>Its parameters, request body and, for a read, response schema, from the document it came from, under <see cref="Name"/>.</summary>
    public string Describe() => _document.Describe(Api, Name);
}

/// <summary>The answer to a name: the operation in the document for the console now, or why that document has none.</summary>
/// <param name="Why">The reason, in words, when it is absent; null when it was found or no bundled document has it.</param>
public sealed record OperationLookup(ConsoleOperation? Found, Absence? Missing, string? Why);

/// <summary>An operation only a newer bundled document has, known only by name: the manifest keeps no summary for it.</summary>
/// <param name="Since">The first UniFi Network version whose document has it.</param>
public sealed record LaterOperation(string Tool, string Since);

/// <summary>What a search found.</summary>
/// <param name="Document">The version of the document searched: the one for the console now.</param>
/// <param name="Matches">Its operations that match, in document order.</param>
/// <param name="Later">The names that match which only newer documents have.</param>
public sealed record OperationSearch(string Document, IReadOnlyList<ConsoleOperation> Matches, IReadOnlyList<LaterOperation> Later);

/// <summary>
/// The one place that answers "can this operation be called on this console, and if not, why". It holds the document
/// chosen at startup, which the tool list and the enabled writes come from for the life of the process, and follows the
/// console's reading (<see cref="ConsoleVersion.Current"/>) for the document now. Built once when the host is built.
/// </summary>
/// <remarks>
/// The enabled writes are the write operations that get a tool: none with UNIFI_ALLOW_WRITES off; else those of the
/// startup document that an official document has, or only those UNIFI_WRITE_TOOLS names (which may name a
/// community-only one). A write that is not enabled has no tool registered, and that is what enforces the list:
/// <see cref="UnifiClient"/>'s own gate checks only UNIFI_ALLOW_WRITES.
/// </remarks>
public sealed class ConsoleOperations
{
    private readonly Settings _settings;
    private readonly BundledDocuments _documents;
    private readonly DocumentMatch _boot;
    private readonly OpenApiCatalog _startup;
    private readonly Func<ConsoleVersion>? _console;
    private readonly IReadOnlySet<string> _enabled;
    private readonly IReadOnlySet<string> _startupWrites;
    private readonly IReadOnlySet<string> _communityOnly;
    private readonly IReadOnlySet<string> _named;
    private readonly IReadOnlyList<OperationEntry> _missing;
    private readonly IReadOnlySet<string> _accepted;

    /// <summary>
    /// Checks the names in UNIFI_WRITE_TOOLS against every write of every bundled document, even with writes off, so a typo
    /// shows before writes are turned on and whatever the console runs. A name only a newer document has is not an error:
    /// it is a warning in the startup log and a note in getting_started.
    /// </summary>
    /// <param name="boot">The document chosen at startup.</param>
    /// <param name="console">The console's version, for the document now; null stays on <paramref name="boot"/> (a host
    /// built with no console, as the startup line's tests are). A function, because the host builds it after this.</param>
    /// <exception cref="ArgumentException">A name in UNIFI_WRITE_TOOLS is not a write of any bundled document.</exception>
    public ConsoleOperations(Settings settings, BundledDocuments documents, DocumentMatch boot, Func<ConsoleVersion>? console = null)
    {
        _settings = settings;
        _documents = documents;
        _boot = boot;
        _console = console;
        _startup = documents.Catalog(boot.Document);

        var writes = _startup.Operations.Where(o => o.IsWrite).ToList();
        var union = documents.Manifest.Generated.Operations;
        var missing = new List<OperationEntry>();
        if (settings.WriteTools is { } named)
        {
            // Exact names only: a near miss is not guessed at, because a guess could switch on a write the owner did not mean.
            var all = union.Where(o => o.IsWrite).Select(o => o.Tool).ToHashSet(StringComparer.Ordinal);
            if (named.FirstOrDefault(n => !all.Contains(n)) is { } bad)
            {
                var what = union.Any(o => o.Tool == bad && !o.IsWrite)
                    ? $"'{bad}' is a read operation, and reads are always on; list only write tools."
                    : $"'{bad}' is not a write tool. Names are exact and case-sensitive, with no wildcards.";
                throw new ArgumentException($"UNIFI_WRITE_TOOLS: {what} The write tools are: {string.Join(", ", all.Order(StringComparer.Ordinal))}.");
            }
            missing.AddRange(named.Distinct(StringComparer.Ordinal).Where(n => writes.All(o => o.ToolName != n))
                .Select(n => union.First(o => o.Tool == n)));
        }
        // A write first seen in a community copy waits for an official document, unless the owner names it.
        _communityOnly = union.Where(o => o.IsWrite && o.OfficialSince is null).Select(o => o.Tool).ToHashSet(StringComparer.Ordinal);
        EnabledWrites = !settings.AllowWrites ? []
            : settings.WriteTools is { } only ? writes.Where(o => only.Contains(o.ToolName, StringComparer.Ordinal)).ToList()
            : writes.Where(o => !_communityOnly.Contains(o.ToolName)).ToList();
        _enabled = EnabledWrites.Select(o => o.ToolName).ToHashSet(StringComparer.Ordinal);
        _startupWrites = writes.Select(o => o.ToolName).ToHashSet(StringComparer.Ordinal);
        _named = (settings.WriteTools ?? []).ToHashSet(StringComparer.Ordinal);
        _missing = missing;

        // With no version read, the startup document is a guess: the console may fit an older one, whose old names (the
        // renamed reads) the startup document lacks.
        var others = boot.Kind is MatchKind.NotRead or MatchKind.Unreadable
            ? union.Where(o => _startup.Find(o.Tool) is null)
            : Later(_startup);
        AcceptedReads =
        [
            .. _startup.Operations.Where(o => !o.IsWrite).Select(o => o.ToolName),
            .. others.Where(o => !o.IsWrite).Select(o => o.Tool),
        ];
        _accepted = AcceptedReads.ToHashSet(StringComparer.Ordinal);
        ReadCategories = _startup.Operations.Where(o => !o.IsWrite).Select(o => o.Tag).Distinct().Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The enabled writes, in the startup document's order, each once: one tool each.</summary>
    public IReadOnlyList<ApiOperation> EnabledWrites { get; }

    // ---- 1. Look up a name ---------------------------------------------------------------------------------------------

    /// <summary>The operation of this name in the document for the console now, or why that document has none.</summary>
    public OperationLookup Lookup(string name)
    {
        var document = Now();
        if (document.Find(name) is { } op) return new(Of(document, op), null, null);
        // A new name on a document from before the rename runs as the old one: a rename keeps its route.
        if (_documents.Manifest.Renames.FirstOrDefault(r => r.To == name && document.Find(r.From) is not null) is { } older)
            return new(Of(document, document.Find(older.From)!), null, null);
        if (_documents.Manifest.Renames.FirstOrDefault(r => r.From == name && document.Find(r.To) is not null) is { } rename)
            return new(null, Absence.Renamed, $"{name} was renamed {rename.To} in UniFi Network {rename.At}: use {rename.To}.");
        if (_documents.Manifest.Generated.Operations.FirstOrDefault(o => o.Tool == name) is not { } entry)
            return new(null, Absence.Unknown, null);
        return IsLater(entry, document)
            ? new(null, Absence.Later, $"{name} came in with UniFi Network {entry.Since}. API document {document.Version}, the one for this console, does not have it, so the console may not either.")
            : new(null, Absence.NotInDocument, $"{name} is not in API document {document.Version}, the one for this console.");
    }

    // ---- 2. Search by words --------------------------------------------------------------------------------------------

    /// <summary>
    /// The operations of the document for the console now whose name (its own or the one it goes by), category and summary
    /// hold every word, and the names that hold every word which only newer documents have. A newer name the document
    /// runs through a rename is not one of those.
    /// </summary>
    public OperationSearch Search(IReadOnlyCollection<string> words)
    {
        var document = Now();
        var matches = document.Operations
            .Select(o => Of(document, o))
            .Where(o => words.All(w => $"{o.Api.ToolName} {o.Name} {o.Api.Tag} {o.Api.Summary}".Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var later = Later(document)
            .Where(o => !_documents.Manifest.Renames.Any(r => r.To == o.Tool && document.Find(r.From) is not null))
            .Where(o => words.All(w => o.Tool.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Select(o => new LaterOperation(o.Tool, o.Since))
            .ToList();
        return new(document.Version, matches, later);
    }

    // ---- 3. The reads call_read_operation accepts -----------------------------------------------------------------------

    /// <summary>
    /// The names call_read_operation's schema accepts: the startup document's reads, then those a newer bundled document
    /// adds, so a client that enforces the schema can still run a read the console gains by an upgrade. Names a newer
    /// document dropped (the renamed ones) are left out, unless no version was read at startup: then the console may turn
    /// out to fit an older document, and they are in too. Every call is still looked up in the document for the console
    /// now, where a new name also finds its old one, and an old name this list lacks goes by the new one
    /// (<see cref="ConsoleOperation.Name"/>).
    /// </summary>
    public IReadOnlyList<string> AcceptedReads { get; }

    /// <summary>The categories of the startup document's reads, for call_read_operation's description.</summary>
    public IReadOnlyList<string> ReadCategories { get; }

    // ---- 4. Prose about writes ----------------------------------------------------------------------------------------

    /// <summary>The Changes paragraph of getting_started: whether writes are on, which are listed, and how a write is approved.</summary>
    public string Changes()
    {
        var all = _startupWrites.Count;
        if (!_settings.AllowWrites)
            return $"This server is read-only: {all} write operations exist but are not listed, because UNIFI_ALLOW_WRITES is off. `describe_operation` still shows them.";
        var limited = _settings.WriteTools is not null;
        var listed = !limited
            ? $"{EnabledWrites.Count} write tools are listed"
            : $"{EnabledWrites.Count} of {all} write tools are listed, because the owner limited them with UNIFI_WRITE_TOOLS; the others cannot be called, and `describe_operation` still shows them";
        var communityOnly = _communityOnly.Count(_startupWrites.Contains);
        if (!limited && communityOnly > 0)
            listed += $" (the other {communityOnly}, which only community copies of the API document have so far, stay off unless the owner names them in UNIFI_WRITE_TOOLS)";
        foreach (var missing in _missing)
            listed += $"; UNIFI_WRITE_TOOLS names `{missing.Tool}`, but API document {_boot.Document.Version} does not have it (from UniFi Network {missing.Since})";
        return $"Writes are on: {listed}. Each is marked destructive and asks the owner to approve it on a confirmation form that shows the whole change; a change too big for the form is refused, so make smaller changes. "
               + (_settings.AllowConfirmFallback
                   ? "UNIFI_ALLOW_CONFIRM_FALLBACK is on: a client that cannot show the form runs a write when `confirm` is set to its own tool name (without it you get a preview and nothing is sent). Show the owner the preview and wait for their yes before confirming."
                   : "`confirm` does nothing. A client that cannot show the form can write only if this page names an approvals page for the owner above; otherwise it is refused every write, and the owner can allow it with UNIFI_ALLOW_CONFIRM_FALLBACK=true.");
    }

    /// <summary>The writes part of the startup line: off, ON, or ON with how many tools UNIFI_WRITE_TOOLS leaves.</summary>
    public string WritesSummary()
    {
        if (!_settings.AllowWrites) return "off";
        if (_settings.WriteTools is null) return "ON";
        var count = EnabledWrites.Count;
        return $"ON ({count} tool{(count == 1 ? "" : "s")}, UNIFI_WRITE_TOOLS)";
    }

    /// <summary>
    /// What the startup log says about the write settings: a warning for each write UNIFI_WRITE_TOOLS names that the
    /// startup document lacks, and a note when the list is set but writes are off.
    /// </summary>
    public IEnumerable<(LogLevel Level, string Text)> StartupLog()
    {
        foreach (var m in _missing)
            yield return (LogLevel.Warning,
                $"UNIFI_WRITE_TOOLS names {m.Tool}, which API document {_boot.Document.Version} does not have (it came in with UniFi Network {m.Since}), so it has no tool.");
        if (_settings.WriteTools is not null && !_settings.AllowWrites)
            yield return (LogLevel.Information, "UNIFI_WRITE_TOOLS has no effect while UNIFI_ALLOW_WRITES is not true: no write tools are registered.");
    }

    /// <summary>
    /// The API document the tool list was built on, for the setup page; when the console has moved on, also the one that
    /// fits it now, and that a restart picks up its write tools (or, for an older one, rebuilds the tool list for it).
    /// </summary>
    public string DocumentsInUse()
    {
        var startup = $"UniFi Network API {_boot.Document.Version}";
        var now = Current();
        // Only a version that was read moves the document, as in ConsoleVersion: an unreadable one falls back to the
        // default, which is no upgrade.
        if (now.Document == _boot.Document || now.Kind is MatchKind.Unreadable or MatchKind.NotRead) return startup;
        return NetworkVersion.Parse(now.Document.Version) > NetworkVersion.Parse(_boot.Document.Version)
            ? $"{startup}; the console now fits {now.Document.Version}, so restart the server to pick up the write tools"
            : $"{startup}; the console now fits {now.Document.Version}, so restart the server to rebuild the tool list for it";
    }

    /// <summary>
    /// The document for one reading: the setup page's key check matches the reading it just took, not whichever came last.
    /// </summary>
    public ManifestDocument DocumentFor(ConsoleReading reading) => _documents.Match(reading, _settings.ApiDocument).Document;

    // ---- Private ------------------------------------------------------------------------------------------------------

    private DocumentMatch Current() => _console?.Invoke().Current ?? _boot;

    private OpenApiCatalog Now() => _documents.Catalog(Current().Document);

    private ConsoleOperation Of(OpenApiCatalog document, ApiOperation op)
    {
        var state = StateOf(op);
        return new(document, op, NameOf(op), state, Phrase(state));
    }

    /// <summary>
    /// A read whose name call_read_operation's schema lacks goes by the newer name a rename gave it, when the schema has
    /// that one: the console fits an older document than the version read at startup, and Lookup runs the newer name as it.
    /// </summary>
    private string NameOf(ApiOperation op) =>
        op.IsWrite || _accepted.Contains(op.ToolName) ? op.ToolName
        : _documents.Manifest.Renames.FirstOrDefault(r => r.From == op.ToolName && _accepted.Contains(r.To))?.To ?? op.ToolName;

    private WriteState StateOf(ApiOperation op) =>
        !op.IsWrite ? WriteState.Read
        : !_settings.AllowWrites ? WriteState.WritesOff
        : _enabled.Contains(op.ToolName) ? WriteState.Enabled
        // What the settings leave out first: a restart would leave those out too.
        : _settings.WriteTools is not null && !_named.Contains(op.ToolName) ? WriteState.NotListed
        : _settings.WriteTools is null && _communityOnly.Contains(op.ToolName) ? WriteState.CommunityOnly
        : !_startupWrites.Contains(op.ToolName) ? WriteState.NotAtStartup
        : WriteState.NotListed;

    /// <summary>The one phrase for each disabled state; every tool frames it its own way.</summary>
    private static string? Phrase(WriteState state) => state switch
    {
        WriteState.WritesOff => "UNIFI_ALLOW_WRITES is off",
        WriteState.NotListed => "the owner left it out of UNIFI_WRITE_TOOLS",
        WriteState.CommunityOnly => "only community copies of the API document have it so far; the owner can name it in UNIFI_WRITE_TOOLS",
        WriteState.NotAtStartup => "the console was upgraded after the server started, and write tools are chosen at startup; a restart picks it up",
        _ => null,
    };

    /// <summary>The operations newer documents add that <paramref name="document"/> lacks, in manifest order.</summary>
    private IEnumerable<OperationEntry> Later(OpenApiCatalog document) =>
        _documents.Manifest.Generated.Operations.Where(o => document.Find(o.Tool) is null && IsLater(o, document));

    /// <summary>
    /// Whether an operation came in after <paramref name="document"/>: its first console version is above the document's.
    /// That compares a console version with a document version, which holds because the version map moves forward
    /// (<see cref="BundledDocuments"/> checks it at load).
    /// </summary>
    private static bool IsLater(OperationEntry entry, OpenApiCatalog document) =>
        NetworkVersion.Parse(entry.Since) > NetworkVersion.Parse(document.Version);
}
