using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace UnifiMcp.Tests;

/// <summary>
/// The three versions an owner compares: the server's (UnifiMcp.csproj), the pinned API document's (its info.version)
/// and the console's (from /v1/info). A console whose major.minor is newer than the document's gets one warning in the
/// log and a Warn line in unifi_status and the setup page; a newer patch stays silent.
/// </summary>
public class VersionTests
{
    private static readonly string Document = OpenApiCatalog.Load().Version;

    /// <summary>The document's version with its minor raised by one: a console the document is too old for.</summary>
    private static string MinorNewer()
    {
        var v = Version.Parse(Document);
        return $"{v.Major}.{v.Minor + 1}.0";
    }

    private static string PatchNewer()
    {
        var v = Version.Parse(Document);
        return $"{v.Major}.{v.Minor}.{v.Build + 1}";
    }

    [Theory]
    [InlineData("11.0.97", "11.0.97", false)]  // equal
    [InlineData("11.0.97", "11.0.120", false)] // patch newer
    [InlineData("11.0.97", "11.1.50", true)]   // minor newer
    [InlineData("11.0.97", "12.0.3", true)]    // major newer
    [InlineData("11.0.97", "10.3.58", false)]  // older
    [InlineData("11.0.97", "11.0.12", false)]  // older patch
    [InlineData("11.0.97", null, false)]
    [InlineData("11.0.97", "", false)]
    [InlineData("11.0.97", "unknown", false)]
    public void Only_a_newer_major_or_minor_than_the_document_is_reported(string document, string? console, bool newer) =>
        Assert.Equal(newer, Versions.ConsoleNewer(document, console) is not null);

    [Fact]
    public void The_report_names_both_versions()
    {
        var text = Versions.ConsoleNewer("11.0.97", "11.1.50")!;
        Assert.Contains("11.1.50", text);
        Assert.Contains("11.0.97", text);
    }

    [Fact]
    public void The_catalog_keeps_the_document_s_own_version()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+$", Document);
        var file = Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(Root(), "openapi"), "unifi-network-*.json")));
        Assert.Equal($"unifi-network-{Document}.json", file);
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

    [Fact]
    public async Task Status_shows_three_versions_and_warns_once_for_a_newer_minor()
    {
        await using var h = await Harness.StartAsync();
        h.Unifi.WithSite().Route("GET", "/v1/info", $$"""{"applicationVersion":"{{MinorNewer()}}"}""");
        var (text, isError) = await h.CallAsync("unifi_status");
        Assert.False(isError, text);
        Assert.Contains($"- Server: unifi-mcp {Versions.Server}", text);
        Assert.Contains($"- API document: UniFi Network API {Document}", text);
        Assert.Contains($"- Console: UniFi Network {MinorNewer()}", text);
        var warn = text.IndexOf("- Warn: ", StringComparison.Ordinal);
        Assert.True(warn >= 0, text);
        Assert.Contains(MinorNewer(), text[warn..]);
        Assert.Contains(Document, text[warn..]);

        await h.CallAsync("unifi_status");
        var warning = Assert.Single(h.Logs.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains(MinorNewer(), StringComparison.Ordinal));
        Assert.Contains(Document, warning.Line);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Status_stays_silent_for_the_same_version_or_a_newer_patch(bool patch)
    {
        var console = patch ? PatchNewer() : Document;
        await using var h = await Harness.StartAsync();
        h.Unifi.WithSite().Route("GET", "/v1/info", $$"""{"applicationVersion":"{{console}}"}""");
        var (text, _) = await h.CallAsync("unifi_status");
        Assert.Contains($"- Console: UniFi Network {console}", text);
        Assert.DoesNotContain("Warn", text);
        Assert.DoesNotContain(h.Logs.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains(console, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Getting_started_shows_the_versions_without_calling_the_console()
    {
        await using var h = await Harness.StartAsync();
        var (text, _) = await h.CallAsync("getting_started");
        Assert.Contains($"Server: unifi-mcp {Versions.Server}", text);
        Assert.Contains($"API document: UniFi Network API {Document}", text);
        Assert.Contains("Console: not read yet", text);
        Assert.Empty(h.Unifi.Requests);

        // Once a tool has read it, getting_started shows the version it saw, and the warning with it.
        h.Unifi.WithSite().Route("GET", "/v1/info", $$"""{"applicationVersion":"{{MinorNewer()}}"}""");
        await h.CallAsync("unifi_status");
        (text, _) = await h.CallAsync("getting_started");
        Assert.Contains($"Console: UniFi Network {MinorNewer()}", text);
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

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "unifi-mcp.slnx"))) dir = dir.Parent;
        return dir!.FullName;
    }
}

