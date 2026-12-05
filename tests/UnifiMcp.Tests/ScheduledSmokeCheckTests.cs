using System.Diagnostics;
using System.Text.RegularExpressions;

namespace UnifiMcp.Tests;

/// <summary>
/// The owner's scheduled smoke check: the Fleet bundle's LAN listener, published on the host's loopback only; the systemd
/// timer and service under deploy/systemd that run tools/smoke-check.sh against it; and tools/smoke-alert.sh, which mails
/// the owner when a run fails, run here against a fake mail and journalctl.
/// </summary>
public sealed class ScheduledSmokeCheckTests : IDisposable
{
    private static readonly string Root = VersionTests.Root();
    private const string Address = "http://127.0.0.1:20742";
    private readonly string _dir = Directory.CreateTempSubdirectory("unifi-alert").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([Root, .. path])).Replace("\r\n", "\n");

    // ---- The Fleet bundle ------------------------------------------------------------------------------------------

    [Fact]
    public void The_bundle_publishes_the_lan_listener_on_the_host_s_loopback_only()
    {
        var compose = Read("deploy", "compose.yaml");
        Assert.Contains("MCP_LAN_LISTEN: http://0.0.0.0:7420", compose);
        Assert.Contains("MCP_LAN_ACCESS_TOKEN: ${MCP_LAN_ACCESS_TOKEN}", compose);
        var published = Regex.Matches(compose, @"(?m)^\s+- ""?(\d[\d.:]*)""?\s*$").Select(m => m.Groups[1].Value).Where(p => p.Contains(':')).ToList();
        Assert.Equal(["127.0.0.1:20742:7420"], published);

        var fleet = Read("deploy", "fleet.yaml");
        Assert.Matches(@"(?m)^ports: \[20742\]\s*$", fleet);
        // An owner key, not a Fleet-generated secret: the timer needs the same value, and nobody ever sees a generated one.
        Assert.Matches(@"(?m)^keys:\n(?:  - \w+\n)*  - MCP_LAN_ACCESS_TOKEN\n", fleet);
    }

    // ---- The systemd units -----------------------------------------------------------------------------------------

    [Fact]
    public void The_timer_runs_the_check_every_half_hour()
    {
        var timer = Read("deploy", "systemd", "unifi-mcp-smoke-check.timer");
        Assert.Contains("OnCalendar=*:0/30", timer);
        Assert.Contains("Unit=unifi-mcp-smoke-check.service", timer);
        Assert.Contains("WantedBy=timers.target", timer);
    }

    [Fact]
    public void The_service_checks_the_loopback_listener_with_a_credential_and_alerts_on_failure()
    {
        var service = Read("deploy", "systemd", "unifi-mcp-smoke-check.service");
        Assert.Contains($"ExecStart=/usr/local/lib/unifi-mcp/smoke-check.sh {Address} lan", service);
        // The token is a credential file only the unit can read, never a word on its command line or in its environment.
        Assert.Contains("LoadCredential=smoke-token:/etc/unifi-mcp/smoke-token", service);
        Assert.Contains("Environment=SMOKE_TOKEN_FILE=%d/smoke-token", service);
        Assert.DoesNotContain("SMOKE_TOKEN=", service);
        Assert.Contains("OnFailure=unifi-mcp-smoke-alert.service", service);
        Assert.Contains("DynamicUser=yes", service);

        var alert = Read("deploy", "systemd", "unifi-mcp-smoke-alert.service");
        Assert.Contains("ExecStart=/usr/local/lib/unifi-mcp/smoke-alert.sh unifi-mcp-smoke-check.service", alert);
        Assert.Contains("EnvironmentFile=/etc/unifi-mcp/smoke-alert.env", alert);
        Assert.Contains("StateDirectory=unifi-mcp-smoke", alert);
    }

    // ---- tools/smoke-alert.sh against a fake mail and journalctl ---------------------------------------------------

    /// <summary>Runs the alert script; returns its exit code and every mail the fake mail command was given.</summary>
    private (int Code, string Output, List<string> Mails) Alert(string? to = "owner@example.com", string journal = "smoke: FAIL: unifi_status -> 000",
        string since = "", long? lastAlertAgo = null, bool slowSince = false)
    {
        var bin = Path.Combine(_dir, "bin");
        var state = Path.Combine(_dir, "state");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(state);
        var mails = Path.Combine(_dir, "mails");
        File.WriteAllText(Path.Combine(bin, "mail"), "#!/usr/bin/env bash\n{ printf 'ARGS %s\\n' \"$*\"; cat; printf '%s\\n' '----'; } >> \"$FAKE_MAILS\"\n");
        // With FAKE_SINCE_SLOW, the log goes on after its lines, one at a time, as a long journal does: a reader that stops
        // at the first match leaves it writing into a closed pipe.
        File.WriteAllText(Path.Combine(bin, "journalctl"), """
            #!/usr/bin/env bash
            case "$*" in
              *--since*)
                printf '%s' "$FAKE_SINCE"
                if [ -n "$FAKE_SINCE_SLOW" ]; then sleep 1; for i in $(seq 1 2000); do printf 'smoke: ok: line %s\n' "$i"; done; fi ;;
              *) printf '%s\n' "$FAKE_JOURNAL" ;;
            esac
            """.Replace("\r\n", "\n") + "\n");
        if (!OperatingSystem.IsWindows())
            foreach (var f in new[] { "mail", "journalctl" })
                File.SetUnixFileMode(Path.Combine(bin, f), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (lastAlertAgo is { } ago)
            File.WriteAllText(Path.Combine(state, "last-alert"), (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ago) + "\n");

        var start = new ProcessStartInfo(SmokeCheckTests.Bash(), [Path.Combine(Root, "tools", "smoke-alert.sh").Replace('\\', '/'), "unifi-mcp-smoke-check.service"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["PATH"] = $"{ApiDocumentsWorkflowTests.ToBash(bin)}:/usr/bin:/bin:/mingw64/bin";
        start.Environment["STATE_DIRECTORY"] = ApiDocumentsWorkflowTests.ToBash(state);
        start.Environment["FAKE_MAILS"] = ApiDocumentsWorkflowTests.ToBash(mails);
        start.Environment["FAKE_JOURNAL"] = journal;
        start.Environment["FAKE_SINCE"] = since;
        start.Environment["FAKE_SINCE_SLOW"] = slowSince ? "1" : "";
        start.Environment.Remove("SMOKE_ALERT_TO");
        if (to is not null) start.Environment["SMOKE_ALERT_TO"] = to;
        using var p = Process.Start(start)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        var sent = File.Exists(mails) ? File.ReadAllText(mails).Split("----\n", StringSplitOptions.RemoveEmptyEntries).ToList() : [];
        return (p.ExitCode, stdout.Result + stderr, sent);
    }

    [Fact]
    public void A_failure_mails_the_owner_the_check_s_last_lines()
    {
        var (code, output, mails) = Alert();
        Assert.True(code == 0, output);
        var mail = Assert.Single(mails);
        Assert.Contains("ARGS -s unifi-mcp smoke check failed on ", mail);
        Assert.EndsWith(" owner@example.com\n", mail.Split('\n')[0] + "\n");
        Assert.Contains("smoke: FAIL: unifi_status -> 000", mail);
    }

    [Fact]
    public void A_failure_that_goes_on_mails_once_in_six_hours()
    {
        Assert.Empty(Alert(lastAlertAgo: 3600).Mails);
        Assert.Single(Alert(lastAlertAgo: 7 * 3600).Mails);
    }

    [Fact]
    public void A_new_failure_after_a_passing_run_mails_again()
    {
        // The check passed since the last mail: this failure is a new one.
        Assert.Single(Alert(lastAlertAgo: 3600, since: "smoke: passed\n").Mails);
    }

    [Fact]
    public void Without_an_address_it_fails_loudly_and_mails_nothing()
    {
        var (code, output, mails) = Alert(to: null);
        Assert.NotEqual(0, code);
        Assert.Contains("SMOKE_ALERT_TO", output);
        Assert.Empty(mails);
    }

    [Fact]
    public void A_passing_run_found_early_in_a_long_log_still_counts()
    {
        // Under pipefail, grep -q stopping at the match made journalctl die of SIGPIPE, the pipeline fail, and the script
        // decide the check had not passed: the new failure went unmailed.
        var (code, output, mails) = Alert(lastAlertAgo: 3600, since: "smoke: passed\n", slowSince: true);
        Assert.True(code == 0, output);
        Assert.Single(mails);
    }
}
