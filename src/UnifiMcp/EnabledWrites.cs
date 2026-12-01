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

/// <summary>
/// The enabled writes: the write operations that get a tool. None with UNIFI_ALLOW_WRITES off; else those of the
/// document chosen at startup that an official document has, or only those UNIFI_WRITE_TOOLS names (which may name a
/// community-only one). Built once when the host is built; the tool registration, the tools that mention writes and the
/// startup line all ask this one instance. A write that is not enabled has no tool registered, and that is what enforces
/// the list: <see cref="UnifiClient"/>'s own gate checks only UNIFI_ALLOW_WRITES.
/// </summary>
public sealed class EnabledWrites
{
    private readonly IReadOnlySet<string> _names;
    private readonly IReadOnlySet<string> _atStartup;
    private readonly IReadOnlySet<string> _communityOnly;
    private readonly IReadOnlySet<string> _named;

    private EnabledWrites(bool on, bool limited, IReadOnlyList<ApiOperation> operations, IReadOnlyList<ApiOperation> all,
        IReadOnlySet<string> communityOnly, IReadOnlyList<OperationEntry> missing, IReadOnlySet<string> named)
    {
        _named = named;
        On = on;
        Limited = limited;
        Operations = operations;
        AllWrites = all.Count;
        Missing = missing;
        _names = operations.Select(o => o.ToolName).ToHashSet(StringComparer.Ordinal);
        _atStartup = all.Select(o => o.ToolName).ToHashSet(StringComparer.Ordinal);
        _communityOnly = communityOnly;
    }

    /// <summary>The enabled writes, in catalog order, each once.</summary>
    public IReadOnlyList<ApiOperation> Operations { get; }

    /// <summary>How many write operations the startup document has, enabled or not.</summary>
    public int AllWrites { get; }

    /// <summary>Whether writes are on at all (UNIFI_ALLOW_WRITES).</summary>
    public bool On { get; }

    /// <summary>Whether the owner named the write tools with UNIFI_WRITE_TOOLS (whether or not writes are on).</summary>
    public bool Limited { get; }

    /// <summary>Writes UNIFI_WRITE_TOOLS names that the startup document does not have: a newer document has them.</summary>
    public IReadOnlyList<OperationEntry> Missing { get; }

    /// <summary>How many of the startup document's writes only community copies have, and so stay off unless named.</summary>
    public int CommunityOnlyCount => _communityOnly.Count(_atStartup.Contains);

    public WriteState StateOf(ApiOperation op) =>
        !op.IsWrite ? WriteState.Read
        : !On ? WriteState.WritesOff
        : _names.Contains(op.ToolName) ? WriteState.Enabled
        // What the settings leave out first: a restart would leave those out too.
        : Limited && !_named.Contains(op.ToolName) ? WriteState.NotListed
        : !Limited && _communityOnly.Contains(op.ToolName) ? WriteState.CommunityOnly
        : !_atStartup.Contains(op.ToolName) ? WriteState.NotAtStartup
        : WriteState.NotListed;

    /// <summary>One warning per named write the startup document lacks, for the startup log.</summary>
    public IEnumerable<string> Warnings(string document) => Missing.Select(m =>
        $"UNIFI_WRITE_TOOLS names {m.Tool}, which API document {document} does not have (it came in with UniFi Network {m.Since}), so it has no tool.");

    /// <summary>
    /// Checks the names in UNIFI_WRITE_TOOLS against every write of every bundled document, even with writes off, so a
    /// typo shows before writes are turned on and whatever the console runs. A name only a newer document has is not an
    /// error: it is listed in <see cref="Missing"/>.
    /// </summary>
    /// <param name="catalog">The document chosen at startup.</param>
    /// <exception cref="ArgumentException">A name in UNIFI_WRITE_TOOLS is not a write of any bundled document.</exception>
    public static EnabledWrites From(Settings settings, OpenApiCatalog catalog, BundledDocuments documents)
    {
        var all = catalog.Operations.Where(o => o.IsWrite).ToList();
        var union = documents.Manifest.Generated.Operations;
        var missing = new List<OperationEntry>();
        if (settings.WriteTools is { } named)
        {
            // Exact names only: a near miss is not guessed at, because a guess could switch on a write the owner did not mean.
            var writes = union.Where(o => o.IsWrite).Select(o => o.Tool).ToHashSet(StringComparer.Ordinal);
            if (named.FirstOrDefault(n => !writes.Contains(n)) is { } bad)
            {
                var what = union.Any(o => o.Tool == bad && !o.IsWrite)
                    ? $"'{bad}' is a read operation, and reads are always on; list only write tools."
                    : $"'{bad}' is not a write tool. Names are exact and case-sensitive, with no wildcards.";
                throw new ArgumentException($"UNIFI_WRITE_TOOLS: {what} The write tools are: {string.Join(", ", writes.Order(StringComparer.Ordinal))}.");
            }
            missing.AddRange(named.Distinct(StringComparer.Ordinal).Where(n => all.All(o => o.ToolName != n))
                .Select(n => union.First(o => o.Tool == n)));
        }
        // A write first seen in a community copy waits for an official document, unless the owner names it.
        var communityOnly = union.Where(o => o.IsWrite && o.OfficialSince is null).Select(o => o.Tool).ToHashSet(StringComparer.Ordinal);
        var enabled = !settings.AllowWrites ? []
            : settings.WriteTools is { } only ? all.Where(o => only.Contains(o.ToolName, StringComparer.Ordinal)).ToList()
            : all.Where(o => !communityOnly.Contains(o.ToolName)).ToList();
        return new EnabledWrites(settings.AllowWrites, settings.WriteTools is not null, enabled, all, communityOnly, missing,
            (settings.WriteTools ?? []).ToHashSet(StringComparer.Ordinal));
    }
}
