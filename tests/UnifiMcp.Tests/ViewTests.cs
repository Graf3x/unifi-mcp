using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnifiMcp.Tests;

/// <summary>
/// The tools that declare MCP Apps, their static resources and the shared bridge spliced into each page.
/// </summary>
public class ViewTests
{
    private const string Uri = "ui://unifi-network/device-diagnostics.html";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Views_are_declared_by_exactly_these_tools(bool writes)
    {
        await using var h = await Harness.StartAsync(writes: writes);
        var tools = (await h.Client.ListToolsAsync()).Select(t => t.ProtocolTool).ToList();
        Assert.Equal(writes ? 47 : 15, tools.Count);
        var withView = tools.Where(t => t.Meta?["ui"]?["resourceUri"] is not null).ToList();
        Assert.Equal(["client_path_faq", "device_diagnostics_faq", "system_log", "who_is_on_network_faq", "wifi_health_faq"], withView.Select(t => t.Name).Order());
        foreach (var t in withView)
        {
            var expected = t.Name switch
            {
                "client_path_faq" => "ui://unifi-network/client-path.html",
                "system_log" => "ui://unifi-network/system-log.html",
                "who_is_on_network_faq" => "ui://unifi-network/clients.html",
                "wifi_health_faq" => "ui://unifi-network/radios.html",
                _ => Uri,
            };
            Assert.Equal(expected, t.Meta!["ui"]!["resourceUri"]!.GetValue<string>());
            Assert.Null(t.Meta["ui/resourceUri"]);
            Assert.Null(t.OutputSchema);
        }
    }