/// <summary>
/// <see cref="ConsoleVersion"/> on its own: it reads /v1/info, returns one reading for any answer the console gives,
/// keeps the last good one, and logs one warning for each console version newer than the API document.
/// </summary>
public sealed class ConsoleVersionTests : IDisposable
{
    private static readonly string Document = OpenApiCatalog.Load().Version;
    private readonly string _dir = Directory.CreateTempSubdirectory("unifi-console-version").FullName;
    private readonly FakeUnifi _fake = new();
    private readonly LogCapture _logs = new();
    private readonly ConsoleVersion _version;

    public ConsoleVersionTests()
    {
        var settings = Harness.NewSettings(_dir);
        var client = new UnifiClient(settings, new ConsoleTransport(settings, _fake));
        _version = new ConsoleVersion(client, OpenApiCatalog.Load(), new Logger<ConsoleVersion>(new LoggerFactory([_logs])));
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Newer(int minor = 1)
    {
        var v = Version.Parse(Document);
        return $"{v.Major}.{v.Minor + minor}.0";
    }

    private int Warnings() => _logs.Entries.Count(e => e.Level == LogLevel.Warning);

    [Theory]
    [InlineData(200, """{"applicationVersion":"10.3.58"}""", true, false, "10.3.58", null)]
    [InlineData(200, "{}", true, false, null, null)]
    [InlineData(200, """{"applicationVersion":5}""", true, false, null, null)]
    [InlineData(200, "[]", true, false, null, null)]
    [InlineData(200, "not json", false, false, null, "The console's answer to /v1/info was not JSON.")]
    [InlineData(401, "{}", false, true, null, "The console refused the key (401).")]
    [InlineData(403, "{}", false, true, null, "The console refused the key (403).")]
    [InlineData(500, """{"message":"boom"}""", false, false, null, "The console answered 500 to /v1/info.")]
    public async Task Every_answer_is_one_reading(int status, string body, bool read, bool refused, string? version, string? failure)
    {
        _fake.Route("GET", "/v1/info", body, status);
        var r = await _version.ReadAsync(default);
        Assert.Equal(status, r.Status);
        Assert.Equal(read, r.Read);
        Assert.Equal(refused, r.Refused);
        Assert.Equal(version, r.Version);
        Assert.Equal(failure, r.Failure);
        Assert.Null(r.Warning);
    }

    [Fact]
    public async Task No_answer_at_all_still_throws()
    {
        _fake.Throw = new HttpRequestException("connection refused");
        await Assert.ThrowsAsync<UnifiError>(() => _version.ReadAsync(default));
    }

    [Fact]
    public async Task A_newer_minor_warns_once_for_each_version()
    {
        _fake.Route("GET", "/v1/info", $$"""{"applicationVersion":"{{Newer()}}"}""");
        var r = await _version.ReadAsync(default);
        Assert.Contains(Newer(), r.Warning);
        Assert.Contains(Document, r.Warning);
        await _version.ReadAsync(default);
        Assert.Equal(1, Warnings());

        _fake.Route("GET", "/v1/info", $$"""{"applicationVersion":"{{Newer(2)}}"}"""); // upgraded again while running
        await _version.ReadAsync(default);
        Assert.Equal(2, Warnings());
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains(Newer(2), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_version_or_a_newer_patch_is_silent()
    {
        var v = Version.Parse(Document);
        foreach (var seen in new[] { Document, $"{v.Major}.{v.Minor}.{v.Build + 1}" })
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
    public async Task Lines_give_each_state_of_the_console()
    {
        Assert.Equal(
            [$"- Server: unifi-mcp {Versions.Server}", $"- API document: UniFi Network API {Document}", "- Console: not read yet (unifi_status reads it)"],
            _version.Lines(null));
        Assert.Equal(["- Console: could not read it: Could not reach the console."], _version.ConsoleLines(ConsoleReading.NoAnswer("Could not reach the console.")));

        _fake.Route("GET", "/v1/info", "{}", 401);
        Assert.Equal(["- Console: could not read it: The console refused the key (401)."], _version.ConsoleLines(await _version.ReadAsync(default)));

        _fake.Route("GET", "/v1/info", "{}");
        Assert.Equal(["- Console: UniFi Network (version not reported)"], _version.ConsoleLines(await _version.ReadAsync(default)));

        _fake.Route("GET", "/v1/info", $$"""{"applicationVersion":"{{Newer()}}"}""");
        var lines = _version.Lines(await _version.ReadAsync(default)).ToList();
        Assert.Equal(4, lines.Count);
        Assert.Equal($"- Console: UniFi Network {Newer()}", lines[2]);
        Assert.StartsWith("- Warn: ", lines[3]);
    }
}
