using System.Text.Json.Nodes;
using UnifiMcp;

namespace ApiDocumentsTool;

/// <summary>How much the prose (descriptions, summaries, titles) moved between two documents.</summary>
/// <param name="Total">Prose texts in the older document.</param>
public sealed record ProseChange(int Total, int Changed, int Added, int Removed);

/// <summary>
/// What changed from one API document to another, read from the documents' structure. <c>add</c> prints it against the
/// nearest lower document (and an official copy against the mirror's copy of the same version); <c>verify</c> uses its
/// removals, which must never happen between neighbours unless a manifest note says why.
/// </summary>
public sealed record DocumentComparison
{
    public required bool SameContract { get; init; }

    /// <summary>"METHOD /path (tool_name)", for operations only the newer document has.</summary>
    public required IReadOnlyList<string> OperationsAdded { get; init; }

    /// <summary>"METHOD /path (tool_name)", for operations only the older document has.</summary>
    public required IReadOnlyList<string> OperationsRemoved { get; init; }

    /// <summary>"METHOD /path: field.path" (or "?name" for a query parameter) the newer document requires and the older did not.</summary>
    public required IReadOnlyList<string> NewlyRequired { get; init; }

    /// <summary>"Place: VALUE" for each enum value only the newer document has.</summary>
    public required IReadOnlyList<string> EnumValuesAdded { get; init; }

    /// <summary>"Place: VALUE" for each enum value only the older document has, where both documents have that enum.</summary>
    public required IReadOnlyList<string> EnumValuesRemoved { get; init; }

    /// <summary>"operationId: Schema.field" for each answer field only the newer document marks secret.</summary>
    public required IReadOnlyList<string> NewSecretFields { get; init; }

    /// <summary>"METHOD /path: {name} was type/format, is type/format", for operations both documents have.</summary>
    public required IReadOnlyList<string> PathParameterChanges { get; init; }

    public required ProseChange Prose { get; init; }

    public bool HasStructuralChanges =>
        !SameContract || OperationsAdded.Count + OperationsRemoved.Count + NewlyRequired.Count + EnumValuesAdded.Count
        + EnumValuesRemoved.Count + NewSecretFields.Count + PathParameterChanges.Count > 0;

    /// <summary>The comparison in words, one line per kind of change; the last line is always the prose.</summary>
    public IEnumerable<string> Lines()
    {
        yield return !SameContract ? "Contract: different."
            : Prose.Changed + Prose.Added + Prose.Removed > 0 ? "Contract: the same; only prose differs."
            : "Contract: the same, and so is the prose.";
        foreach (var (label, items) in new[]
                 {
                     ("Operations added", OperationsAdded), ("Operations removed", OperationsRemoved),
                     ("Newly required request fields", NewlyRequired), ("Enum values added", EnumValuesAdded),
                     ("Enum values removed", EnumValuesRemoved), ("Fields newly marked secret", NewSecretFields),
                     ("Path parameters changed", PathParameterChanges),
                 })
            if (items.Count > 0) yield return $"{label}: {string.Join("; ", items)}";
        yield return $"Prose: {Prose.Changed} of {Prose.Total} prose texts changed, {Prose.Added} added, {Prose.Removed} removed.";
    }

    public static DocumentComparison Compare(DocumentFile older, DocumentFile newer)
    {
        var (oldOps, newOps) = (Operations(older), Operations(newer));
        var both = oldOps.Keys.Intersect(newOps.Keys).ToList();

        var (oldReq, newReq) = (Structure.Required(older.Json), Structure.Required(newer.Json));
        var newlyRequired = both.SelectMany(r => newReq.GetValueOrDefault(r, []).Except(oldReq.GetValueOrDefault(r, [])).Select(f => $"{r}: {f}"));

        var (oldEnums, newEnums) = (Structure.Enums(older.Json), Structure.Enums(newer.Json));
        var enumsAdded = newEnums.SelectMany(e => e.Value.Except(oldEnums.GetValueOrDefault(e.Key, [])).Select(v => $"{Structure.Place(e.Key)}: {v}"));
        var enumsRemoved = oldEnums.Where(e => newEnums.ContainsKey(e.Key))
            .SelectMany(e => e.Value.Except(newEnums[e.Key]).Select(v => $"{Structure.Place(e.Key)}: {v}"));

        static HashSet<string> Secrets(DocumentFile f) =>
            Redaction.Scan(f.Json).SelectMany(o => o.Value.Select(s => $"{o.Key}: {s.Schema}.{s.Field}")).ToHashSet(StringComparer.Ordinal);

        var (oldParams, newParams) = (Structure.PathParameters(older.Json), Structure.PathParameters(newer.Json));
        var paramChanges = both.SelectMany(r =>
            oldParams.GetValueOrDefault(r, new Dictionary<string, string>())
                .Where(p => newParams.GetValueOrDefault(r)?.GetValueOrDefault(p.Key) is { } now && now != p.Value)
                .Select(p => $"{r}: {{{p.Key}}} was {p.Value}, is {newParams[r][p.Key]}"));

        var (oldProse, newProse) = (Structure.Prose(older.Json), Structure.Prose(newer.Json));
        return new DocumentComparison
        {
            SameContract = older.Contract == newer.Contract,
            OperationsAdded = Sorted(newOps.Where(o => !oldOps.ContainsKey(o.Key)).Select(o => $"{o.Key} ({o.Value})")),
            OperationsRemoved = Sorted(oldOps.Where(o => !newOps.ContainsKey(o.Key)).Select(o => $"{o.Key} ({o.Value})")),
            NewlyRequired = Sorted(newlyRequired),
            EnumValuesAdded = Sorted(enumsAdded),
            EnumValuesRemoved = Sorted(enumsRemoved),
            NewSecretFields = Sorted(Secrets(newer).Except(Secrets(older))),
            PathParameterChanges = Sorted(paramChanges),
            Prose = new ProseChange(oldProse.Count,
                oldProse.Count(p => newProse.TryGetValue(p.Key, out var now) && now != p.Value),
                newProse.Keys.Count(k => !oldProse.ContainsKey(k)),
                oldProse.Keys.Count(k => !newProse.ContainsKey(k))),
        };
    }

    /// <summary>Route ("METHOD /path") to tool name, as the server reads the document.</summary>
    private static Dictionary<string, string> Operations(DocumentFile file) =>
        file.Catalog().Operations.ToDictionary(o => $"{o.Method.Method} {o.Path}", o => o.ToolName, StringComparer.Ordinal);

    private static List<string> Sorted(IEnumerable<string> items) => items.Distinct().Order(StringComparer.Ordinal).ToList();
}
