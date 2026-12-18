using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnifiMcp.Tests;

/// <summary>
/// <see cref="ConsoleOperations"/> through its four questions, with no host: the real bundle, and a
/// <see cref="ConsoleVersion"/> fed readings (a console read at startup, then upgraded while the server runs). Behaviour the
/// shipped bundle no longer shows (a write only community copies have) runs on <see cref="HistoricBundles.UpTo11_1_58"/>.
/// </summary>
public sealed class ConsoleOperationsTests : IDisposable
{
    private static readonly BundledDocuments Bundle = BundledDocuments.Embedded;
    private static readonly OpenApiCatalog Default = Bundle.Catalog(Bundle.Default);
    private static readonly OpenApiCatalog Newest = Bundle.Catalog(Bundle.Documents[^1]);

    /// <summary>The bundle cut after 11.1.58: its default is 11.0.104 and its newest document, 11.1.58, a community copy.</summary>
    private static readonly BundledDocuments Historic = HistoricBundles.UpTo11_1_58;
    private static readonly OpenApiCatalog HistoricNewest = Historic.Catalog(Historic.Documents[^1]);

    /// <summary>A write that came in with 11.1.56. Only community copies had it until 11.1.61, so it is community-only in
    /// <see cref="Historic"/> and official in the shipped bundle.</summary>
    private const string CommunityWrite = "issue_personal_wifi_password";

    private readonly string _dir = Directory.CreateTempSubdirectory("unifi-console-operations").FullName;
    private readonly FakeUnifi _fake = new();
    private ConsoleVersion? _version;

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>The operations for these settings, on a console read at startup as <paramref name="console"/> (null: not read),
    /// with the shipped bundle unless <paramref name="bundle"/> names another.</summary>
    private ConsoleOperations Of(bool writes, string[]? only = null, string? console = null, bool fallback = false,
        BundledDocuments? bundle = null)
    {
        bundle ??= Bundle;
        var settings = Harness.NewSettings(_dir, writes: writes, writeTools: only, confirmFallback: fallback);
        var client = new UnifiClient(settings, new ConsoleTransport(settings, _fake));
        var reading = console is null ? null : new ConsoleReading(200, console, null, null);
        var boot = bundle.Match(reading, settings.ApiDocument);
        _version = new ConsoleVersion(client, bundle, new StartupDocument(reading, boot), NullLogger<ConsoleVersion>.Instance);
        var version = _version;
        return new ConsoleOperations(settings, bundle, boot, () => version);
    }

    /// <summary>The console now reports <paramref name="console"/>, as any read of /v1/info would tell the server.</summary>
    private async Task Upgrade(string console)
    {
        _fake.Route("GET", "/v1/info", $$"""{"applicationVersion":"{{console}}"}""");
        await _version!.ReadAsync(default);
    }

    private static ConsoleOperation Found(ConsoleOperations operations, string name) =>
        operations.Lookup(name).Found ?? throw new Xunit.Sdk.XunitException($"{name} was not found");

    private static WriteState StateOf(ConsoleOperations operations, string name) => Found(operations, name).State;

    // ---- Write states --------------------------------------------------------------------------------------------------

    [Fact]
    public void A_read_is_a_read_whatever_the_settings()
    {
        foreach (var operations in new[] { Of(writes: false), Of(writes: true), Of(writes: true, ["create_dns_policy"]) })
        {
            var read = Found(operations, "get_info");
            Assert.Equal(WriteState.Read, read.State);
            Assert.Null(read.Disabled);
        }
    }

    [Fact]
    public void With_writes_off_no_write_is_enabled_list_or_not()
    {
        foreach (var operations in new[] { Of(writes: false), Of(writes: false, ["create_dns_policy"]) })
        {
            Assert.Empty(operations.EnabledWrites);
            Assert.Equal(WriteState.WritesOff, StateOf(operations, "create_dns_policy"));
            Assert.Equal(WriteState.WritesOff, StateOf(operations, "delete_dns_policy"));
        }
    }

