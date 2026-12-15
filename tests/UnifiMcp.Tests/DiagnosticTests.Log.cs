using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace UnifiMcp.Tests;

public partial class DiagnosticTests
{
    private static async Task<(JsonElement View, string Text)> LogAsync(Harness h, Dictionary<string, object?>? args = null, bool error = false)
    {
        var (result, wire) = await h.CallOnWireAsync("system_log", args);
        Assert.Equal(error, result.IsError == true);
        Assert.Null(result.StructuredContent);
        Assert.InRange(wire.Length, 1, 120_000);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        return (JsonDocument.Parse(Assert.IsType<System.Text.Json.Nodes.JsonObject>(result.Meta?["unifi-network/view"]).ToJsonString()).RootElement, text);
    }

    [Fact]
    public async Task Log_view_echoes_its_query_in_the_tools_own_shapes()
    {
        await using var h = await StartAsync();
        var args = new Dictionary<string, object?> { ["hours"] = 6, ["category"] = "Security, audit", ["event"] = "THREAT_BLOCKED",
            ["severity"] = "low,HIGH", ["search"] = " phone ", ["limit"] = 2, ["page"] = 1 };
        var (view, _) = await LogAsync(h, args);
        var q = view.GetProperty("query");
        foreach (var (key, value) in args) Assert.Equal(value!.ToString(), q.GetProperty(key).ToString());
        Assert.Equal(Harness.SiteId, q.GetProperty("siteId").GetString());
        Assert.Equal(view.GetProperty("to").GetInt64(), q.GetProperty("until").GetInt64());
        Assert.Equal(9, q.EnumerateObject().Count());
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("SECURITY", 0)]
    [InlineData(null, 1)]
    public async Task Log_view_carries_counts_on_every_first_page_and_text_only_unfiltered(string? category, int page)
    {
        await using var h = await StartAsync();
        var (view, text) = await LogAsync(h, new() { ["category"] = category, ["page"] = page });
        Assert.Equal(page == 0, view.TryGetProperty("counts", out var counts));
        if (page == 0) Assert.Equal(540, counts.GetProperty("categories")[0].GetProperty("count").GetInt64());
        Assert.Equal(page == 0, h.Unifi.Requests.Any(r => r.Path.EndsWith("/system-log/count")));
        Assert.Equal(page == 0 && category == null, text.Contains("## Counts in this window"));
    }

    [Fact]
    public async Task Log_failed_view_only_counts_leave_the_filtered_text_intact()
    {
        await using var h = await StartAsync();
        h.Unifi.Route("POST", V2 + "/system-log/count", "{}", 500);
        var (view, text) = await LogAsync(h, new() { ["category"] = "SECURITY" });
        Assert.False(view.TryGetProperty("counts", out _));
        Assert.Contains("THREAT_BLOCKED", text);
        Assert.DoesNotContain("Counts", text);
    }

