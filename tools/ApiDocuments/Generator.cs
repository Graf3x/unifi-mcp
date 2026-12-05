using UnifiMcp;

namespace ApiDocumentsTool;

/// <summary>The manifest's generated parts, computed from the documents themselves.</summary>
public static class Generator
{
    /// <summary>
    /// Every operation any document has, with the first console version whose document has it and the first whose
    /// official document has it; and per operation, the response fields any document marks secret, less the exceptions.
    /// </summary>
    public static GeneratedLists Lists(DocumentManifest manifest, BundleFolder folder) => Lists(manifest, folder.Read);

    /// <summary>The same, reading each document's file through <paramref name="read"/>, which may not be on disk yet.</summary>
    public static GeneratedLists Lists(DocumentManifest manifest, Func<string, DocumentFile> read)
    {
        var documents = manifest.Documents.OrderBy(d => d.Parsed).ToList();
        var firstServed = FirstServed(manifest);
        var operations = new Dictionary<string, OperationEntry>(StringComparer.Ordinal);
        var secrets = new Dictionary<string, SortedSet<SecretField>>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            var file = read(document.Version);
            var since = firstServed.GetValueOrDefault(document.Version, document.Version);
            foreach (var op in file.Catalog().Operations)
            {
                if (!operations.TryGetValue(op.ToolName, out var entry))
                    entry = operations[op.ToolName] = new(op.ToolName, op.OperationId, op.Method.Method, op.Path, since, null);
                // The earliest version that has it, whatever order the documents come in.
                if (Earlier(since, entry.Since)) entry = operations[op.ToolName] = entry with { Since = since };
                if (document.IsOfficial && (entry.OfficialSince is null || Earlier(since, entry.OfficialSince)))
                    operations[op.ToolName] = entry with { OfficialSince = since };
            }
            foreach (var (operationId, fields) in Redaction.Scan(file.Json))
                foreach (var field in fields.Where(f => !manifest.RedactionExceptions.Any(e => e.Schema == f.Schema && e.Field == f.Field)))
                {
                    if (!secrets.TryGetValue(operationId, out var set)) set = secrets[operationId] = new(FieldOrder.Instance);
                    set.Add(field);
                }
        }
        return new GeneratedLists(
            operations.Values.OrderBy(o => o.Tool, StringComparer.Ordinal).ToList(),
            secrets.OrderBy(s => s.Key, StringComparer.Ordinal)
                .ToDictionary(s => s.Key, s => (IReadOnlyList<SecretField>)s.Value.ToList(), StringComparer.Ordinal));
    }

    private static bool Earlier(string a, string b) => NetworkVersion.Parse(a) < NetworkVersion.Parse(b);

    /// <summary>For each document, the oldest console version it serves.</summary>
    public static Dictionary<string, string> FirstServed(DocumentManifest manifest) =>
        manifest.Versions
            .GroupBy(v => v.Value, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MinBy(v => NetworkVersion.Parse(v.Key))!.Key, StringComparer.Ordinal);

    /// <summary>The versions map in version order, as the manifest keeps it.</summary>
    public static IReadOnlyDictionary<string, string> Ordered(IEnumerable<KeyValuePair<string, string>> versions) =>
        versions.OrderBy(v => NetworkVersion.Parse(v.Key)).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);

    private sealed class FieldOrder : IComparer<SecretField>
    {
        public static readonly FieldOrder Instance = new();

        public int Compare(SecretField? x, SecretField? y) =>
            string.CompareOrdinal(x?.Schema, y?.Schema) is var c and not 0 ? c : string.CompareOrdinal(x?.Field, y?.Field);
    }
}
