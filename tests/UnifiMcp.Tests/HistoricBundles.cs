using ApiDocumentsTool;
using UnifiMcp;

namespace UnifiMcp.Tests;

/// <summary>
/// Bundles cut from the embedded one, for behaviour the shipped bundle no longer shows. Since 11.1.61 every write has an
/// official document, so no shipped write is community-only; <see cref="UpTo11_1_58"/> is the bundle as it was before
/// then, when the four hotspot guest writes (11.1.56) were only in community copies.
/// </summary>
internal static class HistoricBundles
{
    /// <summary>The embedded bundle's documents up to 11.1.58, with the versions they serve and lists generated from them.
    /// Its newest document, 11.1.58, is a community copy; its default is the newest official one, 11.0.104.</summary>
    public static BundledDocuments UpTo11_1_58 => Cut.Value;

    private static readonly Lazy<BundledDocuments> Cut = new(() => UpTo("11.1.58"));

    /// <summary>The embedded bundle cut after <paramref name="newest"/>: its documents up to it, the console versions they
    /// serve, the newest official of them as the default, and the generated lists rebuilt from those documents.</summary>
    public static BundledDocuments UpTo(string newest)
    {
        var limit = NetworkVersion.Parse(newest)!;
        var folder = BundleFolder.Of(VersionTests.Root());
        var full = BundledDocuments.Embedded.Manifest;
        var documents = full.Documents.Where(d => d.Parsed <= limit).ToList();
        var kept = documents.Select(d => d.Version).ToHashSet(StringComparer.Ordinal);
        var manifest = full with
        {
            Documents = documents,
            Versions = full.Versions.Where(v => kept.Contains(v.Value)).ToDictionary(v => v.Key, v => v.Value),
            Default = documents.Where(d => d.IsOfficial).MaxBy(d => d.Parsed)!.Version,
            Removals = full.Removals.Where(r => kept.Contains(r.At)).ToList(),
        };
        manifest = manifest with { Generated = Generator.Lists(manifest, folder) };
        return new BundledDocuments(manifest, name => File.OpenRead(Path.Combine(folder.Directory, name)));
    }
}
