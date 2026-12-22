using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace UnifiMcp.Tests;

public class AnswerTests
{
    private sealed record SampleView(string View, string? SiteId = null, string? Message = null, string? Detail = null);

    private static Task<T> Fail<T>(Exception e) => Task.FromException<T>(e);

    private static string Text(CallToolResult r) => ((TextContentBlock)Assert.Single(r.Content)).Text;

    private static async Task<string> TextOf(Func<Answer, Task> body) => Text(await Answer.RunAsync(body));

    private static int WireLength(CallToolResult r) => JsonSerializer.Serialize(r, McpJsonUtilities.DefaultOptions).Length;

    // An envelope larger than the budget cannot carry any reply in it; the answer still ends, with the shortest text.
    [Fact]
    public async Task An_envelope_too_large_for_any_reply_still_ends_with_the_shortest_text()
    {
        using var _ = Answer.MeasuredAs(new RequestId(new string('x', Answer.ResultBudget + 10)), System.Text.Json.Nodes.JsonValue.Create("server"));
        var run = Task.Run(() => Answer.RunAsync(a => { a.Line(new string('y', 5_000)); return Task.CompletedTask; },
            _ => new ViewPayload(new SampleView("device")), _ => new SampleView("message")));
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
        var r = await run;
        Assert.Null(r.Meta);
        Assert.DoesNotContain("yyyy", Text(r));
    }

    [Fact]
    public async Task A_view_over_budget_shrinks_before_it_falls_back()
    {
        var capsTried = new List<int>();
        var result = await Answer.RunAsync(_ => Task.CompletedTask, view: caps =>
        {
            capsTried.Add(caps.DeviceTiles);
            return new ViewPayload(new { view = "devices", rows = Enumerable.Repeat(new string('d', 2048), caps.DeviceTiles),
                total = 400, note = $"Showing {caps.DeviceTiles} of 400; ask about one device." }, "The view holds fewer rows. Ask about one device.");
        }, onFatal: why => new SampleView("message", Message: why));

        Assert.Equal([150, 75, 37], capsTried);
        var v = result.Meta![ViewResources.ViewMetaKey]!;
        Assert.Equal("devices", (string?)v["view"]);
        Assert.Equal(37, v["rows"]!.AsArray().Count);
        Assert.Equal(400, (int?)v["total"]);
        Assert.Contains("one device", (string?)v["note"]);
        Assert.Contains("one device", Text(result));
        Assert.InRange(WireLength(result), 1, 120_000);
    }

    [Fact]
    public async Task A_view_that_cannot_shrink_falls_back_to_the_message()
    {
        var capsTried = new List<ViewCaps>();
        var r = await Answer.RunAsync(_ => Task.CompletedTask, view: caps =>
        {
            capsTried.Add(caps);
            return new ViewPayload(new SampleView("devices", Detail: new string('x', 100_000)));
        }, onFatal: why => new SampleView("message", Message: why));
        // A rebuilt payload identical to the last does not end the loop, since a smaller attempt still to come may
        // differ (P6a review): the caps go down to where they stop shrinking, each tried once.
        Assert.Equal([150, 75, 37, 18, 10], capsTried.Select(c => c.DeviceTiles).Distinct());
        Assert.Equal(capsTried.Count, capsTried.Distinct().Count());
        Assert.Equal(capsTried[^1], capsTried[^1].Halved());
        Assert.Equal("message", (string?)r.Meta![ViewResources.ViewMetaKey]!["view"]);
        Assert.InRange(WireLength(r), 1, 120_000);
    }

    [Theory]
    [InlineData(79_500, true)]
    [InlineData(80_000, false)]
    public async Task The_budget_counts_the_text(int viewSize, bool fits)
    {
        var r = await Answer.RunAsync(a =>
        {
            a.Write(new string('x', 40_000));
            a.View = new SampleView("devices", Detail: new string('x', viewSize));
            return Task.CompletedTask;
        }, onFatal: why => new SampleView("message", Message: why));
        Assert.Equal(fits ? "devices" : "message", (string?)r.Meta![ViewResources.ViewMetaKey]!["view"]);
        Assert.InRange(WireLength(r), 1, 120_000);
    }

    [Fact]
    public async Task View_notes_are_display_copy_and_the_wire_budget_counts_escaped_text()
    {
        async Task<CallToolResult> Build(int specials) => await Answer.RunAsync(a =>
        {
            a.Write(new string('<', specials) + new string('x', 40_000 - specials));
            a.View = new { view = "device", detail = new string('x', 70_000), note = "Display only" };
            return Task.CompletedTask;
        }, onFatal: why => new SampleView("message", Message: why));

        var fits = await Build(0);
        Assert.DoesNotContain("Display only", Text(fits));
        var escaped = await Build(3_000);
        Assert.Equal("message", (string?)escaped.Meta![ViewResources.ViewMetaKey]!["view"]);
        Assert.DoesNotContain("Partial answer", Text(escaped));
        Assert.InRange(WireLength(escaped), 1, Answer.ResultBudget);
    }