    [Fact]
    public void With_writes_on_and_no_list_every_write_an_official_document_has_is_enabled()
    {
        var operations = Of(writes: true);
        var writes = Default.Operations.Where(o => o.IsWrite).ToList();
        Assert.Equal(writes, operations.EnabledWrites);
        Assert.All(writes, o => Assert.Equal(WriteState.Enabled, StateOf(operations, o.ToolName)));
        Assert.All(writes, o => Assert.Null(Found(operations, o.ToolName).Disabled));
    }

    [Fact]
    public void A_write_only_community_copies_have_stays_off_until_the_owner_names_it()
    {
        var all = Of(writes: true, console: "11.1.58", bundle: Historic);
        Assert.Equal(WriteState.CommunityOnly, StateOf(all, CommunityWrite));
        Assert.DoesNotContain(all.EnabledWrites, o => o.ToolName == CommunityWrite);
        Assert.Equal(HistoricNewest.Operations.Count(o => o.IsWrite) - 4, all.EnabledWrites.Count); // the hotspot guest writes of 11.1.56
        Assert.Contains($"{all.EnabledWrites.Count} write tools are listed (the other 4, which only community copies", all.Changes());

        var named = Of(writes: true, [CommunityWrite], console: "11.1.58", bundle: Historic);
        Assert.Equal(WriteState.Enabled, StateOf(named, CommunityWrite));
        Assert.Equal([CommunityWrite], named.EnabledWrites.Select(o => o.ToolName));
    }

    [Fact]
    public void A_community_write_joins_the_default_set_once_an_official_document_has_it()
    {
        // Every write the manifest says an official document has is on by default, whichever document is in use.
        var official = Bundle.Manifest.Generated.Operations.Where(o => o.IsWrite && o.OfficialSince is not null).Select(o => o.Tool).ToHashSet();
        var operations = Of(writes: true, console: "11.1.58");
        Assert.All(Newest.Operations.Where(o => o.IsWrite),
            o => Assert.Equal(official.Contains(o.ToolName), StateOf(operations, o.ToolName) == WriteState.Enabled));

        // The 11.1.58 document is still a community copy; official 11.1.61 is what turns the hotspot guest writes on.
        Assert.Equal(WriteState.CommunityOnly, StateOf(Of(writes: true, console: "11.1.58", bundle: Historic), CommunityWrite));
        Assert.Equal(WriteState.Enabled, StateOf(operations, CommunityWrite));
    }