    [Fact]
    public async Task Log_view_entries_match_the_text_rows()
    {
        await using var h = await StartAsync();
        var (view, text) = await LogAsync(h);
        var items = view.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(3, items.Length);
        foreach (var e in items)
            Assert.Contains("| " + string.Join(" | ", new[] { "time", "severity", "category", "event", "message" }.Select(k => e.GetProperty(k).GetString())) + " |", text);
        Assert.Equal(1794899000000, DateTimeOffset.Parse(items[0].GetProperty("at").GetString()!).ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task Log_view_entries_give_their_time_in_utc_whatever_the_consoles_zone()
    {
        await using var h = await StartAsync(); // a console in America/Los_Angeles
        var (view, _) = await LogAsync(h);
        var first = view.GetProperty("items")[0];
        Assert.Equal("2026-11-17T07:03:20.000Z", first.GetProperty("at").GetString()); // the CSV's "UTC" column
        Assert.Equal("2026-11-16 23:03:20", first.GetProperty("time").GetString());
    }

    [Fact]
    public async Task Log_view_entries_carry_the_console_id()
    {
        await using var h = await StartAsync();
        var (view, _) = await LogAsync(h);
        Assert.Equal(JsonDocument.Parse(Roam).RootElement.GetProperty("id").GetString(), view.GetProperty("items")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Log_ids_are_stable_distinct_and_bounded_even_in_the_hash_namespace()
    {
        await using var h = await StartAsync();
        var prefix = new string('x', 200);
        var raw = new[] { prefix + "1", prefix + "2", prefix + "1", "sha256:short", prefix };
        h.Unifi.Route("POST", V2 + "/system-log/all", LogPage(raw.Length,
            raw.Select(id => JsonSerializer.Serialize(new { id })).ToArray()));
        var (view, _) = await LogAsync(h);
        var ids = view.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
        Assert.All(ids.Take(4), id => Assert.Matches("^sha256:[0-9A-F]{64}$", id));
        Assert.Equal(ids[0], ids[2]);
        Assert.Equal(4, ids.Distinct().Count());
        Assert.Equal(prefix, ids[4]);
    }

    [Fact]
    public async Task Log_text_cursor_pages_the_same_window_after_cache_expiry()
    {
        var (h, time) = await StartWithClockAsync();
        await using var cleanup = h;
        await LogAsync(h, new() { ["limit"] = 2 });
        time.Advance(TimeSpan.FromSeconds(5));
        var (_, text) = await LogAsync(h, new() { ["limit"] = 2 });
        var cursor = System.Text.RegularExpressions.Regex.Match(text, @"More: call again with page=(\d+) and until=(\d+)");
        Assert.True(cursor.Success, text);
        var first = LastBody(h, "/system-log/all");
        time.Advance(ConsoleReads.CacheFor + TimeSpan.FromSeconds(1));
        await LogAsync(h, new() { ["limit"] = 2, ["page"] = long.Parse(cursor.Groups[1].Value), ["until"] = long.Parse(cursor.Groups[2].Value) });
        var second = LastBody(h, "/system-log/all");
        Assert.Equal(1, second.GetProperty("pageNumber").GetInt32());
        foreach (var field in new[] { "timestampFrom", "timestampTo" })
            Assert.Equal(first.GetProperty(field).GetInt64(), second.GetProperty(field).GetInt64());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    public async Task Log_page_guard_checks_the_safe_offset_boundary(int delta, bool refused)
    {
        await using var h = await StartAsync();
        const int limit = 10;
        long page = (1L << 53) / limit + delta;
        var (view, text) = await LogAsync(h, new() { ["limit"] = limit, ["page"] = page }, refused);
        if (refused)
        {
            Assert.Contains("page number is too large", text);
            Assert.Empty(h.Unifi.Requests);
        }
        else Assert.Equal(page, view.GetProperty("query").GetProperty("page").GetInt64());
    }

    [Fact]
    public async Task Log_until_description_explains_the_default_window_end()
    {
        await using var h = await StartAsync();
        var tool = (await h.Client.ListToolsAsync()).Single(t => t.Name == "system_log").ProtocolTool;
        var until = tool.InputSchema.GetProperty("properties").GetProperty("until");
        Assert.Contains("Omit to end the window at the current time.", until.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Log_until_pins_the_window_across_pages()
    {
        var (h, time) = await StartWithClockAsync();
        await using var cleanup = h;
        var (view, _) = await LogAsync(h);
        var first = LastBody(h, "/system-log/all");
        time.Advance(ConsoleReads.CacheFor + TimeSpan.FromSeconds(1));
        var args = view.GetProperty("query").Deserialize<Dictionary<string, object?>>()!;
        args["page"] = 1;
        var (next, pinnedText) = await LogAsync(h, args);
        Assert.Contains("in the 24 h to 2025-03-01 04:00:00 (console time)", pinnedText);
        foreach (var field in new[] { "timestampTo", "timestampFrom" })
            Assert.Equal(first.GetProperty(field).GetInt64(), LastBody(h, "/system-log/all").GetProperty(field).GetInt64());
        var until = next.GetProperty("to").GetInt64() - 1;
        args["until"] = until;
        var (different, _) = await LogAsync(h, args);
        Assert.Equal(until, different.GetProperty("to").GetInt64());
        Assert.Equal(until, LastBody(h, "/system-log/all").GetProperty("timestampTo").GetInt64());
    }

    [Theory]
    [InlineData(-2592000001L, true)]
    [InlineData(300001L, true)]
    [InlineData(-2592000000L, false)]
    [InlineData(300000L, false)]
    public async Task Log_until_outside_the_allowed_range_is_refused(long delta, bool refused)
    {
        var (h, time) = await StartWithClockAsync();
        await using var cleanup = h;
        var (view, text) = await LogAsync(h, new() { ["until"] = time.GetUtcNow().ToUnixTimeMilliseconds() + delta }, refused);
        Assert.Equal(refused ? "message" : "log", view.GetProperty("view").GetString());
        if (refused) { Assert.Contains("until", text); Assert.Empty(h.Unifi.Requests); }
    }

    [Theory]
    [InlineData("category")] [InlineData("event")] [InlineData("severity")] [InlineData("search")] [InlineData("siteId")]
    public async Task Log_arguments_over_200_characters_are_refused_before_reads(string key)
    {
        await using var h = await StartAsync();
        var (view, text) = await LogAsync(h, new() { [key] = new string('x', 201) }, true);
        Assert.Equal("message", view.GetProperty("view").GetString());
        Assert.Contains(key, text);
        Assert.DoesNotContain(new string('x', 201), view.GetRawText());
        Assert.Empty(h.Unifi.Requests);
    }

    [Fact]
    public async Task Log_paging_on_a_non_default_site_keeps_the_site()
    {
        await using var h = await StartAsync();
        const string branch = "22222222-2222-2222-2222-222222222222";
        h.Unifi.Route("GET", "/v1/sites", FakeUnifi.Page(
            $$"""{"id":"{{Harness.SiteId}}","internalReference":"default","name":"Default"}""",
            $$"""{"id":"{{branch}}","internalReference":"branch","name":"Branch"}"""));
        h.Unifi.Route("GET", "/proxy/network/api/s/branch/stat/sysinfo", Ok(SysInfo));
        const string path = "/proxy/network/v2/api/site/branch/system-log";
        h.Unifi.Route("POST", path + "/all", LogPage(2, Roam));
        h.Unifi.Route("POST", path + "/count", LogCount);
        var (first, _) = await LogAsync(h, new() { ["siteId"] = "Branch", ["limit"] = 1 });
        var args = first.GetProperty("query").Deserialize<Dictionary<string, object?>>()!;
        args["page"] = 1;
        h.Unifi.Route("POST", path + "/all", LogPage(2, Threat));
        var (next, _) = await LogAsync(h, args);
        Assert.Equal(branch, next.GetProperty("siteId").GetString());
        Assert.Equal("THREAT_BLOCKED", next.GetProperty("items")[0].GetProperty("event").GetString());
        Assert.DoesNotContain(h.Unifi.Requests, r => r.Path.StartsWith(V2));
    }

    [Fact]
    public async Task Log_view_for_a_console_error_is_a_message()
    {
        await using var h = await StartAsync();
        h.Unifi.Route("POST", V2 + "/system-log/all", "{}", 500);
        var (view, _) = await LogAsync(h, error: true);
        Assert.Equal("message", view.GetProperty("view").GetString());
        Assert.Contains("500", view.GetProperty("message").GetString());
        Assert.Equal(Harness.SiteId, view.GetProperty("siteId").GetString());
        Assert.True(view.GetProperty("seq").GetInt64() > 0);
    }

    [Fact]
    public async Task Log_view_carries_no_secrets()
    {
        await using var h = await StartAsync();
        var seeded = System.Text.Json.Nodes.JsonNode.Parse(Roam)!;
        seeded["api_key"] = MapsKey;
        h.Unifi.Route("POST", V2 + "/system-log/all", LogPage(1, seeded.ToJsonString()));
        var (view, _) = await LogAsync(h);
        NoSecrets(view.GetRawText());
        Assert.False(view.GetProperty("items")[0].TryGetProperty("parameters", out _));
    }

    [Fact]
    public async Task Log_tokens_come_from_constants_only()
    {
        await using var h = await StartAsync();
        h.Unifi.Route("POST", V2 + "/system-log/all", LogPage(1, Roam.Replace("CLIENT_DEVICES", "PRIVATE_CUSTOMER")));
        var (view, _) = await LogAsync(h);
        var tokens = view.GetProperty("tokens");
        Assert.Contains("SECURITY", tokens.GetProperty("category").GetRawText());
        Assert.Contains("THREAT_BLOCKED", tokens.GetProperty("event").GetRawText());
        Assert.Contains("VERY_HIGH", tokens.GetProperty("severity").GetRawText());
        Assert.DoesNotContain("PRIVATE_CUSTOMER", tokens.GetRawText());
    }

    [Fact]
    public async Task Log_counts_keep_the_largest_bins_and_sum_the_rest_only_in_the_view()
    {
        await using var h = await StartAsync();
        var bins = Enumerable.Range(1, 53).Select(i => new { name = $"bin-{i}", count = i }).ToArray();
        h.Unifi.Route("POST", V2 + "/system-log/count", JsonSerializer.Serialize(new { categories = bins, events = bins }));
        var (view, text) = await LogAsync(h);
        foreach (var field in new[] { "categories", "events" })
        {
            var list = view.GetProperty("counts").GetProperty(field);
            Assert.Equal(50, list.GetArrayLength());
            Assert.Equal("bin-53", list[0].GetProperty("name").GetString());
            Assert.Equal("bin-5", list[48].GetProperty("name").GetString());
            Assert.True(list[49].GetProperty("aggregate").GetBoolean());
            Assert.Equal(10, list[49].GetProperty("count").GetInt32());
        }
        Assert.Contains("bin-4 4, bin-3 3, bin-2 2, bin-1 1", text);
    }

    [Fact]
    public async Task Log_row_overflow_keeps_all_ordinary_event_counts()
    {
        await using var h = await StartAsync();
        var bins = Enumerable.Range(1, 45).Select(i => new { name = $"CLIENT_DISCONNECTED_AP_{i:D2}", count = i }).ToArray();
        h.Unifi.Route("POST", V2 + "/system-log/count", JsonSerializer.Serialize(new { categories = new[] { new { name = "SECURITY", count = 200 } }, events = bins }));
        h.Unifi.Route("POST", V2 + "/system-log/all", LogPage(200, Enumerable.Range(0, 200)
            .Select(i => JsonSerializer.Serialize(new { id = $"entry-{i}", message = new string('x', 300), category = "CLIENT_DEVICES",
                @event = bins[i % bins.Length].name, severity = "LOW", timestamp = 1794899000000L - i })).ToArray()));

        var (view, _) = await LogAsync(h, new() { ["limit"] = 200 });
        Assert.InRange(view.GetProperty("items").GetArrayLength(), 1, 199);
        var counts = view.GetProperty("counts").GetProperty("events").EnumerateArray();
        Assert.Equal(bins.Reverse().Select(b => (b.name, b.count)),
            counts.Select(c => (c.GetProperty("name").GetString()!, c.GetProperty("count").GetInt32())));
    }

    [Fact]
    public async Task Log_large_count_lists_shrink_before_displacing_event_rows()
    {
        await using var h = await StartAsync();
        var bins = Enumerable.Range(1, 50).Select(i => new { name = new string('界', 188) + i, count = i }).ToArray();
        h.Unifi.Route("POST", V2 + "/system-log/count", JsonSerializer.Serialize(new { categories = bins, events = bins }));
        h.Unifi.Route("POST", V2 + "/system-log/all", LogPage(200, Enumerable.Range(0, 200)
            .Select(i => JsonSerializer.Serialize(new { id = $"entry-{i}", message = "Short event" })).ToArray()));
        var (view, _) = await LogAsync(h, new() { ["limit"] = 200, ["category"] = "SECURITY" });
        Assert.Equal(200, view.GetProperty("items").GetArrayLength());
        foreach (var field in new[] { "categories", "events" })
        {
            var counts = view.GetProperty("counts").GetProperty(field).EnumerateArray().ToArray();
            Assert.InRange(counts.Length, 2, bins.Length - 1);
            Assert.True(counts[^1].GetProperty("aggregate").GetBoolean());
            Assert.Equal(bins.Sum(b => b.count), counts.Sum(b => b.GetProperty("count").GetInt32()));
        }
    }

    [Fact]
    public async Task Log_with_no_reported_total_labels_the_known_lower_bound()
    {
        await using var h = await StartAsync();
        h.Unifi.Route("POST", V2 + "/system-log/all", $$"""{"data":[{{Roam}}]}""");
        var (view, text) = await LogAsync(h, new() { ["limit"] = 1 });
        Assert.True(view.GetProperty("partial").GetBoolean());
        Assert.Equal(1, view.GetProperty("total").GetInt64());
        Assert.Contains("at least 1 event", text);
        Assert.Contains("page=1", text);
    }

    private static string[] LargeLog() => Enumerable.Range(0, 200).Select(i => JsonSerializer.Serialize(new
        { id = $"event-{i}", message = new string('界', 300), category = "SECURITY", severity = "HIGH", timestamp = 1794899000000L - i })).ToArray();

    [Fact]
    public async Task Log_view_stays_under_budget()
    {
        await using var h = await StartAsync();
        h.Unifi.Route("POST", V2 + "/system-log/all", LogPage(200, LargeLog()));
        var (v, text) = await LogAsync(h, new() { ["limit"] = 200 });
        Assert.Equal("log", v.GetProperty("view").GetString());
        Assert.Equal(5, v.GetProperty("items").GetArrayLength()); // largest divisor that fits this escaped text and its wire envelope
        Assert.Equal(200, v.GetProperty("total").GetInt32());
        Assert.Contains("The view shows 5 of 200 events. The user can load older events there.", text);
        Assert.False(v.TryGetProperty("message", out _));
        Assert.Contains("Showing 200", text);
    }

    [Fact]
    public async Task Log_single_row_survives_escaped_filters_and_text_near_the_wire_limit()
    {
        var (h, time) = await StartWithClockAsync();
        await using var cleanup = h;
        var arg = new string('界', 200);
        var args = new Dictionary<string, object?> { ["limit"] = 200, ["category"] = arg, ["severity"] = arg, ["event"] = arg, ["search"] = arg };
        // Vary the proportion of escaped text across the wire threshold. A bounded id and four exact filter echoes
        // can make even a single row bigger than the ordinary text reserve.
        for (int wide = 50; wide <= 70; wide++)
        {
            var label = new string('界', wide);
            var row = JsonSerializer.Serialize(new { id = arg, category = label, severity = label, @event = label, message = new string('a', 300) });
            h.Unifi.Route("POST", V2 + "/system-log/all", LogPage(200, Enumerable.Repeat(row, 200).ToArray()));
            var (view, text) = await LogAsync(h, args);
            Assert.True(view.GetProperty("view").GetString() == "log", $"At {wide} escaped characters per label the log fell back to a message.");
            Assert.NotEmpty(view.GetProperty("items").EnumerateArray());
            if (wide == 56)
            {
                Assert.True(text.Length < 22_000, "The text was cut to make room for the view.");
                Assert.True(view.GetProperty("items").GetArrayLength() > 1, "The smaller text leaves room for more rows.");
            }
            time.Advance(TimeSpan.FromSeconds(12));
        }
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(75, 1)]
    public async Task Log_view_shrunk_page_continues_where_it_stopped(int limit, int page)
    {
        var (h, time) = await StartWithClockAsync();
        await using var cleanup = h;
        var data = LargeLog();
        h.Unifi.Hold = r =>
        {
            if (r.Path == V2 + "/system-log/all")
            {
                var body = JsonDocument.Parse(r.Body!).RootElement;
                var size = body.GetProperty("pageSize").GetInt32();
                var start = body.GetProperty("pageNumber").GetInt32() * size;
                h.Unifi.Route("POST", r.Path, LogPage(data.Length, data.Skip(start).Take(size).ToArray()));
            }
            return null;
        };
        var offset = page * limit;
        var seen = new List<string?>();
        var args = new Dictionary<string, object?> { ["limit"] = limit, ["page"] = page };
        long? until = null;
        while (seen.Count < data.Length - offset)
        {
            var (v, _) = await LogAsync(h, args);
            var q = v.GetProperty("query");
            var size = q.GetProperty("limit").GetInt32();
            Assert.Equal(0, limit % size);
            if (seen.Count == 0) Assert.True(size < limit);
            Assert.Equal(offset + seen.Count, q.GetProperty("page").GetInt64() * size);
            until ??= q.GetProperty("until").GetInt64();
            Assert.Equal(until, q.GetProperty("until").GetInt64());
            var rows = v.GetProperty("items").EnumerateArray().ToList();
            Assert.InRange(rows.Count, 1, size);
            seen.AddRange(rows.Select(e => e.GetProperty("id").GetString()));
            args = q.Deserialize<Dictionary<string, object?>>()!;
            args["page"] = q.GetProperty("page").GetInt64() + 1;
            time.Advance(TimeSpan.FromSeconds(12));
        }
        Assert.Equal(Enumerable.Range(offset, data.Length - offset).Select(i => $"event-{i}"), seen);
    }
}
