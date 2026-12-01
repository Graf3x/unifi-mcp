using System.Text;
using UnifiMcp;

namespace ApiDocumentsTool;

/// <summary>
/// The README's table of write tools, the names an owner picks from for UNIFI_WRITE_TOOLS: every write any bundled
/// document has, with the UniFi Network version it came in with. WriteToolsReadmeTests checks the README against it.
/// </summary>
public static class WriteToolsTable
{
    public const string Start = "<!-- write-tools:start -->";
    public const string End = "<!-- write-tools:end -->";

    /// <summary>One row per write tool, by category then name, as it goes between the README's markers.</summary>
    public static string Markdown(BundledDocuments bundle)
    {
        var sb = new StringBuilder();
        sb.Append("| Tool | Category | What it does | Deletes | Since |\n|---|---|---|---|---|\n");
        var rows = bundle.Manifest.Generated.Operations.Where(o => o.IsWrite).Select(entry =>
        {
            // The category and summary as the newest document that has the operation states them.
            var op = bundle.Documents.Reverse().Select(d => bundle.Catalog(d).Find(entry.Tool)).First(o => o is not null)!;
            return (Entry: entry, Op: op);
        });
        foreach (var (entry, op) in rows.OrderBy(r => r.Op.Tag, StringComparer.Ordinal).ThenBy(r => r.Entry.Tool, StringComparer.Ordinal))
        {
            var since = entry.OfficialSince is null ? $"{entry.Since}, community copy only" : entry.Since;
            sb.Append($"| `{entry.Tool}` | {Cell(op.Tag)} | {Cell(op.Summary)} | {(op.Method == HttpMethod.Delete ? "yes" : "no")} | {since} |\n");
        }
        return sb.ToString().TrimEnd('\n');
    }

    // A pipe in a summary would end the cell early, and a line break the row.
    private static string Cell(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|").Trim();
}
