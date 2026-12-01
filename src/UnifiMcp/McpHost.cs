using System.Reflection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Server;

namespace UnifiMcp;

/// <summary>Builds the server: Unix socket or dev listener, Tailscale-User-Login caller identity, stateless MCP over HTTP.</summary>
public static class McpHost
{
    /// <summary>The header on /healthz that names the listener the request came in on: public, tailnet, lan or setup.</summary>
    public const string HealthListenerHeader = "Unifi-Mcp-Listener";

    /// <summary>What every client is told first; <paramref name="apiVersion"/> is the version of the document chosen at startup.</summary>
    public static string Instructions(string apiVersion) =>
        $"""
        You are talking to a UniFi Network console through its official API (v{apiVersion}), plus read-only diagnostics from its internal API. Treat it as sensitive.

        Conventions:
        - Call getting_started first: it says whether the server is configured and whether writes are on.
        - Prefer the *_faq tools for questions (who is on a network, what path a client takes, is a DHCP reservation honoured, network, internet, Wi-Fi, client and device health). For one known lookup use call_read_operation, which runs any read operation by name.
        - For "what happened" use system_log; call it once without filters to see counts, then filter by category, event, severity or search.
        - The diagnostics tools are rate limited to protect the console. Call each once per question; do not poll or loop on them.
        - search_operations finds an operation (with its parameters) and describe_operation shows its full schema.
        - siteId is optional and takes a UUID or a name; it defaults to the configured site.
        - Tool descriptions are prefixed with their category, e.g. [Firewall]. Lists take offset, limit (max 200) and filter.
        - call_read_operation returns the console's JSON. Answers may be truncated; narrow with filter rather than paging blindly.
        - Writes are off unless the owner enabled them. A write tool is marked destructive and asks the owner on a confirmation form that shows the whole change; it ignores confirm. If the owner declines, do not retry unless asked. A change too big for the form is refused: make smaller changes. A client that cannot show the form is refused every write, unless the owner turned on the confirm fallback (getting_started says); only then does confirm set to the tool's own name run it, and you should show the owner the preview and wait for their yes first.
        """;

