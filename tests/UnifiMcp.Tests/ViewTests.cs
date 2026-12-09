using ModelContextProtocol.Protocol;

namespace UnifiMcp.Tests;

/// <summary>
/// The interactive view (MCP Apps, extension io.modelcontextprotocol/ui) that device_diagnostics_faq carries: one tool
/// declares it, one static resource serves it, and the page itself loads nothing and writes no markup.
/// </summary>
public class ViewTests
{
    private const string Uri = "ui://unifi-network/device-diagnostics.html";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_device_diagnostics_declares_a_view(bool writes)
    {
        await using var h = await Harness.StartAsync(writes: writes);
        var tools = (await h.Client.ListToolsAsync()).Select(t => t.ProtocolTool).ToList();
        Assert.Equal(writes ? 47 : 15, tools.Count);
        var withView = tools.Where(t => t.Meta?["ui"]?["resourceUri"] is not null).ToList();
        Assert.Equal("device_diagnostics_faq", Assert.Single(withView).Name);
        Assert.Equal(Uri, withView[0].Meta!["ui"]!["resourceUri"]!.GetValue<string>());
        Assert.Null(withView[0].Meta!["ui/resourceUri"]);
        Assert.Null(withView[0].OutputSchema);
    }

    // A conforming host refuses a view's tools/call to a tool whose visibility lacks "app" (MCP Apps, "Visibility"), so
    // no view can reach a write. Read tools keep the default, ["model","app"], which the views need for their own calls.
    [Fact]
    public async Task Write_tools_are_for_the_model_only()
    {
        await using var h = await Harness.StartAsync(writes: true);
        var tools = (await h.Client.ListToolsAsync()).Select(t => t.ProtocolTool).ToList();
        var writes = tools.Where(t => t.Annotations?.DestructiveHint == true).ToList();
        Assert.Equal(32, writes.Count);
        foreach (var t in writes)
        {
            var ui = t.Meta?["ui"];
            Assert.True(ui is not null, $"{t.Name} has no _meta.ui");
            Assert.Equal("[\"model\"]", ui!["visibility"]?.ToJsonString());
            Assert.Null(ui["resourceUri"]);
        }
        foreach (var t in tools.Except(writes))
            Assert.True(t.Meta?["ui"]?["visibility"] is null, $"{t.Name} is read-only but has a visibility");
    }

    [Fact]
    public async Task The_view_is_served_as_an_mcp_app()
    {
        await using var h = await Harness.StartAsync();
        var r = await h.Client.ReadResourceAsync(Uri);
        var html = Assert.IsType<TextResourceContents>(Assert.Single(r.Contents));
        Assert.Equal("text/html;profile=mcp-app", html.MimeType);
        Assert.Contains("ui/initialize", html.Text);
        Assert.Null(html.Meta?["ui"]);
        Assert.Empty(h.Unifi.Requests); // serving the view makes no console call
    }

    [Theory]
    [InlineData("http://")] [InlineData("https://")] [InlineData("<link")] [InlineData("src=")] [InlineData("url(")]
    [InlineData("@import")] [InlineData("innerHTML")] [InlineData("outerHTML")] [InlineData("insertAdjacentHTML")]
    [InlineData("document.write")] [InlineData("setInterval")] [InlineData("fetch(")] [InlineData("XMLHttpRequest")]
    public void The_view_loads_nothing_and_writes_no_markup(string banned) =>
        Assert.DoesNotContain(banned, ViewResources.Html("views/device-diagnostics.html"), StringComparison.OrdinalIgnoreCase);

    // The view has no script test runner, so the two protocol shapes a host checks are pinned here as text.
    [Theory]
    [InlineData("request(\"ui/message\", { role: \"user\", content: [{ type: \"text\", text: text }] })")] // a list of blocks, as the SDK's types say
    [InlineData("notify(\"ui/notifications/size-changed\", { height: height })")] // height only: a host applies a width it is given
    public void The_view_speaks_the_protocol_the_way_hosts_check_it(string expected) =>
        Assert.Contains(expected, ViewResources.Html("views/device-diagnostics.html"));

    // The server decides what a device and a port look like (DeviceReading); the view draws its words, and holds no rule
    // that would have to agree with C# by spelling.
    [Theory]
    [InlineData("FAULTS")] [InlineData("\"slow link\"")] [InlineData("\"half duplex\"")] [InlineData("=== \"online\"")] [InlineData("function look(")]
    public void The_view_holds_no_device_rules(string rule) =>
        Assert.DoesNotContain(rule, ViewResources.Html("views/device-diagnostics.html"));

    // An answer that arrives after the user moved on (another tile, Back, a new result from the host) must not replace
    // the screen. Each of those starts a new navigation; Refresh keeps the current one.
    [Fact]
    public void The_view_drops_answers_to_calls_the_user_moved_on_from()
    {
        var html = ViewResources.Html("views/device-diagnostics.html");
        Assert.Equal(2, html.Split("if (token !== navigation) return;").Length - 1); // the answer and the refusal
        Assert.Contains("open(mac, button, ++navigation)", html); // a tile
        Assert.Contains("open(d.mac, null, navigation)", html);   // Refresh
        Assert.Equal(3, html.Split("navigation++").Length - 1 + html.Split("++navigation").Length - 1); // tile, Back, host result
    }

    [Fact]
    public async Task The_tool_description_does_not_mention_the_view()
    {
        await using var h = await Harness.StartAsync();
        var d = (await h.Client.ListToolsAsync()).Single(t => t.Name == "device_diagnostics_faq").Description;
        Assert.Contains("what is connected", d);
        foreach (var word in new[] { "view", "interactive", "widget", "faceplate", "UI" }) Assert.DoesNotContain(word, d);
    }

    [Fact]
    public async Task Device_diagnostics_answers_with_text_and_keeps_the_view_data_in_meta()
    {
        await using var h = await Harness.StartAsync();
        var r = await h.CallRawAsync("device_diagnostics_faq");
        Assert.IsType<TextContentBlock>(Assert.Single(r.Content));
        // Hosts hand the model structuredContent in place of the text when there is one, so the view's data is in _meta.
        Assert.Null(r.StructuredContent);
        Assert.Contains(r.Meta!["unifi-network/view"]!["view"]!.GetValue<string>(), new[] { "devices", "device", "message" });
    }
}