    // P4: device_diagnostics_faq also opens from Claude's Artifacts page (a global entry point, under the key Claude reads
    // from the OpenAI extensions). Claude lists it only while the tool still names its view and the model may call it,
    // so the whole _meta is pinned: the view, the entry point, and nothing else (no visibility, no flat legacy key).
    // It is compared as JSON, not as text: the order of the keys and the spacing are the serializer's, not the contract.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Device_diagnostics_is_a_global_entry_point(bool writes)
    {
        await using var h = await Harness.StartAsync(writes: writes);
        var tools = (await h.Client.ListToolsAsync()).Select(t => t.ProtocolTool).ToList();
        var tool = tools.Single(t => t.Name == "device_diagnostics_faq");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{ "type": "global" }]"""), tool.Meta?["openai/ui"]?["entrypoints"]), tool.Meta?.ToJsonString());
        Assert.Equal(Uri, tool.Meta!["ui"]?["resourceUri"]?.GetValue<string>());
        Assert.Null(tool.Meta["ui"]!["visibility"]);
        var whole = new JsonObject
        {
            ["openai/ui"] = new JsonObject { ["entrypoints"] = new JsonArray(new JsonObject { ["type"] = "global" }) },
            ["ui"] = new JsonObject { ["resourceUri"] = Uri },
        };
        Assert.True(JsonNode.DeepEquals(whole, tool.Meta), tool.Meta.ToJsonString());
        // No other tool is an entry point: each one would be a tile of its own on the Artifacts page.
        Assert.Equal(["device_diagnostics_faq"], tools.Where(t => t.Meta?["openai/ui"] is not null).Select(t => t.Name));
    }

    // D3: no view asks to be moved to the side panel on every call (Claude's preferredDisplayMode): not on the resource,
    // not on a tool, and no page mentions it.
    [Fact]
    public async Task No_view_states_a_preferred_display_mode()
    {
        await using var h = await Harness.StartAsync(writes: true);
        foreach (var view in ViewResources.Views)
        {
            var r = await h.Client.ReadResourceAsync(view.Uri);
            Assert.DoesNotContain("preferredDisplayMode", Assert.IsType<TextResourceContents>(Assert.Single(r.Contents)).Meta?.ToJsonString() ?? "");
            Assert.DoesNotContain("preferredDisplayMode", ViewResources.Page(view.LogicalName));
        }
        foreach (var t in await h.Client.ListToolsAsync())
            Assert.DoesNotContain("preferredDisplayMode", t.ProtocolTool.Meta?.ToJsonString() ?? "");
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

        // Picked by what the wire says, against the catalogue's own methods, so the marking and the hint cannot agree by
        // sharing one source.
        var modelOnly = tools.Where(t => t.Meta?["ui"]?["visibility"]?.ToJsonString() == "[\"model\"]").Select(t => t.Name).Order(StringComparer.Ordinal);
        var nonGet = OpenApiCatalog.Load().Operations.Where(o => o.Method != HttpMethod.Get).Select(o => o.ToolName).Order(StringComparer.Ordinal);
        Assert.Equal(nonGet, modelOnly);
    }

    [Fact]
    public async Task The_view_is_served_as_an_mcp_app()
    {
        await using var h = await Harness.StartAsync();
        var r = await h.Client.ReadResourceAsync(Uri);
        var html = Assert.IsType<TextResourceContents>(Assert.Single(r.Contents));
        Assert.Equal("text/html;profile=mcp-app", html.MimeType);
        Assert.Contains("ui/initialize", html.Text);
        Assert.Empty(h.Unifi.Requests); // serving the view makes no console call
    }

    // D3: every view asks for no border, explicitly, and for nothing else. No domain (the host then scopes the view's
    // origin to one conversation and connector), no CSP entry and no permission: the page loads nothing.
    [Fact]
    public async Task The_view_resource_prefers_no_border_and_sets_no_domain()
    {
        await using var h = await Harness.StartAsync();
        foreach (var view in ViewResources.Views)
        {
            var r = await h.Client.ReadResourceAsync(view.Uri);
            var html = Assert.IsType<TextResourceContents>(Assert.Single(r.Contents));
            Assert.Equal("{\"prefersBorder\":false}", html.Meta?["ui"]?.ToJsonString());
            Assert.Equal("{\"ui\":{\"prefersBorder\":false}}", html.Meta!.ToJsonString()); // and nothing beside it
        }
        // Read twice: the second answer says the same on the wire.
        var again = await h.Client.ReadResourceAsync(Uri);
        Assert.Equal("{\"ui\":{\"prefersBorder\":false}}", Assert.IsType<TextResourceContents>(Assert.Single(again.Contents)).Meta?.ToJsonString());
    }

    // The wire cannot tell one _meta object handed out twice from two: both serialise alike. So two answers are compared
    // before they are serialised: each has a _meta of its own, and a change to one is not seen in the other.
    [Fact]
    public async Task Each_answer_for_a_view_has_its_own_meta()
    {
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions());
        var resource = ViewResources.Create(Uri, "device-diagnostics", "Device diagnostics", DevicePage);
        var request = new RequestContext<ReadResourceRequestParams>(server, new JsonRpcRequest { Id = new(1), Method = "resources/read" }, new() { Uri = Uri });
        async Task<TextResourceContents> Read() => Assert.IsType<TextResourceContents>(Assert.Single((await resource.ReadAsync(request)).Contents));
        var first = await Read();
        var second = await Read();
        Assert.NotSame(first, second);
        Assert.NotSame(first.Meta, second.Meta);
        Assert.NotSame(first.Meta!["ui"], second.Meta!["ui"]);
        first.Meta["ui"]!["prefersBorder"] = true;
        first.Meta["added"] = 1;
        Assert.Equal("{\"ui\":{\"prefersBorder\":false}}", second.Meta.ToJsonString());
        Assert.Equal((Uri, ViewResources.MimeType, ViewResources.Page(DevicePage)), (second.Uri, second.MimeType, second.Text));
    }

    // Without the tag a browser gives the frame an opaque backdrop whenever its colour scheme differs from the host's,
    // and the first paint comes before the script has set the scheme ([C] theming).
    [Theory]
    [MemberData(nameof(Views))]
    public void Every_view_declares_both_colour_schemes(string logicalName)
    {
        var page = ViewResources.Embedded(logicalName);
        Assert.Contains("<meta name=\"color-scheme\" content=\"light dark\">", page);
        Assert.True(page.IndexOf("<meta name=\"color-scheme\"", StringComparison.Ordinal) < page.IndexOf("<style", StringComparison.Ordinal), "the tag comes before the styles");
    }

    // P3b, pinned as text in the bridge. What a host may style: custom properties of four families, and in their values
    // only functions that load nothing (never one that fetches an image or a font). The host's colours make the ground
    // transparent only when its ground and its text both passed and are colours a browser can use, with no variable
    // inside, no CSS-wide keyword and no currentcolor; the text, and the secondary text when there is one, must also be
    // at least half opaque as the browser resolves it. The theme and the colour scheme go on <html> together, so
    // light-dark() resolves for the theme shown, and the mark is worked out again when the theme turns. The host's word
    // on touch goes on <html> too, and the height the host is told is watched on the body's border box.
    [Theory]
    [InlineData("var STYLE_FUNCTIONS = [\"light-dark\", \"rgb\", \"rgba\", \"hsl\", \"hsla\", \"oklch\", \"oklab\", \"color-mix\", \"calc\", \"var\"];")]
    [InlineData("var STYLE_NAME = /^--(color|font|border|shadow)-[a-z0-9-]+$/;")]
    [InlineData("if (typeof value !== \"string\" || value.length > 200 || !value.trim()) return false;")]
    [InlineData("if (/[;{}<>\\\\@\"']/.test(value)) return false;")]
    [InlineData("var NO_COLOUR = [\"inherit\", \"initial\", \"unset\", \"revert\", \"revert-layer\"];")]
    [InlineData("if (text.indexOf(\"var(\") >= 0 || text.indexOf(\"currentcolor\") >= 0 || NO_COLOUR.indexOf(text) >= 0) return false;")]
    [InlineData("return !!(window.CSS && CSS.supports && CSS.supports(\"color\", value));")]
    [InlineData("var HALF = 0.5;")]
    [InlineData("return resolvedAlpha(resolved) >= HALF;")]
    [InlineData("var ground = gave(\"--color-background-primary\") && usableColour(given[\"--color-background-primary\"]);")]
    [InlineData("if (ground && ink(\"--color-text-primary\") && (!gave(\"--color-text-secondary\") || ink(\"--color-text-secondary\"))) root.dataset.hostColours = \"1\";")]
    [InlineData("if (systemLight && systemLight.addEventListener) systemLight.addEventListener(\"change\", restyle);")]
    [InlineData("if (systemLight && systemLight.removeEventListener) systemLight.removeEventListener(\"change\", restyle);")]
    [InlineData("if (isObject(capabilities) && capabilities.touch === true) root.dataset.touch = \"1\";")]
    [InlineData("else delete root.dataset.touch;")]
    [InlineData("observer.observe(document.body, { box: \"border-box\" });")]
    [InlineData("else delete root.dataset.hostColours;")]
    [InlineData("styled.forEach(function (name) { root.style.removeProperty(name); });")]
    [InlineData("root.setAttribute(\"data-theme\", theme);\n    root.style.colorScheme = theme;")]
    [InlineData("Math.min(100, Math.max(0, insets[side]))")]
    [InlineData("createApp.pure = { safeStyleValue: safeStyleValue, resolvedAlpha: resolvedAlpha, younger: younger, token: token, dedupe: dedupe, csv: csv };")]
    public void The_bridge_filters_what_a_host_may_style(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(ViewResources.BridgeName).ReplaceLineEndings("\n"));

    // The host's stylesheet text (styles.css.fonts) would load fonts: no view and no bridge reads it.
    [Theory]
    [MemberData(nameof(Views))]
    public void No_view_takes_the_hosts_font_css(string logicalName)
    {
        var served = ViewResources.Page(logicalName);
        Assert.DoesNotContain("styles.css", served);
        Assert.DoesNotContain(".fonts", served);
        Assert.DoesNotContain("@font-face", served);
    }

    // P3b in the device page, pinned as text: both html and body go transparent under the host's checked colours and
    // only then; the safe area pads the body; touch (the host's word, or any coarse pointer) gets 44 px targets; and
    // below 480 px a list of rows stands in for the faceplate (six 44 px ports with their gaps need 289 px, and a
    // 320 px frame has 270). The light status colours are the ones measured at 4.5:1 or better, a disabled port's
    // number is not dimmed, and the teardown takes the page's resize listener off.
    [Theory]
    [InlineData("html, body { margin: 0; background: var(--ground); }")]
    [InlineData("html[data-host-colours=\"1\"], html[data-host-colours=\"1\"] body { background: transparent; }")]
    [InlineData("padding: calc(12px + var(--safe-top, 0px)) calc(12px + var(--safe-right, 0px)) calc(12px + var(--safe-bottom, 0px)) calc(12px + var(--safe-left, 0px));")]
    [InlineData("@media (any-pointer: coarse) {\n    .port, .others .port, .action, .tile { min-width: 44px; min-height: 44px; }\n    .sk-port { width: 44px; height: 44px; }\n  }")]
    [InlineData(":root[data-touch=\"1\"] :is(.port, .others .port, .action, .tile) { min-width: 44px; min-height: 44px; }")]
    [InlineData(":root[data-touch=\"1\"] .sk-port { width: 44px; height: 44px; }")]
    [InlineData("--blue: #1A63C4; --orange: #A35400; --red: #C8324A; --on: #FFFFFF;")]
    [InlineData(".look-off, .swatch.look-off { border-style: dashed; border-color: color-mix(in srgb, var(--muted) 55%, transparent); }")]
    [InlineData("window.removeEventListener(\"resize\", relayout);")]
    [InlineData("min-height: 44px;")]
    [InlineData("var NARROW = 480;")]
    [InlineData("var TEN_MINUTES = 600000;")]
    [InlineData("\" (older than 10 minutes)\"")]
    public void The_device_view_follows_the_host_and_fits_a_phone(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(DevicePage).ReplaceLineEndings("\n"));

    private const string DevicePage = "views/device-diagnostics.html";

    // One palette for every view: the dark and light tokens and the host-colour remap are the same text in each page.
    [Fact]
    public void Every_view_shares_the_device_views_palette()
    {
        static string Palette(string page) => string.Join("\n", System.Text.RegularExpressions.Regex
            .Matches(ViewResources.Embedded(page).ReplaceLineEndings("\n"), @":root(\[[^\]]*\])? \{[^}]*\}").Select(m => m.Value));
        var expected = Palette(DevicePage);
        Assert.Equal(3, expected.Split(":root").Length - 1);
        Assert.All(ViewResources.Views, v => Assert.Equal(expected, Palette(v.LogicalName)));
    }

    [Fact]
    public void Device_follow_ups_start_with_the_echoed_query() =>
        Assert.Contains("Object.assign({}, model.query", ViewResources.Page(DevicePage));

    public static TheoryData<string> Views() => new(ViewResources.Views.Select(v => v.LogicalName));

    // What a view must never hold: anything that loads from the network, and any way to write markup. The pages are
    // checked as served, with the bridge spliced in, and the bridge is checked on its own as well.
    private static readonly string[] Banned =
    [
        "http://", "https://", "<link", "src=", "url(", "@import", "href", "xlink", "<image", "<use", "foreignObject",
        "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "setInterval", "fetch(", "XMLHttpRequest",
    ];

    public static TheoryData<string, string> ServedTextAndBanned()
    {
        var data = new TheoryData<string, string>();
        foreach (var source in ViewResources.Views.Select(v => v.LogicalName).Append(ViewResources.BridgeName))
            foreach (var banned in Banned) data.Add(source, banned);
        return data;
    }

    private static string Served(string source) =>
        source == ViewResources.BridgeName ? ViewResources.Embedded(source) : ViewResources.Page(source);

    [Theory]
    [MemberData(nameof(ServedTextAndBanned))]
    public void The_view_loads_nothing_and_writes_no_markup(string source, string banned) =>
        Assert.DoesNotContain(banned, Served(source), StringComparison.OrdinalIgnoreCase);

    // One bridge, spliced in once at serve time (ViewResources.Page): the source page holds the marker, the served page
    // holds the bridge in its place.
    [Theory]
    [MemberData(nameof(Views))]
    public void Every_view_is_served_with_the_bridge_once(string logicalName)
    {
        var source = ViewResources.Embedded(logicalName);
        var served = ViewResources.Page(logicalName);
        Assert.Equal(1, Count(source, ViewResources.BridgeMarker));
        // D1: the marker is the first statement of the page's only script, so the bridge is defined before the view's code.
        Assert.Equal(1, Count(source, "<script"));
        Assert.Contains("<script>\n" + ViewResources.BridgeMarker + "\n", source.ReplaceLineEndings("\n"));
        Assert.Equal(0, Count(source, "function createApp("));
        Assert.Equal(1, Count(served, "function createApp("));
        Assert.Equal(0, Count(served, ViewResources.BridgeMarker));
    }

    // Every page embedded under views/ is a row of ViewResources.Views (so the Theories above cover it), and every view a
    // tool names is one of those rows.
    [Fact]
    public async Task Every_embedded_view_is_listed_and_every_tool_view_is_served()
    {
        var embedded = typeof(ViewResources).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("views/", StringComparison.Ordinal) && n.EndsWith(".html", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
        Assert.Equal(embedded, ViewResources.Views.Select(v => v.LogicalName).Order(StringComparer.Ordinal));

        await using var h = await Harness.StartAsync(writes: true);
        var named = (await h.Client.ListToolsAsync()).Select(t => t.ProtocolTool.Meta?["ui"]?["resourceUri"]?.GetValue<string>()).OfType<string>().ToList();
        Assert.NotEmpty(named);
        Assert.All(named, uri => Assert.Contains(uri, ViewResources.Views.Select(v => v.Uri)));
    }

    // The development host splices as the server does, with its own copy of the marker; a drift would show only in a
    // browser, so it is checked here.
    [Fact]
    public void The_view_host_splices_with_the_same_marker()
    {
        var host = File.ReadAllText(RepoFile("tests", "view-host", "index.html"));
        Assert.Contains("var MARKER = \"" + ViewResources.BridgeMarker + "\";", host);
    }

    [Fact]
    public async Task The_served_view_is_the_spliced_page()
    {
        await using var h = await Harness.StartAsync();
        var r = await h.Client.ReadResourceAsync(Uri);
        var html = Assert.IsType<TextResourceContents>(Assert.Single(r.Contents));
        Assert.Equal(ViewResources.Page(DevicePage), html.Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Splice_refuses_a_page_without_exactly_one_marker(int markers)
    {
        var page = "<script>\n" + string.Concat(Enumerable.Repeat(ViewResources.BridgeMarker + "\n", markers)) + "</script>";
        var e = Assert.Throws<InvalidOperationException>(() => ViewResources.Splice(page, "function createApp(info) {}"));
        Assert.Contains($"{markers} bridge markers", e.Message);
    }

    [Fact]
    public void Splice_replaces_the_marker_with_the_bridge()
    {
        var page = "<script>\n" + ViewResources.BridgeMarker + "\nrest();\n</script>";
        Assert.Equal("<script>\nBRIDGE\nrest();\n</script>", ViewResources.Splice(page, "BRIDGE"));
    }

    // The bridge is shared by every view, so it holds nothing about any one of them.
    [Theory]
    [InlineData("unifi-network/view")] [InlineData("device_diagnostics_faq")] [InlineData("faceplate")]
    public void The_bridge_knows_nothing_of_unifi(string word) =>
        Assert.DoesNotContain(word, ViewResources.Embedded(ViewResources.BridgeName), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void The_page_supplies_the_election_channel_to_the_bridge()
    {
        var bridge = ViewResources.Embedded(ViewResources.BridgeName);
        Assert.Contains("new BroadcastChannel(options.channel)", bridge);
        Assert.Contains("\"superseded\"", bridge);
        Assert.Contains("\"bye\"", bridge);
        foreach (var name in new[] { DevicePage, "views/client-path.html" })
        {
            var page = ViewResources.Embedded(name);
            Assert.Contains("\"unifi-network/views/v1\"", page);
            Assert.Contains("{ metaKey: META_KEY, channel: CHANNEL, displayModes: [\"inline\", \"fullscreen\"] }", page);
        }
    }

    // The bridge is spliced inside a script element, where "</script" would end it early.
    [Fact]
    public void The_bridge_never_closes_its_script() =>
        Assert.DoesNotContain("</script", ViewResources.Embedded(ViewResources.BridgeName), StringComparison.OrdinalIgnoreCase);

    // The view has no script test runner here, so the two protocol shapes a host checks are pinned as text.
    [Theory]
    [InlineData("request(\"ui/message\", { role: \"user\", content: [{ type: \"text\", text: text }] })")] // a list of blocks, as the SDK's types say
    [InlineData("notify(\"ui/notifications/size-changed\", { height: height })")] // height only: a host applies a width it is given
    public void The_view_speaks_the_protocol_the_way_hosts_check_it(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(ViewResources.BridgeName));

    // The server decides what a device and a port look like (DeviceReading); the view draws its words, and holds no rule
    // that would have to agree with C# by spelling.
    [Theory]
    [InlineData("FAULTS")] [InlineData("\"slow link\"")] [InlineData("\"half duplex\"")] [InlineData("=== \"online\"")] [InlineData("function look(")]
    [InlineData(">= 50")] [InlineData(">= 30")] [InlineData(">= 15")] [InlineData("< 80")] [InlineData("\"busy channel\"")] [InlineData("\"high retries\"")]
    public void The_view_holds_no_device_rules(string rule)
    {
        foreach (var view in ViewResources.Views) Assert.DoesNotContain(rule, ViewResources.Page(view.LogicalName));
    }

    [Theory]
    [InlineData("-75")] [InlineData("1000")] [InlineData("\"half\"")] [InlineData("\"slow link\"")] [InlineData("\"half duplex\"")]
    public void The_path_page_holds_no_link_rules(string rule) =>
        Assert.DoesNotContain(rule, ViewResources.Embedded("views/client-path.html"));

    private const string ClientsPage = "views/clients.html";

    // D2: the client table takes no part in the election (two tables in one conversation are both right). It names no
    // channel, so the bridge opens none, and it has no older copy to lock.
    [Fact]
    public void The_clients_page_takes_no_part_in_the_election()
    {
        var page = ViewResources.Embedded(ClientsPage);
        Assert.Contains("{ metaKey: META_KEY, displayModes: [\"inline\", \"fullscreen\"] }", page);
        foreach (var word in new[] { "channel:", "CHANNEL", "unifi-network/views/v1", "onSuperseded", "app.elect(" }) Assert.DoesNotContain(word, page);
    }

    // P6a in the clients page, pinned as text. What leaves the page (D9) is built from a MAC and a UUID that passed the
    // page's own check and from whole numbers, never from a name or the filter's text; a row gets its actions only with
    // such an identifier, on the site the answer resolved, where the host takes messages; the model hears of the table
    // only after the user's own sort or filter. Nothing is hidden outside the conversation, and the table scrolls in a
    // box of its own only under a height the host states.
    [Theory]
    [InlineData("function mac(s) { return typeof s === \"string\" && s.length === 17 && /^[a-f0-9]{2}([:-][a-f0-9]{2}){5}$/i.test(s); }")]
    [InlineData("function uuid(s) { return typeof s === \"string\" && s.length === 36 && /^[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(s); }")]
    [InlineData("function whole(n) { return Number.isSafeInteger(n) && n >= 0 ? n : null; }")]
    [InlineData("function site() { var id = model && model.query && model.query.siteId; return uuid(id) && id === model.siteId ? id.toLowerCase() : null; }")]
    [InlineData("var address = mac(c.mac) ? c.mac.toLowerCase().replace(/-/g, \":\") : null, id = uuid(c.id) ? c.id.toLowerCase() : null;")]
    [InlineData("if (!r.key || !app.canMessage() || !site()) { td.textContent = r.name; return; }")]
    [InlineData("send(\"Trace the network path of the client with \" + (r.address ? \"MAC \" + r.address : \"id \" + r.id) + \" on site \" + site() + \".\", b);")]
    [InlineData("send(\"Show client diagnostics for the client with MAC \" + r.address + \" on site \" + site() + \".\", b);")]
    [InlineData("if (quiet || !app.isUserEvent(event) || !site() || !body) return;")]
    [InlineData("if (quiet || !search.isConnected || search.value === typed) return;")]
    [InlineData("var of = rows.length < total || partial ? \"the \" + plural(rows.length, \"client\") + \" in this view (\" + least(total) + \" on \" + where + \")\" : total + \" clients\";")]
    [InlineData("var where = !words(model.network) ? \"the site\" : \"the network\" + (networksLeft(0) > 1 ? \"s\" : \"\") + \" asked about\";")]
    [InlineData("var text = \"The user is looking at the client table: \" + shown + \" of \" + of +")]
    [InlineData("function least(n) { return (partial ? \"at least \" : \"\") + n; }")]
    [InlineData("(group && group.vlan !== null ? \", network VLAN \" + group.vlan : chip === \"none\" ? \", clients without a matched network\" : \"\") +")]
    [InlineData("(filtering() ? \", filtered by text\" : \"\") +")]
    [InlineData("b.addEventListener(\"click\", function (e) { if (!b.hasAttribute(\"data-pending\") && app.isUserEvent(e)) click(e, b); });")]
    [InlineData("html:not([data-fill]):not([data-display=\"fullscreen\"]) { overflow:hidden; }")]
    [InlineData("html[data-fill=\"1\"] .tablebox { flex:1 1 12rem; min-height:12rem; overflow:auto; }")]
    [InlineData("@media (any-pointer: coarse) { button,input { min-width:44px; min-height:44px; } }")]
    [InlineData("html[data-touch=\"1\"] :is(button,input) { min-width:44px; min-height:44px; }")]
    [InlineData("html[data-host-colours=\"1\"] thead, html[data-host-colours=\"1\"] th { background:var(--color-background-primary); }")]
    public void The_clients_page_sends_only_checked_identifiers_and_hides_nothing_full_screen(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(ClientsPage));

    // The page works on the rows it was given: it calls no tool. What the clients in no network are called is the
    // server's word (ClientsView.UnmatchedLabel), and the page knows no client type. Its one timer is the "still
    // waiting" note, it sends from one place each, and it cancels no press.
    [Fact]
    public void The_clients_page_calls_no_tool_and_holds_no_network_rules()
    {
        var page = ViewResources.Embedded(ClientsPage);
        foreach (var word in new[] { "callTool", "tools/call", "No matching network", "Network unknown", "VPN", "TELEPORT", "WIRED", "WIRELESS" })
            Assert.DoesNotContain(word, page);
        Assert.Equal(1, Count(page, "setTimeout("));
        Assert.Contains("}, 60000);", page);
        Assert.Equal(1, Count(page, "app.sendMessage("));
        Assert.Equal(1, Count(page, "app.updateContext("));
        Assert.Equal(1, Count(page, "requestDisplayMode("));
        Assert.Contains("app.requestDisplayMode(\"fullscreen\", event).then(function (r) {", page);
        foreach (var word in new[] { "preventDefault", "stopPropagation", "stopImmediatePropagation", "returnValue", "mousedown", "pointerdown", "touchstart", "mouseup", "pointerup" })
            Assert.DoesNotContain(word, page);
    }

    // An answer that arrives after the user moved on (another tile, Back, a new result from the host) must not replace
    // the screen, nor one that arrives after the host cancelled the call or tore the view down. Each of those starts a
    // new navigation; Refresh keeps the current one.
    [Fact]
    public void The_view_drops_answers_to_calls_the_user_moved_on_from()
    {
        var html = ViewResources.Embedded(DevicePage);
        Assert.Equal(2, Count(html, "if (token !== navigation) return ")); // the answer and the refusal
        Assert.Contains("open(mac, button, ++navigation, true, port)", html); // a tile
        Assert.Contains("open(d.mac, null, navigation, false, state.picked ? state.selectedPort : null)", html); // Refresh
        Assert.Equal(5, Count(html, "navigation++") + Count(html, "++navigation")); // tile, Back, host result, cancel, teardown
        Assert.Contains("app.onCancelled(function (cancel) {\n    navigation++;", html.ReplaceLineEndings("\n"));
        Assert.Contains("app.onTeardown(function () {\n    navigation++;", html.ReplaceLineEndings("\n"));
    }

    // P3a's protocol hygiene, pinned as text in the bridge: the requests a host sends (ping, teardown, anything else is
    // "Method not found"; a malformed one "Invalid Request" or "Invalid params"), cancel, the timeout table, answers
    // matched by exact id and checked for shape, the capability gates (a marker counts only as an object) and their
    // verified exceptions, the message cap, and the gesture backstop for what reaches the model (the user's own press,
    // key or click only). The self-test patches the backstop's exact text, so it is pinned whole.
    [Theory]
    [InlineData("\"ui/notifications/tool-cancelled\"")] [InlineData("-32601")] [InlineData("\"Method not found\"")]
    [InlineData("refuse(validId(message.id) ? message.id : null, -32600, \"Invalid Request\");")]
    [InlineData("refuse(message.id, -32602, \"Invalid params\");")] [InlineData("refuse(id, -32603, \"Internal error\");")]
    [InlineData("\"ui/resource-teardown\"")] [InlineData("var TIMEOUTS = {")] [InlineData("pending = new Map()")]
    [InlineData("Number.isInteger(message.error.code) && typeof message.error.message === \"string\"")]
    [InlineData("isObject(c.serverTools)")] [InlineData("isObject(c.updateModelContext) && isObject(c.updateModelContext.text)")]
    [InlineData("isObject(c.message) && isObject(c.message.text)")]
    [InlineData("var COMPAT = {")] [InlineData("\"no-gesture\"")] [InlineData("if (message.error.code === -32601) off[waiting.method] = true;")]
    [InlineData("var MESSAGE_LIMIT = 8000;")]
    [InlineData("var GESTURES = [\"pointerdown\", \"keydown\", \"click\"];")] [InlineData("function act(event) { if (own(event)) acted = true; }")]
    [InlineData("function own(event) { return isObject(event) && event.isTrusted === true; }")]
    [InlineData("\"ui/initialize\": 15000, \"tools/call\": 60000, \"ui/message\": 60000, \"ui/update-model-context\": 10000,")]
    [InlineData("\"ui/request-display-mode\": 10000, \"ui/download-file\": 600000,")]
    public void The_bridge_keeps_protocol_hygiene(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(ViewResources.BridgeName));

    // P4 in the bridge, pinned as text. The handshake declares the display modes the page names. A mode may be asked for
    // only when the page named it and the host's context lists it now (D10: COMPAT lets no host off this one), never
    // from a superseded copy, never before the user has acted, and only from the user's own click, which the page hands
    // over: an earlier press somewhere else does not let a script's click move the view. An answer that names no mode
    // is refused. What the host says of the height is kept apart: a fixed height fills the frame, a cap is only a cap,
    // and both count only full screen. Whatever acts for the user goes through untimely(), downloadFile included (D2,
    // D7).
    [Theory]
    [InlineData("var modes = options && Array.isArray(options.displayModes) ? options.displayModes.slice() : null;")]
    [InlineData("appCapabilities: modes ? { availableDisplayModes: modes } : {}")]
    [InlineData("if (phase !== \"ready\" || off[\"ui/request-display-mode\"] || !modes || modes.indexOf(mode) < 0) return false;")]
    [InlineData("var offered = context && context.availableDisplayModes;")]
    [InlineData("return Array.isArray(offered) && offered.indexOf(mode) >= 0;")]
    [InlineData("if (superseded) return failure(\"superseded\", \"Another copy is active.\");")]
    [InlineData("requestDisplayMode: function (mode, event) {")]
    [InlineData("var refused = untimely() || (own(event) ? null : failure(\"no-gesture\", \"Only the user's own click or key moves the view.\")) ||")]
    [InlineData("(canDisplay(mode) ? null : unsupported(\"ui/request-display-mode\"));")]
    [InlineData("if (!isObject(result) || typeof result.mode !== \"string\") throw failure(\"invalid\", \"The host's answer to ui/request-display-mode names no mode.\");")]
    [InlineData("downloadFile (ui/download-file, which hands the user a file) goes through here too")]
    [InlineData("return request(\"ui/request-display-mode\", { mode: mode }).then(function (result) {")]
    [InlineData("root.dataset.display = full ? \"fullscreen\" : \"inline\";")]
    [InlineData("if (full && stated(box.height)) root.dataset.fill = \"1\";")]
    [InlineData("else if (full && stated(box.maxHeight)) {")]
    [InlineData("else delete root.dataset.fill;")]
    public void The_bridge_asks_for_a_display_mode_only_when_it_may(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(ViewResources.BridgeName));

    // P6c in the bridge, pinned as text (D7). The CSV: a finite number as it is, every other cell quoted with its quotes
    // doubled and its NUL dropped, and a ' before a cell that a spreadsheet would read as a formula or as something other
    // than its text, at its start or past the spaces, controls and invisible marks a spreadsheet may drop first
    // (= + - @, a leading tab, CR or LF, and the full-width ＝ ＋ － ＠); a byte order mark first, and CRLF after every
    // row. The download: one embedded text/csv resource named file:///<name>; asked of untimely() before anything else,
    // so a superseded copy or a page the user has not touched hands out no file; one at a time; only where the host
    // declared downloads and has not answered -32601 since; and a timed-out request keeps the lock until the host's late
    // answer arrives, which frees it.
    [Theory]
    [InlineData("""var FORMULA = /^[=+\-@\t\r\n\uFF1D\uFF0B\uFF0D\uFF20]/;""")]
    [InlineData("""if (typeof value === "number" && isFinite(value)) return String(value);""")]
    [InlineData("""var IGNORABLE = /^[\s\u0000-\u001F\u007F-\u009F\u00AD\u061C\u180E\u200B-\u200F\u202A-\u202E\u2060-\u2064\u2066-\u206F]+/;""")]
    [InlineData("""var text = String(value === null || value === undefined ? "" : value).replace(/\u0000/g, "");""")]
    [InlineData("""function starts(part) { return FORMULA.test(part) || FORMULA.test(part.replace(IGNORABLE, "")); }""")]
    [InlineData("""return breaks + (starts(part) ? "'" : "") + part;""")]
    [InlineData("""return "\"" + (starts(text) ? "'" : "") + safe.replace(/"/g, "\"\"") + "\"";""")]
    [InlineData("""return (Array.isArray(row) ? row : []).map(cell).join(",") + "\r\n";""")]
    [InlineData("""return "\uFEFF" + [headers].concat(Array.isArray(rows) ? rows : []).map(line).join("");""")]
    [InlineData("""var refused = untimely() || (download ? failure("busy", "A download is still waiting for the host's answer.") : null) ||""")]
    [InlineData("""(canDownload() ? null : unsupported("ui/download-file")) ||""")]
    [InlineData("""function canDownload() { return phase === "ready" && !off["ui/download-file"] && isObject(capabilities().downloadFile); }""")]
    [InlineData("""request("ui/download-file", { contents: [{ type: "resource", resource: { uri: "file:///" + name, mimeType: "text/csv", text: text } }] }, lock)""")]
    [InlineData("""return { ok: isObject(result) && !result.isError };""")]
    [InlineData("""if (error.code === "timeout") error.released = lock.released;""")]
    [InlineData("""if (download && download.id === message.id) free(download);""")]
    public void The_bridge_exports_csv_safely_one_download_at_a_time(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(ViewResources.BridgeName).ReplaceLineEndings("\n"));

    // The bridge sends ui/download-file from one place, and no view sends it itself.
    [Fact]
    public void Only_the_bridge_sends_a_download()
    {
        Assert.Equal(1, Count(ViewResources.Embedded(ViewResources.BridgeName), "request(\"ui/download-file\""));
        foreach (var view in ViewResources.Views) Assert.DoesNotContain("ui/download-file", ViewResources.Embedded(view.LogicalName));
    }

    // P6c in the pages (D7, D10, D12): the client table, the log and the device's ports export as CSV in full screen only;
    // "Export CSV" where the host offers downloads (canDownload: declared, and not answered -32601 since), else "Copy
    // CSV", which fills a box to copy from and tries the clipboard. Each page asks the bridge for one download at a time
    // and says how it ended in the words D7 and the plan give it. The path view has no table to export. The device page
    // redraws on a change of display mode alone, its control checks the mode when clicked, and teardown locks it (P6c
    // review). A late clipboard answer counts only for the copy still current in each page.
    [Theory]
    [InlineData(ClientsPage, """if (full()) actions.append(exportControl());""")]
    [InlineData(ClientsPage, """return app.canDownload() ? pending(action("export", "Export CSV", download, "export"), exporting) : action("export", "Copy CSV", copy, "export");""")]
    [InlineData(LogPage, """exports.hidden = !full;""")]
    [InlineData(LogPage, """exports.replaceChildren(app.canDownload() ? button("Export CSV", "export", download) : button("Copy CSV", "export", copy));""")]
    [InlineData(DevicePage, """if (fullscreen()) bar.appendChild(exportButton(model));""")]
    [InlineData(DevicePage, """var button = el("button", "action export", app.canDownload() ? "Export CSV" : "Copy CSV");""")]
    [InlineData(DevicePage, """function frameKey() { var most = cap(); return [shownIn(), layout(), canFull(), most, most === null ? "" : width()].join("|"); }""")]
    [InlineData(DevicePage, """if (closed || !fullscreen() || button.hasAttribute("aria-disabled") || !app.isUserEvent(event)) return;""")]
    [InlineData(DevicePage, """(button.classList.contains("export") && (exporting || closed))""")]
    [InlineData(DevicePage, """function current() { return attempt === copying && copyBox.isConnected; }""")]
    [InlineData(ClientsPage, """function current() { return attempt === copying && copyBox.isConnected && !copyBox.hidden; }""")]
    [InlineData(LogPage, """function current() { return attempt === copying && copyBox.isConnected && !copyBox.hidden; }""")]
    [InlineData(RadiosPage, """if (full()) actions.append(exportControl());""")]
    [InlineData(RadiosPage, """return app.canDownload() ? pending(action("export", "Export CSV", download, "export"), exporting) : action("export", "Copy CSV", copy, "export");""")]
    [InlineData(RadiosPage, """function current() { return attempt === copying && copyBox.isConnected && !copyBox.hidden; }""")]
    public void Export_appears_only_where_the_host_offers_downloads(string page, string expected)
    {
        var text = ViewResources.Embedded(page).ReplaceLineEndings("\n");
        Assert.Contains(expected, text);
        Assert.Equal(1, Count(text, "app.downloadFile("));
        foreach (var said in new[]
        {
            "\"Download started.\"", "\"The download didn't finish.\"",
            "\"The download couldn't be confirmed. If a save dialog is open, finish or close it.\"",
            "\"Waiting for the host to save the file…\"", "copyHint(app.context(), true)", "copyHint(app.context(), false)", "navigator.clipboard", "document.execCommand(\"copy\")", ".released.then(",
        })
            Assert.Contains(said, text);
        // How the user copies the box themselves is said once, in the bridge.
        foreach (var said in new[]
        {
            "\"Press Ctrl+C (or Cmd+C) to copy.\"", "\"Click in the box, press Ctrl+A, then Ctrl+C (Cmd on a Mac).\"",
            "\"Touch and hold the selected text, then choose Copy.\"", "\"Touch and hold the text in the box, choose Select all, then Copy.\"",
        })
            Assert.Contains(said, ViewResources.Embedded(ViewResources.BridgeName));
        Assert.DoesNotContain("Export CSV", ViewResources.Embedded("views/client-path.html"));
        Assert.DoesNotContain("downloadFile", ViewResources.Embedded("views/client-path.html"));
    }

    private const string LogPage = "views/system-log.html";

    private const string RadiosPage = "views/radios.html";

    // P6d in the radios page, pinned as text. It takes no part in the election and calls no tool. The one thing that
    // leaves it (D9) is the AP click, built from a MAC and the site's UUID that passed the page's own checks, after the
    // user's own click, where the host takes messages; sorting and the metric toggle tell the model nothing. The flags,
    // the worst radios and the shared channels are the server's: the page holds no threshold and ranks nothing itself.
    [Theory]
    [InlineData("{ metaKey: META_KEY, displayModes: [\"inline\", \"fullscreen\"] }")]
    [InlineData("function mac(s) { return typeof s === \"string\" && s.length === 17 && /^[a-f0-9]{2}([:-][a-f0-9]{2}){5}$/i.test(s); }")]
    [InlineData("function uuid(s) { return typeof s === \"string\" && s.length === 36 && /^[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(s); }")]
    [InlineData("function site() { var id = model && model.query && model.query.siteId; return uuid(id) && id === model.siteId ? id.toLowerCase() : null; }")]
    [InlineData("function address(s) { return mac(s) ? s.toLowerCase().replace(/-/g, \":\") : null; }")]
    [InlineData("if (!address(ap.mac) || !app.canMessage() || !site()) return text(\"span\", \"apname\", ap.name);")]
    [InlineData("send(\"Show device diagnostics for the device with MAC \" + address(ap.mac) + \" on site \" + site() + \".\", b);")]
    [InlineData("b.addEventListener(\"click\", function (e) { if (!b.hasAttribute(\"data-pending\") && app.isUserEvent(e)) click(e, b); });")]
    [InlineData("html:not([data-fill]):not([data-display=\"fullscreen\"]) { overflow:hidden; }")]
    [InlineData("html[data-host-colours=\"1\"] thead, html[data-host-colours=\"1\"] th { background:var(--color-background-primary); }")]
    [InlineData("@media (any-pointer: coarse) { button { min-width:44px; min-height:44px; } }")]
    [InlineData("html[data-touch=\"1\"] button { min-width:44px; min-height:44px; }")]
    public void The_radios_page_sends_only_checked_identifiers(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(RadiosPage));

    [Fact]
    public void The_radios_page_calls_no_tool_and_ranks_nothing()
    {
        var page = ViewResources.Embedded(RadiosPage);
        // Its radios have a channel field, so the election is ruled out by the one createApp call, pinned above, naming none.
        Assert.Equal(1, Count(page, "createApp("));
        foreach (var word in new[] { "CHANNEL", "unifi-network/views/v1", "onSuperseded", "app.elect(", "callTool", "tools/call",
                     "app.updateContext(", "low satisfaction", "interference\"", "satisfaction <", "cu_total", "flags.length >" })
            Assert.DoesNotContain(word, page);
        Assert.Equal(1, Count(page, "app.sendMessage("));
        Assert.Equal(1, Count(page, "requestDisplayMode("));
        Assert.Equal(1, Count(page, "setTimeout("));
        Assert.Contains("}, 60000);", page);
        foreach (var word in new[] { "preventDefault", "stopPropagation", "stopImmediatePropagation", "returnValue", "mousedown", "pointerdown", "touchstart", "mouseup", "pointerup" })
            Assert.DoesNotContain(word, page);
    }

    // P4 in the device page, pinned as text: the modes it declares; full screen is the host's word only; two columns only
    // full screen and from 720 px of width; a cap on the height counts only in the conversation and is never a height to
    // fill; a fixed height fills the frame, full screen only; and a locked control does nothing. A fitted card is fitted
    // again when the host's context changes or the notice comes or goes, and never on a resize, which may be the host
    // following the page's own height (P4 review).
    [Theory]
    [InlineData("window.addEventListener(\"resize\", relayout);")]
    [InlineData("if (!waiting && state.model && cap() !== null && document.body.offsetHeight !== drawnHeight) drawnKey = null;")]
    [InlineData("if (!electing) refit(); // the notice takes height from a fitted card, or gives it back")]
    [InlineData("function fullscreen() { return !!hostContext && hostContext.displayMode === \"fullscreen\"; }")]
    [InlineData("function canFull() { return app.canDisplay(\"fullscreen\") && !fullscreen(); }")]
    [InlineData("var WIDE = 720;")]
    [InlineData("function layout() { return narrow() ? (fullscreen() ? \"rows\" : \"few\") : fullscreen() && width() >= WIDE ? \"wide\" : \"face\"; }")]
    [InlineData("return !fullscreen() && box && known(box.maxHeight) && box.maxHeight > 0 ? box.maxHeight : null;")]
    [InlineData("html[data-fill=\"1\"], html[data-fill=\"1\"] body { height: 100%; }")]
    [InlineData("html[data-fill=\"most\"] body { max-height: var(--most-height); }")]
    [InlineData("html[data-display=\"fullscreen\"] .columns { display: grid;")]
    [InlineData("if (button.hasAttribute(\"aria-disabled\")) return;")]
    [InlineData("root.querySelectorAll(\"#refresh, .buttons button, .full, .export\").forEach(updateAction);")]
    public void The_device_view_lays_itself_out_for_the_display_mode(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(DevicePage));

    // The view asks for full screen from one place, a click handler, and for nothing else: the way back to the
    // conversation is the host's own control. A host takes the request only straight from the user's press, so no view
    // and no bridge cancels a press or stops it on its way, and the page reaches the request only through the bridge.
    [Fact]
    public void The_view_never_asks_for_inline()
    {
        var page = ViewResources.Embedded(DevicePage);
        Assert.DoesNotContain("requestDisplayMode(\"inline\")", page);
        Assert.Equal(1, Count(page, "requestDisplayMode("));
        Assert.Contains("app.requestDisplayMode(\"fullscreen\", event).then(function (answer) {", page);
        Assert.DoesNotContain("ui/request-display-mode", page);
        var bridge = ViewResources.Embedded(ViewResources.BridgeName);
        Assert.Equal(1, Count(bridge, "request(\"ui/request-display-mode\""));
        foreach (var word in new[] { "preventDefault", "stopPropagation", "stopImmediatePropagation", "returnValue" })
        {
            Assert.DoesNotContain(word, page);
            Assert.DoesNotContain(word, bridge);
        }
        foreach (var word in new[] { "mousedown", "pointerdown", "touchstart", "mouseup", "pointerup" }) Assert.DoesNotContain(word, page);
    }

    // Context reaches the model only from the user's own click: a tile or a candidate announces the device it opens,
    // and a device the host delivered never announces, with ports or without. A device's MAC goes to the model only
    // when it is one (D9), and nothing that needs it (opening, Refresh, the question) is drawn without one.
    [Theory]
    [InlineData("open(mac, button, ++navigation, true, port)")] [InlineData("if (announce) tellModel(device, null);")]
    [InlineData("select(chosen, announce);")] [InlineData("if (model) show(model, false);")]
    [InlineData("(isMac(device.mac) ? \" (\" + device.mac + \")\" : \"\")")] [InlineData("var live = app.canCallTools() && isMac(mac);")]
    [InlineData("if (!isMac(d.mac)) return bar;")] [InlineData("list(port.flags).length > 0 && isMac(device.mac)")]
    public void The_device_view_tells_the_model_only_what_the_user_opened(string expected) =>
        Assert.Contains(expected, ViewResources.Embedded(DevicePage));

    // setTimeout is allowed only for the bridge's request timeouts, the Refresh lock and the one "still waiting" note.
    [Fact]
    public void Timers_are_only_the_ones_allowed()
    {
        Assert.Equal(1, Count(ViewResources.Embedded(ViewResources.BridgeName), "setTimeout("));
        var page = ViewResources.Embedded(DevicePage);
        Assert.Equal(2, Count(page, "setTimeout("));
        Assert.Contains("}, 10000);", page); // the Refresh lock
        Assert.Contains("}, 60000);", page); // the still-waiting note
    }

    // D10: a host is let off a capability it did not declare only on recorded evidence. Each COMPAT entry,
    // "<hostInfo.name>|<method>": "<date>, <surface>", must match a row of the spec's "Host handshakes" table that names
    // the entry, gives that hostInfo.name, and says "yes" in the method's "worked" column; the table starts empty.
    [Fact]
    public void Every_compat_entry_names_its_host_handshake_record()
    {
        var bridge = ViewResources.Embedded(ViewResources.BridgeName).ReplaceLineEndings("\n");
        var table = System.Text.RegularExpressions.Regex.Match(bridge, @"\nvar COMPAT = \{(?<body>[^{}]*)\};\n");
        Assert.True(table.Success, "the bridge has no flat COMPAT table");
        var body = table.Groups["body"].Value;
        var entries = System.Text.RegularExpressions.Regex.Matches(body,
            "\"(?<host>[^\"|]+)\\|(?<method>tools/call|ui/message|ui/update-model-context)\"\\s*:\\s*\"(?<date>\\d{4}-\\d{2}-\\d{2}), (?<surface>[^\"]+)\",?");
        Assert.Equal(body.Count(c => c == ':'), entries.Count); // nothing in the table that this check cannot read

        var spec = File.ReadAllText(RepoFile("docs", "superpowers", "specs", "2026-12-08-mcp-apps-design.md")).ReplaceLineEndings("\n");
        var start = spec.IndexOf("\n### Host handshakes", StringComparison.Ordinal);
        Assert.True(start >= 0, "the spec has no Host handshakes record");
        var end = spec.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
        var lines = spec[start..(end < 0 ? spec.Length : end)].Split('\n');
        var header = Cells(Assert.Single(lines, l => l.StartsWith("| Date |", StringComparison.Ordinal)));
        var nameColumn = Array.IndexOf(header, "`hostInfo.name`");
        Assert.True(nameColumn > 0, "the Host handshakes table has no hostInfo.name column");
        var rows = lines.Where(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\| \d{4}-")).Select(Cells).ToList();
        foreach (System.Text.RegularExpressions.Match e in entries)
        {
            var host = e.Groups["host"].Value;
            var method = e.Groups["method"].Value;
            var key = host + "|" + method;
            var worked = Array.IndexOf(header, $"`{method}` worked");
            Assert.True(worked > 0, $"the Host handshakes table has no column for whether {method} worked");
            Assert.True(rows.Any(r => r.Length == header.Length && r[0] == e.Groups["date"].Value && r[1] == e.Groups["surface"].Value
                    && r[nameColumn].Trim('`') == host && r[worked].Equals("yes", StringComparison.OrdinalIgnoreCase) && r[^1].Contains($"`{key}`", StringComparison.Ordinal)),
                $"COMPAT entry {key} has no Host handshakes row for {e.Groups["date"].Value}, {e.Groups["surface"].Value} with that hostInfo.name, " +
                $"\"yes\" under \"{method} worked\", and the entry named");
        }
    }

    // A Markdown table row's cells, trimmed, without the outer pipes. A pipe inside a cell is written "\|" (as the
    // COMPAT entry's own pipe must be) and read back as "|".
    private static string[] Cells(string row) =>
        System.Text.RegularExpressions.Regex.Split(row.Trim()[1..^1], @"(?<!\\)\|").Select(c => c.Replace("\\|", "|").Trim()).ToArray();

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "unifi-mcp.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine([dir!.FullName, .. parts]);
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public async Task The_tool_description_does_not_mention_the_view()
    {
        await using var h = await Harness.StartAsync();
        var d = (await h.Client.ListToolsAsync()).Single(t => t.Name == "device_diagnostics_faq").Description;
        Assert.Contains("what is connected", d);
        foreach (var t in (await h.Client.ListToolsAsync()).Where(t => t.ProtocolTool.Meta?["ui"]?["resourceUri"] is not null))
            Assert.DoesNotMatch(@"(?i)\b(view|interactive|widget|faceplate|UI)\b", t.Description);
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
