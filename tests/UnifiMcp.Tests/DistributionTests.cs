using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace UnifiMcp.Tests;

/// <summary>
/// The ways in that live beside the server: the plugin marketplace (Claude Code's, which Codex reads too), the Unraid
/// template, the Compose file for Tailscale Funnel, and the number of steps guide 2 says it takes. These read the
/// repository's files; tools/unraid-gate.sh starts the Unraid template in CI, and `claude plugin validate --strict .`
/// checks the plugins against Claude Code itself.
/// </summary>
public sealed partial class DistributionTests
{
    private static readonly string Root = RepoRoot();

    private static JsonElement Json(params string[] path) => JsonDocument.Parse(File.ReadAllText(Path.Combine([Root, .. path]))).RootElement;

    // ---- The plugin marketplace ----------------------------------------------------------------------------------------

    [Fact]
    public void The_marketplace_lists_every_plugin_folder_by_its_own_name()
    {
        var market = Json(".claude-plugin", "marketplace.json");
        Assert.Equal("unifi-mcp", market.GetProperty("name").GetString());
        var listed = market.GetProperty("plugins").EnumerateArray()
            .Select(p => (Name: p.GetProperty("name").GetString()!, Source: p.GetProperty("source").GetString()!)).ToList();
        var folders = Directory.GetDirectories(Path.Combine(Root, "plugins")).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(folders, listed.Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.All(listed, p =>
        {
            Assert.Equal($"./plugins/{p.Name}", p.Source);
            Assert.Equal(p.Name, Json("plugins", p.Name, ".claude-plugin", "plugin.json").GetProperty("name").GetString());
        });
    }

    [Theory]
    [InlineData("unifi", false)]
    [InlineData("unifi-token", true)]
    public void Each_plugin_adds_one_http_server_at_the_address_its_form_asks_for(string plugin, bool token)
    {
        var config = Json("plugins", plugin, ".claude-plugin", "plugin.json").GetProperty("userConfig");
        var url = config.GetProperty("url");
        Assert.Equal("string", url.GetProperty("type").GetString());
        Assert.True(url.GetProperty("required").GetBoolean());
        Assert.False(url.TryGetProperty("sensitive", out _));

        var server = Assert.Single(Json("plugins", plugin, ".mcp.json").GetProperty("mcpServers").EnumerateObject());
        Assert.Equal("unifi", server.Name);
        Assert.Equal("http", server.Value.GetProperty("type").GetString());
        Assert.Equal("${user_config.url}", server.Value.GetProperty("url").GetString());

        if (token)
        {
            // The token goes in Claude Code's credential store, never in settings or the shell history.
            var t = config.GetProperty("token");
            Assert.True(t.GetProperty("sensitive").GetBoolean());
            Assert.True(t.GetProperty("required").GetBoolean());
            var headers = server.Value.GetProperty("headers").EnumerateObject().ToList();
            Assert.Equal("Authorization", Assert.Single(headers).Name);
            Assert.Equal("Bearer ${user_config.token}", headers[0].Value.GetString());
        }
        else
        {
            // No header at all: Claude Code signs in in the browser on the connector, and the tailnet needs none. An
            // Authorization header here would stand in the way of the sign-in's own.
            Assert.False(config.TryGetProperty("token", out _));
            Assert.False(server.Value.TryGetProperty("headers", out _));
        }
    }

    [Theory]
    [InlineData("unifi")]
    [InlineData("unifi-token")]
    public void Each_plugin_has_a_codex_manifest_that_brings_the_skill_and_no_server(string plugin)
    {
        // Codex reads a .claude-plugin marketplace too, but it has no form and no ${user_config.*}: from .mcp.json it would
        // add a server at the literal address "${user_config.url}" and drop the token header. Its own manifest comes first,
        // and an inline mcpServers keeps it from reading .mcp.json at all.
        var claude = Json("plugins", plugin, ".claude-plugin", "plugin.json");
        var codex = Json("plugins", plugin, ".codex-plugin", "plugin.json");
        Assert.Equal(claude.GetProperty("name").GetString(), codex.GetProperty("name").GetString());
        Assert.Equal(claude.GetProperty("version").GetString(), codex.GetProperty("version").GetString());

        var servers = codex.GetProperty("mcpServers");
        Assert.Equal(JsonValueKind.Object, servers.ValueKind);
        Assert.Empty(servers.EnumerateObject());

        // The skill comes from the default skills/ folder, the one Claude Code reads.
        Assert.False(codex.TryGetProperty("skills", out _));
        Assert.True(File.Exists(Path.Combine(Root, "plugins", plugin, "skills", "getting-started", "SKILL.md")));
        Assert.False(codex.TryGetProperty("userConfig", out _));
        Assert.Contains("codex mcp add", codex.GetProperty("description").GetString());
    }

    [Fact]
    public void Every_plugin_folder_has_a_codex_manifest_beside_its_claude_one()
    {
        // A new plugin without one would reach Codex users as a server at "${user_config.url}".
        Assert.All(Directory.GetDirectories(Path.Combine(Root, "plugins")), dir =>
            Assert.True(File.Exists(Path.Combine(dir, ".codex-plugin", "plugin.json")), $"{Path.GetFileName(dir)} has no .codex-plugin/plugin.json"));
    }

    [Fact]
    public void Every_plugin_carries_the_same_getting_started_skill_naming_tools_that_exist()
    {
        var skills = Directory.GetDirectories(Path.Combine(Root, "plugins"))
            .Select(d => File.ReadAllText(Path.Combine(d, "skills", "getting-started", "SKILL.md")).ReplaceLineEndings("\n"))
            .ToList();
        Assert.True(skills.Count >= 2);
        Assert.Single(skills.Distinct());
        var skill = skills[0];
        Assert.Matches(@"^---\nname: getting-started\ndescription: .+\n---\n", skill);

        var tools = typeof(GuideTools).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Select(m => m.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false)
                .Cast<ModelContextProtocol.Server.McpServerToolAttribute>().FirstOrDefault()?.Name)
            .Where(n => n is not null)
            .Append("call_read_operation")
            .ToHashSet(StringComparer.Ordinal);
        var named = SnakeName().Matches(skill).Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.NotEmpty(named);
        Assert.All(named, n => Assert.True(tools.Contains(n), $"The skill names `{n}`, which is no tool."));
    }

