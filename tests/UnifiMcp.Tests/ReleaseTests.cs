using System.Diagnostics;
using System.Text.RegularExpressions;

namespace UnifiMcp.Tests;

/// <summary>
/// The release around the code: which runtime the images run, the gate an image passes before it is published, and the
/// operator docs for upgrades and for sharing one server. These read the repository's files; nothing here builds an image.
/// </summary>
public sealed partial class ReleaseTests
{
    private static readonly string Root = RepoRoot();
    private static readonly string[] Dockerfiles = ["Dockerfile", Path.Combine("deploy", "Dockerfile")];

    // ---- The runtime -------------------------------------------------------------------------------------------------

    [Fact]
    public void Both_dockerfiles_pin_the_same_exact_runtime_and_sdk()
    {
        var runtimes = Dockerfiles.Select(f => Pin(f, "aspnet")).ToList();
        var sdks = Dockerfiles.Select(f => Pin(f, "sdk")).ToList();
        Assert.All(runtimes.Concat(sdks), v => Assert.Matches(@"^\d+\.\d+\.\d+$", v));
        Assert.Single(runtimes.Distinct());
        Assert.Single(sdks.Distinct());
    }

    [Fact]
    public void Both_dockerfiles_pin_each_base_image_by_digest_and_agree()
    {
        // A tag can be pushed again; the digest cannot. Dependabot moves the tag and the digest together.
        foreach (var image in new[] { "sdk", "aspnet" })
        {
            var digests = Dockerfiles.Select(f => Digest(File.ReadAllText(Path.Combine(Root, f)), $@"^FROM\s+(?:--platform=\S+\s+)?mcr\.microsoft\.com/dotnet/{image}:\S+?"))
                .ToList();
            Assert.All(digests, d => Assert.True(d is not null, $"a Dockerfile pins dotnet/{image} by tag only: add @sha256:<digest>"));
            Assert.Single(digests.Distinct());
        }
    }

    [Fact]
    public void No_dockerfile_builds_with_an_unpinned_frontend()
    {
        // A "# syntax=" line makes BuildKit pull and run that image to translate the Dockerfile, so by tag alone it is
        // unreviewed code in every build. Without the line the builder uses its own frontend.
        var everywhere = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var files = Directory.EnumerateFiles(Root, "*Dockerfile*", everywhere)
            .Select(f => Path.GetRelativePath(Root, f))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj" or "node_modules" || p.StartsWith('.')))
            .ToList();
        Assert.All(Dockerfiles, f => Assert.Contains(f, files));
        foreach (var file in files)
            foreach (Match m in Regex.Matches(File.ReadAllText(Path.Combine(Root, file)), @"(?im)^\s*(?:#|//)\s*syntax\s*=\s*(\S+)"))
                Assert.True(Regex.IsMatch(m.Groups[1].Value, "@sha256:[0-9a-f]{64}$"),
                    $"{file} builds with the frontend {m.Groups[1].Value}: drop the syntax line, or add @sha256:<digest>");
    }

    [Fact]
    public void Both_compose_files_pin_the_same_cloudflared_by_tag_and_digest()
    {
        var pins = new[] { "docker-compose.yml", Path.Combine("deploy", "compose.yaml") }
            .Select(f => Regex.Match(File.ReadAllText(Path.Combine(Root, f)), @"(?m)^\s+image: (cloudflare/cloudflared:\d{4}\.\d+\.\d+@sha256:[0-9a-f]{64})\s*$"))
            .ToList();
        Assert.All(pins, m => Assert.True(m.Success, "cloudflared must be pinned as cloudflare/cloudflared:<version>@sha256:<digest>"));
        Assert.Single(pins.Select(m => m.Groups[1].Value).Distinct());
    }

    [Fact]
    public void Dependabot_moves_cloudflared_in_both_compose_folders()
    {
        // The docker ecosystem reads only Dockerfiles; images in compose files are the docker-compose ecosystem's.
        var compose = Assert.Single(DependabotUpdates(), u => u.Ecosystem == "docker-compose");
        Assert.Equal(["/", "/deploy"], YamlList(compose.Block, "directories").Order(StringComparer.Ordinal));
        Assert.Matches(@"(?m)^    groups:\s*$", compose.Block);
        // cloudflared's versions are dates, so a new year is a "major": it must not be ignored. The server's own image is
        // moved by tools/release.sh, not Dependabot.
        Assert.DoesNotContain("version-update:semver-major", compose.Block);
        Assert.Matches(@"dependency-name:\s*""?[^""\n]*unifi-mcp", compose.Block);
    }

    [Fact]
    public void The_image_runtime_is_not_older_than_the_aspnet_packages_the_server_is_built_and_tested_with()
    {
        var csproj = File.ReadAllText(Path.Combine(Root, "src", "UnifiMcp", "UnifiMcp.csproj"));
        var packages = PackageVersion().Matches(csproj).Select(m => Version.Parse(m.Groups[1].Value)).ToList();
        Assert.NotEmpty(packages);
        var newest = packages.Max()!;
        foreach (var file in Dockerfiles)
            Assert.True(Version.Parse(Pin(file, "aspnet")) >= newest,
                $"{file} runs ASP.NET Core {Pin(file, "aspnet")}, older than the {newest} packages in UnifiMcp.csproj.");
    }

    // ---- The image gate ----------------------------------------------------------------------------------------------

    [Fact]
    public void Every_image_check_starts_the_image_through_the_gate_on_amd64_and_arm64()
    {
        var check = Jobs()["image-check"];
        Assert.Contains("tools/image-gate.sh", check);
        Assert.Contains("linux/amd64", check);
        Assert.Contains("linux/arm64", check);
        Assert.Contains("ubuntu-24.04-arm", check); // arm64 runs natively, not under emulation
        Assert.Contains("load: true", check);
    }

    [Fact]
    public void A_release_is_tagged_only_after_the_gate_passed_on_the_pushed_digest()
    {
        var jobs = Jobs();
        // The build pushes by digest only: no tag a user could pull exists until the gate passes.
        var build = jobs.Single(j => j.Value.Contains("docker/build-push-action") && j.Value.Contains("push-by-digest=true"));
        Assert.DoesNotMatch(@"(?m)^\s+tags:", build.Value);
        Assert.Contains("digest", build.Value);

        var gate = jobs.Single(j => j.Key != "image-check" && j.Value.Contains("tools/image-gate.sh"));
        Assert.Contains(build.Key, Needs(gate.Value));
        Assert.Contains("@${{ needs." + build.Key + ".outputs.digest }}", gate.Value);
        Assert.Contains("linux/arm64", gate.Value);
        Assert.Contains("ubuntu-24.04-arm", gate.Value);

        var promote = jobs.Single(j => j.Value.Contains("imagetools create"));
        Assert.Contains(gate.Key, Needs(promote.Value));
        Assert.Contains(build.Key, Needs(promote.Value));
        Assert.All(jobs.Where(j => j.Key != promote.Key && j.Key != build.Key), j => Assert.DoesNotContain("packages: write", j.Value));
    }

