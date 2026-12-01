namespace UnifiMcp.Tests;

/// <summary>Which write operations are enabled writes: the one place every tool and the startup line ask.</summary>
public class EnabledWritesTests
{
    private static readonly BundledDocuments Bundle = BundledDocuments.Embedded;
    private static readonly OpenApiCatalog Catalog = OpenApiCatalog.Load();
    private static readonly OpenApiCatalog Newest = Bundle.Catalog(Bundle.Documents[^1]);
    private static readonly ApiOperation Read = Catalog.Find("get_info")!;
    private static readonly ApiOperation Listed = Catalog.Find("create_dns_policy")!;
    private static readonly ApiOperation Unlisted = Catalog.Find("delete_dns_policy")!;

    /// <summary>A write the newest document has that only community copies have so far (11.1.56 and later).</summary>
    private const string CommunityWrite = "issue_personal_wifi_password";

    private static EnabledWrites Of(bool writes, params string[]? only) => Of(Catalog, writes, only);

    private static EnabledWrites Of(OpenApiCatalog catalog, bool writes, params string[]? only) =>
        EnabledWrites.From(new Settings { AllowWrites = writes, WriteTools = only }, catalog, Bundle);

    [Fact]
    public void A_read_is_a_read_whatever_the_settings()
    {
        Assert.Equal(WriteState.Read, Of(writes: false).StateOf(Read));
        Assert.Equal(WriteState.Read, Of(writes: true).StateOf(Read));
        Assert.Equal(WriteState.Read, Of(writes: true, "create_dns_policy").StateOf(Read));
    }

    [Fact]
    public void With_writes_off_no_write_is_enabled_list_or_not()
    {
        foreach (var writes in new[] { Of(writes: false), Of(writes: false, "create_dns_policy") })
        {
            Assert.Empty(writes.Operations);
            Assert.Equal(WriteState.WritesOff, writes.StateOf(Listed));
            Assert.Equal(WriteState.WritesOff, writes.StateOf(Unlisted));
        }
    }

    [Fact]
    public void With_writes_on_and_no_list_every_write_an_official_document_has_is_enabled()
    {
        var writes = Of(writes: true, null);
        Assert.False(writes.Limited);
        Assert.Equal(writes.AllWrites, writes.Operations.Count);
        Assert.All(Catalog.Operations.Where(o => o.IsWrite), o => Assert.Equal(WriteState.Enabled, writes.StateOf(o)));
    }

    [Fact]
    public void A_write_only_community_copies_have_stays_off_until_the_owner_names_it()
    {
        var all = Of(Newest, writes: true, null);
        var community = Newest.Find(CommunityWrite)!;
        Assert.Equal(WriteState.CommunityOnly, all.StateOf(community));
        Assert.DoesNotContain(all.Operations, o => o.ToolName == CommunityWrite);
        Assert.Equal(4, all.CommunityOnlyCount); // the hotspot guest writes of 11.1.56
        Assert.Equal(all.AllWrites - 4, all.Operations.Count);

        var named = Of(Newest, writes: true, CommunityWrite);
        Assert.Equal(WriteState.Enabled, named.StateOf(community));
        Assert.Equal([CommunityWrite], named.Operations.Select(o => o.ToolName));
    }

    [Fact]
    public void A_community_write_joins_the_default_set_once_an_official_document_has_it()
    {
        // Every write the manifest says an official document has is on by default, whichever document is in use.
        var official = Bundle.Manifest.Generated.Operations.Where(o => o.IsWrite && o.OfficialSince is not null).Select(o => o.Tool).ToHashSet();
        var writes = Of(Newest, writes: true, null);
        Assert.All(Newest.Operations.Where(o => o.IsWrite),
            o => Assert.Equal(official.Contains(o.ToolName), writes.StateOf(o) == WriteState.Enabled));
    }

    [Fact]
    public void With_a_list_only_the_named_writes_are_enabled_and_a_repeated_name_counts_once()
    {
        var writes = Of(writes: true, "create_dns_policy", "create_dns_policy");
        Assert.True(writes.Limited);
        Assert.Equal(WriteState.Enabled, writes.StateOf(Listed));
        Assert.Equal(WriteState.NotListed, writes.StateOf(Unlisted));
        Assert.Equal(new[] { "create_dns_policy" }, writes.Operations.Select(o => o.ToolName));
    }

    [Fact]
    public void All_writes_counts_the_catalog_s_write_operations() =>
        Assert.Equal(Catalog.Operations.Count(o => o.IsWrite), Of(writes: false).AllWrites);

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a typo shows before writes are turned on
    public void A_name_that_is_not_a_write_tool_is_refused_with_writes_on_or_off(bool on)
    {
        var e = Assert.Throws<ArgumentException>(() => Of(on, "create_dns_polcy"));
        Assert.Contains("UNIFI_WRITE_TOOLS", e.Message);
        Assert.Contains("'create_dns_polcy'", e.Message);
        Assert.Contains(CommunityWrite, e.Message); // the list is every bundled write, not just this document's
    }

    [Fact]
    public void A_read_only_a_newer_document_has_is_still_called_a_read() =>
        Assert.Contains("'get_guests' is a read operation", Assert.Throws<ArgumentException>(() => Of(true, "get_guests")).Message);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_write_only_a_newer_document_has_is_a_warning_not_an_error(bool on)
    {
        var writes = Of(on, "create_dns_policy", CommunityWrite);
        var missing = Assert.Single(writes.Missing);
        Assert.Equal(CommunityWrite, missing.Tool);
        Assert.Equal("11.1.56", missing.Since);
        var warning = Assert.Single(writes.Warnings(Catalog.Version));
        Assert.Contains(CommunityWrite, warning);
        Assert.Contains(Catalog.Version, warning);
        Assert.Contains("11.1.56", warning);
        Assert.Equal(on ? ["create_dns_policy"] : [], writes.Operations.Select(o => o.ToolName));
    }

    [Fact]
    public void A_write_the_startup_document_lacks_says_a_restart_picks_it_up_only_when_the_settings_allow_it()
    {
        // remove_device came in with 10.1.78, after the 10.1.68 document, and an official document has it.
        var old = Bundle.Catalog(Bundle.Find("10.1.68")!);
        var removeDevice = Catalog.Find("remove_device")!;
        Assert.Null(old.Find("remove_device"));
        Assert.Equal(WriteState.NotAtStartup, Of(old, writes: true, null).StateOf(removeDevice));
        Assert.Equal(WriteState.NotAtStartup, Of(old, writes: true, "remove_device").StateOf(removeDevice));
        // A restart would leave these out too, so they say why instead.
        Assert.Equal(WriteState.NotListed, Of(old, writes: true, "create_dns_policy").StateOf(removeDevice));
        Assert.Equal(WriteState.CommunityOnly, Of(writes: true, null).StateOf(Newest.Find(CommunityWrite)!));
    }
}