    /// <param name="listenerOf">Tests only: replaces <see cref="Listeners.Of"/>, because a TestServer has no endpoint.</param>
    /// <param name="google">Tests only: the Google OIDC backchannel (discovery, JWKS, token endpoint).</param>
    /// <param name="unknownNameWarnings">The <see cref="Settings.UnknownNameWarnings"/> for the process's environment, logged once
    /// the host has started. Null logs none.</param>
    /// <param name="startup">The console's version as read once at startup (<see cref="ConsoleVersion.ReadAtStartupAsync"/>),
    /// which chooses the API document; null builds on the default document, as when the console could not be read.</param>
    public static WebApplication Build(Settings settings, HttpMessageHandler? unifi = null, Action<WebApplicationBuilder>? configure = null,
        Func<HttpContext, Listener>? listenerOf = null, HttpMessageHandler? google = null, IReadOnlyList<string>? unknownNameWarnings = null,
        ConsoleReading? startup = null)
    {
        // First, so a bad UNIFI_API_DOCUMENT, or a name in UNIFI_WRITE_TOOLS that is no write tool, stops startup before
        // anything is built. The document chosen here gives the tool list and the write tools for the life of the process.
        var documents = BundledDocuments.Embedded;
        if (documents.CheckSetting(settings.ApiDocument) is { } badDocument) throw new ArgumentException(badDocument);
        var boot = documents.Match(startup, settings.ApiDocument);
        var catalog = documents.Catalog(boot.Document);
        var writes = EnabledWrites.From(settings, catalog, documents);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        var unixConnections = new UnixConnections();
        ConfigureListener(builder, settings, unixConnections);
        configure?.Invoke(builder);
        // One clock for the host (tests register a fake one first): the console's throttle and cache, the system-log
        // window and the connector's expiry checks all read it.
        builder.Services.TryAddSingleton(TimeProvider.System);

        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(new UnifiClient(settings, new ConsoleTransport(settings, unifi)));
        builder.Services.AddSingleton(sp => new ConsoleReads(sp.GetRequiredService<UnifiClient>(), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(catalog);
        builder.Services.AddSingleton(documents);
        builder.Services.AddSingleton(new StartupDocument(startup, boot));
        builder.Services.AddSingleton<ConsoleVersion>();
        builder.Services.AddSingleton(writes);
        // Reads share one tool; each write is its own destructive tool, listed only when writes are on (and, with
        // UNIFI_WRITE_TOOLS, only the ones named). Registered as services (which the MCP server collects) so they get the
        // host's client.
        builder.Services.AddSingleton<McpServerTool>(sp => new ReadOperationTool(catalog, sp.GetRequiredService<ConsoleVersion>(), sp.GetRequiredService<UnifiClient>(), writes));
        foreach (var op in writes.Operations)
            builder.Services.AddSingleton<McpServerTool>(sp => new ApiTool(op, sp.GetRequiredService<UnifiClient>()));
        // The Google callback URL carries the authorization code and state in its query. Hosting logs every request URL at
        // Information and OIDC traces the message at Trace, so neither may reach the logs.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Authentication", LogLevel.Information);
        // The default scheme stays UnifiCaller: the sign-in cookie never authenticates /mcp. Only the tailnet listener reaches
        // the Tailscale handler, and the LAN listener only its own token (with or without a connector). The public side gets
        // the configured access token (MCP_ACCESS_TOKEN, when presented) or the bearer scheme, or (connector not configured)
        // a scheme that only refuses.
        var connector = ConnectorHosting.AddConnector(builder, settings, google);
        SetupPage.Add(builder, settings);
        var configured = connector.Configured;
        var bearerScheme = configured ? McpAuthenticationDefaults.AuthenticationScheme : PlaceholderBearerHandler.SchemeName;
        builder.Services.AddAuthentication(UnifiCallerScheme)
            .AddPolicyScheme(UnifiCallerScheme, null, o => o.ForwardDefaultSelector = ctx => ctx.ListenerOf() switch
            {
                Listener.Tailnet => TailscaleServeAuthHandler.SchemeName,
                Listener.Lan => AccessTokenHandler.SchemeName,
                _ => configured && AccessTokenHandler.Presented(ctx.Request, settings.AccessToken) ? AccessTokenHandler.SchemeName : bearerScheme,
            })
            .AddScheme<AuthenticationSchemeOptions, TailscaleServeAuthHandler>(TailscaleServeAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, AccessTokenHandler>(AccessTokenHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, PlaceholderBearerHandler>(PlaceholderBearerHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy("unifi", p => p.AddAuthenticationSchemes(UnifiCallerScheme).RequireAuthenticatedUser()));
        var publicBase = settings.PublicBaseUrl?.GetLeftPart(UriPartial.Authority);
        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new()
                {
                    Name = "unifi-network",
                    Title = "UniFi Network",
                    Description = $"The UniFi Network API (v{catalog.Version}) for this home network: read-only unless the owner enables writes.",
                    Version = Versions.Server,
                    // What Claude shows in its connector list. The icons are served on the public listener (Task 8).
                    WebsiteUrl = publicBase,
                    Icons = publicBase is null ? null :
                    [
                        new() { Source = $"{publicBase}/mcp/icon-512.png", MimeType = "image/png", Sizes = ["512x512"] },
                        new() { Source = $"{publicBase}/mcp/icon-180.png", MimeType = "image/png", Sizes = ["180x180"] },
                        new() { Source = $"{publicBase}/mcp/icon-32.png", MimeType = "image/png", Sizes = ["32x32"] },
                    ],
                };
                o.ServerInstructions = Instructions(catalog.Version);
            })
            .WithHttpTransport(o => o.Stateless = true)
            // Who ran which tool, for every tool; arguments are never logged.
            .WithRequestFilters(f => f.AddCallToolFilter(Audit.Calls))
            .WithTools<GuideTools>()
            .WithTools<FaqTools>()
            .WithTools<DiagnosticTools>()
            .WithResources(ViewResources.All());

        var app = builder.Build();
        var publicOrigin = settings.PublicBaseUrl?.GetLeftPart(UriPartial.Authority);
        app.Use(async (ctx, next) =>
        {
            Listeners.Classify(ctx, settings, listenerOf, unixConnections);
            await next();
        });
        app.UseMiddleware<PublicGate>();
        app.Use(async (ctx, next) =>
        {
            if (RequestGuard.Check(ctx.ListenerOf(), ctx.Request.Path.Value ?? "/", ctx.Request.Method,
                    ctx.Request.Headers.Origin.ToString(), ctx.Request.ContentType, publicOrigin, $"{ctx.Request.Scheme}://{ctx.Request.Host}") is { } status)
            {
                ctx.Response.StatusCode = status;
                return;
            }
            await next();
        });
        ConnectorHosting.UseConnector(app);
        app.UseAuthentication();
        app.UseAuthorization();
        // Names the listener it came in on, so the setup page can tell a public address that reaches the tailnet socket
        // (Funnel pointed at mcp.sock, which trusts a login header) from one that reaches the public socket.
        app.MapGet("/healthz", (HttpContext ctx) =>
        {
            ctx.Response.Headers[HealthListenerHeader] = ctx.ListenerOf().ToString().ToLowerInvariant();
            return "ok";
        }).AllowAnonymous();
        app.MapMcp("/mcp").RequireAuthorization("unifi");
        ConnectorHosting.MapConnector(app);
        SetupPage.Map(app);

        var total = 1 + writes.Operations.Count + CountTools(typeof(GuideTools)) + CountTools(typeof(FaqTools)) + CountTools(typeof(DiagnosticTools));
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var claims = app.Services.GetService<SocketClaims>();
            RestrictSocket(claims);
            app.Logger.LogInformation("{Summary}", StartupSummary(settings, writes, total, connector));
            // Built now, so every answer to /v1/info from here on keeps the console's version.
            _ = app.Services.GetRequiredService<ConsoleVersion>();
            // A configured server that could not read the console at startup is worth a warning: it may be on the wrong document.
            app.Logger.Log(boot.Kind == MatchKind.NotRead && startup is { Read: false } && settings.Missing().Count == 0 ? LogLevel.Warning : LogLevel.Information,
                "API document: UniFi Network API {Document} ({Source}), {How}.", boot.Document.Version, boot.Document.SourceText, boot.How);
            if (boot.Warning is { } bootWarning) app.Logger.LogWarning("{Warning}", bootWarning);
            foreach (var warning in writes.Warnings(boot.Document.Version))
                app.Logger.LogWarning("{Warning}", warning);
            if (writes.Limited && !writes.On)
                app.Logger.LogInformation("UNIFI_WRITE_TOOLS has no effect while UNIFI_ALLOW_WRITES is not true: no write tools are registered.");
            // A misspelt setting is otherwise ignored without a word; names only, never values.
            foreach (var warning in unknownNameWarnings ?? [])
                app.Logger.LogWarning("{Warning}", warning);
            if (settings.SetupPage)
                app.Logger.LogWarning("Setup page: {Link} (opens the sign-in code and checks; the key changes on each start)",
                    SetupPage.Link(settings, app.Services.GetRequiredService<SetupKey>()));
            if (settings.SetupPage && Listeners.SetupEndpoint(settings.SetupListen) is ({ } address, _) && !System.Net.IPAddress.IsLoopback(address)
                && Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") != "true")
                app.Logger.LogWarning("The setup page listens on {Listen}, beyond this machine, over plain HTTP: anyone on the network who sees its traffic sees the sign-in code. Prefer 127.0.0.1.", settings.SetupListen);
            if (settings.LanListen is { } lan)
                app.Logger.LogWarning("The LAN listener on {Listen} is plain HTTP: anyone on the network who sees its traffic sees MCP_LAN_ACCESS_TOKEN, and the token gives full access to the tools. Use it only on a network you trust, or put a TLS proxy in front.", lan);
            // With no public URL nobody expects the connector (guide 4 mounts no public folder), so it is not a warning then.
            if (claims?.PublicSkipped is { } skipped)
                app.Logger.Log(settings.PublicBaseUrl is null ? LogLevel.Information : LogLevel.Warning,
                    "Public socket not bound: {Reason}. The tailnet side still runs.", skipped);
            if (claims?.SharedFolder is { } shared)
                app.Logger.LogWarning("The public and tailnet sockets share the folder {Folder}, so whatever can reach the public one (the tunnel container) can reach the tailnet one too. Give the public socket a folder of its own (README, Updating).", shared);
            // With the LAN listener on, an empty allow-list is the normal state: only the tailnet listener uses it.
            if (settings.AllowedLogins().Count == 0 && settings.LanListen is null)
                app.Logger.LogWarning("No allowed logins yet ({File}): every caller is refused.", settings.AllowedLoginsFile);
            else if (settings.AllowedLogins().Count == 0)
                app.Logger.LogInformation("No allowed logins ({File}): callers on {Listen} are refused; the LAN listener takes its token instead.",
                    settings.AllowedLoginsFile, settings.Listen);
        });
        return app;
    }

    /// <summary>One line for the logs: what is missing and what mode this is. Paths and counts only, never a value.</summary>
    /// <param name="connectorState">The host's connector state, so a broken keyring is reported; null judges by the settings alone.</param>
    public static string StartupSummary(Settings settings, EnabledWrites writes, int tools, ConnectorState? connectorState = null)
    {
        var missing = settings.Missing();
        var state = missing.Count == 0 ? "configured" : "not configured (" + string.Join("; ", missing) + ")";
        var publicMissing = settings.PublicMissing();
        // Broken reasons (e.g. "UNIFI_MCP_DATA_KEY does not match <dir>") name a path, never a value.
        var connector = publicMissing.Count > 0 ? "not configured (" + string.Join("; ", publicMissing) + ")"
            : connectorState?.Reason is { } reason ? "unavailable (" + reason + ")"
            : "ready";
        return $"unifi-mcp on {settings.Listen} for {settings.BaseUrl}: {state}, writes {Writes(writes)}, {tools} tools, {settings.AllowedLogins().Count} allowed login(s), connector {connector}, sign-in {settings.SignIn.ToString().ToLowerInvariant()}, access token {(settings.AccessToken is null ? "off" : "on")}, LAN {settings.LanListen ?? "off"}";
    }

    /// <summary>
    /// Reads the settings, builds the host and runs it until shutdown. A misspelt setting is often what stops startup (a
    /// typo in MCP_LAN_ACCESS_TOKEN makes MCP_LAN_LISTEN refuse to start), and the started host's log never comes then, so
    /// on a startup error the unknown-name warnings go to <paramref name="stderr"/> beside it. Names only, never values.
    /// </summary>
    /// <param name="environment">The process's environment. Its comparer is how the system compares names, which decides
    /// both what is read and which names count as unknown.</param>
    public static async Task RunAsync(Dictionary<string, string> environment, TextWriter stderr)
    {
        var warnings = Settings.UnknownNameWarnings(environment.Keys, environment.Comparer);
        WebApplication? app = null;
        try
        {
            var settings = Settings.FromEnvironment(name => environment.GetValueOrDefault(name));
            // One try, before the host exists, to choose the API document; it never stops startup.
            var startup = await ConsoleVersion.ReadAtStartupAsync(settings);
            app = Build(settings, unknownNameWarnings: warnings, startup: startup);
            await app.StartAsync();
        }
        catch
        {
            foreach (var warning in warnings)
                await stderr.WriteLineAsync(warning);
            if (app is not null) await app.DisposeAsync();
            throw;
        }
        await using (app)
            await app.WaitForShutdownAsync();
    }

    private static string Writes(EnabledWrites writes)
    {
        if (!writes.On) return "off";
        if (!writes.Limited) return "ON";
        var count = writes.Operations.Count;
        return $"ON ({count} tool{(count == 1 ? "" : "s")}, UNIFI_WRITE_TOOLS)";
    }

    private const string UnifiCallerScheme = "UnifiCaller";

    /// <summary>Both sockets in production. A TCP Listen is the development setup: only URLs are bound then, never a unix socket.</summary>
    private static void ConfigureListener(WebApplicationBuilder builder, Settings settings, UnixConnections unixConnections)
    {
        if (Listeners.UnixPath(settings.Listen) is null)
        {
            var urls = Listeners.UnixPath(settings.PublicListen) is null ? $"{settings.Listen};{settings.PublicListen}" : settings.Listen;
            if (settings.SetupPage) urls += $";{settings.SetupListen}";
            if (settings.LanListen is { } lanUrl) urls += $";{lanUrl}";
            builder.WebHost.UseUrls(urls);
            return;
        }
        // The paths are claimed when Kestrel's options are built (as the host is), not before: the host's services hold the
        // locks and release them when it is disposed. A path that is taken stops the build.
        builder.Services.AddSingleton<SocketClaims>();
        builder.WebHost.ConfigureKestrel(k =>
        {
            foreach (var path in k.ApplicationServices.GetRequiredService<SocketClaims>().Claim(settings)) unixConnections.Listen(k, path);
            if (settings.SetupPage && Listeners.SetupEndpoint(settings.SetupListen) is var (address, port))
            {
                if (address is null) k.ListenLocalhost(port);
                else k.Listen(address, port);
            }
            if (settings.LanListen is { } lan && Listeners.SetupEndpoint(lan) is var (lanAddress, lanPort))
            {
                if (lanAddress is null) k.ListenLocalhost(lanPort);
                else k.Listen(lanAddress, lanPort);
            }
        });
    }

    /// <summary>Only the server's own user and root may connect to either socket.</summary>
    private static void RestrictSocket(SocketClaims? claims)
    {
        if (OperatingSystem.IsWindows() || claims is null) return;
        foreach (var path in claims.Bound)
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static int CountTools(Type type) =>
        type.GetMethods().Count(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null);
}