    [Fact]
    public void The_gate_runs_the_image_as_compose_does_never_as_root()
    {
        var gate = File.ReadAllText(Path.Combine(Root, "tools", "image-gate.sh"));
        foreach (var flag in new[] { "--read-only", "--tmpfs /tmp", "--user \"$uid:$gid\"", "/data", "/run/unifi-mcp", "127.0.0.1:" })
            Assert.Contains(flag, gate);
        // The setup listener's isolation: what it refuses, and the socket check the public socket's move will extend.
        foreach (var path in new[] { "/mcp", "/healthz", "/oauth/jwks", "/connections", "/signin-code" })
            Assert.Contains($"setup_refuses {path}", gate);
        Assert.Contains("check_sockets", gate);
        Assert.Matches(@"uid.*= 0|uid.*-eq 0", gate);
    }

    [Fact]
    public void The_gate_mounts_each_socket_folder_where_the_server_binds_by_default()
    {
        var gate = File.ReadAllText(Path.Combine(Root, "tools", "image-gate.sh"));
        var defaults = new Settings();
        foreach (var listen in new[] { defaults.Listen, defaults.PublicListen! })
        {
            var folder = Path.GetDirectoryName(listen["unix:".Length..])!.Replace('\\', '/');
            Assert.Matches($@"-v ""\$\w+:{System.Text.RegularExpressions.Regex.Escape(folder)}""", gate);
        }
    }

    [Fact]
    public void The_gate_script_is_valid_bash()
    {
        if (Bash() is not { } bash) return; // no bash here (CI on Linux always has one)
        using var p = Process.Start(new ProcessStartInfo(bash, ["-n", Path.Combine(Root, "tools", "image-gate.sh").Replace('\\', '/')])
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, err);
    }

