using System.Text;

namespace UnifiMcp;

/// <summary>
/// The setup page's markup. It reads well with scripts off (the guide, the commands, every check as "not checked yet");
/// setup.js runs the checks, lights the ports and shows the code. Every value passes through <see cref="Pages.Encode"/>.
/// </summary>
public static class SetupHtml
{
    private sealed record Port(string Id, string Label, string Cable);

    private static readonly Port[] Console =
        [new("console", "Console", "blue"), new("certificate", "Certificate", "blue"), new("apikey", "API key", "blue"), new("site", "Site", "blue")];

    /// <summary>The README heading the Codex panel points at, for every route, the IDE extension and the app.</summary>
    internal const string CodexSection = "codex-cli-ide-extension-and-app";

    /// <summary>The environment variable the Codex commands name for MCP_ACCESS_TOKEN. Only its name ever appears on the page.</summary>
    internal const string CodexTokenVariable = "UNIFI_MCP_TOKEN";

    /// <summary>
    /// The variable for MCP_LAN_ACCESS_TOKEN. It differs from <see cref="CodexTokenVariable"/> so the public token is never
    /// the one sent to the LAN listener, which is plain HTTP.
    /// </summary>
    internal const string CodexLanTokenVariable = "UNIFI_MCP_LAN_TOKEN";

    /// <summary>The ports to the clients. Guide 4 shows the LAN listener where the others show callers; elsewhere it is a fifth port.</summary>
    private static Port[] Clients(int guide, Settings s)
    {
        Port[] internet = [new("connector", "Connector", "orange"), new("tunnel", "Tunnel", "orange"), new("signin", "Sign-in", "orange")];
        var lan = new Port("lan", "LAN", "blue");
        if (guide == 4) return [.. internet, lan];
        var callers = new Port("callers", guide == 1 ? "Local" : "Tailnet", guide == 1 ? "blue" : "green");
        return s.LanListen is null ? [.. internet, callers] : [.. internet, callers, lan];
    }

    private static string E(string s) => Pages.Encode(s);

    private static string Version => Versions.Server;

    public static string Page(Settings s, SetupGuide guide, ConnectorState connector, bool codes, string documents)
    {
        var g = SetupGuide.GuideOf(s);
        var body = new StringBuilder();
        body.Append(Plate(s, g, codes, locked: false));
        body.Append("<main id=\"main\">");
        body.Append("<div class=\"desk\">");
        body.Append(Checks(s, g));
        body.Append("<div class=\"connects\">");
        body.Append(Connect(s, g, connector, codes));
        // Inside the page when this build carries the guide, else the README on GitHub.
        var codexGuide = guide.Parts.Any(p => p.Id == CodexSection) ? "#" + CodexSection : $"{SetupGuide.RepoUrl}#{CodexSection}";
        body.Append(ConnectCodex(s, g, connector, codexGuide));
        body.Append("</div>");
        body.Append("</div>");
        body.Append(Guide(guide, g));
        body.Append("</main>");
        body.Append(Footer(s, documents));
        return Shell("Setup", body.ToString(), g, codes);
    }

    public static string Locked(Settings s, string? why)
    {
        var g = SetupGuide.GuideOf(s);
        var docker = Listeners.UnixPath(s.Listen) is not null;
        var where = docker
            ? """<pre><code>docker compose logs unifi-mcp | grep "Setup page"</code></pre>"""
            : "<p>It's in the terminal where the server runs, a few lines after it starts.</p>";
        var body = $"""
            {Plate(s, g, codes: false, locked: true)}
            <main id="main" class="locked">
              <h1>Open this page from the server's log</h1>
              {(why is null ? "" : $"<p class=\"why\">{E(why)}</p>")}
              <p>The setup page can show the sign-in code, so it opens only from the link the server prints when it starts.
              That link carries a key; this browser is let in for {(int)SetupKey.SessionLifetime.TotalHours} hours, or until the server restarts.</p>
              {where}
              <p>Look for the line that starts with <code>Setup page:</code> and open its link here.</p>
            </main>
            {Footer(s)}
            """;
        return Shell("Locked", body, g, codes: false);
    }