    [Fact]
    public void The_plugins_are_named_as_the_setup_page_and_the_readme_install_them()
    {
        var readme = File.ReadAllText(Path.Combine(Root, "README.md"));
        Assert.Contains("/plugin marketplace add Graf3x/unifi-mcp", readme);
        foreach (var plugin in Directory.GetDirectories(Path.Combine(Root, "plugins")).Select(Path.GetFileName))
            Assert.Contains($"/plugin install {plugin}@unifi-mcp", readme);
        Assert.Equal("/plugin marketplace add Graf3x/unifi-mcp\n/plugin install unifi-token@unifi-mcp", SetupChecks.PluginInstall("unifi-token"));
    }

    // ---- Codex ----------------------------------------------------------------------------------------------------------

    // Every config.toml key the README and the example give Codex, by the table Codex reads it in. Each was checked against
    // openai/codex at tag rust-v0.174.0: codex-rs/config/src/mcp_types.rs (RawMcpServerConfig for a server's keys,
    // McpServerToolConfig for a tool's). Codex ignores a key it doesn't know, or one in the wrong table, without a
    // message, so a key that is not here for its table fails a test rather than do nothing.
    private const string CodexServerTable = "mcp_servers.unifi";

    private static readonly HashSet<string> CodexServerKeys =
        new(["url", "bearer_token_env_var", "http_headers", "http_headers_helper"], StringComparer.Ordinal);

    private static readonly HashSet<string> CodexToolKeys = new(["output_token_limit"], StringComparer.Ordinal);

    [GeneratedRegex(@"^mcp_servers\.unifi\.tools\.([a-z0-9_]+)$")]
    private static partial Regex CodexToolTable();

    /// <summary>
    /// One table against the keys and value types Codex reads in it. Returns the tool a
    /// <c>[mcp_servers.unifi.tools.&lt;tool&gt;]</c> table names, or null for the server's own table.
    /// </summary>
    private static string? CheckCodexTable(string name, Dictionary<string, object> keys)
    {
        if (name == CodexServerTable)
        {
            foreach (var (key, value) in keys) CheckCodexServerKey(key, value);
            return null;
        }
        var tool = CodexToolTable().Match(name);
        Assert.True(tool.Success, $"[{name}] is not a table Codex reads for this server.");
        foreach (var (key, value) in keys)
        {
            Assert.True(CodexToolKeys.Contains(key), $"{key} is not a key of [{name}].");
            Assert.True(value is long n && n > 0, $"{key} in [{name}] must be a positive integer.");
        }
        return tool.Groups[1].Value;
    }

