using System.Text.Json.Nodes;
using ApiDocumentsTool;

namespace UnifiMcp.Tests;

/// <summary>
/// verify's rule between neighbouring documents: no operation or enum value goes, and no path parameter changes, unless
/// the manifest's removals list says why.
/// </summary>
public sealed class VerifyRemovalTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("unifi-verify").FullName;
    private BundleFolder Folder => BundleFolder.Of(_root);

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>Writes 10.0.1 (the base document) and 10.0.2 (the base with <paramref name="change"/>), both official.</summary>
    private List<string> Verify(Action<JsonObject> change, params RemovalNote[] notes)
    {
        Directory.CreateDirectory(Folder.Directory);
        var newer = DocumentComparisonTests.Base();
        // One operation more, so the two documents never share a contract.
        newer["paths"]!["/v1/info"] = JsonNode.Parse("""{ "get": { "operationId": "getInfo", "responses": { "200": { "description": "ok" } } } }""");
        change(newer);
        var documents = new[] { DocumentComparisonTests.File(DocumentComparisonTests.Base()), DocumentComparisonTests.File(newer, "10.0.2") }
            .Select(f =>
            {
                File.WriteAllBytes(Path.Combine(Folder.Directory, f.Version + ".json"), f.Bytes);
                return new ManifestDocument(f.Version, ManifestDocument.Official, $"https://developer.ui.com/network/v{f.Version}/openapi.json", null,
                    f.Blob, f.Sha256, f.Contract, "2026-12-01");
            }).ToList();
        var manifest = new DocumentManifest
        {
            Default = "10.0.2",
            Documents = documents,
            Versions = new Dictionary<string, string> { ["10.0.1"] = "10.0.1", ["10.0.2"] = "10.0.2" },
            Removals = notes,
            Generated = new GeneratedLists([], new Dictionary<string, IReadOnlyList<SecretField>>()),
        };
        Folder.WriteManifest(manifest with { Generated = Generator.Lists(manifest, Folder) });
        return Verifier.Run(Folder);
    }

    private static void DropVlanOnly(JsonObject d) =>
        d["components"]!["schemas"]!["NetworkCreate"]!["properties"]!["purpose"]!["enum"] = new JsonArray("CORPORATE", "GUEST");

    private static void SiteIdBecomesInteger(JsonObject d) =>
        d["paths"]!["/v1/sites/{siteId}"]!["get"]!["parameters"]![0]!["schema"] = JsonNode.Parse("""{ "type": "integer" }""");

    [Fact]
    public void The_unchanged_pair_passes() => Assert.Empty(Verify(_ => { }));

    [Fact]
    public void A_removed_enum_value_fails_and_names_the_note_that_would_allow_it()
    {
        var problem = Assert.Single(Verify(DropVlanOnly));
        Assert.Contains("enum NetworkCreate.purpose: VLAN_ONLY", problem);
        Assert.Contains("10.0.1", problem);
        Assert.Contains("10.0.2", problem);
        Assert.Contains("removals", problem);
    }

    [Fact]
    public void A_removed_enum_value_with_a_note_passes() =>
        Assert.Empty(Verify(DropVlanOnly, new RemovalNote("enum NetworkCreate.purpose: VLAN_ONLY", "10.0.2", "The console stopped offering it.")));

    [Fact]
    public void A_changed_path_parameter_fails()
    {
        var problem = Assert.Single(Verify(SiteIdBecomesInteger));
        Assert.Contains("path parameter GET /v1/sites/{siteId}: {siteId} was string/uuid, is integer", problem);
    }

    [Fact]
    public void A_removed_operation_with_a_note_passes()
    {
        Assert.Single(Verify(d => d["paths"]!.AsObject().Remove("/v1/sites/{siteId}")), p => p.Contains("operation GET /v1/sites/{siteId}"));
        Assert.Empty(Verify(d => d["paths"]!.AsObject().Remove("/v1/sites/{siteId}"),
            new RemovalNote("operation GET /v1/sites/{siteId}", "10.0.2", "Merged into the site list.")));
    }

    [Fact]
    public void A_note_needs_a_reason_and_something_to_allow()
    {
        var problems = Verify(DropVlanOnly, new RemovalNote("enum NetworkCreate.purpose: VLAN_ONLY", "10.0.2", " "),
            new RemovalNote("enum NetworkCreate.purpose: GUEST", "10.0.2", "Never removed."));
        Assert.Contains(problems, p => p.Contains("has no reason"));
        Assert.Contains(problems, p => p.Contains("enum NetworkCreate.purpose: GUEST") && p.Contains("remove the note"));
    }
}
