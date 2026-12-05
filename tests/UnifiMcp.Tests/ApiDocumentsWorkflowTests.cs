using System.Diagnostics;
using System.Text.RegularExpressions;

namespace UnifiMcp.Tests;

/// <summary>
/// .github/workflows/api-documents.yml and tools/api-documents-issue.sh: the daily drift check runs without a write token,
/// and only the step that keeps the one issue current holds one. The script runs here against a fake gh.
/// </summary>
public sealed class ApiDocumentsWorkflowTests : IDisposable
{
    private static readonly string Root = VersionTests.Root();
    private static readonly string Workflow = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "api-documents.yml")).Replace("\r\n", "\n");
    private readonly string _dir = Directory.CreateTempSubdirectory("unifi-issue").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>The workflow's jobs by id, each as its block's text.</summary>
    private static Dictionary<string, string> Jobs() =>
        Regex.Matches(Workflow[Workflow.IndexOf("\njobs:\n", StringComparison.Ordinal)..], @"(?ms)^  ([\w-]+):\n(.*?)(?=^  [\w-]+:\n|\z)")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);

    [Fact]
    public void It_runs_daily_after_the_mirror_and_by_hand()
    {
        Assert.Matches(@"(?m)^\s+- cron: ""20 8 \* \* \*""", Workflow);
        Assert.Contains("workflow_dispatch:", Workflow);
    }

    [Fact]
    public void Only_the_issue_job_holds_a_write_token_and_it_fetches_nothing_upstream()
    {
        Assert.Matches(@"(?m)^permissions:\n  contents: read\n", Workflow);
        var jobs = Jobs();
        var detect = Assert.Single(jobs, j => j.Value.Contains("-- drift --out"));
        var issue = Assert.Single(jobs, j => j.Value.Contains("tools/api-documents-issue.sh"));
        Assert.DoesNotContain("write", detect.Value);
        Assert.Matches(@"(?m)^    permissions:\n      contents: read\n      issues: write\n", issue.Value);
        Assert.Contains($"needs: {detect.Key}", issue.Value);
        // The issue job never builds or runs the tool, and never reaches the sources.
        foreach (var never in new[] { "dotnet", "developer.ui.com", "api.github.com/repos/beezly", "curl" })
            Assert.DoesNotContain(never, issue.Value);
        // A pull request runs the check, never the issue step.
        Assert.Contains("github.event_name != 'pull_request'", issue.Value);
    }

    [Fact]
    public void The_issue_job_runs_only_after_the_check_ran()
    {
        // A check that could not run fails detect; with no status function in its if, the issue job then never runs (GitHub
        // adds success()), so the issue is never told the findings changed when only a source failed.
        var issue = Assert.Single(Jobs(), j => j.Value.Contains("tools/api-documents-issue.sh")).Value;
        var condition = Assert.Single(Regex.Matches(issue, @"(?m)^    if: (.*)$")).Groups[1].Value;
        foreach (var status in new[] { "always()", "failure()", "cancelled()", "success() ||" })
            Assert.DoesNotContain(status, condition);
    }

    [Fact]
    public void It_never_opens_a_pull_request_or_merges()
    {
        foreach (var text in new[] { Workflow, File.ReadAllText(Path.Combine(Root, "tools", "api-documents-issue.sh")) })
        {
            Assert.DoesNotContain("pull-requests: write", text);
            Assert.DoesNotContain("contents: write", text);
            Assert.DoesNotContain("gh pr", text);
            Assert.DoesNotMatch(@"(?mi)^[^#\n]*merge", text); // in a command; the comments say it never does
            Assert.DoesNotContain("git push", text);
        }
    }

    // ---- tools/api-documents-issue.sh against a fake gh --------------------------------------------------------------

    /// <summary>A drift run's output folder.</summary>
    private string Output(string fingerprint, int count, bool security)
    {
        var dir = Path.Combine(_dir, "drift");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "body.md"), $"{ApiDocumentsTool.DriftReport.Marker}\nBody.\n\nFindings: `{fingerprint}`\n");
        File.WriteAllText(Path.Combine(dir, "comment.md"), "Comment.\n");
        File.WriteAllText(Path.Combine(dir, "fingerprint"), fingerprint + "\n");
        File.WriteAllText(Path.Combine(dir, "count"), count + "\n");
        File.WriteAllText(Path.Combine(dir, "security"), (security ? "true" : "false") + "\n");
        return dir;
    }

    /// <summary>Runs the script with a gh that logs each call and plays an issue (none when <paramref name="number"/> is empty).</summary>
    /// <param name="marked">Whether that issue's body carries the check's marker, as one the check opened does.</param>
    /// <param name="refused">Whether the script should refuse the output folder and exit non-zero.</param>
    private List<string> Issue(string output, string number = "", string state = "OPEN", string previous = "none", string fail = "",
        bool marked = true, bool refused = false, bool crlf = false)
    {
        var bash = Bash();
        var bin = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "gh"), """
            #!/usr/bin/env bash
            printf '%s\n' "$*" >> "$FAKE_LOG"
            if [ -n "$FAKE_FAIL" ] && [ "$1 $2" = "$FAKE_FAIL" ]; then exit 1; fi
            case "$1 $2" in
              "issue list") printf '%s\n' "$FAKE_NUMBER" ;;
              "issue view")
                case "$*" in
                  *state*) printf '%s\n' "$FAKE_STATE" ;;
                  *body*)
                    {
                      if [ "$FAKE_MARKED" = true ]; then printf '%s\n' "$FAKE_MARKER"; fi
                      printf 'Old body.\n\nFindings: `%s`\n' "$FAKE_PREVIOUS"
                    } | if [ "$FAKE_CRLF" = true ]; then sed 's/$/\r/'; else cat; fi ;;
                esac ;;
            esac
            """.Replace("\r\n", "\n"));
        var log = Path.Combine(_dir, "gh.log");
        File.WriteAllText(log, "");
        var start = new ProcessStartInfo(bash, [Path.Combine(Root, "tools", "api-documents-issue.sh").Replace('\\', '/'), output.Replace('\\', '/')])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // Executable, or bash passes over it to a real gh later on the PATH. Should one ever run, it reaches no GitHub.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(bin, "gh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        start.Environment["GH_HOST"] = "gh.invalid";
        start.Environment["GH_TOKEN"] = "not-a-token";
        start.Environment["GITHUB_TOKEN"] = "";
        start.Environment["PATH"] = $"{ToBash(bin)}:/usr/bin:/bin:/mingw64/bin";
        start.Environment["FAKE_LOG"] = ToBash(log);
        start.Environment["FAKE_NUMBER"] = number;
        start.Environment["FAKE_STATE"] = state;
        start.Environment["FAKE_PREVIOUS"] = previous;
        start.Environment["FAKE_FAIL"] = fail;
        start.Environment["FAKE_MARKED"] = marked ? "true" : "false";
        start.Environment["FAKE_MARKER"] = ApiDocumentsTool.DriftReport.Marker;
        start.Environment["FAKE_CRLF"] = crlf ? "true" : "false";
        using var p = Process.Start(start)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(fail.Length > 0 || refused ? p.ExitCode != 0 : p.ExitCode == 0, stderr + stdout.Result);
        return File.ReadAllLines(log).Where(l => l.Length > 0).Select(l => l.Replace(output.Replace('\\', '/'), "OUT")).ToList();
    }

    internal static string ToBash(string path) =>
        OperatingSystem.IsWindows() ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/') : path;

    private static string Bash()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [@"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files\Git\usr\bin\bash.exe"]
            : ["/bin/bash", "/usr/bin/bash"];
        return candidates.First(File.Exists);
    }

    private static IEnumerable<string> Writes(List<string> calls) => calls.Where(c => !c.StartsWith("issue list", StringComparison.Ordinal) && !c.StartsWith("issue view", StringComparison.Ordinal) && !c.StartsWith("label create", StringComparison.Ordinal));

    [Fact]
    public void No_drift_and_no_issue_does_nothing() => Assert.Empty(Writes(Issue(Output("none", 0, false))));

    [Fact]
    public void The_first_findings_open_the_issue_with_its_label()
    {
        var calls = Issue(Output("0123456789abcdef", 2, security: false));
        var create = Assert.Single(Writes(calls));
        Assert.StartsWith("issue create", create);
        Assert.Contains("--label api-documents", create);
        Assert.DoesNotContain("security", create);
        Assert.Contains("--body-file OUT/body.md", create);
    }

    [Fact]
    public void A_security_finding_adds_the_security_label()
    {
        Assert.Contains("--label security", Assert.Single(Writes(Issue(Output("0123456789abcdef", 1, security: true)))));
        Assert.Contains(Issue(Output("0123456789abcdef", 1, security: true), number: "7", previous: "0123456789abcdef"), c => c == "issue edit 7 --add-label security");
        Assert.Contains(Issue(Output("0123456789abcdef", 1, security: false), number: "7", previous: "0123456789abcdef"), c => c == "issue edit 7 --remove-label security");
    }

    [Fact]
    public void The_same_findings_only_refresh_the_body()
    {
        var writes = Writes(Issue(Output("0123456789abcdef", 2, false), number: "7", previous: "0123456789abcdef")).ToList();
        Assert.Contains("issue edit 7 --body-file OUT/body.md", writes);
        Assert.DoesNotContain(writes, c => c.StartsWith("issue comment", StringComparison.Ordinal));
    }

    [Fact]
    public void Changed_findings_get_a_comment()
    {
        var writes = Writes(Issue(Output("fedcba9876543210", 3, false), number: "7", previous: "0123456789abcdef")).ToList();
        Assert.Contains("issue comment 7 --body-file OUT/comment.md", writes);
        Assert.DoesNotContain(writes, c => c.StartsWith("issue close", StringComparison.Ordinal) || c.StartsWith("issue reopen", StringComparison.Ordinal));
    }

    [Fact]
    public void Findings_that_clear_close_the_issue_and_new_ones_reopen_it()
    {
        var cleared = Writes(Issue(Output("none", 0, false), number: "7", previous: "0123456789abcdef")).ToList();
        Assert.Contains("issue comment 7 --body-file OUT/comment.md", cleared);
        Assert.Contains("issue close 7", cleared);

        var back = Writes(Issue(Output("0123456789abcdef", 1, false), number: "7", state: "CLOSED", previous: "none")).ToList();
        Assert.Contains("issue reopen 7", back);
        // An issue the owner closed while the findings stayed the same stays closed.
        Assert.DoesNotContain("issue reopen 7", Writes(Issue(Output("0123456789abcdef", 1, false), number: "7", state: "CLOSED", previous: "0123456789abcdef")));
    }

    [Theory]
    [InlineData("issue comment", "OPEN", 0)]
    [InlineData("issue close", "OPEN", 0)]
    [InlineData("issue reopen", "CLOSED", 1)]
    public void A_failed_comment_or_state_change_leaves_the_old_fingerprint_for_the_next_run(string fail, string state, int count)
    {
        // The body holds the fingerprint. Written first, it would make the next run think the change was already handled.
        var writes = Writes(Issue(Output(count == 0 ? "none" : "fedcba9876543210", count, false), number: "7", state: state,
            previous: "0123456789abcdef", fail: fail)).ToList();
        Assert.DoesNotContain("issue edit 7 --body-file OUT/body.md", writes);
    }

    [Fact]
    public void Changed_findings_write_the_body_after_the_comment()
    {
        var writes = Writes(Issue(Output("fedcba9876543210", 3, false), number: "7", previous: "0123456789abcdef")).ToList();
        Assert.True(writes.IndexOf("issue comment 7 --body-file OUT/comment.md") < writes.IndexOf("issue edit 7 --body-file OUT/body.md"));
    }

    [Fact]
    public void A_malformed_output_folder_is_refused_before_any_call()
    {
        var dir = Output("0123456789abcdef", 1, false);
        File.WriteAllText(Path.Combine(dir, "fingerprint"), "@everyone\n");
        Assert.Throws<Xunit.Sdk.TrueException>(() => Issue(dir));
    }

    // ---- Only the check's own issue, and only bodies GitHub takes ----------------------------------------------------

    [Fact]
    public void A_labelled_issue_without_the_marker_is_left_alone_and_a_new_one_opened()
    {
        // Someone else's issue under the same label, newest: never adopted, its body never overwritten.
        var writes = Writes(Issue(Output("0123456789abcdef", 2, false), number: "7", previous: "0123456789abcdef", marked: false)).ToList();
        var create = Assert.Single(writes);
        Assert.StartsWith("issue create", create);
        Assert.DoesNotContain(writes, c => c.Contains(" 7", StringComparison.Ordinal));

        Assert.Empty(Writes(Issue(Output("none", 0, false), number: "7", previous: "0123456789abcdef", marked: false)));
    }

    [Fact]
    public void A_labelled_issue_with_the_marker_is_the_one_kept_current()
    {
        var writes = Writes(Issue(Output("0123456789abcdef", 2, false), number: "7", previous: "0123456789abcdef")).ToList();
        Assert.Equal(["issue edit 7 --remove-label security", "issue edit 7 --body-file OUT/body.md"], writes);
    }

    [Fact]
    public void A_marked_body_edited_in_the_browser_with_crlf_line_endings_is_still_the_one_kept_current()
    {
        var writes = Writes(Issue(Output("0123456789abcdef", 2, false), number: "7", previous: "0123456789abcdef", crlf: true)).ToList();
        Assert.Equal(["issue edit 7 --remove-label security", "issue edit 7 --body-file OUT/body.md"], writes);
    }

    [Theory]
    [InlineData("body.md")]
    [InlineData("comment.md")]
    public void A_body_or_comment_with_a_mention_is_refused_before_any_call(string file)
    {
        var dir = Output("0123456789abcdef", 1, false);
        File.AppendAllText(Path.Combine(dir, file), "Thanks @someone.\n");
        Assert.Empty(Issue(dir, number: "7", refused: true));
    }

    [Theory]
    [InlineData("body.md")]
    [InlineData("comment.md")]
    public void A_body_or_comment_over_the_cap_is_refused_before_any_call(string file)
    {
        var dir = Output("0123456789abcdef", 1, false);
        File.AppendAllText(Path.Combine(dir, file), new string('x', ApiDocumentsTool.DriftReport.BodyLimit));
        Assert.Empty(Issue(dir, number: "7", refused: true));
    }

    [Fact]
    public void The_script_and_the_tool_agree_on_the_cap_and_the_marker()
    {
        var script = File.ReadAllText(Path.Combine(Root, "tools", "api-documents-issue.sh"));
        Assert.Contains($"limit={ApiDocumentsTool.DriftReport.BodyLimit}", script);
        Assert.Contains($"marker='{ApiDocumentsTool.DriftReport.Marker}'", script);
    }
}
