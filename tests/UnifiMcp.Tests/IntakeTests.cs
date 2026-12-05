using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ApiDocumentsTool;

namespace UnifiMcp.Tests;

/// <summary>
/// tools/ApiDocuments' <c>add</c>, on a small synthetic bundle with a fake source, so no test reaches the network.
/// </summary>
public sealed class IntakeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("unifi-intake").FullName;
    private BundleFolder Folder => BundleFolder.Of(_root);

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>
    /// A minimal document: one read whose answer's one field has <paramref name="type"/>, which sets the contract, and
    /// <paramref name="description"/>, which does not, but can mark the field secret (<see cref="Secret"/>). The answer is
    /// written out in place, or, with <paramref name="schema"/>, a component of that name (another contract). The read is
    /// <paramref name="operationId"/>, whose name is part of the contract too.
    /// </summary>
    private static byte[] Document(string version, string type, string description = "The version.", string? schema = null,
        string operationId = "getInfo")
    {
        var answer = """{"type":"object","properties":{"applicationVersion":{"type":"TYPE","description":"DESCRIPTION"}}}"""
            .Replace("TYPE", type).Replace("DESCRIPTION", description);
        return Encoding.UTF8.GetBytes(
            """{"openapi":"3.1.0","info":{"title":"t","version":"VERSION"},"paths":{"/v1/info":{"get":{"operationId":"OPERATION","responses":{"200":{"content":{"application/json":{"schema":ANSWER}}}}}}},"components":{"schemas":SCHEMAS}}"""
                .Replace("VERSION", version)
                .Replace("OPERATION", operationId)
                .Replace("ANSWER", schema is null ? answer : $$"""{"$ref":"#/components/schemas/{{schema}}"}""")
                .Replace("SCHEMAS", schema is null ? "{}" : $$"""{"{{schema}}":{{answer}}}"""));
    }

    private const string Secret = "A secret.";

    private ManifestDocument Put(string version, byte[] bytes, bool official)
    {
        File.WriteAllBytes(Path.Combine(Folder.Directory, version + ".json"), bytes);
        var file = new DocumentFile(bytes);
        const string commit = "0123456789abcdef0123456789abcdef01234567";
        return official
            ? new(version, ManifestDocument.Official, $"https://developer.ui.com/network/v{version}/openapi.json", null, file.Blob, file.Sha256, file.Contract, "2026-11-30")
            : new(version, ManifestDocument.Community, $"{Verifier.MirrorRaw}{commit}/unifi-network/{version}.json", commit, file.Blob, file.Sha256, file.Contract, "2026-11-30");
    }

    private const string MirrorCommit = "89abcdef0123456789abcdef0123456789abcdef";

    /// <summary>
    /// Answers the official URL for each version it has, the mirror's commits, contents and raw file for each version the
    /// mirror has (all at <see cref="MirrorCommit"/>), and 404 to everything else.
    /// </summary>
    private sealed class Source(Dictionary<string, byte[]> official, Dictionary<string, byte[]>? mirror = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            foreach (var (version, bytes) in official)
                if (url == $"https://developer.ui.com/network/v{version}/openapi.json") return Ok(bytes);
            foreach (var (version, bytes) in mirror ?? [])
            {
                var path = $"unifi-network/{version}.json";
                if (url == $"{Intake.GitHubApi}/commits?path={Uri.EscapeDataString(path)}&per_page=1")
                    return Ok(Encoding.UTF8.GetBytes($$"""[{"sha":"{{MirrorCommit}}"}]"""));
                if (url == $"{Verifier.MirrorRaw}{MirrorCommit}/{path}") return Ok(bytes);
                if (url == $"{Intake.GitHubApi}/contents/{path}?ref={MirrorCommit}")
                    return Ok(Encoding.UTF8.GetBytes($$"""{"sha":"{{DocumentFile.GitBlob(bytes)}}"}"""));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Ok(byte[] bytes) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }

    /// <summary>10.0.5 is a community copy of its own contract, also serving 10.0.4; 10.0.9 is official.</summary>
    private void TwoDocuments(string communityNote = "The version.", string officialNote = "The version.")
    {
        Directory.CreateDirectory(Folder.Directory);
        var community = Put("10.0.5", Document("10.0.5", "string", communityNote), official: false);
        var newer = Put("10.0.9", Document("10.0.9", "integer", officialNote), official: true);
        Write(new DocumentManifest
        {
            Default = "10.0.9",
            Documents = [community, newer],
            Versions = new Dictionary<string, string> { ["10.0.4"] = "10.0.5", ["10.0.5"] = "10.0.5", ["10.0.9"] = "10.0.9" },
            Generated = new GeneratedLists([], new Dictionary<string, IReadOnlyList<SecretField>>()),
        });
    }

    /// <summary>A bundle of these documents, oldest first, each serving its own version.</summary>
    private void Bundle(params (string Version, byte[] Bytes, bool Official)[] documents) => RenamedBundle([], documents);

    /// <summary>The same, with these renames listed in the manifest.</summary>
    private void RenamedBundle(IReadOnlyList<OperationRename> renames, params (string Version, byte[] Bytes, bool Official)[] documents)
    {
        Directory.CreateDirectory(Folder.Directory);
        var entries = documents.Select(d => Put(d.Version, d.Bytes, d.Official)).ToList();
        Write(new DocumentManifest
        {
            Default = entries.Last(d => d.IsOfficial).Version,
            Documents = entries,
            Versions = entries.ToDictionary(d => d.Version, d => d.Version),
            Renames = renames,
            Generated = new GeneratedLists([], new Dictionary<string, IReadOnlyList<SecretField>>()),
        });
    }

    /// <summary>Writes the manifest with its generated lists; the bundle a test starts from passes verify.</summary>
    private void Write(DocumentManifest manifest)
    {
        Folder.WriteManifest(manifest with { Generated = Generator.Lists(manifest, Folder) });
        Assert.Empty(Verifier.Run(Folder));
    }

    /// <summary>Whether the manifest's list hides getInfo's one field.</summary>
    private bool Hidden() => Folder.ReadManifest()!.Generated.Secrets.GetValueOrDefault("getInfo") is { } fields
                             && fields.Contains(new SecretField("", "applicationVersion"));

    /// <summary>Every file in the bundle folder, manifest included, by name.</summary>
    private SortedDictionary<string, byte[]> Snapshot() =>
        new(Directory.EnumerateFiles(Folder.Directory).ToDictionary(Path.GetFileName, File.ReadAllBytes)!, StringComparer.Ordinal);

    /// <summary>Asserts that the bundle folder holds exactly these files, byte for byte.</summary>
    private void Unchanged(SortedDictionary<string, byte[]> before)
    {
        var after = Snapshot();
        Assert.Equal(before.Keys, after.Keys);
        foreach (var (name, bytes) in before) Assert.True(bytes.AsSpan().SequenceEqual(after[name]), $"{name} changed");
    }

    private async Task<(int Code, string Output)> Add(string version, byte[] official)
    {
        var output = new StringWriter();
        using var http = new HttpClient(new Source(new() { [version] = official }));
        return (await new Intake(Folder, http, output).AddAsync(version), output.ToString());
    }

    [Fact]
    public async Task The_floor_is_the_oldest_known_version_not_the_oldest_document()
    {
        TwoDocuments();
        using var http = new HttpClient(new Source([]));
        var output = new StringWriter();
        // 10.0.4 is known (the 10.0.5 document serves it): looked at, and with no official copy left as it is.
        Assert.Equal(0, await new Intake(Folder, http, output).AddAsync("10.0.4"));
        Assert.Contains("already served by 10.0.5", output.ToString());
        // Older than every known version: refused.
        Assert.Equal(2, await new Intake(Folder, http, output).AddAsync("10.0.3"));
        Assert.Contains("older than 10.0.4", output.ToString());
    }

    [Fact]
    public async Task An_official_copy_that_matches_a_newer_official_document_folds_its_version_into_that_one()
    {
        // The official 10.0.5 turns out to have 10.0.9's contract.
        TwoDocuments();

        var output = new StringWriter();
        using var http = new HttpClient(new Source(new() { ["10.0.5"] = Document("10.0.5", "integer") }));
        var code = await new Intake(Folder, http, output).AddAsync("10.0.5");

        Assert.True(code == 0, output.ToString());
        Assert.Contains("different contract", output.ToString());
        var after = Folder.ReadManifest()!;
        Assert.Equal(["10.0.9"], after.Documents.Select(d => d.Version));
        Assert.Equal(["10.0.9.json"], Folder.JsonFiles());
        Assert.All(after.Versions.Values, v => Assert.Equal("10.0.9", v));
        Assert.Equal(["10.0.4", "10.0.5", "10.0.9"], after.Versions.Keys);
    }

    // The contract leaves descriptions out, so copies that differ only there are one contract and intake keeps one of
    // them. A description can mark a field secret, though, and the copy that goes may be the only one marking it.

    [Fact]
    public async Task A_newer_copy_of_the_same_contract_that_drops_a_marking_fails()
    {
        Bundle(("10.0.1", Document("10.0.1", "string", Secret), true));
        Assert.True(Hidden());
        Assert.False(Redaction.IsSecretName("applicationVersion"));

        var (code, output) = await Add("10.0.2", Document("10.0.2", "string"));

        Assert.Equal(1, code);
        Assert.Contains("redaction: getInfo's applicationVersion", output);
        Assert.Contains("10.0.1 (official)", output);
    }

    [Fact]
    public async Task A_copy_that_stays_out_but_marks_a_field_the_kept_document_does_not_fails()
    {
        // The official 10.0.7 has 10.0.9's contract; the newer 10.0.9 stays, and 10.0.7's marking would be lost.
        TwoDocuments();

        var (code, output) = await Add("10.0.7", Document("10.0.7", "integer", Secret));

        Assert.Equal(1, code);
        Assert.Contains("redaction: 10.0.7 (official) marks getInfo's applicationVersion", output);
        Assert.Equal(["10.0.5", "10.0.9"], Folder.ReadManifest()!.Documents.Select(d => d.Version));
    }

    [Fact]
    public async Task An_official_copy_that_replaces_a_community_copy_of_its_version_and_drops_a_marking_fails()
    {
        // The community copy is the newest, as 11.1.58 is: the only document marking the field.
        Bundle(("10.0.1", Document("10.0.1", "integer"), true), ("10.0.5", Document("10.0.5", "string", Secret), false));
        Assert.True(Hidden());

        var (code, output) = await Add("10.0.5", Document("10.0.5", "string"));

        Assert.Equal(1, code);
        Assert.Contains("redaction: getInfo's applicationVersion", output);
        Assert.Contains("10.0.5 (community copy", output);
    }

    [Fact]
    public async Task A_community_copy_folded_into_another_contracts_document_cannot_take_a_marking_with_it()
    {
        // The community 10.0.5 marks the field in the answer written out in place; 10.0.9 marks it only in the voucher
        // schema, whose fields UNIFI_REVEAL_SECRETS=voucher-codes shows. The official 10.0.5 has 10.0.9's contract, so
        // the community copy goes, and with it the marking that hid the field whatever the setting.
        Bundle(("10.0.5", Document("10.0.5", "string", Secret), false),
            ("10.0.9", Document("10.0.9", "integer", Secret, schema: Redaction.VoucherSchema), true));

        var (code, output) = await Add("10.0.5", Document("10.0.5", "integer", schema: Redaction.VoucherSchema));

        Assert.Equal(1, code);
        Assert.Contains("redaction: getInfo's applicationVersion", output);
        Assert.Contains("10.0.5 (community copy", output);
        Assert.Equal(["10.0.5.json", "10.0.9.json"], Folder.JsonFiles());
    }

    [Fact]
    public async Task A_marking_a_kept_document_has_under_another_schema_is_not_lost()
    {
        // The community 10.0.5 marks the field in its Info schema, 10.0.9 in the answer written out in place. An
        // operation's answers hide a listed field by its name, wherever it sits, so the fold loses nothing.
        Bundle(("10.0.5", Document("10.0.5", "string", Secret, schema: "Info"), false), ("10.0.9", Document("10.0.9", "integer", Secret), true));

        var (code, output) = await Add("10.0.5", Document("10.0.5", "integer"));

        Assert.True(code == 0, output);
        Assert.DoesNotContain("redaction:", output);
        Assert.Equal(["10.0.9.json"], Folder.JsonFiles());
        Assert.True(Hidden());
    }

    [Fact]
    public async Task A_marking_another_kept_document_still_has_is_not_lost()
    {
        // The community 10.0.5 goes and the official copy does not mark the field, but 10.0.9 still does.
        TwoDocuments(communityNote: Secret, officialNote: Secret);

        var (code, output) = await Add("10.0.5", Document("10.0.5", "string"));

        Assert.True(code == 0, output);
        Assert.DoesNotContain("redaction:", output);
        Assert.True(Hidden());
    }

    // get_info is get_version_info from 10.0.9 on: one route under two names, listed as a rename, and 10.0.1 keeps the
    // old one. The community 10.0.5 marks the field under getInfo; the official 10.0.5 has 10.0.9's contract, so the
    // community copy folds into 10.0.9, which serves the operation as getVersionInfo and marks the field in the answer
    // written out in place, or in the schema given.

    private void RenamedBetweenCopies(string? schema) =>
        RenamedBundle([new OperationRename("get_info", "get_version_info", "10.0.9")],
            ("10.0.1", Document("10.0.1", "boolean"), true),
            ("10.0.5", Document("10.0.5", "string", Secret), false),
            ("10.0.9", Document("10.0.9", "integer", Secret, schema, operationId: "getVersionInfo"), true));

    [Fact]
    public async Task A_marking_the_kept_document_has_under_the_operations_new_name_does_not_stand_in()
    {
        // 10.0.1 stays and serves getInfo, whose answers only getInfo's list hides; the community copy was its last marking.
        // Verify wants a document that serves the old name, so there always is one.
        RenamedBetweenCopies(schema: null);

        var (code, output) = await Add("10.0.5", Document("10.0.5", "integer", operationId: "getVersionInfo"));

        Assert.Equal(1, code);
        Assert.Contains("redaction: getInfo's applicationVersion", output);
        Assert.Contains("10.0.5 (community copy", output);
    }

    [Fact]
    public async Task A_marking_the_operations_new_name_has_only_in_the_voucher_schema_is_lost()
    {
        // Verify refuses a newer document that drops a marking outright, so the new name's list has the field, but only
        // in the voucher schema, which UNIFI_REVEAL_SECRETS=voucher-codes shows.
        RenamedBetweenCopies(schema: Redaction.VoucherSchema);

        var (code, output) = await Add("10.0.5", Document("10.0.5", "integer", schema: Redaction.VoucherSchema, operationId: "getVersionInfo"));

        Assert.Equal(1, code);
        Assert.Contains("redaction: getInfo's applicationVersion", output);
        Assert.Contains("10.0.5 (community copy", output);
    }

    [Fact]
    public async Task A_marking_under_the_new_name_does_not_cover_a_kept_document_that_serves_the_old_one()
    {
        // The official 10.0.5 has 10.0.1's contract and replaces it, so the community copy's versions go to a document
        // that still serves getInfo, whose answers no list now hides the field in; 10.0.9's getVersionInfo is not theirs.
        RenamedBetweenCopies(schema: null);

        var (code, output) = await Add("10.0.5", Document("10.0.5", "boolean"));

        Assert.Equal(1, code);
        Assert.Contains("redaction: getInfo's applicationVersion", output);
        Assert.Contains("10.0.5 (community copy", output);
        Assert.Equal(["10.0.1.json", "10.0.5.json", "10.0.9.json"], Folder.JsonFiles());
    }

    // A refused add changes nothing: had it written the bundle first, a re-run would find the version served, say there
    // is nothing to do, and verify would pass, so the field would be served unhidden.

    [Fact]
    public async Task A_refused_replacement_leaves_the_bundle_as_it_was_and_a_rerun_is_refused_the_same_way()
    {
        Bundle(("10.0.1", Document("10.0.1", "integer"), true), ("10.0.5", Document("10.0.5", "string", Secret), false));
        var before = Snapshot();

        var (code, output) = await Add("10.0.5", Document("10.0.5", "string"));

        Assert.Equal(1, code);
        Assert.Contains("redaction: getInfo's applicationVersion", output);
        Unchanged(before);
        Assert.True(Hidden());

        var (again, rerun) = await Add("10.0.5", Document("10.0.5", "string"));

        Assert.Equal(1, again);
        Assert.Equal(Lines(output), Lines(rerun));
        Unchanged(before);
    }

    [Fact]
    public async Task A_refused_fold_leaves_the_bundle_as_it_was_and_a_rerun_is_refused_the_same_way()
    {
        Bundle(("10.0.5", Document("10.0.5", "string", Secret), false),
            ("10.0.9", Document("10.0.9", "integer", Secret, schema: Redaction.VoucherSchema), true));
        var before = Snapshot();

        var (code, output) = await Add("10.0.5", Document("10.0.5", "integer", schema: Redaction.VoucherSchema));

        Assert.Equal(1, code);
        Assert.Contains("redaction: getInfo's applicationVersion", output);
        Unchanged(before);

        var (again, rerun) = await Add("10.0.5", Document("10.0.5", "integer", schema: Redaction.VoucherSchema));

        Assert.Equal(1, again);
        Assert.Equal(Lines(output), Lines(rerun));
        Unchanged(before);
    }

    private static string[] Lines(string output) => output.Split('\n').Where(l => l.StartsWith("redaction: ")).ToArray();

    [Fact]
    public async Task A_newer_copy_with_the_same_markings_replaces_the_kept_one()
    {
        Bundle(("10.0.1", Document("10.0.1", "string", Secret), true));

        var (code, output) = await Add("10.0.2", Document("10.0.2", "string", Secret));

        Assert.True(code == 0, output);
        Assert.Equal(["10.0.2.json"], Folder.JsonFiles());
        Assert.True(Hidden());
    }

    // ---- Classification ---------------------------------------------------------------------------------------------

    /// <summary>The comparison tests' base document as <paramref name="version"/>, changed by <paramref name="change"/>.</summary>
    private static byte[] Rich(string version, Action<JsonObject>? change = null)
    {
        var json = DocumentComparisonTests.Base();
        change?.Invoke(json);
        return DocumentComparisonTests.File(json, version).Bytes;
    }

    private static void AddInfo(JsonObject d) =>
        d["paths"]!["/v1/info"] = JsonNode.Parse("""{ "get": { "operationId": "getInfo", "responses": { "200": { "description": "ok" } } } }""");

    /// <summary>
    /// One community copy, 10.0.5, pinned at the mirror's commit, above an official 10.0.3 (the default) that lacks the
    /// network create.
    /// </summary>
    /// <param name="aliases">Versions the community copy serves besides its own, as 10.0.2 is served by 10.0.3.</param>
    private void OneCommunityDocument(byte[] bytes, params string[] aliases)
    {
        Directory.CreateDirectory(Folder.Directory);
        var oldest = Put("10.0.3", Rich("10.0.3", d => d["paths"]!.AsObject().Remove("/v1/sites/{siteId}/networks")), official: true);
        File.WriteAllBytes(Path.Combine(Folder.Directory, "10.0.5.json"), bytes);
        var file = new DocumentFile(bytes);
        var entry = new ManifestDocument("10.0.5", ManifestDocument.Community, $"{Verifier.MirrorRaw}{MirrorCommit}/unifi-network/10.0.5.json",
            MirrorCommit, file.Blob, file.Sha256, file.Contract, "2026-11-30");
        var manifest = new DocumentManifest
        {
            Default = "10.0.3",
            Documents = [oldest, entry],
            Versions = new Dictionary<string, string> { ["10.0.3"] = "10.0.3", ["10.0.5"] = "10.0.5" }
                .Concat(aliases.Select(a => KeyValuePair.Create(a, "10.0.5"))).ToDictionary(),
            Generated = new GeneratedLists([], new Dictionary<string, IReadOnlyList<SecretField>>()),
        };
        Folder.WriteManifest(manifest with { Generated = Generator.Lists(manifest, Folder) });
        Assert.Empty(Verifier.Run(Folder));
    }

    [Fact]
    public async Task A_new_contract_is_compared_with_the_nearest_lower_document()
    {
        OneCommunityDocument(Rich("10.0.5"));
        var output = new StringWriter();
        using var http = new HttpClient(new Source(new() { ["10.0.7"] = Rich("10.0.7", AddInfo) }));

        Assert.True(await new Intake(Folder, http, output).AddAsync("10.0.7") == 0, output.ToString());

        var text = output.ToString();
        Assert.Contains("Compared with 10.0.5, the nearest lower document:", text);
        Assert.Contains("Operations added: GET /v1/info (get_info)", text);
        Assert.Contains("Contract: different.", text);
    }

    [Fact]
    public async Task An_official_copy_is_compared_with_the_mirror_s_copy_of_the_same_version()
    {
        OneCommunityDocument(Rich("10.0.5"));
        var output = new StringWriter();
        var official = Rich("10.0.7", d => { AddInfo(d); d["paths"]!["/v1/info"]!["get"]!["summary"] = "Application info"; });
        using var http = new HttpClient(new Source(new() { ["10.0.7"] = official }, mirror: new() { ["10.0.7"] = Rich("10.0.7", AddInfo) }));

        Assert.True(await new Intake(Folder, http, output).AddAsync("10.0.7") == 0, output.ToString());

        var text = output.ToString();
        Assert.Contains("The official copy compared with the mirror's copy of 10.0.7:", text);
        Assert.Contains("Contract: the same; only prose differs.", text);
        Assert.Contains("0 of 4 prose texts changed, 1 added", text);
    }

    [Fact]
    public async Task A_community_copy_the_mirror_still_has_unchanged_needs_nothing()
    {
        var bytes = Rich("10.0.5");
        OneCommunityDocument(bytes);
        var output = new StringWriter();
        using var http = new HttpClient(new Source([], mirror: new() { ["10.0.5"] = bytes }));

        Assert.Equal(0, await new Intake(Folder, http, output).AddAsync("10.0.5"));
        Assert.Contains("the mirror's copy is unchanged", output.ToString());
    }

    [Fact]
    public async Task A_community_copy_the_mirror_changed_is_taken_again_and_compared_with_the_pinned_one()
    {
        OneCommunityDocument(Rich("10.0.5"));
        var output = new StringWriter();
        var changed = Rich("10.0.5", d => d["paths"]!["/v1/sites/{siteId}"]!["get"]!["summary"] = "Get one site");
        using var http = new HttpClient(new Source([], mirror: new() { ["10.0.5"] = changed }));

        Assert.True(await new Intake(Folder, http, output).AddAsync("10.0.5") == 0, output.ToString());

        var text = output.ToString();
        Assert.Contains("10.0.5: this copy (community copy, beezly/unifi-apis @ 89abcde) replaces the one pinned before, with the same contract.", text);
        Assert.DoesNotContain("a new contract", text);
        Assert.Contains("Compared with the copy it replaces:", text);
        Assert.Contains("Contract: the same; only prose differs.", text);
        Assert.Contains("1 of 3 prose texts changed", text);
        Assert.Equal(new DocumentFile(changed).Blob, Folder.ReadManifest()!.Documents.Single(d => d.Version == "10.0.5").Blob);
    }

    // ---- What add keeps of the manifest ----------------------------------------------------------------------------

    private static void DropVlanOnly(JsonObject d) =>
        d["components"]!["schemas"]!["NetworkCreate"]!["properties"]!["purpose"]!["enum"] = new JsonArray("CORPORATE", "GUEST");

    [Fact]
    public async Task A_reviewed_removal_survives_an_unrelated_add()
    {
        // 10.0.5 dropped an enum value and the owner wrote down why; taking in 10.0.7 has nothing to do with it.
        Directory.CreateDirectory(Folder.Directory);
        var note = new RemovalNote("enum NetworkCreate.purpose: VLAN_ONLY", "10.0.5", "The console stopped offering it.");
        var older = Put("10.0.3", Rich("10.0.3"), official: true);
        var newer = Put("10.0.5", Rich("10.0.5", d => { DropVlanOnly(d); AddInfo(d); }), official: true);
        Write(new DocumentManifest
        {
            Default = "10.0.5",
            Documents = [older, newer],
            Versions = new Dictionary<string, string> { ["10.0.3"] = "10.0.3", ["10.0.5"] = "10.0.5" },
            Removals = [note],
            Generated = new GeneratedLists([], new Dictionary<string, IReadOnlyList<SecretField>>()),
        });

        var (code, output) = await Add("10.0.7", Rich("10.0.7", d =>
        {
            DropVlanOnly(d);
            AddInfo(d);
            d["paths"]!["/v1/version"] = JsonNode.Parse("""{ "get": { "operationId": "getVersion", "responses": { "200": { "description": "ok" } } } }""");
        }));

        Assert.True(code == 0, output);
        Assert.Equal([note], Folder.ReadManifest()!.Removals);
        Assert.Empty(Verifier.Run(Folder));
    }

    // ---- A mirror refresh and the versions the copy serves besides its own -------------------------------------------

    [Fact]
    public async Task A_refresh_that_changes_the_contract_of_aliased_versions_is_refused_and_changes_nothing()
    {
        // 10.0.4 is served by 10.0.5's copy; the mirror's 10.0.5 now has an operation more, which 10.0.4's consoles were
        // never checked for.
        OneCommunityDocument(Rich("10.0.5"), "10.0.4");
        var before = Snapshot();
        var output = new StringWriter();
        using var http = new HttpClient(new Source([], mirror: new() { ["10.0.5"] = Rich("10.0.5", AddInfo) }));

        var code = await new Intake(Folder, http, output).AddAsync("10.0.5");

        var text = output.ToString();
        Assert.True(code == 1, text);
        Assert.Contains("10.0.4", text);
        Assert.Contains("Operations added: GET /v1/info (get_info)", text);
        Assert.Contains("Nothing was changed", text);
        // The way on is by hand: add for the alias would map it straight back to this pinned copy.
        Assert.Contains("document entry of its own by hand", text);
        Assert.DoesNotContain("run add for it", text);
        Unchanged(before);
    }

    [Fact]
    public async Task A_prose_only_refresh_with_aliased_versions_is_taken()
    {
        OneCommunityDocument(Rich("10.0.5"), "10.0.4");
        var output = new StringWriter();
        var changed = Rich("10.0.5", d => d["paths"]!["/v1/sites/{siteId}"]!["get"]!["summary"] = "Get one site");
        using var http = new HttpClient(new Source([], mirror: new() { ["10.0.5"] = changed }));

        Assert.True(await new Intake(Folder, http, output).AddAsync("10.0.5") == 0, output.ToString());
        Assert.Equal(new DocumentFile(changed).Blob, Folder.ReadManifest()!.Documents.Single(d => d.Version == "10.0.5").Blob);
        Assert.Equal("10.0.5", Folder.ReadManifest()!.Versions["10.0.4"]);
    }

    // ---- The mirror's copy is only compared ------------------------------------------------------------------------

    [Fact]
    public async Task A_mirror_copy_that_cannot_be_read_does_not_stop_official_intake()
    {
        OneCommunityDocument(Rich("10.0.5"));
        var output = new StringWriter();
        var broken = Rich("10.0.7", d => { AddInfo(d); d.Remove("components"); });
        using var http = new HttpClient(new Source(new() { ["10.0.7"] = Rich("10.0.7", AddInfo) }, mirror: new() { ["10.0.7"] = broken }));

        var code = await new Intake(Folder, http, output).AddAsync("10.0.7");

        var text = output.ToString();
        Assert.True(code == 0, text);
        Assert.Contains("Could not compare with the mirror's copy of 10.0.7", text);
        Assert.Contains("10.0.7", Folder.ReadManifest()!.Versions.Keys);
    }
}