    [Fact]
    public void A_failed_command_in_a_check_fails_the_check_instead_of_reading_as_empty()
    {
        // Bash drops the exit status of a process substitution and, under pipefail, a grep -q that stops reading early
        // can fail its writer: either way a failed command reads as "nothing to report" and the check passes. Checks
        // capture each command's output in an assignment, which set -e checks, and compare only what they captured.
        foreach (var file in Workflows().Append(Path.Combine(Root, "tools", "image-gate.sh")))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, @"<\(([^)]*)\)"))
                Assert.Matches(@"^printf '%s\\n' ""\$\w+""$", m.Groups[1].Value);
            Assert.DoesNotMatch(@"\|\s*grep\s+-\w*q", text);
        }
    }

    // ---- Dependencies ------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_action_a_workflow_uses_is_pinned_to_a_commit()
    {
        // A tag can be moved to other code after it was reviewed; a commit cannot. The tag stays as a comment so a reader
        // and Dependabot know which release it is.
        var uses = Workflows()
            .SelectMany(w => Regex.Matches(File.ReadAllText(w), @"(?m)^\s*(?:-\s+)?uses:\s*(.+?)\s*$")
                .Select(m => (File: Path.GetFileName(w), Ref: m.Groups[1].Value)))
            .ToList();
        Assert.NotEmpty(uses);
        Assert.All(uses, u => Assert.True(u.Ref.StartsWith("./") || Regex.IsMatch(u.Ref, @"^[\w.-]+/[\w./-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+$"),
            $"{u.File} uses {u.Ref}: pin it to the release's full commit SHA with the tag as a comment, e.g. actions/checkout@<40-hex sha> # v4.4.0"));
    }

    [Fact]
    public void Dependabot_moves_both_dockerfiles_in_one_pull_request()
    {
        // One entry over both folders with one group: Dependabot raises a group's update across all its directories as a
        // single pull request, so the published image and the Fleet build never pin different .NET versions.
        var docker = Assert.Single(DependabotUpdates(), u => u.Ecosystem == "docker");
        var folders = Dockerfiles.Select(f => "/" + Path.GetDirectoryName(f)!.Replace('\\', '/')).Order();
        Assert.Equal(folders, YamlList(docker.Block, "directories").Order());
        Assert.DoesNotMatch(@"(?m)^\s+directory:", docker.Block);
        Assert.Matches(@"(?m)^    groups:\s*$", docker.Block);
        Assert.Contains("*", YamlList(docker.Block, "patterns"));
        Assert.DoesNotContain("group-by:", docker.Block); // one pull request per image, which splits the pair again
        // A new major is a new .NET (TargetFramework, setup-dotnet, both images): a change of its own, not a weekly bump.
        Assert.Contains("version-update:semver-major", docker.Block);
    }

    [Fact]
    public void Dependabot_watches_every_project_and_the_workflows()
    {
        var updates = DependabotUpdates();
        var nuget = Assert.Single(updates, u => u.Ecosystem == "nuget");
        var projects = Regex.Matches(File.ReadAllText(Path.Combine(Root, "unifi-mcp.slnx")), @"<Project Path=""([^""]+)/[^/""]+\.csproj""")
            .Select(m => "/" + m.Groups[1].Value).Order();
        Assert.Equal(projects, YamlList(nuget.Block, "directories").Order());
        var actions = Assert.Single(updates, u => u.Ecosystem == "github-actions");
        Assert.Matches(@"(?m)^    directory:\s*""?/""?\s*$", actions.Block);
    }

    [Fact]
    public void A_workflow_audits_every_package_weekly_and_reads_the_report_not_the_exit_status()
    {
        var audit = File.ReadAllText(Assert.Single(Workflows(), w => File.ReadAllText(w).Contains("--vulnerable")));
        foreach (var trigger in new[] { "schedule:", "workflow_dispatch:", "pull_request:", "push:" })
            Assert.Contains(trigger, audit);
        Assert.Contains("--include-transitive", audit);
        // The listing exits 0 when it finds vulnerable packages, and after a failed restore it reports nothing at all.
        Assert.Contains("dotnet restore unifi-mcp.slnx", audit);
        Assert.Contains("--no-restore --format json", audit);
        Assert.Contains(".problems", audit);
        Assert.Contains(".vulnerabilities", audit);
    }

    [Fact]
    public void A_new_advisory_never_breaks_a_build()
    {
        // The Fleet deploy builds from source: an advisory published overnight must show in the audit, not stop a deploy.
        var projects = Regex.Matches(File.ReadAllText(Path.Combine(Root, "unifi-mcp.slnx")), @"<Project Path=""([^""]+)""")
            .Select(m => Path.Combine(Root, m.Groups[1].Value)).ToList();
        Assert.NotEmpty(projects);
        // Directory.Build.* anywhere from the root down to a project applies to it.
        var folders = projects.SelectMany(p => Ancestors(Path.GetDirectoryName(p)!)).Distinct();
        var props = folders.SelectMany(d => new[] { "Directory.Build.props", "Directory.Build.targets" }.Select(n => Path.Combine(d, n))).Where(File.Exists);
        foreach (var file in projects.Concat(props))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotMatch(@"<TreatWarningsAsErrors>\s*true", text);
            Assert.DoesNotMatch(@"<WarningsAsErrors>[^<]*NU19", text);
        }

        static IEnumerable<string> Ancestors(string dir)
        {
            for (var d = new DirectoryInfo(dir); d is not null && d.FullName.Length >= Root.Length; d = d.Parent) yield return d.FullName;
        }
    }

    // ---- deploy/SHA256SUMS -------------------------------------------------------------------------------------------

    /// <summary>The test job's steps, each as its text from its "- " line to the next.</summary>
    private static List<string> Steps(string job) =>
        Regex.Split(job, @"(?m)^(?=      - )").Where(s => s.StartsWith("      - ", StringComparison.Ordinal)).ToList();

    [Fact]
    public void Every_pull_request_checks_the_sums_list_only_the_tracked_sources()
    {
        // Fleet deploys only release commits, so a NuGet update (which changes UnifiMcp.csproj) may leave the hashes stale
        // until the release; what it may not do is add or drop a file the Fleet build would then skip.
        var test = Jobs()["test"];
        var list = Assert.Single(Steps(test), s => s.Contains("git ls-files src/UnifiMcp openapi/network") && s.Contains("deploy/SHA256SUMS"));
        Assert.DoesNotMatch(@"(?m)^        if:", list);
        Assert.DoesNotContain("sha256sum -c", list);
        Assert.Contains("diff <(printf '%s\\n' \"$tracked\") <(printf '%s\\n' \"$listed\")", list);
    }

    [Fact]
    public void The_full_hash_check_runs_on_release_commits_only()
    {
        var steps = Steps(Jobs()["test"]);
        var full = Assert.Single(steps, s => s.Contains("sha256sum -c"));
        Assert.Matches(@"(?m)^        if: \$\{\{ steps\.release\.outputs\.full == 'true' \}\}\s*$", full);
        var decide = Assert.Single(steps, s => s.Contains("id: release"));
        Assert.True(steps.IndexOf(decide) < steps.IndexOf(full));
        // A release pull request, a push to main that touches deploy/, and a tag.
        Assert.Contains("chore:\\ v", decide);
        Assert.Contains("refs/tags/v", decide);
        Assert.Contains("refs/heads/main", decide);
        Assert.Contains("-- deploy/", decide);
        // A push's before commit must be in the clone for the diff.
        Assert.Contains("fetch-depth: 0", steps[0]);
    }

    [Fact]
    public void Dependabot_s_header_describes_the_release_commit_route()
    {
        var header = string.Join('\n', File.ReadLines(Path.Combine(Root, ".github", "dependabot.yml")).TakeWhile(l => l.StartsWith('#')));
        Assert.Contains("release commits", header);
        Assert.Contains("tools/release.sh", header);
        Assert.DoesNotContain("fails CI until", header);
    }

    // ---- The bundled API documents ----------------------------------------------------------------------------------

    [Fact]
    public void Every_build_embeds_the_bundled_documents_and_the_fleet_build_does_not_download_them()
    {
        var csproj = File.ReadAllText(Path.Combine(Root, "src", "UnifiMcp", "UnifiMcp.csproj"));
        Assert.Contains(@"<EmbeddedResource Include=""..\..\openapi\network\*.json"" LogicalName=""openapi/network/%(Filename)%(Extension)"" />", csproj);
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.json", csproj); // no document named on its own

        // The Fleet build gets the documents in its context, checked by SHA256SUMS. Its publish still restores NuGet
        // packages, which the sums do not cover, and its header must say so.
        var fleet = File.ReadAllText(Path.Combine(Root, "deploy", "Dockerfile"));
        foreach (var never in new[] { "curl", "wget", "http://", "https://" }) Assert.DoesNotContain(never, fleet);
        Assert.Contains("RUN sha256sum -c SHA256SUMS", fleet);
        Assert.DoesNotContain("downloads nothing", fleet);
        Assert.Contains("nuget.org", fleet);
        var sums = File.ReadAllLines(Path.Combine(Root, "deploy", "SHA256SUMS"))
            .Select(l => l.Split(" *", 2)).ToDictionary(p => p[1], p => p[0], StringComparer.Ordinal);
        var manifest = BundledDocuments.Embedded.Manifest;
        foreach (var document in manifest.Documents)
            Assert.Equal(document.Sha256, sums[$"openapi/network/{document.Version}.json"]);
        Assert.True(sums.ContainsKey("openapi/network/manifest.json"));

        // The published image copies the folder whole.
        Assert.Contains("COPY openapi/ openapi/", File.ReadAllText(Path.Combine(Root, "Dockerfile")));
        // The documents keep upstream's exact bytes in every checkout.
        Assert.Contains("openapi/network/*.json -text", File.ReadAllText(Path.Combine(Root, ".gitattributes")));
    }

    [Fact]
    public void The_readme_states_the_bundled_range_the_default_and_the_operation_counts()
    {
        var bundle = BundledDocuments.Embedded;
        var (oldest, newest, count) = (bundle.Documents[0].Version, bundle.Documents[^1].Version, bundle.Documents.Count);
        var readme = File.ReadAllText(Path.Combine(Root, "README.md")).ReplaceLineEndings(" ");
        // The opening and the versions FAQ.
        var ranges = Regex.Matches(readme, @"(\d+) API documents, (\d+\.\d+\.\d+) to (\d+\.\d+\.\d+)").ToList();
        Assert.Equal(2, ranges.Count);
        Assert.All(ranges, m => Assert.Equal($"{count} {oldest} {newest}", $"{m.Groups[1].Value} {m.Groups[2].Value} {m.Groups[3].Value}"));
        var defaults = Regex.Matches(readme, @"the newest official one, (\d+\.\d+\.\d+)").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(defaults);
        Assert.All(defaults, v => Assert.Equal(bundle.Default.Version, v));

        // "Up to N operations", and the default document's reads and writes.
        var catalog = bundle.Catalog(bundle.Default);
        var most = bundle.Documents.Max(d => bundle.Catalog(d).Operations.Count);
        Assert.Contains($"up to {most} operations", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"{catalog.Operations.Count(o => !o.IsWrite)} reads", readme);
        Assert.Contains($"{catalog.Operations.Count(o => o.IsWrite)} writes", readme);
    }

    [Fact]
    public void The_manifest_credits_the_community_mirror_and_pins_every_copy_to_a_commit()
    {
        var community = BundledDocuments.Embedded.Documents.Where(d => !d.IsOfficial).ToList();
        Assert.Equal(6, community.Count);
        Assert.All(community, d => Assert.Matches("^https://raw\\.githubusercontent\\.com/beezly/unifi-apis/[0-9a-f]{40}/unifi-network/", d.Url));
        Assert.Contains("beezly/unifi-apis", File.ReadAllText(Path.Combine(Root, "README.md")));
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    // ---- The release version ------------------------------------------------------------------------------------------

    private static string ReleaseVersion() =>
        Regex.Match(File.ReadAllText(Path.Combine(Root, "src", "UnifiMcp", "UnifiMcp.csproj")), "<Version>([^<]+)</Version>").Groups[1].Value;

    /// <summary>Every place a release names its version. The csproj is the one source; the rest must agree with it.</summary>
    private static Dictionary<string, string?> VersionsNamed(string root)
    {
        string Read(params string[] path) => File.ReadAllText(Path.Combine([root, .. path]));
        string? One(string text, string pattern) => Regex.Match(text, pattern) is { Success: true } m ? m.Groups[1].Value : null;
        var server = System.Text.Json.JsonDocument.Parse(Read("server.json")).RootElement;
        var identifier = server.GetProperty("packages")[0].GetProperty("identifier").GetString()!;
        var named = new Dictionary<string, string?>
        {
            ["src/UnifiMcp/UnifiMcp.csproj <Version>"] = One(Read("src", "UnifiMcp", "UnifiMcp.csproj"), "<Version>([^<]+)</Version>"),
            ["deploy/compose.yaml image tag"] = One(Read("deploy", "compose.yaml"), @"(?m)^\s+image: unifi-mcp:(\S+)\s*$"),
            ["CHANGELOG.md newest release heading"] = One(Read("CHANGELOG.md"), @"(?m)^## (\d\S*)\s*$"),
            ["server.json version"] = server.GetProperty("version").GetString(),
            ["server.json package tag"] = identifier[(identifier.LastIndexOf(':') + 1)..],
            ["Dockerfile org.opencontainers.image.version label"] = One(Read("Dockerfile"), @"(?m)^LABEL org\.opencontainers\.image\.version=""([^""]+)""\s*$"),
        };
        foreach (var plugin in PluginManifests(root))
            named[$"{Path.GetRelativePath(root, plugin).Replace('\\', '/')} version"] =
                System.Text.Json.JsonDocument.Parse(File.ReadAllText(plugin)).RootElement.GetProperty("version").GetString();
        return named;
    }

    /// <summary>
    /// Each plugin's two manifests, plugins/&lt;name&gt;/.claude-plugin/plugin.json for Claude Code and
    /// plugins/&lt;name&gt;/.codex-plugin/plugin.json for Codex.
    /// </summary>
    internal static IEnumerable<string> PluginManifests(string root) =>
        Directory.GetDirectories(Path.Combine(root, "plugins")).Order(StringComparer.Ordinal)
            .SelectMany(d => new[] { Path.Combine(d, ".claude-plugin", "plugin.json"), Path.Combine(d, ".codex-plugin", "plugin.json") });

    [Fact]
    public void Every_place_that_names_the_release_version_agrees()
    {
        var named = VersionsNamed(Root);
        var version = named["src/UnifiMcp/UnifiMcp.csproj <Version>"];
        Assert.Matches(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$", version);
        Assert.All(named, n => Assert.True(n.Value == version, $"{n.Key} says {n.Value ?? "nothing"}, the csproj {version}. tools/release.sh moves them together."));
    }

    [Fact]
    public void The_release_script_is_valid_bash_and_regenerates_the_sums_as_contributing_says()
    {
        var script = File.ReadAllText(Path.Combine(Root, "tools", "release.sh"));
        var contributing = File.ReadAllText(Path.Combine(Root, "CONTRIBUTING.md"));
        var command = Regex.Match(contributing, @"`(sha256sum -b \$\(git ls-files src/UnifiMcp openapi/network \| LC_ALL=C sort\) > deploy/SHA256SUMS)`").Groups[1].Value;
        Assert.NotEmpty(command);
        Assert.Contains(command, script);
        // It prepares a branch for the owner to push: it never pushes, tags or releases itself.
        foreach (var never in new[] { "git push", "git tag", "gh release", "gh pr" })
            Assert.DoesNotContain(never, script);
        if (Bash() is not { } bash) return;
        var (code, _, err) = Run(bash, Root, "-n", Path.Combine(Root, "tools", "release.sh").Replace('\\', '/'));
        Assert.True(code == 0, err);
    }

    [Fact]
    public void The_release_script_moves_every_version_and_commits_it_on_a_branch_of_its_own()
    {
        if (Bash() is not { } bash) return; // CI on Linux always has one
        using var repo = ReleaseRepo.Create();
        File.WriteAllText(Path.Combine(repo.Dir, "CHANGELOG.md"), Changelog(unreleased: "### Fixed\n\n- A fix.\n"));
        repo.Commit();

        var (code, output, err) = Run(bash, repo.Dir, "tools/release.sh", "9.8.7");
        Assert.True(code == 0, err + output);

        Assert.All(VersionsNamed(repo.Dir), n => Assert.Equal("9.8.7", n.Value));
        var changelog = File.ReadAllText(Path.Combine(repo.Dir, "CHANGELOG.md")).Replace("\r\n", "\n");
        Assert.Contains("## Unreleased\n\n## 9.8.7\n\n### Fixed\n\n- A fix.\n\n## 9.8.6\n", changelog); // a patch with only fixes is fine
        Assert.Equal("release/v9.8.7", repo.Git("rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal("chore: v9.8.7", repo.Git("log", "-1", "--format=%s"));
        Assert.Empty(repo.Git("status", "--porcelain"));
        // The sums it wrote are the files it committed.
        var sums = File.ReadAllLines(Path.Combine(repo.Dir, "deploy", "SHA256SUMS"));
        var csproj = Assert.Single(sums, l => l.EndsWith(" *src/UnifiMcp/UnifiMcp.csproj", StringComparison.Ordinal));
        Assert.StartsWith(Sha256(File.ReadAllBytes(Path.Combine(repo.Dir, "src", "UnifiMcp", "UnifiMcp.csproj"))) + " ", csproj);
    }

    [Theory]
    [InlineData("", "9.8.7", "Unreleased")]         // nothing to release
    [InlineData("### Fixed\n\n", "9.8.7", "Unreleased")] // a heading with no entries is still empty
    [InlineData("### Fixed\n\n- A fix.\n", "9.8.6", "9.8.6")] // already released
    [InlineData("### Fixed\n\n- A fix.\n", "9.8", "version")]
    public void The_release_script_refuses_what_is_not_a_release(string unreleased, string version, string named)
    {
        if (Bash() is not { } bash) return;
        using var repo = ReleaseRepo.Create();
        File.WriteAllText(Path.Combine(repo.Dir, "CHANGELOG.md"), Changelog(unreleased));
        repo.Commit();
        var head = repo.Git("rev-parse", "HEAD");

        var (code, output, err) = Run(bash, repo.Dir, "tools/release.sh", version);
        Assert.NotEqual(0, code);
        Assert.Contains(named, err + output);
        Assert.Equal(head, repo.Git("rev-parse", "HEAD"));
        Assert.Empty(repo.Git("status", "--porcelain"));
    }

    [Fact]
    public void The_release_script_refuses_an_existing_release_branch_before_changing_anything()
    {
        if (Bash() is not { } bash) return;
        using var repo = ReleaseRepo.Create();
        File.WriteAllText(Path.Combine(repo.Dir, "CHANGELOG.md"), Changelog("### Fixed\n\n- A fix.\n"));
        repo.Commit();
        repo.Git("branch", "release/v9.8.7"); // left over from an abandoned preparation
        var head = repo.Git("rev-parse", "HEAD");

        var (code, output, err) = Run(bash, repo.Dir, "tools/release.sh", "9.8.7");
        Assert.NotEqual(0, code);
        Assert.Contains("release/v9.8.7", err + output);
        Assert.Equal("main", repo.Git("rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal(head, repo.Git("rev-parse", "HEAD"));
        Assert.Empty(repo.Git("status", "--porcelain"));
    }

    [Fact]
    public void A_release_script_that_stops_partway_says_how_to_start_again()
    {
        if (Bash() is not { } bash) return;
        using var repo = ReleaseRepo.Create();
        File.WriteAllText(Path.Combine(repo.Dir, "CHANGELOG.md"), Changelog("### Fixed\n\n- A fix.\n"));
        repo.Commit();
        var hooks = Path.Combine(repo.Dir, ".git", "hooks");
        Directory.CreateDirectory(hooks);
        var hook = Path.Combine(hooks, "pre-commit");
        File.WriteAllText(hook, "#!/bin/sh\nexit 1\n"); // the last step, git commit, fails
        // Git runs a hook only when it is executable, which a new file is not outside Windows.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        repo.Git("config", "core.hooksPath", ".git/hooks");

        var (code, output, err) = Run(bash, repo.Dir, "tools/release.sh", "9.8.7");
        Assert.NotEqual(0, code);
        Assert.Contains("git switch -q main && git branch -D release/v9.8.7", err + output);
    }

    private static string Changelog(string unreleased) =>
        $"# Changelog\n\nIntro.\n\n## Unreleased\n\n{unreleased}\n## 9.8.6\n\n### Added\n\n- Something.\n";

    /// <summary>A throwaway git repository holding the files a release touches, at version 9.8.6.</summary>
    private sealed class ReleaseRepo : IDisposable
    {
        public required string Dir { get; init; }

        public static ReleaseRepo Create()
        {
            var dir = Path.Combine(Path.GetTempPath(), "unifi-mcp-release-" + Guid.NewGuid().ToString("N"));
            foreach (var file in new[] { "Dockerfile", "server.json", "CONTRIBUTING.md", Path.Combine("tools", "release.sh"), Path.Combine("deploy", "compose.yaml") }
                         .Concat(PluginManifests(Root).Select(f => Path.GetRelativePath(Root, f)))
                         .Concat(Directory.GetFiles(Path.Combine(Root, "src", "UnifiMcp"), "*", SearchOption.AllDirectories)
                             .Select(f => Path.GetRelativePath(Root, f))
                             .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))))
            {
                var to = Path.Combine(dir, file);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(Path.Combine(Root, file), to);
            }
            var repo = new ReleaseRepo { Dir = dir };
            // Start from a known version everywhere, so the test does not depend on the current release.
            var current = ReleaseVersion();
            foreach (var file in new[] { "Dockerfile", "server.json", Path.Combine("deploy", "compose.yaml"), Path.Combine("src", "UnifiMcp", "UnifiMcp.csproj") }
                         .Concat(PluginManifests(Root).Select(f => Path.GetRelativePath(Root, f))))
            {
                var path = Path.Combine(dir, file);
                File.WriteAllText(path, File.ReadAllText(path).Replace(current, "9.8.6"));
            }
            Directory.CreateDirectory(Path.Combine(dir, "deploy"));
            File.WriteAllText(Path.Combine(dir, "deploy", "SHA256SUMS"), "");
            repo.Git("init", "-q", "-b", "main");
            repo.Git("config", "user.name", "Release Test");
            repo.Git("config", "user.email", "release@example.test");
            repo.Git("config", "core.autocrlf", "false");
            File.WriteAllText(Path.Combine(dir, ".gitattributes"), "* text=auto eol=lf\n");
            return repo;
        }

        public void Commit()
        {
            Git("add", "-A");
            Git("commit", "-q", "-m", "start");
        }

        public string Git(params string[] args)
        {
            var (code, output, err) = Run("git", Dir, args);
            Assert.True(code == 0, $"git {string.Join(' ', args)}: {err}");
            return output.Trim();
        }

        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(Dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(Dir, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static (int Code, string Output, string Error) Run(string file, string dir, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output.Result, error);
    }

    // ---- The MCP Registry listing --------------------------------------------------------------------------------------

    private static System.Text.Json.JsonElement ServerJson() =>
        System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "server.json"))).RootElement;

    [Fact]
    public void The_image_label_names_the_registry_entry_byte_for_byte()
    {
        // The registry pulls the image and checks this label against server.json's name before it lists the package.
        var name = ServerJson().GetProperty("name").GetString()!;
        Assert.Equal("io.github.Graf3x/unifi-mcp", name);
        var dockerfile = File.ReadAllText(Path.Combine(Root, "Dockerfile"));
        var label = Regex.Match(dockerfile, @"(?m)^LABEL io\.modelcontextprotocol\.server\.name=""([^""]*)""\s*$");
        Assert.True(label.Success, "Dockerfile has no io.modelcontextprotocol.server.name label");
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(name), System.Text.Encoding.UTF8.GetBytes(label.Groups[1].Value));
    }

    [Fact]
    public void The_registry_entry_follows_the_current_schema()
    {
        var server = ServerJson();
        Assert.Equal("https://static.modelcontextprotocol.io/schemas/2025-12-11/server.schema.json", server.GetProperty("$schema").GetString());
        Assert.Matches(@"^[a-zA-Z0-9.-]+/[a-zA-Z0-9._-]+$", server.GetProperty("name").GetString());
        Assert.InRange(server.GetProperty("description").GetString()!.Length, 1, 100);
        var package = Assert.Single(server.GetProperty("packages").EnumerateArray());
        Assert.Equal("oci", package.GetProperty("registryType").GetString());
        Assert.Equal($"ghcr.io/graf3x/unifi-mcp:{ReleaseVersion()}", package.GetProperty("identifier").GetString());
        Assert.False(package.TryGetProperty("version", out _)); // an OCI package carries its tag in the identifier
        var transport = package.GetProperty("transport");
        Assert.Equal("streamable-http", transport.GetProperty("type").GetString());
        Assert.Equal("http://localhost:7420/mcp", transport.GetProperty("url").GetString());
        var auth = Assert.Single(transport.GetProperty("headers").EnumerateArray());
        Assert.Equal("Authorization", auth.GetProperty("name").GetString());
        Assert.True(auth.GetProperty("isSecret").GetBoolean());
        // A client fills {NAME} in a header's value from that header's own variables, not from the environment.
        var placeholders = Regex.Matches(auth.GetProperty("value").GetString()!, @"\{(\w+)\}").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["MCP_LAN_ACCESS_TOKEN"], placeholders);
        var variable = auth.GetProperty("variables").GetProperty("MCP_LAN_ACCESS_TOKEN");
        Assert.True(variable.GetProperty("isSecret").GetBoolean());
        Assert.True(variable.GetProperty("isRequired").GetBoolean());

        var env = package.GetProperty("environmentVariables").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        Assert.Equal(["MCP_LAN_ACCESS_TOKEN", "MCP_LAN_LISTEN", "UNIFI_API_KEY", "UNIFI_CERT_SHA256", "UNIFI_URL"], env.Keys.Order(StringComparer.Ordinal));
        Assert.All(env.Keys, n => Assert.Contains(n, Settings.EnvironmentNames));
        foreach (var secret in new[] { "UNIFI_API_KEY", "MCP_LAN_ACCESS_TOKEN" })
            Assert.True(env[secret].TryGetProperty("isSecret", out var s) && s.GetBoolean(), $"{secret} must be marked secret");
        // The listener inside the container and the published port are the same port.
        Assert.Equal("http://0.0.0.0:7420", env["MCP_LAN_LISTEN"].GetProperty("value").GetString());
    }

    [Fact]
    public void The_registry_entry_never_publishes_the_port_beyond_loopback()
    {
        // The LAN listener is plain HTTP with full access to the tools: a one-line install must not put it on the network.
        var package = ServerJson().GetProperty("packages")[0];
        var args = package.GetProperty("runtimeArguments").EnumerateArray().ToList();
        var published = args.Where(a => a.GetProperty("name").GetString() is "-p" or "--publish").Select(a => a.GetProperty("value").GetString()!).ToList();
        Assert.NotEmpty(published);
        Assert.All(published, p => Assert.Matches(@"^(127\.0\.0\.1|\[::1\]):\d+:\d+$", p));
        Assert.Contains("127.0.0.1:7420:7420", published);
        // Nor any other way to the network: no host networking, no publish-all, no unnamed -p in a value.
        var all = string.Join(' ', args.Select(a => a.GetRawText()));
        foreach (var flag in new[] { "--network", "--net", "-P", "--publish-all" })
            Assert.DoesNotContain($"\"{flag}\"", all);
        Assert.DoesNotContain("0.0.0.0:7420:", all);
        Assert.DoesNotContain("\"7420:7420\"", all);
        Assert.False(ServerJson().TryGetProperty("remotes", out _), "the owner chose no templated remote");
    }

    [Fact]
    public void Every_image_also_starts_as_the_registry_listing_runs_it()
    {
        // server.json runs the image with a plain docker run: its own user, no mounts. The image must start like that.
        var jobs = Jobs();
        foreach (var job in new[] { jobs["image-check"], jobs.Single(j => j.Key != "image-check" && j.Value.Contains("tools/image-gate.sh")).Value })
            Assert.Contains("tools/registry-gate.sh", job);
        var gate = File.ReadAllText(Path.Combine(Root, "tools", "registry-gate.sh"));
        Assert.DoesNotContain(" -v ", gate);
        Assert.DoesNotContain("--user", gate);
        Assert.Contains("server.json", gate); // the port and listener come from the listing itself
        Assert.Contains("-p \"127.0.0.1:", gate);
        Assert.Contains(".transport.headers[]", gate); // the Authorization header as the listing writes it
        Assert.Equal(2, Regex.Matches(gate, @"curl -s --max-time \d+ ").Count); // a probe that hangs fails instead
        Assert.DoesNotMatch(@"curl [^\n]*\|\| true", gate); // and its exit status counts, not only the status line
        var dockerfile = File.ReadAllText(Path.Combine(Root, "Dockerfile"));
        var defaults = new Settings();
        foreach (var folder in new[] { Path.GetDirectoryName(defaults.Listen["unix:".Length..])!, Path.GetDirectoryName(defaults.PublicListen!["unix:".Length..])!, "/data" })
            Assert.Matches($@"(?m)^RUN mkdir -p [^\n]*{Regex.Escape(folder.Replace('\\', '/'))}(\s|$)", dockerfile);
        Assert.Contains("chown \"$APP_UID\"", dockerfile);
        if (Bash() is not { } bash) return;
        var (code, _, err) = Run(bash, Root, "-n", Path.Combine(Root, "tools", "registry-gate.sh").Replace('\\', '/'));
        Assert.True(code == 0, err);
    }

    // ---- Release jobs: GitHub release, signed SBOM and provenance, registry ---------------------------------------------

    [Fact]
    public void The_github_release_runs_after_promote_with_contents_write_only()
    {
        var job = Jobs().Single(j => j.Value.Contains("gh release create"));
        Assert.Contains("promote", Needs(job.Value));
        Assert.Equal(["contents: write"], Permissions(job.Value));
        Assert.Contains("CHANGELOG.md", job.Value);
        Assert.Contains("--prerelease", job.Value); // a hyphenated version
        Assert.Contains("*-*", job.Value);
    }

    [Fact]
    public void Attestations_run_only_in_promote_before_any_tag_and_only_on_the_gated_digest()
    {
        var jobs = Jobs();
        var promote = jobs.Single(j => j.Value.Contains("imagetools create"));
        Assert.All(jobs.Where(j => j.Key != promote.Key), j =>
        {
            Assert.DoesNotContain("actions/attest", j.Value);
            Assert.DoesNotContain("sbom-action", j.Value);
            Assert.DoesNotContain("attestations: write", j.Value);
        });
        var text = promote.Value;
        // A failed SBOM or attestation must stop the release while the digest has no tag, so no tag a user can pull ever
        // names an unattested image. The tag check comes last.
        var create = text.IndexOf("docker buildx imagetools create", StringComparison.Ordinal);
        var check = text.IndexOf("--format '{{json .Manifest}}'", StringComparison.Ordinal);
        Assert.True(create >= 0 && check > create, "promote must check the tag's index digest after imagetools create");
        Assert.Contains("needs.image.outputs.digest", text[create..check]);
        var sbom = text.IndexOf("anchore/sbom-action@", StringComparison.Ordinal);
        var attests = Regex.Matches(text, @"actions/attest@").Select(m => m.Index).ToList();
        Assert.True(sbom >= 0 && sbom < create, "the SBOM is made before the digest gets a tag");
        Assert.Equal(2, attests.Count); // provenance, and the SBOM
        Assert.All(attests, i => Assert.True(i < create, "attestation runs before the digest gets a tag"));
        Assert.True(attests[1] > sbom, "the SBOM is made before it is attested");
        Assert.Contains("--format '{{json .Manifest}}'", Steps(text)[^1]);
        Assert.Equal(2, Regex.Matches(text, @"(?m)^\s+subject-digest: \$\{\{ needs\.image\.outputs\.digest \}\}\s*$").Count);
        Assert.DoesNotMatch(@"subject-digest: (?!\$\{\{ needs\.image\.outputs\.digest \}\})", text);
        Assert.Contains("image: ${{ env.IMAGE }}@${{ needs.image.outputs.digest }}", text);
        Assert.Contains("sbom-path:", text);
        Assert.Contains("push-to-registry: false", text);
        Assert.Equal(["artifact-metadata: write", "attestations: write", "contents: read", "id-token: write", "packages: write"], Permissions(text).Order());
    }

    [Fact]
    public void The_registry_listing_publishes_after_promote_with_a_verified_publisher()
    {
        var job = Jobs().Single(j => j.Value.Contains("mcp-publisher publish"));
        Assert.Contains("promote", Needs(job.Value));
        Assert.Equal(["contents: read", "id-token: write"], Permissions(job.Value).Order());
        Assert.Contains("sigstore/cosign-installer@", job.Value);
        Assert.Contains("tools/mcp-publisher.sh", job.Value);
        Assert.True(job.Value.IndexOf("login github-oidc", StringComparison.Ordinal) is var login && login > 0
                    && login < job.Value.IndexOf("mcp-publisher publish", StringComparison.Ordinal));
        var installer = File.ReadAllText(Path.Combine(Root, "tools", "mcp-publisher.sh"));
        Assert.Contains("cosign verify-blob", installer);
        Assert.Contains("sha256sum -c", installer);
        Assert.Matches(@"(?m)^version=v\d+\.\d+\.\d+$", installer); // pinned, never latest
        Assert.Contains("--certificate-identity \"https://github.com/modelcontextprotocol/registry/.github/workflows/release.yml@refs/tags/$version\"", installer);
        Assert.Contains("--certificate-oidc-issuer https://token.actions.githubusercontent.com", installer);
    }

    [Fact]
    public void Only_the_release_jobs_get_a_token_that_writes_or_signs()
    {
        foreach (var (name, text) in Jobs())
        {
            var writes = Permissions(text).Where(p => p.EndsWith(": write", StringComparison.Ordinal)).ToList();
            if (writes.Count == 0) continue;
            Assert.True(Needs(text).Contains("promote") || name is "image" or "promote", $"{name} asks for {string.Join(", ", writes)}");
        }
    }

    [Fact]
    public void The_docs_show_how_to_verify_both_attestations()
    {
        // A tag can be republished between the check and the pull, so the docs resolve it to a digest once, verify that
        // digest, and run that same digest.
        const string Resolve = "docker buildx imagetools inspect ghcr.io/graf3x/unifi-mcp:<version> --format '{{.Manifest.Digest}}'";
        const string Provenance = "gh attestation verify \"oci://ghcr.io/graf3x/unifi-mcp@$digest\"";
        const string Sbom = "--predicate-type https://spdx.dev/Document/v2.3";
        foreach (var text in new[] { File.ReadAllText(Path.Combine(Root, "SECURITY.md")), System.Net.WebUtility.HtmlDecode(PartText("updating")) })
        {
            Assert.Contains(Resolve, text);
            Assert.Equal(2, Regex.Matches(text, Regex.Escape(Provenance + " -R Graf3x/unifi-mcp")).Count);
            Assert.Contains(Sbom, text);
            // -R alone accepts any attestation from this repository: both also pin the release workflow and the tag.
            Assert.Equal(2, Regex.Matches(text, @"--signer-workflow Graf3x/unifi-mcp/\.github/workflows/image\.yml --source-ref refs/tags/v<version>").Count);
            Assert.Matches(@"set `?image:`? to `?ghcr\.io/graf3x/unifi-mcp@<digest>", text); // run the digest you verified
            // Each step runs only after the one before passed, so a digest is printed only once both checks pass.
            Assert.Contains(Resolve + ") &&\n", text);
            Assert.Single(Regex.Matches(text, @"--source-ref refs/tags/v<version> &&\n"));
            Assert.Contains(Sbom + " &&\necho \"Verified: $digest\"", text);
            // A pinned digest never moves, so every upgrade repeats the check and sets image: before pulling.
            Assert.Contains("repeat these\nsteps for each new release", text.Replace("\r\n", "\n"));
        }
    }

    /// <summary>A job's permissions, one "name: level" each.</summary>
    private static List<string> Permissions(string job)
    {
        var m = Regex.Match(job, @"(?m)^    permissions:[ ]*\n((?:      (?:[\w-]+: \w+|\#.*)[ ]*(?:\n|$))+)");
        return m.Success ? Regex.Matches(m.Groups[1].Value, @"(?m)^ +([\w-]+: \w+)[ ]*$").Select(x => x.Groups[1].Value).ToList() : [];
    }

    // ---- Operator docs -----------------------------------------------------------------------------------------------

    private static readonly SetupGuide Guide = new(File.ReadAllText(Path.Combine(Root, "README.md")), new Settings());

    private static string PartText(string id) =>
        Regex.Replace(Guide.Parts.SingleOrDefault(p => p.Id == id)?.Html ?? throw new Xunit.Sdk.XunitException($"no setup part #{id}"), "<[^>]+>", "");

    [Fact]
    public void The_upgrade_path_backs_up_state_and_keeps_the_digest_for_rollback()
    {
        var backup = PartText("backup-and-rollback");
        foreach (var needed in new[] { "oauth.db", "oauth.db-wal", "keys", "UNIFI_MCP_DATA_KEY", "docker compose stop", "RepoDigests", "@sha256:", "chmod 700" })
            Assert.Contains(needed, backup);
        Assert.Contains("href=\"#backup-and-rollback\"", Guide.Parts.Single(p => p.Id == "updating").Html);
    }

    [Fact]
    public void The_shared_server_trust_model_sits_next_to_the_setup_guides()
    {
        var sharing = PartText("sharing-one-server");
        foreach (var needed in new[] { "UNIFI_SITE", "siteId", "MCP_ACCESS_TOKEN", "MCP_LAN_ACCESS_TOKEN", "MCP_ALLOWED_LOGINS",
                     "MCP_ALLOWED_GOOGLE_EMAILS", "Disconnect", "UnifiMcp.Audit", "separate instance" })
            Assert.Contains(needed, sharing);
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------------

    private static string Pin(string dockerfile, string image)
    {
        var text = File.ReadAllText(Path.Combine(Root, dockerfile));
        var m = Regex.Match(text, $@"(?m)^FROM\s+(?:--platform=\S+\s+)?mcr\.microsoft\.com/dotnet/{image}:(\S+?)(?:@sha256:[0-9a-f]{{64}})?(?:\s|$)");
        Assert.True(m.Success, $"{dockerfile} has no FROM mcr.microsoft.com/dotnet/{image}");
        return m.Groups[1].Value;
    }

    /// <summary>The sha256 digest pinned right after the first line matching <paramref name="prefix"/>; null when it has none.</summary>
    private static string? Digest(string text, string prefix)
    {
        var m = Regex.Match(text, $@"(?m){prefix}(?:@sha256:([0-9a-f]{{64}}))?(?:\s|$)");
        Assert.True(m.Success, $"no line matches {prefix}");
        return m.Groups[1].Success ? m.Groups[1].Value : null;
    }

    [GeneratedRegex("""<PackageReference Include="Microsoft\.(?:AspNetCore\.[\w.]+|Data\.Sqlite)" Version="(10\.\d+\.\d+)" />""")]
    private static partial Regex PackageVersion();

    /// <summary>The workflow's jobs by id, each as the text of its block. Two-space-indented keys under <c>jobs:</c>.</summary>
    private static Dictionary<string, string> Jobs()
    {
        var lines = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "image.yml")).Replace("\r\n", "\n").Split('\n');
        var jobs = new Dictionary<string, string>();
        var inJobs = false;
        string? current = null;
        var block = new List<string>();
        void Flush()
        {
            if (current is not null) jobs[current] = string.Join('\n', block);
            block.Clear();
        }
        foreach (var line in lines)
        {
            if (!inJobs) { inJobs = line == "jobs:"; continue; }
            if (line.Length > 0 && !char.IsWhiteSpace(line[0])) break;
            if (Regex.Match(line, @"^  ([\w-]+):\s*$") is { Success: true } m)
            {
                Flush();
                current = m.Groups[1].Value;
                continue;
            }
            block.Add(line);
        }
        Flush();
        Assert.NotEmpty(jobs);
        return jobs;
    }

    private static IEnumerable<string> Workflows() =>
        Directory.EnumerateFiles(Path.Combine(Root, ".github", "workflows"))
            .Where(f => f.EndsWith(".yml", StringComparison.Ordinal) || f.EndsWith(".yaml", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

    /// <summary>dependabot.yml's update entries, each as its ecosystem and the text of its block.</summary>
    private static List<(string Ecosystem, string Block)> DependabotUpdates()
    {
        var text = File.ReadAllText(Path.Combine(Root, ".github", "dependabot.yml")).Replace("\r\n", "\n");
        var start = text.IndexOf("\nupdates:\n", StringComparison.Ordinal);
        Assert.True(start >= 0, ".github/dependabot.yml has no top-level updates: list");
        var updates = text[(start + "\nupdates:\n".Length)..];
        if (Regex.Match(updates, @"(?m)^\S") is { Success: true } next) updates = updates[..next.Index]; // the next top-level key
        return Regex.Split(updates, @"(?m)^  - (?=package-ecosystem:)").Skip(1)
            .Select(b => (Regex.Match(b, @"^package-ecosystem:\s*""?([\w-]+)""?").Groups[1].Value, "    " + b))
            .ToList();
    }

    /// <summary>The items of every block list under <paramref name="key"/> in a YAML block, quotes and comments dropped.</summary>
    private static List<string> YamlList(string block, string key) =>
        Regex.Matches(block, $@"(?m)^([ ]*){Regex.Escape(key)}:[ ]*\n((?:\1[ ]+-[ ].*(?:\n|$))+)")
            .SelectMany(m => Regex.Matches(m.Groups[2].Value, @"(?m)^[ ]+-[ ]+""?([^""#\n]*?)""?[ ]*(?:#.*)?$").Select(i => i.Groups[1].Value))
            .ToList();

    private static IReadOnlyList<string> Needs(string job)
    {
        var m = Regex.Match(job, @"(?m)^    needs:\s*(.+)$");
        if (!m.Success) return [];
        return m.Groups[1].Value.Trim().Trim('[', ']').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? Bash()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [@"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files\Git\usr\bin\bash.exe"]
            : ["/bin/bash", "/usr/bin/bash"];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "unifi-mcp.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