    [Fact]
    public async Task Text_that_escaping_swells_is_clipped_before_the_view()
    {
        var text = string.Concat(Enumerable.Repeat("\u0001<", 20_000));
        var r = await Answer.RunAsync(a =>
        {
            a.Write(text);
            a.View = new SampleView("device", Detail: new string('x', 6500));
            return Task.CompletedTask;
        });
        Assert.Equal("device", (string?)r.Meta![ViewResources.ViewMetaKey]!["view"]);
        Assert.EndsWith(ToolText.Cap(new string('x', 40_001))[40_000..], Text(r));
        Assert.InRange(WireLength(r), 1, 120_000);
    }

    [Fact]
    public async Task Text_leaves_the_reserved_floor_even_when_the_complete_result_would_fit()
    {
        var text = new string('\u0001', 14_800) + new string('x', 25_200);
        var result = await Answer.RunAsync(a =>
        {
            a.Write(text);
            a.View = new SampleView("device", Detail: "small");
            return Task.CompletedTask;
        });
        Assert.Contains("[truncated:", Text(result));
        Assert.Equal("device", (string?)result.Meta![ViewResources.ViewMetaKey]!["view"]);
        Assert.InRange(WireLength(result), 1, Answer.ResultBudget);
    }

    [Fact]
    public void A_clip_keeps_unicode_characters_whole()
    {
        var prefix = new string('a', ViewText.Name - 2);
        var name = prefix + "🌐 switch";
        Assert.Equal(prefix + "…", ViewText.Clip(name, ViewText.Name));
        Assert.StartsWith(prefix + "\n\n[truncated:", ToolText.Cap(name, ViewText.Name - 1));
    }

    [Fact]
    public async Task A_failed_step_is_reported_and_the_rest_still_runs()
    {
        var text = await TextOf(async a =>
        {
            a.Line("before");
            var devices = await a.Step("Devices", () => Fail<List<string>>(new UnifiError("The console answered 500.")));
            Assert.Null(devices);
            a.Line("after");
        });

        Assert.Contains("**Devices step failed:** The console answered 500.", text);
        Assert.True(text.IndexOf("before", StringComparison.Ordinal) < text.IndexOf("step failed", StringComparison.Ordinal));
        Assert.Contains("after", text);
    }

    [Fact]
    public async Task A_step_hands_back_what_it_read()
    {
        using var doc = JsonDocument.Parse("""{"name":"UDM"}""");
        JsonElement? read = null;
        List<string>? list = null;
        await TextOf(async a =>
        {
            read = await a.Step("Console", () => Task.FromResult(doc.RootElement));
            list = await a.Step("Devices", () => Task.FromResult(new List<string> { "UDM" }));
        });

        Assert.Equal("UDM", read?.GetProperty("name").GetString());
        Assert.Equal(["UDM"], list);
    }

    [Fact]
    public async Task A_json_step_that_fails_hands_back_nothing()
    {
        JsonElement? read = default(JsonElement);
        var text = await TextOf(async a =>
            read = await a.Step("Dashboard", () => Fail<JsonElement>(new UnifiError("no dashboard"))));

        Assert.Null(read);
        Assert.Contains("**Dashboard step failed:** no dashboard", text);
    }

    public static TheoryData<Exception> UnexpectedShapes => new()
    {
        new InvalidOperationException("The requested operation requires an element of type 'Object', but the target element has type 'Array'."),
        new KeyNotFoundException("The given key was not present in the dictionary."),
        new FormatException("One of the identified items was in an invalid format."),
    };

    [Theory]
    [MemberData(nameof(UnexpectedShapes))]
    public async Task A_console_answer_of_an_unexpected_shape_fails_only_its_step(Exception shape)
    {
        var text = await TextOf(async a =>
        {
            Assert.Null(await a.Step("Devices", () => Fail<List<string>>(shape)));
            Assert.Null(await a.Step("Dashboard", () => Fail<JsonElement>(shape)));
            a.Line("after");
        });

        Assert.Contains("**Devices step failed:** The console's answer was not what this server expects.", text);
        Assert.Contains("**Dashboard step failed:** The console's answer was not what this server expects.", text);
        Assert.DoesNotContain(shape.Message, text);
        Assert.Contains("after", text);
    }

