using System.Text.RegularExpressions;
using ApiDocumentsTool;

namespace UnifiMcp.Tests;

/// <summary>
/// The README's table of write tools, the names an owner picks from for UNIFI_WRITE_TOOLS: every write any bundled
/// document has, with the version it came in with. tools/ApiDocuments generates it (its <c>readme</c> command prints it),
/// not the server: only the docs use it.
/// </summary>
public class WriteToolsReadmeTests
{
    private static readonly BundledDocuments Bundle = BundledDocuments.Embedded;

    [Fact]
    public void The_readme_lists_every_write_tool_as_generated()
    {
        var expected = WriteToolsTable.Markdown(Bundle);
        var block = ReadmeBlock();
        // The message carries the whole block, so a contributor can paste it between the markers.
        Assert.True(block == expected,
            $"README.md's write tools table is out of date. Replace everything between {WriteToolsTable.Start} and {WriteToolsTable.End} with:\n\n{expected}");
    }

    [Fact]
    public void The_readme_table_has_one_real_write_tool_per_row()
    {
        var names = Regex.Matches(ReadmeBlock(), @"(?m)^\| `([a-z0-9_]+)` \|").Select(m => m.Groups[1].Value).ToList();
        var writes = Bundle.Manifest.Generated.Operations.Where(o => o.IsWrite).Select(o => o.Tool).ToHashSet();
        Assert.Equal(writes.Count, names.Count);
        Assert.All(names, n => Assert.True(writes.Contains(n), $"{n} is not a write tool"));
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void A_write_only_community_copies_have_says_so()
    {
        // No shipped write is community-only since 11.1.61, so this is the bundle as it was up to 11.1.58.
        var row = Regex.Match(WriteToolsTable.Markdown(HistoricBundles.UpTo11_1_58), @"(?m)^\| `issue_personal_wifi_password` \|.*$").Value;
        Assert.EndsWith("| 11.1.56, community copy only |", row);
    }

    [Fact]
    public void A_write_an_official_document_has_says_only_its_version()
    {
        var row = Regex.Match(ReadmeBlock(), @"(?m)^\| `issue_personal_wifi_password` \|.*$").Value;
        Assert.EndsWith("| 11.1.56 |", row);
        Assert.DoesNotContain("community copy only", ReadmeBlock());
    }

    private static string ReadmeBlock()
    {
        var readme = File.ReadAllText(Path.Combine(VersionTests.Root(), "README.md")).Replace("\r\n", "\n");
        var from = readme.IndexOf(WriteToolsTable.Start, StringComparison.Ordinal);
        var to = readme.IndexOf(WriteToolsTable.End, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from,
            $"README.md needs {WriteToolsTable.Start} and {WriteToolsTable.End} in its Writes section, with this between them:\n\n{WriteToolsTable.Markdown(Bundle)}");
        // Blank lines around the table keep it apart from the markers; they are not part of it.
        return readme[(from + WriteToolsTable.Start.Length)..to].Trim('\n');
    }
}
