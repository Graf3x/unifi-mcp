using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace UnifiMcp.Tests;

/// <summary>
/// tools/smoke-check.sh, the owner's check of a running server, run with bash and curl against the real server on a
/// loopback LAN listener (Kestrel, not a test server) with a fake console behind it.
/// </summary>
public sealed class SmokeCheckTests
{
    private const string Token = "smoke-token-0123456789abcdef0123456789";
    private static readonly string Script = Path.Combine(VersionTests.Root(), "tools", "smoke-check.sh");

    private sealed class Server : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required string Dir { get; init; }
        public required string Address { get; init; }
        public required Recorder Seen { get; init; }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
            Directory.Delete(Dir, recursive: true);
        }
    }

    private static async Task<Server> StartAsync(bool consoleAnswers = true)
    {
        var dir = Directory.CreateTempSubdirectory("unifi-smoke").FullName;
        var port = FreePort();
        var unifi = new FakeUnifi().WithSite();
        if (consoleAnswers) unifi.Route("GET", "/v1/info", """{"applicationVersion":"11.0.97"}""");
        var settings = Harness.NewSettings(dir) with { LanListen = $"http://127.0.0.1:{port}", LanAccessToken = Token };
        var seen = new Recorder();
        var app = McpHost.Build(settings, unifi, b => b.Services.AddSingleton<IStartupFilter>(seen));
        await app.StartAsync();
        return new Server { App = app, Dir = dir, Address = $"http://127.0.0.1:{port}", Seen = seen };
    }

    /// <summary>Every request the server answered, in order: method, path, the session it carried and the one it opened.</summary>
    private sealed class Recorder : IStartupFilter
    {
        public sealed record Exchange(string Method, string Path, string Session, string Opened, int Status);

        public ConcurrentQueue<Exchange> Exchanges { get; } = new();

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, inner) =>
            {
                var session = context.Request.Headers["Mcp-Session-Id"].ToString();
                await inner(context);
                Exchanges.Enqueue(new(context.Request.Method, context.Request.Path.Value ?? "", session,
                    context.Response.Headers["Mcp-Session-Id"].ToString(), context.Response.StatusCode));
            });
            next(app);
        };
    }

    /// <summary>The initialize opened a session, and the check's last request ended it with DELETE, which the server took.</summary>
    private static void AssertTheSessionWasEnded(Server server)
    {
        var seen = server.Seen.Exchanges.ToList();
        var opened = seen.First(e => e.Opened.Length > 0).Opened; // the initialize's answer; later answers repeat it
        var last = seen[^1];
        Assert.Equal(("DELETE", "/mcp", opened, 200), (last.Method, last.Path, last.Session, last.Status));
        Assert.Single(seen, e => e.Method == "DELETE");
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static (int Code, string[] Lines) Run(string? token, params string[] args) => RunWith(token, null, args);

    /// <param name="tokenFile">SMOKE_TOKEN_FILE, as the systemd unit sets it.</param>
    private static (int Code, string[] Lines) RunWith(string? token, string? tokenFile, params string[] args)
    {
        var bash = Bash();
        var start = new ProcessStartInfo(bash, [Script.Replace('\\', '/'), .. args]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Remove("SMOKE_TOKEN");
        start.Environment.Remove("SMOKE_TOKEN_FILE");
        if (token is not null) start.Environment["SMOKE_TOKEN"] = token;
        if (tokenFile is not null) start.Environment["SMOKE_TOKEN_FILE"] = ApiDocumentsWorkflowTests.ToBash(tokenFile);
        using var p = Process.Start(start)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000))
        {
            p.Kill(entireProcessTree: true);
            Assert.Fail("the smoke check did not finish");
        }
        return (p.ExitCode, (stdout.Result + stderr.Result).Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    internal static string Bash()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [@"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files\Git\usr\bin\bash.exe"]
            : ["/bin/bash", "/usr/bin/bash"];
        return candidates.First(File.Exists);
    }

    [Fact]
    public async Task A_healthy_server_passes_the_four_checks_in_order()
    {
        await using var server = await StartAsync();
        var (code, lines) = Run(Token, server.Address, "lan");
        Assert.True(code == 0, string.Join('\n', lines));
        var checks = lines.Where(l => l.StartsWith("smoke: ", StringComparison.Ordinal) && !l.StartsWith("smoke: passed", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, checks.Count);
        Assert.All(checks, l => Assert.StartsWith("smoke: ok: ", l));
        Assert.Contains("healthz", checks[0]);
        Assert.Contains("lan", checks[0]);
        Assert.Contains("initialize", checks[1]);
        Assert.Contains("tools/list", checks[2]);
        Assert.Contains("unifi_status", checks[3]);
        Assert.Contains("UniFi Network 11.0.97", checks[3]);
        Assert.Equal("smoke: passed", lines[^1]);
        AssertTheSessionWasEnded(server);
    }

    [Fact]
    public async Task The_token_can_come_from_a_file_as_a_systemd_credential_gives_it()
    {
        await using var server = await StartAsync();
        var file = Path.Combine(server.Dir, "smoke-token");
        File.WriteAllText(file, Token + "\n");
        var (code, lines) = RunWith(null, file, server.Address, "lan");
        Assert.True(code == 0, string.Join('\n', lines));
        Assert.Equal("smoke: passed", lines[^1]);

        var (missing, said) = RunWith(null, Path.Combine(server.Dir, "no-such-file"), server.Address);
        Assert.Equal(2, missing);
        Assert.Contains(said, l => l.Contains("SMOKE_TOKEN_FILE"));
    }

    [Fact]
    public async Task A_wrong_token_fails_from_initialize_on()
    {
        await using var server = await StartAsync();
        var (code, lines) = Run("not-the-token-0123456789abcdef0123456789", server.Address);
        Assert.Equal(1, code);
        Assert.StartsWith("smoke: ok: healthz", lines[0]);
        Assert.StartsWith("smoke: FAIL: initialize", lines[1]);
        Assert.Contains(lines, l => l.StartsWith("smoke: FAIL: tools/list", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("smoke: FAIL: unifi_status", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Another_listener_than_expected_fails_healthz()
    {
        await using var server = await StartAsync();
        var (code, lines) = Run(Token, server.Address, "public");
        Assert.Equal(1, code);
        Assert.StartsWith("smoke: FAIL: healthz", lines[0]);
        Assert.Contains("lan", lines[0]);
        AssertStoppedAtHealthz(lines);
        Assert.Equal(["/healthz"], server.Seen.Exchanges.Select(e => e.Path));
    }

    [Theory]
    [InlineData(503, "lan")]  // not healthy
    [InlineData(200, null)]   // something else on the port: no Unifi-Mcp-Listener header
    [InlineData(200, "tailnet")]
    public async Task No_request_carries_the_token_after_a_failed_healthz(int status, string? listener)
    {
        var seen = new ConcurrentQueue<(string Path, bool Authorized)>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var other = builder.Build();
        other.Run(context =>
        {
            seen.Enqueue((context.Request.Path.Value ?? "", context.Request.Headers.ContainsKey("Authorization")));
            if (listener is not null) context.Response.Headers["Unifi-Mcp-Listener"] = listener;
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        });
        await other.StartAsync();

        var (code, lines) = Run(Token, other.Urls.Single(), "lan");
        Assert.Equal(1, code);
        AssertStoppedAtHealthz(lines);
        Assert.Equal([("/healthz", false)], seen);
    }

    /// <summary>The healthz failure is the only check reported, and the output says why the others did not run.</summary>
    private static void AssertStoppedAtHealthz(string[] lines)
    {
        Assert.StartsWith("smoke: FAIL: healthz", Assert.Single(lines, l => l.StartsWith("smoke: FAIL: ", StringComparison.Ordinal)));
        Assert.DoesNotContain(lines, l => l.StartsWith("smoke: ok: ", StringComparison.Ordinal));
        Assert.Equal("smoke: failed; the token was not sent, so the other checks did not run", lines[^1]);
    }

    [Fact]
    public async Task A_console_the_server_cannot_read_fails_unifi_status()
    {
        await using var server = await StartAsync(consoleAnswers: false);
        var (code, lines) = Run(Token, server.Address);
        Assert.Equal(1, code);
        Assert.StartsWith("smoke: FAIL: unifi_status", lines.Single(l => l.Contains("unifi_status ->")));
        // A failed check still ends the session it opened.
        AssertTheSessionWasEnded(server);
    }

    [Fact]
    public void Nothing_answering_fails_healthz_and_stops()
    {
        var (code, lines) = Run(Token, $"http://127.0.0.1:{FreePort()}");
        Assert.Equal(1, code);
        AssertStoppedAtHealthz(lines);
    }

    [Fact]
    public void The_token_comes_from_the_environment_only()
    {
        var (code, lines) = Run(null, "http://127.0.0.1:1");
        Assert.Equal(2, code);
        Assert.Contains(lines, l => l.Contains("SMOKE_TOKEN"));
        // curl reads it from a file only this user can read, so it never shows in the process list either.
        var script = File.ReadAllText(Script);
        Assert.DoesNotMatch(@"curl[^\n]*SMOKE_TOKEN", script);
        Assert.Contains("umask 077", script);
        Assert.Matches(@"-H @""\$work/auth""", script);
    }
}