    [Fact]
    public async Task A_failed_step_is_not_a_tool_error()
    {
        var result = await Answer.RunAsync(async a => await a.Step("Devices", () => Fail<List<string>>(new UnifiError("boom"))));

        Assert.NotEqual(true, result.IsError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failure_outside_a_step_is_a_tool_error_that_keeps_what_was_written(bool notConfigured)
    {
        var result = await Answer.RunAsync(a =>
        {
            a.Line("## Partial");
            Exception e = notConfigured ? new UnifiNotConfigured("UniFi MCP is not configured.") : new UnifiError("The console has no site 'x'.");
            throw e;
        });

        Assert.True(result.IsError);
        Assert.StartsWith("## Partial", Text(result));
        Assert.Contains(notConfigured ? "not configured" : "no site 'x'", Text(result));
    }

    [Fact]
    public async Task An_answer_without_a_view_has_no_meta()
    {
        var result = await Answer.RunAsync(a => { a.Line("text"); return Task.CompletedTask; });

        Assert.Null(result.Meta);
        Assert.Null(result.StructuredContent);
    }

    [Fact]
    public async Task A_view_travels_in_meta_beside_one_text_block_and_is_not_capped()
    {
        var detail = new string('d', ToolText.Limit + 10);
        var result = await Answer.RunAsync(a =>
        {
            a.Line("Devices: 2");
            a.View = new SampleView("devices", Detail: detail);
            return Task.CompletedTask;
        });

        Assert.Equal("Devices: 2" + Environment.NewLine, Text(result));
        var view = result.Meta?[ViewResources.ViewMetaKey];
        Assert.Equal("devices", (string?)view?["view"]);
        Assert.Equal(detail, (string?)view?["detail"]);
        Assert.False(view!.AsObject().ContainsKey("siteId"), "nulls are left out");
        Assert.Null(result.StructuredContent);
        Assert.NotEqual(true, result.IsError);
    }

    [Fact]
    public async Task A_failure_outside_a_step_shows_the_fatal_view()
    {
        var result = await Answer.RunAsync(a =>
        {
            a.View = new SampleView("devices");
            throw new UnifiError("The console did not answer in time.");
        }, onFatal: message => new SampleView("message", Message: message));

        Assert.True(result.IsError);
        var view = result.Meta?[ViewResources.ViewMetaKey];
        Assert.Equal("message", (string?)view?["view"]);
        Assert.Equal("The console did not answer in time.", (string?)view?["message"]);
    }

    [Fact]
    public async Task An_unexpected_exception_is_not_an_answer()
    {
        await Assert.ThrowsAsync<NullReferenceException>(() => TextOf(a => throw new NullReferenceException()));
        await Assert.ThrowsAsync<NullReferenceException>(() => TextOf(async a =>
            await a.Step("Devices", () => Fail<List<string>>(new NullReferenceException()))));
    }

    [Fact]
    public async Task A_long_answer_is_capped_with_a_marker()
    {
        var text = await TextOf(a =>
        {
            a.Line(new string('x', ToolText.Limit + 1000));
            return Task.CompletedTask;
        });

        Assert.True(text.Length <= ToolText.Limit + 200, $"{text.Length} characters");
        Assert.Contains("[truncated:", text);
    }

    [Fact]
    public async Task Text_past_the_cap_is_not_kept_even_from_one_large_write()
    {
        var kept = new List<int>();
        var text = await TextOf(a =>
        {
            a.Write(new string('x', 3 * ToolText.Limit));
            kept.Add(a.ToString().Length);
            a.Line(new string('y', 3 * ToolText.Limit)).Line("more");
            kept.Add(a.ToString().Length);
            return Task.CompletedTask;
        });

        Assert.All(kept, n => Assert.Equal(ToolText.Limit + 1, n));
        Assert.Contains("[truncated:", text);

        // One character past the cap is enough for the marker; a text exactly at the cap has none.
        var line = await TextOf(a =>
        {
            a.Write(new string('x', ToolText.Limit - 1)).Line("abc");
            return Task.CompletedTask;
        });
        Assert.Contains("[truncated:", line);
        var exact = await TextOf(a =>
        {
            a.Write(new string('x', ToolText.Limit));
            return Task.CompletedTask;
        });
        Assert.DoesNotContain("[truncated:", exact);
    }

    [Fact]
    public async Task Write_and_line_build_the_text_in_order()
    {
        var text = await TextOf(a =>
        {
            a.Write("# Title").Line(" matching x").Line().Line("body");
            return Task.CompletedTask;
        });

        Assert.Equal($"# Title matching x{Environment.NewLine}{Environment.NewLine}body{Environment.NewLine}", text);
    }

    [Fact]
    public void A_table_has_one_line_ending_and_nothing_in_a_cell_can_break_it()
    {
        var table = Answer.Table(["Name|alias", "IP"], [["a|b", "192.168.1.5"], ["first\nsecond", "c\r\nd"]]);

        Assert.Equal("| Name\\|alias | IP |\n|---|---|\n| a\\|b | 192.168.1.5 |\n| first second | c d |\n", table);
    }

    // A backslash before a pipe would otherwise escape the escape, and the pipe would end the cell after all.
    [Fact]
    public void A_backslash_in_a_cell_is_escaped_before_its_pipes()
    {
        var table = Answer.Table(["Name"], [[@"a\|b"], [@"c:\dir"], ["[link](https://example.com) <b>"]]);

        Assert.Equal("| Name |\n|---|\n| a\\\\\\|b |\n| c:\\\\dir |\n| [link](https://example.com) <b> |\n", table);
    }
}