    /// <summary>One key of <c>[mcp_servers.unifi]</c>: a string, or for http_headers an inline table of strings.</summary>
    private static void CheckCodexServerKey(string key, object value)
    {
        Assert.True(CodexServerKeys.Contains(key), $"{key} is not a key of [{CodexServerTable}].");
        if (key == "http_headers")
            Assert.All(Assert.IsType<Dictionary<string, object>>(value).Values, v => Assert.IsType<string>(v));
        else
            Assert.IsType<string>(value);
    }

    /// <summary>The tool names this server lists, writes included, so a per-tool table can only name a real tool.</summary>
    private static async Task<HashSet<string>> ListedToolsAsync()
    {
        await using var h = await Harness.StartAsync(writes: true);
        return (await h.Client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The README's Codex section, from its heading to the next.</summary>
    private static string CodexSection()
    {
        var readme = File.ReadAllText(Path.Combine(Root, "README.md")).ReplaceLineEndings("\n");
        var start = readme.IndexOf("\n### Codex: CLI, IDE extension and app\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "The README has no Codex section.");
        var end = readme.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
        return readme[start..end];
    }

    [Fact]
    public async Task The_readme_adds_the_server_to_codex_and_names_every_key_it_documents()
    {
        var section = CodexSection();
        Assert.Contains("codex mcp add unifi --url https://unifi.example.com/mcp\n", section);
        // As the setup page writes them: a separate variable for each token.
        Assert.Contains(SetupHtml.CodexAdd("http://192.168.1.20:7420/mcp", SetupHtml.CodexLanTokenVariable) + "\n", section);
        Assert.Contains(SetupHtml.CodexAdd("https://unifi.example.com/mcp", SetupHtml.CodexTokenVariable) + "\n", section);
        Assert.Contains("codex mcp login unifi", section);
        Assert.Contains("Codex 0.174.0", section);
        Assert.Contains("**Codex asks you on the form.**", section);
        Assert.Contains("**Leave Codex's `mcp_2026_07_28` feature off.**", section);
        // Codex takes the form on its session: nothing says its writes are refused, or that it accepts the form unseen.
        Assert.DoesNotContain("reads only", section);
        Assert.DoesNotContain("run unseen", section);
        // Codex reads this repository's marketplace, but its plugins add no server (.codex-plugin/plugin.json).
        Assert.Contains("**This repository's plugin marketplace brings Codex the skill, not the server.**", section);
        // auto_review answers Codex's own prompt, not the server's form: the section says so.
        Assert.Contains("`approvals_reviewer = \"auto_review\"`", section);
        Assert.Contains("sudo tailscale serve --bg --https=7420 unix:$PWD/run/mcp.sock\n", section);
        // The token file is made new under umask 077: an existing file would keep its old, perhaps readable, mode.
        Assert.Contains("(umask 077; mkdir -p ~/.config/unifi-mcp && read -rs t && rm -f ~/.config/unifi-mcp/token &&\n"
            + "  printf '%s' \"$t\" > ~/.config/unifi-mcp/token)", section);
        Assert.Contains("codex.config.toml.example", section);

        // Each config.toml block in the section parses on its own, and sets only checked keys, each in its own table.
        var blocks = Regex.Matches(section, "```toml\n(.*?)```", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();
        Assert.True(blocks.Count >= 4, $"{blocks.Count} toml blocks");
        var used = new HashSet<string>(StringComparer.Ordinal);
        var tools = new List<string>();
        foreach (var block in blocks)
            foreach (var (name, keys) in MiniToml.Parse(block))
            {
                if (CheckCodexTable(name, keys) is { } tool) tools.Add(tool);
                used.UnionWith(keys.Keys);
            }
        Assert.NotEmpty(tools);
        var listed = await ListedToolsAsync();
        Assert.All(tools, t => Assert.Contains(t, listed));
        // And the section names every checked key, in a block or in the text.
        Assert.All(CodexServerKeys.Concat(CodexToolKeys), k => Assert.True(used.Contains(k) || section.Contains($"`{k}`") || section.Contains($"`{k} = "),
            $"The README's Codex section never names {k}."));
    }

    [Fact]
    public async Task The_codex_example_parses_as_toml_and_sets_only_checked_keys()
    {
        var text = File.ReadAllText(Path.Combine(Root, "codex.config.toml.example"));
        var tables = MiniToml.Parse(text);
        Assert.Equal([CodexServerTable, "mcp_servers.unifi.tools.call_read_operation"], tables.Keys);
        Assert.Equal("https://unifi.example.com/mcp", tables[CodexServerTable]["url"]);
        Assert.Equal(10000L, tables["mcp_servers.unifi.tools.call_read_operation"]["output_token_limit"]);
        var tools = tables.Select(t => CheckCodexTable(t.Key, t.Value)).OfType<string>().ToList();
        var listed = await ListedToolsAsync();
        Assert.All(tools, t => Assert.Contains(t, listed)); // the tool it sets the budget for exists

        // The other routes are commented out, one line each, all in [mcp_servers.unifi]: every one of them parses too.
        var alternatives = Regex.Matches(text, @"(?m)^# ([a-z_]+ = .*)$").Select(m => MiniToml.ParseLine(m.Groups[1].Value)).ToList();
        Assert.All(alternatives, a => CheckCodexServerKey(a.Key, a.Value));
        var variables = alternatives.Where(a => a.Key == "bearer_token_env_var").Select(a => (string)a.Value).ToList();
        Assert.Equal([SetupHtml.CodexLanTokenVariable, SetupHtml.CodexTokenVariable], variables);
        Assert.Contains(alternatives, a => a.Key == "http_headers"
            && ((Dictionary<string, object>)a.Value).ContainsKey(CallerPolicy.LoginHeader));
        Assert.Contains(alternatives, a => a.Key == "http_headers_helper");
    }

    [Theory]
    [InlineData("[mcp_servers.unifi]\noutput_token_limit = 10000")]                          // a tool's key on the server
    [InlineData("[mcp_servers.unifi.tools.call_read_operation]\nurl = \"http://x/mcp\"")]     // a server's key on a tool
    [InlineData("[mcp_servers.unifi.tool.call_read_operation]\noutput_token_limit = 10000")]  // a misspelled table
    [InlineData("[mcp_servers.unifix]\nurl = \"http://x/mcp\"")]
    [InlineData("[mcp_servers.unifi]\ntools.call_read_operation.output_token_limit = 10000")] // a dotted key
    [InlineData("[mcp_servers.unifi]\nurl = 1")]
    [InlineData("[mcp_servers.unifi]\nhttp_headers = { \"A\" = 1 }")]
    [InlineData("[mcp_servers.unifi.tools.call_read_operation]\noutput_token_limit = 0")]
    [InlineData("[mcp_servers.unifi.tools.call_read_operation]\noutput_token_limit = \"10000\"")]
    public void The_codex_check_refuses_a_key_codex_would_ignore_or_refuse(string text) =>
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
        {
            foreach (var (name, keys) in MiniToml.Parse(text)) CheckCodexTable(name, keys);
        });

    [Theory]
    [InlineData("url = \"unterminated")]
    [InlineData("url = bare-word")]
    [InlineData("[a]\nx = 1\n[a]")]
    [InlineData("x = 1\nx = 2")]
    [InlineData("x = 01")]
    [InlineData("x = { a = 1, a = 2 }")]
    [InlineData("x = 1 y = 2")]
    [InlineData("x = '''five'''''' ")]
    [InlineData("[a.]")]
    [InlineData("a = 1\na.b = 2")]               // a key that holds a value can't also be a table
    [InlineData("a.b = 1\na = 2")]
    [InlineData("a = 1\n[a]")]
    [InlineData("a.b = 1\n[a]")]                 // a table dotted keys made can't get a header
    [InlineData("[a]\nb = 1\n[a.b]")]
    [InlineData("[a.b]\n[a]\nb.c = 1")]          // nor dotted keys into a table a header made
    [InlineData("x = { a = 1, a.b = 2 }")]
    [InlineData("x = \"\\uD800\"")]              // a surrogate
    [InlineData("x = \"\\U00110000\"")]          // past U+10FFFF
    [InlineData("x = \"\\UFFFFFFFF\"")]
    [InlineData("x = 'a\u0001b'")]               // control characters, in every kind of string
    [InlineData("x = 'a\u007Fb'")]
    [InlineData("x = '''a\u0001b'''")]
    [InlineData("x = \"a\u007Fb\"")]
    public void The_toml_reader_refuses_what_toml_refuses(string text) =>
        Assert.Throws<FormatException>(() => MiniToml.Parse(text));

    [Theory]
    [InlineData("[\"mcp_servers.unifi\"]\nurl = \"x\"")]   // one table named "mcp_servers.unifi", not [mcp_servers.unifi]
    [InlineData("['mcp_servers.unifi']\nurl = \"x\"")]
    [InlineData("[mcp_servers.unifi]\n\"tools.x\" = 1")]
    public void The_toml_reader_refuses_a_quoted_key_with_a_dot_rather_than_read_it_as_two(string text) =>
        Assert.Throws<FormatException>(() => MiniToml.Parse(text));

    [Fact]
    public void The_toml_reader_reads_the_forms_the_examples_use()
    {
        var t = MiniToml.Parse("""
            # a comment
            [mcp_servers.unifi]
            url = "http://127.0.0.1:5199/mcp" # trailing comment
            http_headers = { "Tailscale-User-Login" = "me" }
            http_headers_helper = '''printf '{"a":"%s"}' "$x"'''
            [mcp_servers.unifi.tools.call_read_operation]
            output_token_limit = 10_000
            enabled = true
            """);
        var server = Table(t, "mcp_servers.unifi");
        Assert.Equal("http://127.0.0.1:5199/mcp", server["url"]);
        Assert.Equal("me", ((Dictionary<string, object>)server["http_headers"])["Tailscale-User-Login"]);
        Assert.Equal("""printf '{"a":"%s"}' "$x" """.TrimEnd(), server["http_headers_helper"]);
        Assert.Equal(10000L, Table(t, "mcp_servers.unifi.tools.call_read_operation")["output_token_limit"]);
        Assert.Equal("it's", MiniToml.ParseLine("x = '''it's'''").Value);
        Assert.Equal("a\"bé", MiniToml.ParseLine("x = \"a\\\"b\\u00e9\"").Value);
        Assert.Equal("a\tb\U0001F600", MiniToml.ParseLine("x = \"a\tb\\U0001F600\"").Value); // a tab, and a scalar past U+FFFF
        // A header may open a table its subtable's header made, and dotted keys may add to a table they made.
        Assert.Equal(["a.b", "a"], MiniToml.Parse("[a.b]\nx = 1\n[a]\ny = 1").Keys);
        Assert.Equal(2, MiniToml.Parse("a.b = 1\na.c = 2").Single().Value.Count);

        static Dictionary<string, object> Table(Dictionary<string, Dictionary<string, object>> all, string name) => all[name];
    }

    // ---- The Unraid template --------------------------------------------------------------------------------------------

    private static XElement Template() => XDocument.Load(Path.Combine(Root, "unraid", "unifi-mcp.xml")).Root!;

    private static Dictionary<string, XElement> Configs(string type) =>
        Template().Elements("Config").Where(c => (string?)c.Attribute("Type") == type).ToDictionary(c => (string)c.Attribute("Target")!);

    [Fact]
    public void The_unraid_template_runs_the_published_image_with_the_token_only_listener()
    {
        var template = Template();
        var compose = File.ReadAllText(Path.Combine(Root, "docker-compose.yml"));
        Assert.Equal(Regex.Match(compose, @"(?m)^\s+image: (\S+)").Groups[1].Value, template.Element("Repository")!.Value);
        Assert.Equal("bridge", template.Element("Network")!.Value);
        Assert.Equal("false", template.Element("Privileged")!.Value);

        var vars = Configs("Variable");
        Assert.Equal("http://0.0.0.0:7420", vars["MCP_LAN_LISTEN"].Value);
        Assert.Equal("http://0.0.0.0:5198", vars["MCP_SETUP_LISTEN"].Value);
        Assert.Equal("false", vars["UNIFI_ALLOW_WRITES"].Value);
        Assert.DoesNotContain("UNIFI_ALLOW_CONFIRM_FALLBACK", vars.Keys);
        // The form is for the LAN listener only: no connector, so no public address and nothing kept in /data.
        Assert.DoesNotContain("MCP_PUBLIC_BASE_URL", vars.Keys);
        Assert.Empty(Configs("Path"));
        Assert.Equal(["5198", "7420"], Configs("Port").Keys.Order(StringComparer.Ordinal));
        Assert.All(Configs("Port").Values, p => Assert.Equal((string)p.Attribute("Target")!, p.Value));
        Assert.All(vars.Keys, n => Assert.Contains(n, Settings.EnvironmentNames));
    }

    [Theory]
    [InlineData("UNIFI_API_KEY")]
    [InlineData("MCP_LAN_ACCESS_TOKEN")]
    public void The_unraid_form_masks_each_secret_and_ships_no_value_for_it(string name)
    {
        var secret = Configs("Variable")[name];
        Assert.Equal("true", (string?)secret.Attribute("Mask"));
        Assert.Equal("true", (string?)secret.Attribute("Required"));
        Assert.Equal("", (string?)secret.Attribute("Default"));
        Assert.Equal("", secret.Value);
    }

    [Fact]
    public void The_unraid_container_runs_read_only_with_its_socket_folders_in_memory()
    {
        var extra = Template().Element("ExtraParams")!.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("--read-only", extra);
        Assert.Contains("no-new-privileges", extra);
        var defaults = new Settings();
        foreach (var listen in new[] { defaults.Listen, defaults.PublicListen })
        {
            var folder = Path.GetDirectoryName(Listeners.UnixPath(listen))!.Replace('\\', '/');
            Assert.Contains(extra, e => e.StartsWith(folder + ":", StringComparison.Ordinal) && e.Contains("mode=0700"));
        }
        Assert.True(File.Exists(Path.Combine(Root, "unraid", "icon.png")));
        Assert.EndsWith("/unraid/icon.png", Template().Element("Icon")!.Value);
        Assert.EndsWith("/unraid/unifi-mcp.xml", Template().Element("TemplateURL")!.Value);
    }

    // ---- Tailscale Funnel -----------------------------------------------------------------------------------------------

    [Fact]
    public void The_funnel_compose_file_has_no_tunnel_container_and_publishes_only_the_setup_page_locally()
    {
        var funnel = File.ReadAllText(Path.Combine(Root, "docker-compose.funnel.yml"));
        var code = string.Join('\n', funnel.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        Assert.DoesNotContain("cloudflared", code);
        Assert.DoesNotContain("TUNNEL_TOKEN", code);
        Assert.Equal(["\"127.0.0.1:5198:5198\""], Regex.Matches(funnel, @"(?m)^\s+- (""[^""]*:\d+"")\s*$").Select(m => m.Groups[1].Value));
        Assert.Contains("- ./run-public:/run/unifi-mcp-public", funnel);
        Assert.Contains("read_only: true", funnel);
    }

    [Fact]
    public void The_readme_points_funnel_at_the_public_socket_only()
    {
        var guide = Guide2();
        var command = Regex.Match(guide, @"sudo tailscale funnel --bg (\S+)").Groups[1].Value;
        Assert.Equal("unix:$PWD/run-public/public.sock", command);
        Assert.Contains("Never at\n`run/mcp.sock`", guide);
        Assert.Contains("docs/adr/0001-no-domain-route-for-claude-ai.md", guide);
        Assert.True(File.Exists(Path.Combine(Root, "docs", "adr", "0001-no-domain-route-for-claude-ai.md")));
    }

    // ---- Guide 2's steps ------------------------------------------------------------------------------------------------

    private static string Guide2()
    {
        var readme = File.ReadAllText(Path.Combine(Root, "README.md")).ReplaceLineEndings("\n");
        var start = readme.IndexOf("\n### Guide 2:", StringComparison.Ordinal);
        var end = readme.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
        return readme[start..end];
    }

    [Fact]
    public void Guide_2_takes_the_number_of_steps_it_says()
    {
        var guide = Guide2();
        var steps = Regex.Matches(guide, @"(?m)^#### Step (\d+):").Select(m => int.Parse(m.Groups[1].Value)).ToList();
        Assert.Equal(Enumerable.Range(1, steps.Count), steps);
        var said = Regex.Match(guide, @"It takes (\d+) steps").Groups[1].Value;
        Assert.Equal(steps.Count.ToString(), said);
        Assert.Matches(@"this guide took \d+ up to version 0\.12", guide.ReplaceLineEndings(" ").Replace("\n", " "));
    }

    [GeneratedRegex(@"`([a-z]+(?:_[a-z]+)+)`")]
    private static partial Regex SnakeName();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "unifi-mcp.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
