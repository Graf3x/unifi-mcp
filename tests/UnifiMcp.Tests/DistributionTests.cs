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
