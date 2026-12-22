using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace UnifiMcp.Tests;

/// <summary>
/// The three versions an owner compares: the server's (UnifiMcp.csproj), the API document's (the bundled document that
/// fits the console) and the console's (from /v1/info). unifi_status shows the console's raw version, the document,
/// where it came from and how it fits, and a Warn line when no document fits or the tool list needs a restart.
/// </summary>
public class VersionTests
{
    /// <summary>The default document: the one a server that has not read the console starts on.</summary>
    private static readonly string Document = OpenApiCatalog.Load().Version;

    [Theory]
    [InlineData("11.1.50", "11.1.50")]
    [InlineData("v11.1.50", "11.1.50")]
    [InlineData(" 11.1.50", "11.1.50")]
    [InlineData("11.1.50-beta.2", "11.1.50")]
    [InlineData("11.1.50+abc123", "11.1.50")]
    [InlineData("11.1.50.7", "11.1.50")]   // a fourth part is ignored
    [InlineData("10.0.162", "10.0.162")]
    [InlineData("11.1", null)]             // no patch: unreadable, not 11.1.0
    [InlineData("11", null)]
    [InlineData("11.1.x", null)]
    [InlineData("unknown", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_version_is_its_leading_major_minor_patch(string? text, string? expected) =>
        Assert.Equal(expected, NetworkVersion.Parse(text)?.ToString());

    // The version is the console's own text, and it goes into the log and the answers: one line of it, and not much.
    [Fact]
    public void A_multi_line_version_from_the_console_is_read_as_one_short_line()
    {
        var reading = ConsoleVersion.Parse(new UnifiResponse(200, """{"applicationVersion":"11.1.61\nwarn: UnifiMcp[0]\r\n      Setup page: http://attacker.example/?key=1\u2028\u001b[2K"}"""));

        Assert.True(reading.Read);
        Assert.Equal("11.1.61warn: UnifiMcp[0]      Setup page…", reading.Version);
        Assert.Equal("11.1.61", NetworkVersion.Parse(reading.Version)?.ToString());
    }

    [Fact]
    public void An_oversized_version_from_the_console_is_cut()
    {
        var reading = ConsoleVersion.Parse(new UnifiResponse(200, $$"""{"applicationVersion":"{{new string('9', 100_000)}}"}"""));

        Assert.Equal(new string('9', 40) + "…", reading.Version);
    }

    [Theory]
    [InlineData("11.1.61")]
    [InlineData("11.1.50-beta.2")]
    [InlineData("unknown")]
    public void An_ordinary_version_is_read_as_sent(string version) =>
        Assert.Equal(version, ConsoleVersion.Parse(new UnifiResponse(200, $$"""{"applicationVersion":"{{version}}"}""")).Version);

    [Fact]
    public void A_version_of_control_characters_alone_is_no_version() =>
        Assert.Null(ConsoleVersion.Parse(new UnifiResponse(200, """{"applicationVersion":"\n\r\u001b"}""")).Version);

    // Each new warning is logged once and remembered, so a console whose version changes on every read must not grow
    // the memory or the log without end.
    [Fact]
    public async Task A_console_that_reports_a_new_version_on_every_read_is_warned_about_a_bounded_number_of_times()
    {
        var dir = Directory.CreateTempSubdirectory("unifi-version-warnings").FullName;
        try
        {
            var fake = new FakeUnifi();
            var settings = Harness.NewSettings(dir);
            var client = new UnifiClient(settings, new ConsoleTransport(settings, fake));
            var bundle = BundledDocuments.Embedded;
            var logs = new LogCapture();
            using var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(b => b.AddProvider(logs));
            var version = new ConsoleVersion(client, bundle, new StartupDocument(null, bundle.Match(null, settings.ApiDocument)),
                Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<ConsoleVersion>(factory));

            for (var i = 0; i < 200; i++)
            {
                fake.Route("GET", "/v1/info", $$"""{"applicationVersion":"not-a-version-{{i}}"}""");
                var reading = await version.ReadAsync(default);
                Assert.Contains($"not-a-version-{i}", reading.Warning); // the answer still says so, every time
            }

            Assert.Equal(ConsoleVersion.MaxWarnings, logs.Lines.Count);
            Assert.Contains(logs.Lines, l => l.Contains("not-a-version-0'", StringComparison.Ordinal));
            Assert.DoesNotContain(logs.Lines, l => l.Contains("not-a-version-199", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Versions_compare_by_number_patch_included()
    {
        Assert.True(NetworkVersion.Parse("11.0.104") > NetworkVersion.Parse("11.0.99"));
        Assert.True(NetworkVersion.Parse("10.10.1") > NetworkVersion.Parse("10.9.200"));
        Assert.True(NetworkVersion.Parse("10.1.78") < NetworkVersion.Parse("10.1.80"));
    }

    [Fact]
    public void The_server_s_version_is_the_csproj_one()
    {
        var csproj = File.ReadAllText(Path.Combine(Root(), "src", "UnifiMcp", "UnifiMcp.csproj"));
        Assert.Equal(Regex.Match(csproj, "<Version>([^<]+)</Version>").Groups[1].Value, Versions.Server);
    }

    [Fact]
    public void The_instructions_name_the_document_s_version_not_a_fixed_one()
    {
        Assert.Contains($"(v{Document})", McpHost.Instructions(Document));
        Assert.Contains("(v1.2.3)", McpHost.Instructions("1.2.3"));
    }

    [Theory]
    [InlineData("11.1.61", "11.1.61 (official), the console's own version")]
    [InlineData("11.1.65", "11.1.61 (official), the same contract as the console's 11.1.65")]
    [InlineData("11.1.70", "11.1.61 (official), the nearest lower to the console's 11.1.70 (it serves 11.1.65)")]
    public async Task Status_names_the_document_and_how_it_fits_with_no_warning(string console, string line)
    {
        await using var h = await Harness.StartAsync(console: console);
        h.Unifi.WithSite().Route("GET", "/v1/info", $$"""{"applicationVersion":"{{console}}"}""");
        var (text, isError) = await h.CallAsync("unifi_status");
        Assert.False(isError, text);
        Assert.Contains($"- Server: unifi-mcp {Versions.Server}", text);
        Assert.Contains($"- API document: UniFi Network API {line}", text);
        Assert.Contains($"- Console: UniFi Network {console}", text);
        Assert.Contains("- Bundled documents: 16, from 10.0.162 to 11.2.48", text);
        Assert.DoesNotContain("Warn", text);
    }

    [Fact]
    public async Task A_console_upgraded_after_startup_is_followed_and_the_write_tools_need_a_restart()
    {
        await using var h = await Harness.StartAsync(console: "11.1.61");
        h.Unifi.WithSite().Route("GET", "/v1/info", """{"applicationVersion":"11.2.48"}""");
        var (text, _) = await h.CallAsync("unifi_status");
        Assert.Contains("- API document: UniFi Network API 11.2.48 (community copy, beezly/unifi-apis @ ", text);
        Assert.Contains("- Console: UniFi Network 11.2.48", text);
        var warn = text[text.IndexOf("- Warn: ", StringComparison.Ordinal)..];
        Assert.Contains("chosen at startup from 11.1.61: restart the server to pick up new write tools", warn);

        await h.CallAsync("unifi_status");
        Assert.Single(h.Logs.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains("restart the server", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_console_older_than_the_startup_document_asks_for_a_restart_to_rebuild_the_tool_list()
    {
        await using var h = await Harness.StartAsync(console: "11.1.61");
        h.Unifi.WithSite().Route("GET", "/v1/info", """{"applicationVersion":"10.0.162"}""");
        var (text, _) = await h.CallAsync("unifi_status");
        var warn = text[text.IndexOf("- Warn: ", StringComparison.Ordinal)..];
        Assert.Contains("the tool list was built at startup from 11.1.61, a newer document: restart the server to rebuild it for this console.", warn);
        Assert.DoesNotContain("new write tools", warn);
    }

    [Fact]
    public async Task On_a_console_older_than_the_startup_document_discovery_names_only_reads_the_schema_accepts()
    {
        await using var h = await Harness.StartAsync(console: "11.0.97");
        var tool = (await h.Client.ListToolsAsync()).Single(t => t.Name == "call_read_operation").ProtocolTool;
        var accepted = tool.InputSchema.GetProperty("properties").GetProperty("operation").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToList();
        h.Unifi.WithSite().Route("GET", "/v1/info", """{"applicationVersion":"10.0.162"}""")
            .Route("GET", "/v1/dpi/categories", """{"offset":0,"limit":25,"count":0,"totalCount":0,"data":[]}""");
        await h.CallAsync("unifi_status");

        var (search, _) = await h.CallAsync("search_operations", new() { ["query"] = "dpi" });
        Assert.Contains("| get_dpi_application_categories |", search);
        Assert.Contains("| get_dpi_applications |", search);
        Assert.DoesNotContain("get_categories", search);
        Assert.DoesNotContain("get_applications", search);
        Assert.DoesNotContain("newer UniFi Network versions", search);
        var (described, isError) = await h.CallAsync("describe_operation", new() { ["operation"] = "get_dpi_application_categories" });
        Assert.False(isError, described);
        Assert.Contains("operation \"get_dpi_application_categories\"", described);
        Assert.Contains("\"tool\":\"get_dpi_application_categories\"", described);
        Assert.All(new[] { "get_dpi_application_categories", "get_dpi_applications" }, n => Assert.Contains(n, accepted));
        Assert.DoesNotContain("get_categories", accepted);

        var (answer, failed) = await h.CallAsync("call_read_operation", new() { ["operation"] = "get_dpi_application_categories" });
        Assert.False(failed, answer);
        Assert.Contains(h.Unifi.Requests, r => r.Path.StartsWith("/v1/dpi/categories", StringComparison.Ordinal));
        var (refused, _) = await h.CallAsync("call_read_operation", new() { ["operation"] = "get_dpi_applications", ["arguments"] = new Dictionary<string, object?> { ["appId"] = "x" } });
        Assert.StartsWith("get_dpi_applications has no parameter 'appId'", refused);
    }

    [Theory]
    [InlineData("12.0.3", "newer than every API document in this release")]
    [InlineData("9.5.21", "older than every API document in this release")]
    [InlineData("11.1", "cannot read as major.minor.patch")]
    public async Task Status_warns_when_no_document_fits(string console, string warning)
    {
        await using var h = await Harness.StartAsync();
        h.Unifi.WithSite().Route("GET", "/v1/info", $$"""{"applicationVersion":"{{console}}"}""");
        var (text, _) = await h.CallAsync("unifi_status");
        Assert.Contains($"- Console: UniFi Network {console}", text); // the raw string, as the console sent it
        var warn = text.IndexOf("- Warn: ", StringComparison.Ordinal);
        Assert.True(warn >= 0, text);
        Assert.Contains(warning, text[warn..]);
    }

    [Fact]
    public async Task Getting_started_shows_the_versions_without_calling_the_console()
    {
        await using var h = await Harness.StartAsync();
        var (text, _) = await h.CallAsync("getting_started");
        Assert.Contains($"Server: unifi-mcp {Versions.Server}", text);
        Assert.Contains($"API document: UniFi Network API {Document} (official), the default: the console's version was not read", text);
        Assert.Contains("Console: not read yet", text);
        Assert.Empty(h.Unifi.Requests);

        // Once any tool has read it, getting_started shows the version it saw, and the warning with it.
        h.Unifi.WithSite().Route("GET", "/v1/info", """{"applicationVersion":"12.0.3"}""");
        await h.CallAsync(ReadOperationTool.ToolName, new() { ["operation"] = "get_info" });
        (text, _) = await h.CallAsync("getting_started");
        Assert.Contains("Console: UniFi Network 12.0.3", text);
        Assert.Contains("Warn: ", text);
    }

    [Fact]
    public async Task Status_says_why_the_console_s_version_is_missing_and_skips_the_site()
    {
        await using var h = await Harness.StartAsync();
        h.Unifi.WithSite().Route("GET", "/v1/info", """{"message":"boom"}""", 500);
        var (text, isError) = await h.CallAsync("unifi_status");
        Assert.False(isError, text);
        Assert.Contains($"- Server: unifi-mcp {Versions.Server}", text);
        Assert.Contains($"- API document: UniFi Network API {Document}", text);
        Assert.Contains("- Console: could not read it: The console answered 500 to /v1/info.", text);
        Assert.DoesNotContain("Default site", text);
    }

    [Fact]
    public async Task Status_on_an_unconfigured_server_says_why_it_did_not_read_the_console()
    {
        await using var h = await Harness.StartAsync(key: false);
        var (text, _) = await h.CallAsync("unifi_status");
        Assert.Contains("- Console: could not read it: the server is not configured yet", text);
        Assert.DoesNotContain("unifi_status reads it", text); // it would send the model back to the tool it just called
        Assert.Empty(h.Unifi.Requests);
    }

    [Fact]
    public async Task Status_reads_an_answer_without_a_version_and_still_finds_the_site()
    {
        await using var h = await Harness.StartAsync();
        h.Unifi.WithSite().Route("GET", "/v1/info", "{}");
        var (text, isError) = await h.CallAsync("unifi_status");
        Assert.False(isError, text);
        Assert.Contains("- Console: UniFi Network (version not reported)", text);
        Assert.Contains(Harness.SiteId, text);
    }

    [Fact]
    public async Task Status_keeps_the_versions_when_only_the_site_lookup_fails()
    {
        await using var h = await Harness.StartAsync();
        h.Unifi.Route("GET", "/v1/info", $$"""{"applicationVersion":"{{Document}}"}""").Route("GET", "/v1/sites", """{"message":"boom"}""", 500);
        var (text, isError) = await h.CallAsync("unifi_status");
        Assert.False(isError, text);
        Assert.Contains($"- Console: UniFi Network {Document}", text);
        Assert.Matches(@"- Default site '[^']*': could not find it: ", text);
    }

    [Fact]
    public async Task Network_health_shows_the_console_line_and_runs_on_when_the_version_cannot_be_read()
    {
        await using var h = await Harness.StartAsync();
        h.Unifi.WithSite().Route("GET", "/v1/info", "{}")
            .Route("GET", $"/v1/sites/{Harness.SiteId}/devices", FakeUnifi.Page())
            .Route("GET", $"/v1/sites/{Harness.SiteId}/clients", FakeUnifi.Page());
        var (text, _) = await h.CallAsync("network_health_faq");
        Assert.Contains("- Console: UniFi Network (version not reported)", text);
        Assert.DoesNotContain("Application version", text);
        Assert.DoesNotContain("- Server:", text); // the server's and document's versions are unifi_status's

        h.Unifi.Route("GET", "/v1/info", "not json");
        (text, _) = await h.CallAsync("network_health_faq");
        Assert.Contains("- Console: could not read it: The console's answer to /v1/info was not JSON.", text);
        Assert.Contains("## Devices", text);
    }

    internal static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "unifi-mcp.slnx"))) dir = dir.Parent;
        return dir!.FullName;
    }
}

/// <summary>
/// <see cref="ConsoleVersion"/> on its own: it reads /v1/info, returns one reading for any answer the console gives,
/// keeps the last good one, and logs each warning once.
/// </summary>
public sealed class ConsoleVersionTests : IDisposable
{
    private static readonly string Document = OpenApiCatalog.Load().Version;
    private readonly string _dir = Directory.CreateTempSubdirectory("unifi-console-version").FullName;
    private readonly FakeUnifi _fake = new();
    private readonly LogCapture _logs = new();
    private readonly UnifiClient _client;
    private readonly ConsoleVersion _version;

    public ConsoleVersionTests()
    {
        var settings = Harness.NewSettings(_dir);
        _client = new UnifiClient(settings, new ConsoleTransport(settings, _fake));
        _version = New(_client, null);
    }

    private ConsoleVersion New(UnifiClient client, ConsoleReading? startup) =>
        new(client, BundledDocuments.Embedded, new StartupDocument(startup, BundledDocuments.Embedded.Match(startup, BundledDocuments.Auto)),
            new Logger<ConsoleVersion>(new LoggerFactory([_logs])));

    public void Dispose() => Directory.Delete(_dir, true);

    private int Warnings() => _logs.Entries.Count(e => e.Level == LogLevel.Warning);

    [Theory]
    [InlineData(200, """{"applicationVersion":"11.1.61"}""", true, false, "11.1.61", null, false)]
    [InlineData(200, "{}", true, false, null, null, true)]
    [InlineData(200, """{"applicationVersion":5}""", true, false, null, null, true)]
    [InlineData(200, "[]", true, false, null, null, true)]
    [InlineData(200, "not json", false, false, null, "The console's answer to /v1/info was not JSON.", false)]
    [InlineData(401, "{}", false, true, null, "The console refused the key (401).", false)]
    [InlineData(403, "{}", false, true, null, "The console refused the key (403).", false)]
    [InlineData(500, """{"message":"boom"}""", false, false, null, "The console answered 500 to /v1/info.", false)]
    public async Task Every_answer_is_one_reading(int status, string body, bool read, bool refused, string? version, string? failure, bool warned)
    {
        _fake.Route("GET", "/v1/info", body, status);
        var r = await _version.ReadAsync(default);
        Assert.Equal(status, r.Status);
        Assert.Equal(read, r.Read);
        Assert.Equal(refused, r.Refused);
        Assert.Equal(version, r.Version);
        Assert.Equal(failure, r.Failure);
        Assert.Equal(warned, r.Warning is not null); // no version to match is a warning: the default document is a guess
    }

    [Fact]
    public async Task No_answer_at_all_still_throws()
    {
        _fake.Throw = new HttpRequestException("connection refused");
        await Assert.ThrowsAsync<UnifiError>(() => _version.ReadAsync(default));
    }

    [Fact]
    public async Task A_warning_is_logged_once_for_each_version()
    {
        _fake.Route("GET", "/v1/info", """{"applicationVersion":"12.0.3"}""");
        var r = await _version.ReadAsync(default);
        Assert.Contains("12.0.3", r.Warning);
        await _version.ReadAsync(default);
        Assert.Equal(1, Warnings());

        _fake.Route("GET", "/v1/info", """{"applicationVersion":"12.1.0"}"""); // upgraded again while running
        await _version.ReadAsync(default);
        Assert.Equal(2, Warnings());
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains("12.1.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_version_the_startup_document_fits_is_silent()
    {
        foreach (var seen in new[] { Document, "11.1.65", "11.1.70" })
        {
            _fake.Route("GET", "/v1/info", $$"""{"applicationVersion":"{{seen}}"}""");
            Assert.Null((await _version.ReadAsync(default)).Warning);
        }
        Assert.Equal(0, Warnings());
    }

    [Fact]
    public async Task A_failed_read_keeps_the_last_good_one()
    {
        Assert.Null(_version.Last);
        _fake.Route("GET", "/v1/info", $$"""{"applicationVersion":"{{Document}}"}""");
        await _version.ReadAsync(default);
        _fake.Route("GET", "/v1/info", "{}", 500);
        await _version.ReadAsync(default);
        Assert.Equal(Document, _version.Last?.Version);
    }

    [Fact]
    public async Task Any_answer_to_v1_info_updates_the_reading_whoever_asked()
    {
        _fake.Route("GET", "/v1/info", """{"applicationVersion":"11.1.58"}""");
        await _client.SendAsync(HttpMethod.Get, "/v1/info", null, default); // as get_info through call_read_operation
        Assert.Equal("11.1.58", _version.Last?.Version);
        Assert.Equal("11.1.58", _version.Current.Document.Version);
        Assert.Equal(Document, _version.Boot.Document.Version);
    }

    [Fact]
    public void The_startup_reading_is_the_first_one()
    {
        var version = New(_client, new ConsoleReading(200, "11.1.50", null, null));
        Assert.Equal("11.1.50", version.Last?.Version);
        Assert.Equal("11.1.50", version.Boot.Document.Version);
        Assert.Equal(MatchKind.Exact, version.Boot.Kind);
    }

    [Fact]
    public async Task Lines_give_each_state_of_the_console()
    {
        Assert.Equal(
        [
            $"- Server: unifi-mcp {Versions.Server}",
            $"- API document: UniFi Network API {Document} (official), the default: the console's version was not read (the server has not asked the console yet)",
            "- Bundled documents: 16, from 10.0.162 to 11.2.48",
            "- Console: not read yet (unifi_status reads it)",
        ], _version.Lines(null));
        Assert.Equal(["- Console: could not read it: Could not reach the console."], _version.ConsoleLines(ConsoleReading.NoAnswer("Could not reach the console.")));

        _fake.Route("GET", "/v1/info", "{}", 401);
        Assert.Equal(["- Console: could not read it: The console refused the key (401)."], _version.ConsoleLines(await _version.ReadAsync(default)));

        _fake.Route("GET", "/v1/info", """{"applicationVersion":"12.0.3"}""");
        var lines = _version.Lines(await _version.ReadAsync(default)).ToList();
        Assert.Equal(5, lines.Count);
        Assert.Equal("- Console: UniFi Network 12.0.3", lines[3]);
        Assert.StartsWith("- Warn: ", lines[4]);
    }
}
