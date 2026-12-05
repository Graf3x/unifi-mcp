using System.Net;
using System.Text;
using ApiDocumentsTool;

namespace UnifiMcp.Tests;

/// <summary>
/// tools/ApiDocuments' <c>drift</c>: the daily check that compares the manifest with the mirror's names, blob shas and
/// history and with Ubiquiti's version list, against saved answers (Fixtures/drift). It holds a write token in CI, so it
/// must never fetch or read a document.
/// </summary>
public sealed class DriftTests
{
    private static readonly string Fixtures = Path.Combine(VersionTests.Root(), "tests", "UnifiMcp.Tests", "Fixtures", "drift");
    private const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string C1 = "c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1";
    private const string C2 = "c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2";
    private const string C3 = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
    private const string Pinned58 = "b3b3b3b3b3b3b3b3b3b3b3b3b3b3b3b3b3b3b3b3";

    /// <summary>Answers from the saved fixtures; every request is recorded, and <see cref="Failing"/> URLs answer 503.</summary>
    private sealed class Saved : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public HashSet<string> Failing { get; } = [];
        public bool MirrorGone { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            if (Failing.Contains(url)) return Status(HttpStatusCode.ServiceUnavailable);
            if (MirrorGone && url.StartsWith(Intake.GitHubApi, StringComparison.Ordinal)) return Status(HttpStatusCode.NotFound);
            var file = url switch
            {
                $"{Intake.GitHubApi}/commits?sha=main&per_page=1" => "commits.json",
                $"{Intake.GitHubApi}/contents/unifi-network?ref={Head}" => "contents.json",
                Drift.OfficialVersions => "versions.json",
                _ when url.StartsWith($"{Intake.GitHubApi}/compare/", StringComparison.Ordinal) && url.EndsWith($"...{Head}", StringComparison.Ordinal)
                    => $"compare-{url[(Intake.GitHubApi.Length + "/compare/".Length)..url.IndexOf("...", StringComparison.Ordinal)]}.json",
                _ => null,
            };
            if (file is null || !File.Exists(Path.Combine(Fixtures, file))) return Status(HttpStatusCode.NotFound);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(Fixtures, file))) });
        }

        private static Task<HttpResponseMessage> Status(HttpStatusCode code) => Task.FromResult(new HttpResponseMessage(code));
    }

    private static ManifestDocument Community(string version, string commit, string blob) =>
        new(version, ManifestDocument.Community, $"{Verifier.MirrorRaw}{commit}/unifi-network/{version}.json", commit, blob, "s", "c", "2026-11-30");

    private static ManifestDocument Official(string version) =>
        new(version, ManifestDocument.Official, $"https://developer.ui.com/network/v{version}/openapi.json", null, "0000000000000000000000000000000000000000", "s", "c", "2026-11-30");

    /// <summary>A manifest like the fixtures' world: 10.1.78, 11.1.50 and 11.1.58 pinned from the mirror, 11.0.97 official.</summary>
    private static DocumentManifest Manifest(string blob58 = Pinned58, string commit58 = C3, bool knows61 = false) => new()
    {
        Default = "11.0.97",
        Documents =
        [
            Community("10.1.78", C1, "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1"), Official("11.0.97"),
            Community("11.1.50", C2, "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2"), Community("11.1.58", commit58, blob58),
        ],
        Versions = new Dictionary<string, string>
        {
            ["10.1.78"] = "10.1.78", ["11.0.97"] = "11.0.97", ["11.0.99"] = "11.0.97", ["11.1.50"] = "11.1.50", ["11.1.58"] = "11.1.58",
        }.Concat(knows61 ? [new("11.1.61", "11.1.58"), new("12.0.1", "11.1.58"), new("11.0.104", "11.0.97")] : Array.Empty<KeyValuePair<string, string>>())
         .ToDictionary(),
        Generated = new GeneratedLists([], new Dictionary<string, IReadOnlyList<SecretField>>()),
    };

    private static async Task<(DriftReport Report, Saved Source)> Run(DocumentManifest manifest, Saved? source = null)
    {
        source ??= new Saved();
        using var http = new HttpClient(source);
        return (await new Drift(manifest, http).RunAsync(), source);
    }

    private static IEnumerable<string> Keys(DriftReport report) => report.Findings.Select(f => f.Key);

    [Fact]
    public async Task The_fixtures_world_has_each_kind_of_finding()
    {
        var (report, _) = await Run(Manifest());
        Assert.Equal(
        [
            $"changed:11.1.58:b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4", $"history:11.1.58:{C3}", "new:11.1.61", "new:12.0.1",
            "official-only:11.0.104", "official:11.1.50",
        ], Keys(report).Order(StringComparer.Ordinal));
        Assert.Equal(Head, report.MirrorHead);
    }

    [Fact]
    public async Task A_world_that_matches_the_manifest_has_no_findings()
    {
        // 11.1.58 pinned to the mirror's current blob at a commit in main's history; every version known; 11.1.50 taken as official.
        var manifest = Manifest(blob58: "b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4", commit58: C1, knows61: true);
        manifest = manifest with { Documents = manifest.Documents.Select(d => d.Version == "11.1.50" ? Official("11.1.50") : d).ToList() };
        var (report, _) = await Run(manifest);
        Assert.Empty(report.Findings);
        Assert.Contains("No drift", report.Markdown());
        Assert.Equal("none", report.Fingerprint);
    }

    [Fact]
    public async Task Only_a_changed_blob_or_rewritten_history_is_a_security_finding()
    {
        var (report, _) = await Run(Manifest());
        Assert.Equal(["changed", "history"], report.Findings.Where(f => f.Security).Select(f => f.Key.Split(':')[0]).Order());
        Assert.True(report.Security);
        var changed = Assert.Single(report.Findings, f => f.Key.StartsWith("changed:", StringComparison.Ordinal));
        Assert.Contains("re-run `add` to classify", changed.Text);
        Assert.Contains("reformatting", changed.Text);
    }

    [Fact]
    public async Task A_version_only_official_has_is_for_information()
    {
        var (report, _) = await Run(Manifest());
        var info = Assert.Single(report.Findings, f => f.Key == "official-only:11.0.104");
        Assert.Equal(FindingKind.Information, info.Kind);
        Assert.False(info.Security);
        Assert.Equal(FindingKind.Intake, Assert.Single(report.Findings, f => f.Key == "new:11.1.61").Kind);
        Assert.Equal(FindingKind.Intake, Assert.Single(report.Findings, f => f.Key == "official:11.1.50").Kind);
    }

    [Fact]
    public async Task A_pinned_commit_github_does_not_know_is_rewritten_history()
    {
        const string unknown = "c9c9c9c9c9c9c9c9c9c9c9c9c9c9c9c9c9c9c9c9";
        var (report, _) = await Run(Manifest(commit58: unknown, blob58: "b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4b4"));
        var history = Assert.Single(report.Findings, f => f.Key.StartsWith("history:", StringComparison.Ordinal));
        Assert.Equal($"history:11.1.58:{unknown}", history.Key);
        Assert.True(history.Security);
    }

    /// <summary>The version list answers <paramref name="code"/> with <paramref name="body"/>; the rest from the fixtures.</summary>
    private sealed class VersionList(HttpStatusCode code, string body) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _saved = new(new Saved());

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.ToString() == Drift.OfficialVersions
                ? Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) })
                : _saved.SendAsync(request, ct);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.Forbidden, "")]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, "{\"versions\":[]}")]
    public async Task An_unreadable_version_list_stops_the_check_instead_of_dropping_findings(HttpStatusCode code, string body)
    {
        // A partial list (llms.txt names only the newest version) would drop every other version's official findings,
        // change the fingerprint, and comment on, close or reopen the issue for nothing.
        using var http = new HttpClient(new VersionList(code, body));
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => new Drift(Manifest(), http).RunAsync());
        Assert.Contains("version list", e.Message);
        Assert.Contains("cannot tell which versions are official", e.Message);
    }

    [Fact]
    public async Task A_source_that_cannot_be_read_breaks_the_check()
    {
        var source = new Saved();
        source.Failing.Add(Drift.OfficialVersions);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(Manifest(), source));

        var github = new Saved();
        github.Failing.Add($"{Intake.GitHubApi}/contents/unifi-network?ref={Head}");
        await Assert.ThrowsAsync<HttpRequestException>(() => Run(Manifest(), github));
    }

    [Fact]
    public async Task A_mirror_that_is_gone_is_a_finding_and_the_official_list_is_still_read()
    {
        var (report, _) = await Run(Manifest(), new Saved { MirrorGone = true });
        Assert.Contains("mirror-gone", Keys(report));
        Assert.Contains("official:11.1.50", Keys(report));
        Assert.DoesNotContain(Keys(report), k => k.StartsWith("changed:", StringComparison.Ordinal) || k.StartsWith("history:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_document_is_ever_fetched()
    {
        var (_, source) = await Run(Manifest());
        Assert.NotEmpty(source.Requests);
        Assert.All(source.Requests, url =>
        {
            Assert.DoesNotContain("raw.githubusercontent", url);
            Assert.False(url.EndsWith(".json", StringComparison.Ordinal), url);
            Assert.DoesNotContain("/contents/unifi-network/", url);
        });
        // The check's own code reads the manifest and nothing else of the bundle.
        var code = File.ReadAllText(Path.Combine(VersionTests.Root(), "tools", "ApiDocuments", "Drift.cs"));
        foreach (var never in new[] { "DocumentFile", "Catalog", "MirrorRaw", "JsonNode.Parse", "folder.Read(" })
            Assert.DoesNotContain(never, code);
    }

    [Fact]
    public async Task No_upstream_text_reaches_the_issue()
    {
        var (report, _) = await Run(Manifest());
        foreach (var text in new[] { report.Markdown().Replace(DriftReport.Marker, ""), report.Summary() })
        {
            Assert.DoesNotContain("@", text);
            Assert.DoesNotContain("<", text);
            Assert.DoesNotContain(">", text);
            Assert.DoesNotContain("someone", text);
            Assert.DoesNotContain("not-a-sha", text);
        }
    }

    [Fact]
    public async Task Versions_older_than_the_bundle_and_files_that_are_no_version_are_ignored()
    {
        var (report, _) = await Run(Manifest());
        Assert.DoesNotContain(Keys(report), k => k.Contains("9.5.21") || k.Contains("9.0.120") || k.Contains("README"));
    }

    [Fact]
    public async Task The_fingerprint_follows_the_set_of_findings_not_the_day()
    {
        var (first, _) = await Run(Manifest());
        var (again, _) = await Run(Manifest());
        var (fewer, _) = await Run(Manifest(knows61: true));
        Assert.Equal(first.Fingerprint, again.Fingerprint);
        Assert.NotEqual(first.Fingerprint, fewer.Fingerprint);
        Assert.Matches("^[0-9a-f]{16}$", first.Fingerprint);
    }

    [Fact]
    public async Task The_issue_body_groups_the_findings_and_says_how_intake_starts()
    {
        var (report, _) = await Run(Manifest());
        var body = report.Markdown();
        Assert.Contains("### Security", body);
        Assert.Contains("### To take in", body);
        Assert.Contains("### For information", body);
        Assert.Contains("`dotnet run --project tools/ApiDocuments -- add 11.1.61`", body);
        Assert.Contains($"Findings: `{report.Fingerprint}`", body);
        Assert.True(body.Length < 4000, $"the body is {body.Length} characters");
    }

    // ---- The issue's body: marked as the check's own, and never over GitHub's limit ---------------------------------

    [Fact]
    public async Task The_body_carries_the_check_s_marker()
    {
        var (report, _) = await Run(Manifest());
        Assert.StartsWith(DriftReport.Marker + "\n", report.Body().ReplaceLineEndings("\n"));
        Assert.Equal(report.Markdown(), report.Body());
    }

    [Fact]
    public void A_body_with_too_many_findings_is_cut_security_first_and_says_how_many_more()
    {
        var info = Enumerable.Range(0, 3000).Select(i =>
            new Finding($"a-info:{i:D4}", FindingKind.Information, $"`{i}`: an information finding, long enough to add up quickly over many lines of the body."));
        var security = Enumerable.Range(0, 40).Select(i =>
            new Finding($"z-security:{i:D2}", FindingKind.Security, $"`{i}`: a security finding the owner must see first."));
        var report = new DriftReport(info.Concat(security).OrderBy(f => f.Key, StringComparer.Ordinal).ToList(), Head, null);

        var body = report.Body();
        var full = report.Markdown();

        Assert.True(Encoding.UTF8.GetByteCount(body) <= DriftReport.BodyLimit, $"the body is {Encoding.UTF8.GetByteCount(body)} bytes");
        Assert.True(Encoding.UTF8.GetByteCount(full) > DriftReport.BodyLimit);
        Assert.All(security, f => Assert.Contains(f.Text, body));
        var shown = info.Count(f => body.Contains(f.Text, StringComparison.Ordinal));
        Assert.Contains($"and {3000 - shown} more; see the run's artifact", body);
        // The fingerprint stays over every finding, and the full report keeps them all.
        Assert.EndsWith($"Findings: `{report.Fingerprint}`\n", body.ReplaceLineEndings("\n"));
        Assert.All(info, f => Assert.Contains(f.Text, full));
        Assert.Equal(report.Fingerprint, new DriftReport(report.Findings.Reverse().ToList(), Head, null).Fingerprint);
    }
}