    private static string Shell(string title, string body, int guide, bool codes) => $"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="referrer" content="same-origin"><meta name="color-scheme" content="light dark">
        <title>{E(title)} · unifi-mcp</title>
        <link rel="icon" href="/setup/icon.png"><link rel="stylesheet" href="/setup/setup.css">
        <script src="/setup/setup.js" defer></script></head>
        <body data-guide="{guide}" data-codes="{(codes ? "on" : "off")}">
        <a class="skip" href="#main">Skip to the checks</a>
        {body}
        </body></html>
        """;

    private static string Plate(Settings s, int g, bool codes, bool locked)
    {
        var chips = new StringBuilder();
        // Locked, the page says only how to open it: not which console this is, nor which version (nor does the footer).
        if (!locked)
        {
            chips.Append($"<li>Console <b>{E(s.BaseUrl.Authority)}</b></li>");
            chips.Append($"<li>Guide <b>{g}</b> setup</li>");
            chips.Append(s.AllowWrites ? "<li class=\"hot\">Writes <b>on</b></li>" : "<li>Read-only</li>");
            if (s.AccessToken is not null) chips.Append("<li>Access token <b>on</b></li>");
            if (s.LanListen is not null) chips.Append("<li>LAN listener <b>on</b></li>");
        }

        var ports = new StringBuilder();
        foreach (var (name, bank) in new[] { ("To the console", Console), ("To clients", Clients(g, s)) })
        {
            ports.Append($"<div class=\"bank\" role=\"group\" aria-label=\"{E(name)}\"><p class=\"bank-label\" aria-hidden=\"true\">{E(name)}</p><ol class=\"bank-ports{(bank.Length > 4 ? " wide" : "")}\">");
            foreach (var p in bank)
            {
                ports.Append($"""
                    <li class="port" data-check="{p.Id}" data-cable="{p.Cable}"><a href="#check-{p.Id}">
                    <span class="port-label">{E(p.Label)}</span>
                    <span class="jack" aria-hidden="true"><span class="led link"></span><span class="led act"></span><span class="hole"></span><span class="plug"></span></span>
                    <span class="port-state">{(locked ? "locked" : "not checked yet")}</span></a></li>
                    """);
            }
            ports.Append("</ol></div>");
        }

        var readout = locked
            ? """<div class="lcd"><p class="lcd-label">Setup page</p><p class="digits">Locked</p><p class="lcd-line">Needs the link from the log.</p></div>"""
            : codes
            ? $"""
              <section class="lcd" id="code" aria-labelledby="code-label">
                <h2 class="lcd-label" id="code-label">Sign-in code</h2>
                <p class="digits" id="code-digits" aria-live="polite">-----&#8202;-----</p>
                <p class="lcd-line" id="code-line">Shows here when a client opens the sign-in page.</p>
                <div class="meter" aria-hidden="true"><span id="code-meter"></span></div>
                <div class="lcd-actions"><button type="button" id="code-copy" disabled>Copy code</button><button type="button" id="code-new">Get a code now</button></div>
              </section>
              """
            : Readout(s, g);
        var foot = locked ? "" :
            """<div class="plate-foot"><button type="button" id="rerun" class="plate-button">Run the checks again</button><p class="tally" id="tally" aria-live="polite"></p></div>""";

        return $"""
            <header class="rack">
              <div class="plate">
                <span class="ear left" aria-hidden="true"></span><span class="ear right" aria-hidden="true"></span>
                <div class="plate-top">
                  <p class="brand"><span class="name">unifi-mcp</span>{(locked ? "" : $" <span class=\"ver\">{E(Version)}</span>")}</p>
                  <ul class="chips">{chips}</ul>
                </div>
                <div class="plate-body">
                  {readout}
                  {foot}
                  <div class="ports">{ports}</div>
                </div>
              </div>
            </header>
            """;
    }

    /// <summary>Without sign-in codes, the readout shows the one address the owner gives a client.</summary>
    private static string Readout(Settings s, int g)
    {
        var (label, value, line) = g == 1
            ? ("Clients connect to", LocalMcp(s), "With the login header; see Connect Claude or Connect Codex.")
            : g == 4
            ? ("Clients connect to", SetupChecks.LanUrl(s), "With the LAN token in a header; see Connect Claude or Connect Codex.")
            : s.PublicBaseUrl is { } pub
            ? ("Connector URL", pub.GetLeftPart(UriPartial.Authority) + "/mcp", "Paste it into Claude's Add custom connector, or give it to codex mcp add.")
            : ("Connector URL", "Not set", "Set MCP_PUBLIC_BASE_URL first.");
        return $"""
            <section class="lcd readout" aria-labelledby="readout-label">
              <h2 class="lcd-label" id="readout-label">{E(label)}</h2>
              <p class="digits url">{E(value)}</p>
              <p class="lcd-line">{E(line)}</p>
            </section>
            """;
    }

    private static string LocalMcp(Settings s) =>
        s.Listen.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0]
            .Replace("://0.0.0.0", "://127.0.0.1", StringComparison.Ordinal).TrimEnd('/') + "/mcp";

    private static string Checks(Settings s, int g)
    {
        var sb = new StringBuilder("""
            <section class="checks" aria-labelledby="checks-h">
              <h2 id="checks-h">Checks</h2>
              <p class="lede">Each one tests a setting against the real thing: the console, Cloudflare, your sign-in. They only read; nothing is changed.</p>
              <ol class="results" id="results">
            """);
        foreach (var p in Console.Concat(Clients(g, s)))
        {
            sb.Append($"""
                <li class="result" id="check-{p.Id}" data-check="{p.Id}">
                  <span class="dot" aria-hidden="true"></span>
                  <h3 class="result-name">{E(p.Label)}</h3>
                  <p class="result-summary">Not checked yet.</p>
                  <div class="result-more"></div>
                </li>
                """);
        }
        sb.Append("</ol></section>");
        return sb.ToString();
    }

    private static string Connect(Settings s, int g, ConnectorState connector, bool codes)
    {
        var sb = new StringBuilder("""<aside class="connect" aria-labelledby="connect-h"><h2 id="connect-h">Connect Claude</h2>""");
        if (g == 1)
        {
            var login = s.AllowedLogins().FirstOrDefault() ?? "me";
            sb.Append("<p>In a second terminal, add the server to Claude Code. The header carries a name from <code>MCP_ALLOWED_LOGINS</code>.</p>");
            sb.Append(Code($"claude mcp add --transport http unifi {LocalMcp(s)} --header \"{CallerPolicy.LoginHeader}: {login}\""));
            sb.Append("<p>Then ask Claude to call <code>getting_started</code>. It should say the server is configured.</p>");
        }
        else if (g == 4)
        {
            sb.Append("<p>On each machine that runs Claude Code, type these in Claude Code. The install asks for the address and the token from <code>MCP_LAN_ACCESS_TOKEN</code> on a form, and keeps the token out of your shell history; this page never shows it.</p>");
            sb.Append(Codes(SetupChecks.PluginInstall("unifi-token")));
            sb.Append($"<p>The address, with the machine that runs the server and the port you published:</p>{Code(SetupChecks.LanUrl(s))}");
            sb.Append("<p>Then ask Claude to call <code>getting_started</code>.</p>");
            sb.Append("<p class=\"aside\">It is plain HTTP: use it on a network you trust. Anyone with the token has the same access as you.</p>");
        }
        else if (s.PublicBaseUrl is not { } pub0)
        {
            sb.Append("<p>Set <code>MCP_PUBLIC_BASE_URL</code> to the public address (the tunnel's hostname or the Funnel address) and restart; the connector URL then appears here.</p>");
        }
        else
        {
            var pub = pub0.GetLeftPart(UriPartial.Authority);
            sb.Append("<ol class=\"steps\">");
            sb.Append("<li>In Claude, open Settings, Connectors, and choose Add custom connector.</li>");
            sb.Append($"<li>Paste the connector URL:{Code(pub + "/mcp")}</li>");
            sb.Append(s.SignIn == SignInMode.Code
                ? "<li>Claude opens a sign-in page. Its code appears at the top of this page" + (codes ? "" : " once the connector is ready") + "; enter it there and approve.</li>"
                : "<li>Claude opens a sign-in page that sends you to Google. Sign in with an allowed address and approve.</li>");
            sb.Append("<li>Ask Claude to call <code>getting_started</code>.</li></ol>");
            sb.Append($"<p class=\"aside\">Connected clients, each with a Disconnect button: <a href=\"{E(pub)}/connections\" rel=\"noopener\" target=\"_blank\">{E(pub)}/connections</a></p>");
            if (s.AccessToken is not null)
            {
                sb.Append("<h3>Claude Code with the access token</h3>");
                sb.Append(Codes(SetupChecks.PluginInstall("unifi-token")));
                sb.Append($"<p class=\"aside\">The form asks for the address, <code>{E(pub)}/mcp</code>, and the token from <code>.env</code>. This page never shows it.</p>");
            }
            if (s.LanListen is not null)
            {
                sb.Append("<h3>Claude Code over the LAN</h3>");
                sb.Append(Codes(SetupChecks.PluginInstall("unifi-token")));
                sb.Append($"<p class=\"aside\">The form asks for the address, <code>{E(SetupChecks.LanUrl(s))}</code>, and the token from <code>MCP_LAN_ACCESS_TOKEN</code>.</p>");
            }
            if (s.AllowedLogins().Count > 0)
            {
                sb.Append("<h3>Claude Code over Tailscale</h3>");
                sb.Append(Code("sudo tailscale serve --bg --https=7420 unix:$PWD/run/mcp.sock"));
                sb.Append(Code("claude mcp add --transport http unifi https://<machine>.<tailnet>.ts.net:7420/mcp"));
            }
            if (!connector.Ready) sb.Append("<p class=\"aside warn\">The connector isn't ready yet; the Connector check says why.</p>");
        }
        sb.Append("</aside>");
        return sb.ToString();
    }

    /// <summary>
    /// Codex (the CLI, the IDE extension and the app share one config.toml) uses every route. It adds the server with
    /// <c>codex mcp add</c>, or in config.toml where it must send a fixed header. Codex connects with the initialize
    /// handshake and gets a session, so each write asks the owner on the form there; the panel says so, and to leave
    /// Codex's under-development 2026-07-28 feature off.
    /// </summary>
    private static string ConnectCodex(Settings s, int g, ConnectorState connector, string guideHref)
    {
        var sb = new StringBuilder("""<aside class="connect codex" aria-labelledby="codex-h"><h2 id="codex-h">Connect Codex</h2>""");
        var ready = true;
        if (g == 1)
        {
            var login = s.AllowedLogins().FirstOrDefault() ?? "me";
            sb.Append("<p><code>codex mcp add</code> can't send a header, so add these lines to <code>~/.codex/config.toml</code>. The header carries a name from <code>MCP_ALLOWED_LOGINS</code>.</p>");
            sb.Append(Code($"[mcp_servers.unifi]\nurl = {TomlString(LocalMcp(s))}\nhttp_headers = {{ {TomlString(CallerPolicy.LoginHeader)} = {TomlString(login)} }}"));
        }
        else if (g == 4)
        {
            sb.Append($"<p>On each machine that runs Codex, put the token from <code>MCP_LAN_ACCESS_TOKEN</code> in the environment variable <code>{CodexLanTokenVariable}</code> where Codex starts.{TokenHint(CodexLanTokenVariable)} Then:</p>");
            sb.Append(LanPlaceholder(s));
            sb.Append(Code(CodexAdd(SetupChecks.LanUrl(s), CodexLanTokenVariable)));
            sb.Append("<p class=\"aside\">It is plain HTTP: use it on a network you trust. This page never shows the token.</p>");
        }
        else if (s.PublicBaseUrl is not { } pub0)
        {
            ready = false;
            sb.Append("<p>Once <code>MCP_PUBLIC_BASE_URL</code> is set, the command for Codex appears here.</p>");
        }
        else
        {
            var pub = pub0.GetLeftPart(UriPartial.Authority);
            sb.Append("<p>In a terminal, add the connector. Codex finds its sign-in page and opens it in your browser"
                + (s.SignIn == SignInMode.Code ? "; the code appears at the top of this page." : ", which sends you to Google.") + "</p>");
            sb.Append(Code(CodexAdd(pub + "/mcp", tokenVariable: null)));
            sb.Append("<p class=\"aside\"><code>codex mcp login unifi</code> signs in again.</p>");
            var routes = 1;
            if (s.AccessToken is not null)
            {
                routes++;
                sb.Append("<h3>With the access token</h3>");
                sb.Append(Code(CodexAdd(pub + "/mcp", CodexTokenVariable)));
                sb.Append($"<p class=\"aside\"><code>{CodexTokenVariable}</code> holds <code>MCP_ACCESS_TOKEN</code> from <code>.env</code>.{TokenHint(CodexTokenVariable)} This page never shows it.</p>");
            }
            if (s.LanListen is not null)
            {
                routes++;
                sb.Append("<h3>Over the LAN</h3>");
                sb.Append(LanPlaceholder(s));
                sb.Append(Code(CodexAdd(SetupChecks.LanUrl(s), CodexLanTokenVariable)));
                sb.Append($"<p class=\"aside\"><code>{CodexLanTokenVariable}</code> holds the token from <code>MCP_LAN_ACCESS_TOKEN</code>.{TokenHint(CodexLanTokenVariable)} Never put <code>MCP_ACCESS_TOKEN</code> in it: the listener is plain HTTP.</p>");
            }
            if (s.AllowedLogins().Count > 0)
            {
                routes++;
                sb.Append("<h3>Over Tailscale</h3>");
                sb.Append("<p>Once, on the host, if you haven't already (Connect Claude has the same step):</p>");
                sb.Append(Code("sudo tailscale serve --bg --https=7420 unix:$PWD/run/mcp.sock"));
                sb.Append(Code(CodexAdd("https://<machine>.<tailnet>.ts.net:7420/mcp", tokenVariable: null)));
            }
            // codex mcp add replaces a server of the same name, so the commands above don't add up.
            if (routes > 1) sb.Append("<p class=\"aside\">Run one of these: each adds the server as <code>unifi</code> and replaces the one added before.</p>");
            if (!connector.Ready) sb.Append("<p class=\"aside warn\">The connector isn't ready yet; the Connector check says why.</p>");
        }
        if (ready) sb.Append("<p>Then ask Codex to call <code>getting_started</code>.</p>");
        // Codex declares form elicitation and gets a session, so each write asks the owner on the form; the confirm
        // fallback, for clients without one, never applies to it.
        sb.Append("<p class=\"aside\">Each write asks you on the approval form, which Codex shows on its session: choose True for approve and accept to send it. With Codex's approval set to <code>never</code>, or in <code>codex exec</code>, the call is refused or the form declined without showing it, and nothing is sent.</p>");
        sb.Append("<p class=\"aside\">Leave Codex's under-development <code>[features] mcp_2026_07_28</code> off: Codex shows the form without it.</p>");
        var external = guideHref.StartsWith('#') ? "" : " rel=\"noopener\" target=\"_blank\"";
        sb.Append($"<p class=\"aside\">The IDE extension and the app read the same <code>config.toml</code>. <a href=\"{E(guideHref)}\"{external}>The Codex guide</a> has every route, and what to do when the app can't see the token's variable.</p>");
        sb.Append("</aside>");
        return sb.ToString();
    }

    /// <summary>How to set a token's variable without typing the token where the shell keeps it.</summary>
    private static string TokenHint(string variable) =>
        $" Don't type the token after <code>export</code>, which keeps it in your shell history: <code>read -rs {variable} &amp;&amp; export {variable}</code> sets it for one terminal, and the Codex guide reads it from a file instead.";

    /// <summary>The sentence that goes with a LAN address whose host is a placeholder: the listener binds every interface.</summary>
    private static string LanPlaceholder(Settings s) =>
        SetupChecks.LanUrl(s).Contains("<server-ip>", StringComparison.Ordinal)
            ? "<p>Replace <code>&lt;server-ip&gt;</code> with the address of the machine that runs the server, and check that the port is the one you published.</p>"
            : "";

    /// <summary>The command that adds the server to Codex, naming the token's environment variable, never its value.</summary>
    /// <remarks>An IPv6 address's brackets are quoted: zsh would read them as a filename pattern and not run the command.</remarks>
    internal static string CodexAdd(string url, string? tokenVariable) =>
        $"codex mcp add unifi --url {(url.Contains('[') ? $"'{url}'" : url)}"
        + (tokenVariable is null ? "" : $" --bearer-token-env-var {tokenVariable}");

    /// <summary>A TOML basic string: a login such as <c>DOMAIN\bob</c> keeps its backslash instead of becoming an escape.</summary>
    internal static string TomlString(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                < ' ' or '\u007F' => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        return sb.Append('"').ToString();
    }

    private static string Code(string text) => $"<pre class=\"cmd\"><code>{E(text)}</code></pre>";

    // One block per line, for commands such as Claude Code's slash commands that must be typed one at a time: copied together,
    // the second would become part of the first one's argument.
    private static string Codes(string lines) => string.Concat(lines.Split('\n').Select(Code));

    private static string Guide(SetupGuide guide, int g)
    {
        var sb = new StringBuilder("""<section class="guide" id="guide" aria-labelledby="guide-h"><h2 id="guide-h">Setup guide</h2>""");
        if (guide.Parts.Count == 0)
        {
            sb.Append($"<p>This build doesn't carry the guide. It's in the <a href=\"{SetupGuide.RepoUrl}#setup\" rel=\"noopener\" target=\"_blank\">README on GitHub</a>.</p></section>");
            return sb.ToString();
        }
        sb.Append($"<p class=\"lede\">The README's setup section. Highlighted values are this server's own. Your settings follow guide {g}, so it opens first.</p>");
        foreach (var part in guide.Parts.Where(p => p.Id == "intro"))
            sb.Append($"<div class=\"intro\">{part.Html}</div>");
        sb.Append("<div class=\"tabs\" role=\"tablist\" aria-label=\"Setup guide parts\" hidden></div>");
        foreach (var part in guide.Parts.Where(p => p.Id != "intro"))
            sb.Append($"<section class=\"part\" data-part=\"{E(part.Id)}\" data-title=\"{E(part.Title)}\">{part.Html}</section>");
        sb.Append("</section>");
        return sb.ToString();
    }

    /// <param name="documents">The API document the tool list was built on, and the one the console fits now when that
    /// differs (<see cref="ConsoleOperations.DocumentsInUse"/>); shown only once the page is unlocked.</param>
    private static string Footer(Settings s, string? documents = null) => $"""
        <footer class="foot">
          <p>{(documents is null ? "" : $"unifi-mcp {E(Version)}, built on the {E(documents)}. ")}This page answers only on {E(s.SetupListen)}, never through the tunnel, and only to the
          browser that opened the setup link. Turn it off with <code>MCP_SETUP_PAGE=off</code>.</p>
          <p><a href="{SetupGuide.RepoUrl}" rel="noopener" target="_blank">Source and README on GitHub</a>.</p>
        </footer>
        """;
}
