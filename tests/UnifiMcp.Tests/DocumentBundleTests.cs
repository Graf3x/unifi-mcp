using System.Text.RegularExpressions;
using ApiDocumentsTool;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

namespace UnifiMcp.Tests;

/// <summary>
/// The bundled API documents (openapi/network/): the manifest and files as tools/ApiDocuments checks them, which document
/// a console gets, the one startup read, and the promise that the server talks only to the console.
/// </summary>
public class DocumentBundleTests
{
    private static readonly BundledDocuments Bundle = BundledDocuments.Embedded;
    private static readonly string Root = VersionTests.Root();

    // ---- The bundle --------------------------------------------------------------------------------------------------

    [Fact]
    public void The_bundle_passes_the_tool_s_offline_verify()
    {
        var problems = Verifier.Run(BundleFolder.Of(Root));
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void The_bundle_is_14_documents_from_10_0_162_to_11_1_58_with_the_newest_official_as_default()
    {
        Assert.Equal(14, Bundle.Documents.Count);
        Assert.Equal(8, Bundle.Documents.Count(d => d.IsOfficial));
        Assert.Equal("10.0.162", Bundle.Documents[0].Version);
        Assert.Equal("11.1.58", Bundle.Documents[^1].Version);
        Assert.Equal("11.0.97", Bundle.Default.Version);
        Assert.Equal(Bundle.Documents.Last(d => d.IsOfficial), Bundle.Default);
    }

    [Fact]
    public void The_embedded_bundle_is_the_one_in_the_repository()
    {
        var folder = BundleFolder.Of(Root);
        Assert.Equal(Bundle.Manifest.Documents.Select(d => d.Sha256), folder.ReadManifest()!.Documents.Select(d => d.Sha256));
        foreach (var document in Bundle.Documents)
            Assert.Equal(document.Version, Bundle.Catalog(document).Version);
    }

    [Fact]
    public void A_versions_map_that_goes_back_fails_at_load()
    {
        var manifest = Bundle.Manifest;
        Stream Never(string name) => throw new InvalidOperationException("not opened");
        // The real map loads; one version sent back to an older document, or the oldest version sent forward, does not.
        _ = new BundledDocuments(manifest, Never);
        var back = new Dictionary<string, string>(manifest.Versions) { ["11.1.58"] = "10.1.68" };
        var e = Assert.Throws<InvalidOperationException>(() => new BundledDocuments(manifest with { Versions = back }, Never));
        Assert.Contains("11.1.58 maps to 10.1.68", e.Message);
        var oldest = manifest.Versions.MinBy(v => NetworkVersion.Parse(v.Key)).Key;
        var forward = new Dictionary<string, string>(manifest.Versions) { [oldest] = "10.1.68" };
        e = Assert.Throws<InvalidOperationException>(() => new BundledDocuments(manifest with { Versions = forward }, Never));
        Assert.Contains($"the oldest known version, {oldest}", e.Message);
    }

    [Fact]
    public void The_operation_counts_are_tied_to_two_documents()
    {
        var oldContract = Bundle.Catalog(Bundle.Find("11.0.97")!);
        Assert.Equal(73, oldContract.Operations.Count);
        var newest = Bundle.Catalog(Bundle.Find("11.1.58")!);
        Assert.Equal(79, newest.Operations.Count);
        Assert.Equal(["get_guest", "get_guests", "issue_personal_wifi_password", "revoke_personal_wifi_password", "unauthorize_guest", "unauthorize_guests"],
            newest.Operations.Select(o => o.ToolName).Except(oldContract.Operations.Select(o => o.ToolName)).Order(StringComparer.Ordinal));
    }

    // ---- Which document a console gets ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("11.0.97", "11.0.97", MatchKind.Exact, "11.0.97")]
    [InlineData("11.0.99", "11.0.97", MatchKind.Exact, "11.0.99")]       // same contract, a community-only version
    [InlineData("11.0.104", "11.0.97", MatchKind.NearestLower, "11.0.99")] // the current GA: no document anywhere
    [InlineData("10.4.50", "10.4.46", MatchKind.NearestLower, "10.4.46")]  // inside a patch series whose contract changes
    [InlineData("10.6.111", "10.6.109", MatchKind.NearestLower, "10.6.109")]
    [InlineData("11.1.47", "11.1.50", MatchKind.Exact, "11.1.47")]
    [InlineData("11.1.56", "11.1.58", MatchKind.Exact, "11.1.56")]
    [InlineData("v11.1.50-beta", "11.1.50", MatchKind.Exact, "11.1.50")]
    [InlineData("11.1.61", "11.1.58", MatchKind.Newer, "11.1.58")]
    [InlineData("9.5.21", "10.0.162", MatchKind.Older, "10.0.162")]
    public void A_readable_version_gets_exact_then_nearest_lower_then_newest_or_oldest(string console, string document, MatchKind kind, string via)
    {
        var match = Bundle.Match(new ConsoleReading(200, console, null, null), BundledDocuments.Auto);
        Assert.Equal(document, match.Document.Version);
        Assert.Equal(kind, match.Kind);
        Assert.Equal(via, match.Via);
        Assert.Equal(console, match.Console);
        Assert.Equal(kind is MatchKind.Newer or MatchKind.Older, match.Warning is not null);
    }

    [Theory]
    [InlineData("11.1")]
    [InlineData("unknown")]
    [InlineData(null)]
    public void An_unreadable_version_gets_the_default_and_says_why(string? console)
    {
        var match = Bundle.Match(new ConsoleReading(200, console, null, null), BundledDocuments.Auto);
        Assert.Equal(Bundle.Default, match.Document);
        Assert.Equal(MatchKind.Unreadable, match.Kind);
        Assert.NotNull(match.Warning);
        Assert.NotNull(match.Reason);
    }

    [Fact]
    public void No_reading_gets_the_default_with_the_reason()
    {
        var match = Bundle.Match(ConsoleReading.NoAnswer("The console did not answer in time."), BundledDocuments.Auto);
        Assert.Equal(Bundle.Default, match.Document);
        Assert.Equal(MatchKind.NotRead, match.Kind);
        Assert.Contains("did not answer in time", match.How);
        Assert.Equal(MatchKind.NotRead, Bundle.Match(null, BundledDocuments.Auto).Kind);
    }

    [Theory]
    [InlineData("11.1.58", "11.0.97", MatchKind.Newer)]          // newer than every official version
    [InlineData("10.4.46", "10.3.58", MatchKind.NearestLower)]   // its own document is a community copy
    [InlineData("10.4.57", "10.4.57", MatchKind.Exact)]
    public void Official_only_leaves_the_community_copies_out(string console, string document, MatchKind kind)
    {
        var match = Bundle.Match(new ConsoleReading(200, console, null, null), BundledDocuments.OfficialOnly);
        Assert.Equal(document, match.Document.Version);
        Assert.Equal(kind, match.Kind);
        Assert.True(match.Document.IsOfficial);
    }

    [Fact]
    public void A_version_pins_its_document_whatever_the_console_runs()
    {
        var match = Bundle.Match(new ConsoleReading(200, "11.1.58", null, null), "10.4.57");
        Assert.Equal("10.4.57", match.Document.Version);
        Assert.Equal(MatchKind.Pinned, match.Kind);
    }

    [Theory]
    [InlineData("auto", true)]
    [InlineData("official", true)]
    [InlineData("11.0.97", true)]
    [InlineData("11.0.99", false)] // served by 11.0.97, but not itself a bundled document
    [InlineData("latest", false)]
    public void Api_document_takes_auto_official_or_a_bundled_version(string value, bool ok)
    {
        Assert.Equal(ok, Bundle.CheckSetting(value) is null);
        if (!ok) Assert.Contains("10.0.162", Bundle.CheckSetting(value));
    }

    [Fact]
    public void A_bad_api_document_stops_startup()
    {
        var settings = Harness.NewSettings(Directory.CreateTempSubdirectory().FullName, apiDocument: "11.0.99");
        var e = Assert.Throws<ArgumentException>(() => McpHost.Build(settings, new FakeUnifi(), b => b.WebHost.UseTestServer()));
        Assert.Contains("UNIFI_API_DOCUMENT", e.Message);
    }

    [Fact]
    public void Api_document_is_a_known_setting_read_in_lower_case()
    {
        Assert.Contains("UNIFI_API_DOCUMENT", Settings.EnvironmentNames);
        Assert.Equal("official", Settings.FromEnvironment(k => k == "UNIFI_API_DOCUMENT" ? " Official " : null).ApiDocument);
        Assert.Equal(BundledDocuments.Auto, Settings.FromEnvironment(_ => null).ApiDocument);
        Assert.Contains("Did you mean UNIFI_API_DOCUMENT?", Assert.Single(Settings.UnknownNameWarnings(["UNIFI_API_DOCUMNT"], StringComparer.Ordinal)));
    }

    // ---- The startup read ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_startup_read_asks_v1_info_once()
    {
        var fake = new FakeUnifi().Route("GET", "/v1/info", """{"applicationVersion":"11.1.50"}""");
        var reading = await ConsoleVersion.ReadAtStartupAsync(Harness.NewSettings(Directory.CreateTempSubdirectory().FullName), fake);
        Assert.Equal("11.1.50", reading.Version);
        var request = Assert.Single(fake.Requests);
        Assert.Equal("/v1/info", request.Path);
        Assert.Equal(Harness.ApiKey, request.ApiKey);
    }

    [Fact]
    public async Task An_unconfigured_server_does_not_read_at_startup()
    {
        var fake = new FakeUnifi();
        var reading = await ConsoleVersion.ReadAtStartupAsync(Harness.NewSettings(Directory.CreateTempSubdirectory().FullName, pin: false), fake);
        Assert.False(reading.Read);
        Assert.Contains("not configured", reading.Failure);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task A_startup_read_that_fails_is_a_reason_not_an_error()
    {
        var fake = new FakeUnifi { Throw = new HttpRequestException("connection refused") };
        var reading = await ConsoleVersion.ReadAtStartupAsync(Harness.NewSettings(Directory.CreateTempSubdirectory().FullName), fake);
        Assert.False(reading.Read);
        Assert.Contains("Could not reach the console", reading.Failure);
        Assert.Single(fake.Requests); // no retry
    }

    [Fact]
    public async Task A_startup_read_gives_up_at_its_limit()
    {
        var slow = new Hanging();
        var started = DateTime.UtcNow;
        var reading = await ConsoleVersion.ReadAtStartupAsync(Harness.NewSettings(Directory.CreateTempSubdirectory().FullName), slow,
            TimeSpan.FromMilliseconds(200));
        Assert.Equal("The console did not answer in time.", reading.Failure);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(5), ConsoleVersion.StartupLimit);
    }

    /// <summary>A console that never answers.</summary>
    private sealed class Hanging : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    // ---- What the startup document decides -----------------------------------------------------------------------------

    private const int GuideAndFaqTools = 15;

    [Theory]
    [InlineData(null, "11.0.97", 32)]      // not read: the default
    [InlineData("10.1.68", "10.1.68", 31)]
    [InlineData("11.1.58", "11.1.58", 32)] // its 4 new writes are community-only, so off by default
    public async Task The_tool_list_is_built_from_the_document_chosen_at_startup(string? console, string document, int writes)
    {
        await using var h = await Harness.StartAsync(writes: true, console: console);
        var catalog = Bundle.Catalog(Bundle.Find(document)!);
        var tools = await h.Client.ListToolsAsync();
        Assert.Equal(GuideAndFaqTools + writes, tools.Count);
        var read = tools.Single(t => t.Name == ReadOperationTool.ToolName).ProtocolTool.InputSchema;
        var names = read.GetProperty("properties").GetProperty("operation").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToList();
        // The startup document's reads first, then those a newer document adds, so an upgrade's reads pass a strict client.
        var own = catalog.Operations.Where(o => !o.IsWrite).Select(o => o.ToolName).ToList();
        var later = Bundle.Manifest.Generated.Operations
            .Where(o => !o.IsWrite && catalog.Find(o.Tool) is null && NetworkVersion.Parse(o.Since) > NetworkVersion.Parse(document))
            .Select(o => o.Tool).ToList();
        Assert.Equal([.. own, .. later], names);
        Assert.DoesNotContain("get_categories", names); // renamed before any of these documents' versions
        if (document == "11.0.97") Assert.Contains("get_guests", later);
        if (document == "11.1.58") Assert.Empty(later);
        Assert.Contains(h.Logs.Entries, e => e.Line.StartsWith($"API document: UniFi Network API {document} (", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Getting_started_counts_the_listed_writes_and_the_community_only_ones_apart()
    {
        await using var h = await Harness.StartAsync(writes: true, console: "11.1.58");
        var (text, _) = await h.CallAsync("getting_started");
        Assert.Contains("32 write tools are listed (the other 4, which only community copies", text);
    }

    [Fact]
    public void A_field_an_inline_response_marks_secret_is_found()
    {
        var document = System.Text.Json.Nodes.JsonNode.Parse("""
            {"paths":{"/v1/x":{"get":{"operationId":"getX","responses":{"200":{"content":{"application/json":{"schema":
              {"type":"object","properties":{"pin":{"type":"string","format":"password"},"name":{"type":"string"},
               "nested":{"type":"object","properties":{"code":{"type":"string","description":"The secret code."}}}}}}}}}}}},
             "components":{"schemas":{}}}
            """)!.AsObject();
        Assert.Equal(["pin", "code"], Redaction.Scan(document)["getX"].Select(f => f.Field));
    }

    [Fact]
    public void A_property_named_like_prose_is_part_of_the_contract()
    {
        static string Contract(string type) => Hashes.Contract(System.Text.Json.Nodes.JsonNode.Parse("""
            {"paths":{},"components":{"schemas":{"Thing":{"type":"object","description":"prose",
              "properties":{"title":{"type":"TYPE"},"summary":{"type":"string"}}}}}}
            """.Replace("TYPE", type))!.AsObject());
        Assert.NotEqual(Contract("string"), Contract("integer"));
        // Every keyword whose keys are property names keeps them.
        static string Dependent(string field) => Hashes.Contract(System.Text.Json.Nodes.JsonNode.Parse(
            """{"paths":{},"components":{"schemas":{"T":{"type":"object","dependentRequired":{"title":["FIELD"]}}}}}""".Replace("FIELD", field))!.AsObject());
        Assert.NotEqual(Dependent("a"), Dependent("b"));
        // Real prose still does not count.
        Assert.Equal(Hashes.Contract(System.Text.Json.Nodes.JsonNode.Parse("""{"paths":{},"components":{"schemas":{"T":{"type":"string","description":"a"}}}}""")!.AsObject()),
            Hashes.Contract(System.Text.Json.Nodes.JsonNode.Parse("""{"paths":{},"components":{"schemas":{"T":{"type":"string","description":"b"}}}}""")!.AsObject()));
    }

    [Fact]
    public async Task An_unreadable_version_after_startup_is_not_called_an_upgrade()
    {
        await using var h = await Harness.StartAsync(console: "11.1.58");
        h.Unifi.WithSite().Route("GET", "/v1/info", "{}");
        var (text, _) = await h.CallAsync("unifi_status");
        Assert.Contains("- Warn: The console did not report its UniFi Network version", text);
        Assert.DoesNotContain("restart the server", text);
    }

    [Fact]
    public async Task A_named_community_write_gets_its_tool()
    {
        await using var h = await Harness.StartAsync(writes: true, console: "11.1.58", writeTools: ["issue_personal_wifi_password"]);
        var tools = await h.Client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "issue_personal_wifi_password");
        Assert.Equal(GuideAndFaqTools + 1, tools.Count);
    }

    [Fact]
    public async Task A_named_write_the_startup_document_lacks_is_logged_and_shown_not_fatal()
    {
        await using var h = await Harness.StartAsync(writes: true, writeTools: ["create_dns_policy", "issue_personal_wifi_password"]);
        Assert.Contains(h.Logs.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains("issue_personal_wifi_password", StringComparison.Ordinal));
        var (text, _) = await h.CallAsync("getting_started");
        Assert.Contains("UNIFI_WRITE_TOOLS names `issue_personal_wifi_password`, but API document 11.0.97 does not have it (from UniFi Network 11.1.56)", text);
    }

    [Fact]
    public async Task After_an_upgrade_reads_describe_and_search_follow_the_console()
    {
        await using var h = await Harness.StartAsync(writes: true, console: "11.0.97");
        // Before: the startup document has no hotspot guests, and says which version brought them.
        var (text, isError) = await h.CallAsync("describe_operation", new() { ["operation"] = "get_guests" });
        Assert.True(isError);
        Assert.Contains("came in with UniFi Network 11.1.56", text);
        (text, _) = await h.CallAsync("search_operations", new() { ["query"] = "guest" });
        Assert.Contains("get_guests (from 11.1.56)", text);

        // Any read of /v1/info, here get_info, moves the server onto the console's document.
        h.Unifi.WithSite().Route("GET", "/v1/info", """{"applicationVersion":"11.1.58"}""")
            .Route("GET", $"/v1/sites/{Harness.SiteId}/hotspot/guests", FakeUnifi.Page());
        (text, isError) = await h.CallAsync(ReadOperationTool.ToolName, new() { ["operation"] = "get_info" });
        Assert.False(isError, text);
        (text, isError) = await h.CallAsync("describe_operation", new() { ["operation"] = "get_guests" });
        Assert.False(isError, text);
        Assert.Contains("\"tool\":\"get_guests\"", text);
        (text, _) = await h.CallAsync("search_operations", new() { ["query"] = "guest" });
        Assert.Contains("| get_guests |", text);
        (text, isError) = await h.CallAsync(ReadOperationTool.ToolName, new() { ["operation"] = "get_guests" });
        Assert.False(isError, text);

        // A write the newer document has: this one only community copies have, so even a restart leaves it off.
        (text, _) = await h.CallAsync("describe_operation", new() { ["operation"] = "issue_personal_wifi_password" });
        Assert.Contains("only community copies of the API document have it", text);
    }

    [Fact]
    public async Task A_renamed_operation_points_at_its_new_name()
    {
        await using var h = await Harness.StartAsync();
        var (text, isError) = await h.CallAsync(ReadOperationTool.ToolName, new() { ["operation"] = "get_categories" });
        Assert.True(isError);
        Assert.Contains("get_categories was renamed get_dpi_application_categories in UniFi Network 10.1.68", text);
    }

    [Fact]
    public async Task A_console_that_did_not_answer_at_startup_is_a_warning()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var logs = new LogCapture();
        await using var app = McpHost.Build(Harness.NewSettings(dir), new FakeUnifi(), b => { b.WebHost.UseTestServer(); b.Logging.AddProvider(logs); },
            startup: ConsoleReading.NoAnswer("The console did not answer in time."));
        await app.StartAsync();
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains("API document: UniFi Network API 11.0.97 (official), the default", StringComparison.Ordinal)
                                           && e.Line.Contains("did not answer in time", StringComparison.Ordinal));
    }

    // ---- Only the console ----------------------------------------------------------------------------------------------

    [Fact]
    public void Nothing_in_the_server_names_a_document_source_or_the_intake_tool()
    {
        string[] never = ["developer.ui.com", "apidoc-cdn", "beezly", "raw.githubusercontent", "api.github.com", "ApiDocumentsTool"];
        foreach (var source in Sources())
        {
            var text = File.ReadAllText(source);
            foreach (var word in never) Assert.False(text.Contains(word, StringComparison.OrdinalIgnoreCase), $"{source} names {word}");
        }
        var csproj = File.ReadAllText(Path.Combine(Root, "src", "UnifiMcp", "UnifiMcp.csproj"));
        Assert.DoesNotContain("tools", csproj, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void No_server_source_names_a_bundled_version()
    {
        foreach (var source in Sources())
        {
            var text = File.ReadAllText(source);
            foreach (var document in Bundle.Documents) Assert.False(text.Contains(document.Version, StringComparison.Ordinal), $"{source} names {document.Version}");
        }
    }

    [Fact]
    public async Task Every_call_goes_to_the_configured_console_whatever_the_document_s_servers_say()
    {
        // The community copies say servers=/integration and the official ones name the cloud connector and {consoleIP}: none count.
        foreach (var console in new[] { "11.1.58", "11.0.97" })
        {
            await using var h = await Harness.StartAsync(console: console);
            h.Unifi.WithSite().Route("GET", "/v1/info", $$"""{"applicationVersion":"{{console}}"}""");
            await h.CallAsync(ReadOperationTool.ToolName, new() { ["operation"] = "get_info" });
            Assert.All(h.Unifi.Requests, r => Assert.Equal(new Settings().BaseUrl.Host, r.Host));
            Assert.Contains(h.Unifi.Requests, r => r.Path == "/v1/info");
        }
        foreach (var source in Sources())
            Assert.DoesNotMatch(@"\[""servers""\]", File.ReadAllText(source));
    }

    private static IEnumerable<string> Sources() =>
        Directory.EnumerateFiles(Path.Combine(Root, "src", "UnifiMcp"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !Regex.IsMatch(f, @"[\\/](obj|bin)[\\/]"));
}