    [Fact]
    public void With_a_list_only_the_named_writes_are_enabled_and_a_repeated_name_counts_once()
    {
        var operations = Of(writes: true, ["create_dns_policy", "create_dns_policy"]);
        Assert.Equal(WriteState.Enabled, StateOf(operations, "create_dns_policy"));
        Assert.Equal(WriteState.NotListed, StateOf(operations, "delete_dns_policy"));
        Assert.Equal(["create_dns_policy"], operations.EnabledWrites.Select(o => o.ToolName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a typo shows before writes are turned on
    public void A_name_that_is_not_a_write_tool_is_refused_with_writes_on_or_off(bool on)
    {
        var e = Assert.Throws<ArgumentException>(() => Of(on, ["create_dns_polcy"], console: "11.0.104"));
        Assert.Contains("UNIFI_WRITE_TOOLS", e.Message);
        Assert.Contains("'create_dns_polcy'", e.Message);
        Assert.Contains(CommunityWrite, e.Message); // the list is every bundled write, not just this document's
    }

    [Fact]
    public void A_read_only_a_newer_document_has_is_still_called_a_read() =>
        Assert.Contains("'get_guests' is a read operation",
            Assert.Throws<ArgumentException>(() => Of(true, ["get_guests"], console: "11.0.104")).Message);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_write_only_a_newer_document_has_is_a_warning_not_an_error(bool on)
    {
        var operations = Of(on, ["create_dns_policy", CommunityWrite], console: "11.0.104");
        var (level, warning) = operations.StartupLog().First();
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains(CommunityWrite, warning);
        Assert.Contains("11.0.104", warning);
        Assert.Contains("11.1.56", warning);
        Assert.Equal(on ? ["create_dns_policy"] : [], operations.EnabledWrites.Select(o => o.ToolName));
        if (on)
            Assert.Contains($"UNIFI_WRITE_TOOLS names `{CommunityWrite}`, but API document 11.0.104 does not have it (from UniFi Network 11.1.56)",
                operations.Changes());
    }

    [Fact]
    public async Task A_write_the_startup_document_lacks_says_a_restart_picks_it_up_only_when_the_settings_allow_it()
    {
        // remove_device came in with 10.1.78, after the 10.1.68 document, and an official document has it.
        var all = Of(writes: true, console: "10.1.68");
        Assert.Equal(Absence.Later, all.Lookup("remove_device").Missing);
        await Upgrade("11.0.104");
        Assert.Equal(WriteState.NotAtStartup, StateOf(all, "remove_device"));
        Assert.DoesNotContain(all.EnabledWrites, o => o.ToolName == "remove_device"); // the tool list holds still

        var named = Of(writes: true, ["remove_device"], console: "10.1.68");
        await Upgrade("11.0.104");
        Assert.Equal(WriteState.NotAtStartup, StateOf(named, "remove_device"));

        // A restart would leave these out too, so they say why instead.
        var other = Of(writes: true, ["create_dns_policy"], console: "10.1.68");
        await Upgrade("11.0.104");
        Assert.Equal(WriteState.NotListed, StateOf(other, "remove_device"));
        var community = Of(writes: true, console: "11.0.104", bundle: Historic);
        await Upgrade("11.1.58");
        Assert.Equal(WriteState.CommunityOnly, StateOf(community, CommunityWrite));

        // Once an official document has it, a restart does pick it up.
        var official = Of(writes: true, console: "11.0.104");
        await Upgrade("11.1.58");
        Assert.Equal(WriteState.NotAtStartup, StateOf(official, CommunityWrite));
    }

    [Fact]
    public async Task Each_disabled_state_has_one_phrase_of_its_own()
    {
        var off = Found(Of(writes: false), "create_dns_policy");
        var notListed = Found(Of(writes: true, ["create_dns_policy"]), "delete_dns_policy");
        var communityOnly = Found(Of(writes: true, console: "11.1.58", bundle: Historic), CommunityWrite);
        var operations = Of(writes: true, console: "10.1.68");
        await Upgrade("11.0.104");
        var notAtStartup = Found(operations, "remove_device");

        Assert.Equal([WriteState.WritesOff, WriteState.NotListed, WriteState.CommunityOnly, WriteState.NotAtStartup],
            new[] { off, notListed, communityOnly, notAtStartup }.Select(o => o.State));
        Assert.Equal("UNIFI_ALLOW_WRITES is off", off.Disabled);
        Assert.Contains("UNIFI_WRITE_TOOLS", notListed.Disabled);
        Assert.Contains("only community copies of the API document have it", communityOnly.Disabled);
        Assert.Contains("a restart picks it up", notAtStartup.Disabled);
    }

    // ---- Looking up a name -------------------------------------------------------------------------------------------

    [Fact]
    public void A_renamed_operation_points_at_its_new_name()
    {
        var lookup = Of(writes: false).Lookup("get_categories");
        Assert.Null(lookup.Found);
        Assert.Equal(Absence.Renamed, lookup.Missing);
        Assert.Equal("get_categories was renamed get_dpi_application_categories in UniFi Network 10.1.68: use get_dpi_application_categories.", lookup.Why);
    }

    [Fact]
    public void A_name_no_bundled_document_has_is_unknown_with_no_reason()
    {
        var lookup = Of(writes: false).Lookup("get_nothing");
        Assert.Equal(Absence.Unknown, lookup.Missing);
        Assert.Null(lookup.Why);
        Assert.Null(lookup.Found);
    }

    [Fact]
    public async Task After_an_upgrade_a_name_the_newer_document_adds_is_found_and_described()
    {
        var operations = Of(writes: true, console: "11.0.104");
        var before = operations.Lookup("get_guests");
        Assert.Equal(Absence.Later, before.Missing);
        Assert.Equal("get_guests came in with UniFi Network 11.1.56. API document 11.0.104, the one for this console, does not have it, so the console may not either.",
            before.Why);

        await Upgrade("11.1.58");
        var guests = Found(operations, "get_guests");
        Assert.Equal(WriteState.Read, guests.State);
        Assert.Contains("\"tool\":\"get_guests\"", guests.Describe());
    }

    // ---- Search ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Search_names_the_operations_only_newer_documents_have_until_the_console_has_them()
    {
        // On the cut bundle, so the hotspot guest writes of 11.1.56 are still community-only once the console has them.
        var operations = Of(writes: true, console: "11.0.104", bundle: Historic);
        var before = operations.Search(["guest"]);
        Assert.Equal("11.0.104", before.Document);
        Assert.DoesNotContain(before.Matches, o => o.Api.ToolName == "get_guests");
        Assert.Contains(new LaterOperation("get_guests", "11.1.56"), before.Later);
        Assert.Contains(new LaterOperation(CommunityWrite, "11.1.56"), operations.Search(["password"]).Later);

        await Upgrade("11.1.58");
        var after = operations.Search(["guest"]);
        Assert.Equal("11.1.58", after.Document);
        Assert.Empty(after.Later);
        Assert.Contains(after.Matches, o => o.Api.ToolName == "get_guests" && o.State == WriteState.Read);
        Assert.Contains(after.Matches, o => o.Api.ToolName == "unauthorize_guest" && o.State == WriteState.CommunityOnly);
    }

    [Fact]
    public void Search_matches_every_word_across_name_category_and_summary()
    {
        var found = Of(writes: false).Search(["dns", "delete"]);
        Assert.Contains(found.Matches, o => o.Api.ToolName == "delete_dns_policy" && o.State == WriteState.WritesOff);
        Assert.All(found.Matches, o => Assert.Contains("dns", $"{o.Api.ToolName} {o.Api.Tag} {o.Api.Summary}", StringComparison.OrdinalIgnoreCase));
    }

    // ---- The reads call_read_operation accepts ------------------------------------------------------------------------

    [Theory]
    [InlineData("11.0.104", "11.0.104")]
    [InlineData("11.0.97", "11.0.104")]
    [InlineData("10.1.68", "10.1.68")]
    [InlineData("11.1.58", "11.1.58")]
    public void The_accepted_reads_are_the_startup_document_s_then_those_newer_documents_add(string console, string document)
    {
        var startup = Bundle.Catalog(Bundle.Find(document)!);
        var own = startup.Operations.Where(o => !o.IsWrite).Select(o => o.ToolName).ToList();
        var names = Of(writes: false, console: console).AcceptedReads;
        Assert.Equal(own, names.Take(own.Count));
        var later = names.Skip(own.Count).ToList();
        Assert.DoesNotContain("get_categories", names); // renamed before any of these documents' versions
        Assert.All(later, n => Assert.Null(startup.Find(n)));
        if (document == "11.0.104") Assert.Contains("get_guests", later);
        if (document == "10.1.68") Assert.Contains("get_guests", later);
        if (document == "11.1.58") Assert.Empty(later);
        Assert.DoesNotContain(later, n => Bundle.Manifest.Generated.Operations.Single(o => o.Tool == n).IsWrite);
    }

    [Theory]
    [InlineData(null)] // the startup read failed
    [InlineData("11.1")] // read, but not major.minor.patch
    public async Task With_no_version_at_startup_the_accepted_reads_also_hold_the_old_names_an_older_console_has(string? console)
    {
        var operations = Of(writes: false, console: console);
        var own = Default.Operations.Where(o => !o.IsWrite).Select(o => o.ToolName).ToList();
        Assert.Equal(own, operations.AcceptedReads.Take(own.Count));
        Assert.Contains("get_guests", operations.AcceptedReads);

        await Upgrade("10.0.162");
        foreach (var name in new[] { "get_categories", "get_applications" })
        {
            Assert.Contains(name, operations.AcceptedReads);
            Assert.Equal(name, Found(operations, name).Api.ToolName);
        }
    }

    [Fact]
    public async Task On_an_older_document_a_renamed_read_answers_to_its_new_name_too()
    {
        var operations = Of(writes: false);
        await Upgrade("10.0.162");
        Assert.Contains("get_dpi_application_categories", operations.AcceptedReads);
        var categories = Found(operations, "get_dpi_application_categories");
        Assert.Equal("get_categories", categories.Api.ToolName);
        Assert.Equal(WriteState.Read, categories.State);
        Assert.Equal("get_applications", Found(operations, "get_dpi_applications").Api.ToolName);
    }

    [Fact]
    public async Task On_an_older_document_than_a_read_startup_a_renamed_read_goes_by_the_name_the_enum_has()
    {
        var operations = Of(writes: false, console: "11.0.104");
        Assert.DoesNotContain("get_categories", operations.AcceptedReads);
        await Upgrade("10.0.162");

        foreach (var (old, name) in new[] { ("get_categories", "get_dpi_application_categories"), ("get_applications", "get_dpi_applications") })
        {
            Assert.Contains(name, operations.AcceptedReads);
            Assert.Equal(name, Found(operations, name).Name);
            Assert.Equal(old, Found(operations, name).Api.ToolName);
            Assert.Equal(name, Found(operations, old).Name);
            Assert.Contains($"\"tool\":\"{name}\"", Found(operations, name).Describe());
        }
        var dpi = operations.Search(["dpi"]);
        Assert.Contains(dpi.Matches, o => o.Name == "get_dpi_application_categories");
        Assert.Contains(dpi.Matches, o => o.Name == "get_dpi_applications");
        Assert.DoesNotContain(dpi.Later, o => o.Tool.StartsWith("get_dpi_", StringComparison.Ordinal));
        // A search by the name the enum has finds the operation too.
        Assert.Contains(operations.Search(["get_dpi_applications"]).Matches, o => o.Api.ToolName == "get_applications");
        Assert.All(operations.Search([]).Matches.Where(o => !o.Api.IsWrite), o => Assert.Contains(o.Name, operations.AcceptedReads));
    }

    [Fact]
    public async Task With_no_version_at_startup_a_renamed_read_on_an_older_document_keeps_its_old_name()
    {
        var operations = Of(writes: false);
        await Upgrade("10.0.162");
        Assert.Equal("get_categories", Found(operations, "get_dpi_application_categories").Name);
        Assert.Equal("get_categories", Found(operations, "get_categories").Name);
        Assert.Contains("\"tool\":\"get_categories\"", Found(operations, "get_categories").Describe());
        var dpi = operations.Search(["dpi"]);
        Assert.Contains(dpi.Matches, o => o.Name == "get_categories");
        Assert.Contains(dpi.Matches, o => o.Name == "get_applications");
        // The new names run here too, through the rename, so they are not called newer.
        Assert.DoesNotContain(dpi.Later, o => o.Tool.StartsWith("get_dpi_", StringComparison.Ordinal));
    }

    [Fact]
    public void On_the_startup_document_every_operation_goes_by_its_own_name()
    {
        var operations = Of(writes: true, console: "11.0.104");
        Assert.All(operations.Search([]).Matches, o => Assert.Equal(o.Api.ToolName, o.Name));
        Assert.Equal("get_dpi_application_categories", Found(operations, "get_dpi_application_categories").Name);
    }

    [Fact]
    public async Task The_accepted_reads_and_categories_hold_still_when_the_console_moves()
    {
        var operations = Of(writes: false, console: "10.1.68");
        var names = operations.AcceptedReads.ToList();
        var categories = operations.ReadCategories.ToList();
        await Upgrade("11.1.58");
        Assert.Equal(names, operations.AcceptedReads);
        Assert.Equal(categories, operations.ReadCategories);
    }

    [Fact]
    public void The_categories_are_the_startup_reads_tags_once_each_in_order() =>
        Assert.Equal(Default.Operations.Where(o => !o.IsWrite).Select(o => o.Tag).Distinct().Order(StringComparer.Ordinal),
            Of(writes: false).ReadCategories);

    // ---- Prose about writes --------------------------------------------------------------------------------------------

    [Fact]
    public void Changes_says_read_only_with_how_many_writes_exist()
    {
        var writes = Default.Operations.Count(o => o.IsWrite);
        Assert.Equal($"This server is read-only: {writes} write operations exist but are not listed, because UNIFI_ALLOW_WRITES is off. `describe_operation` still shows them.",
            Of(writes: false).Changes());
    }

    [Fact]
    public void Changes_counts_the_listed_writes_and_says_how_a_client_without_the_form_fares()
    {
        var writes = Default.Operations.Count(o => o.IsWrite);
        var all = Of(writes: true).Changes();
        Assert.StartsWith($"Writes are on: {writes} write tools are listed. ", all);
        Assert.Contains("the owner can allow it with UNIFI_ALLOW_CONFIRM_FALLBACK=true", all);
        Assert.DoesNotContain("UNIFI_WRITE_TOOLS", all);

        var limited = Of(writes: true, ["create_dns_policy"], fallback: true).Changes();
        Assert.Contains($"1 of {writes} write tools are listed, because the owner limited them with UNIFI_WRITE_TOOLS", limited);
        Assert.Contains("UNIFI_ALLOW_CONFIRM_FALLBACK is on", limited);
    }

    [Fact]
    public void The_startup_line_s_writes_part_says_off_on_or_how_many_the_list_leaves()
    {
        Assert.Equal("off", Of(writes: false).WritesSummary());
        Assert.Equal("off", Of(writes: false, ["create_dns_policy"]).WritesSummary());
        Assert.Equal("ON", Of(writes: true).WritesSummary());
        Assert.Equal("ON (1 tool, UNIFI_WRITE_TOOLS)", Of(writes: true, ["create_dns_policy", "create_dns_policy"]).WritesSummary());
        Assert.Equal("ON (2 tools, UNIFI_WRITE_TOOLS)", Of(writes: true, ["create_dns_policy", "delete_dns_policy"]).WritesSummary());
    }

    [Fact]
    public void The_startup_log_notes_a_list_that_has_no_effect_with_writes_off()
    {
        var (level, text) = Assert.Single(Of(writes: false, ["create_dns_policy"]).StartupLog());
        Assert.Equal(LogLevel.Information, level);
        Assert.Contains("UNIFI_WRITE_TOOLS has no effect while UNIFI_ALLOW_WRITES is not true", text);
        Assert.Empty(Of(writes: true, ["create_dns_policy"]).StartupLog());
        Assert.Empty(Of(writes: true).StartupLog());
    }

    // ---- The documents, for the setup page ----------------------------------------------------------------------------

    [Fact]
    public async Task The_setup_page_shows_the_startup_document_and_the_current_one_once_they_differ()
    {
        var operations = Of(writes: true, console: "10.1.68");
        Assert.Equal("UniFi Network API 10.1.68", operations.DocumentsInUse());
        await Upgrade("11.1.58");
        Assert.Equal("UniFi Network API 10.1.68; the console now fits 11.1.58, so restart the server to pick up the write tools", operations.DocumentsInUse());
    }

    [Fact]
    public async Task The_setup_page_asks_for_a_restart_to_rebuild_the_tool_list_when_the_console_fits_an_older_document()
    {
        var operations = Of(writes: true);
        await Upgrade("10.0.162");
        Assert.Equal("UniFi Network API 11.1.61; the console now fits 10.0.162, so restart the server to rebuild the tool list for it", operations.DocumentsInUse());
    }

    [Fact]
    public async Task An_unreadable_version_after_startup_is_not_called_a_move_on_the_setup_page()
    {
        var operations = Of(writes: true, console: "11.1.58");
        _fake.Route("GET", "/v1/info", "{}"); // no version: the document falls back to the default
        await _version!.ReadAsync(default);
        Assert.Equal("UniFi Network API 11.1.58", operations.DocumentsInUse());
    }

    [Fact]
    public void The_key_check_s_document_is_the_one_for_its_own_reading()
    {
        var operations = Of(writes: false, console: "10.1.68");
        Assert.Equal("11.1.58", operations.DocumentFor(new ConsoleReading(200, "11.1.58", null, null)).Version);
        Assert.Equal("UniFi Network API 10.1.68", operations.DocumentsInUse()); // it moves nothing
    }

    [Fact]
    public void With_no_console_the_operations_stay_on_the_startup_document()
    {
        // On the cut bundle, whose default (11.0.104) lacks a read a newer document has.
        var settings = Harness.NewSettings(_dir);
        var operations = new ConsoleOperations(settings, Historic, Historic.Match(null, settings.ApiDocument));
        Assert.Equal($"UniFi Network API {Historic.Default.Version}", operations.DocumentsInUse());
        Assert.Equal(Absence.Later, operations.Lookup("get_guests").Missing);
    }
}
