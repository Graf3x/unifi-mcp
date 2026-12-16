using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace UnifiMcp.Tests;

/// <summary>
/// The owner's approvals page, the way to approve a change that does not depend on the client: what waits there, who may
/// approve it, and that an approval sends that one change once.
/// </summary>
public sealed class ApprovalsPageTests
{
    private const string Tool = "create_dns_policy";
    private const string Page = OAuthFlowTests.Base + "/approvals";
    private static readonly string PostPath = $"/v1/sites/{Harness.SiteId}/dns/policies";

    /// <summary>The ways a client fails to show the form: it says it can and answers cancel by itself, or it says it cannot.</summary>
    public static TheoryData<string> Formless => ["cancels, mrtr", "cancels, session", "no form, mrtr", "no form, session"];

    private static async Task<(PublicHarness Host, string Token)> StartAsync(Func<Settings, Settings>? settings = null, string? accessToken = null,
        Func<HttpContext, Listener>? listenerOf = null)
    {
        var h = await PublicHarness.StartAsync(writes: true, settings: settings, accessToken: accessToken, listenerOf: listenerOf);
        h.Unifi.WithSite().Route("POST", PostPath, """{"id":"new"}""", 201);
        var clientId = await OAuthFlowTests.RegisterAsync(h);
        var tokens = await OAuthFlowTests.ExchangeAsync(h, clientId, await OAuthFlowTests.AuthorizeAsync(h, clientId));
        return (h, tokens.Access);
    }

    private static Task<McpClient> ConnectAsync(PublicHarness h, string token, string kind, Func<CancellationToken, ValueTask<ElicitResult>>? answer = null)
    {
        var options = new McpClientOptions
        {
            ProtocolVersion = kind.EndsWith("session", StringComparison.Ordinal) ? "2025-06-18" : null,
            ClientInfo = new Implementation { Name = "hosted<b>client", Version = "1" },
        };
        if (!kind.StartsWith("no form", StringComparison.Ordinal))
        {
            options.Capabilities = new ClientCapabilities { Elicitation = new ElicitationCapability { Form = new FormElicitationCapability() } };
            options.Handlers.ElicitationHandler = (_, ct) => answer?.Invoke(ct) ?? new ValueTask<ElicitResult>(new ElicitResult { Action = "cancel" });
        }
        var http = h.NewClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(PublicHarness.BaseAddress, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, http, loggerFactory: null, ownsHttpClient: true), options);
    }

    private static async Task<string> CallAsync(McpClient mcp, string domain = "x.test")
    {
        var r = await mcp.CallToolAsync(Tool, new Dictionary<string, object?> { ["body"] = new { type = "A_RECORD", domain }, ["confirm"] = Tool });
        return string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text));
    }

    private static int Posts(PublicHarness h) => h.Unifi.Requests.Count(r => r.Method == "POST");

    private static async Task<string> PageAsync(PublicHarness h)
    {
        var page = await h.Http.GetAsync("/approvals");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("no-store", page.Headers.CacheControl!.ToString());
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        return await page.Content.ReadAsStringAsync();
    }

    private static string IdOn(string html) => Assert.Single(Regex.Matches(html, "action=\"/approvals/([0-9A-F]+)/decline\"")).Groups[1].Value;

    private static Task<HttpResponseMessage> DecideAsync(PublicHarness h, string id, string what = "approve", string? origin = OAuthFlowTests.Base, HttpClient? browser = null)
    {
        var post = new HttpRequestMessage(HttpMethod.Post, $"/approvals/{id}/{what}") { Content = new FormUrlEncodedContent([]) };
        if (origin is not null) post.Headers.Add("Origin", origin);
        return (browser ?? h.Http).SendAsync(post);
    }

    [Theory]
    [MemberData(nameof(Formless))]
    public async Task An_approval_on_the_page_sends_the_change_once(string kind)
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, kind);

        var first = await CallAsync(mcp);
        Assert.Contains(Page, first);
        Assert.Contains("exactly the same arguments", first);
        Assert.Equal(0, Posts(h));

        // Calling again without the owner's yes sends nothing, and it is still one change on the page.
        await CallAsync(mcp);
        Assert.Equal(0, Posts(h));
        var html = await PageAsync(h);
        Assert.Contains($"POST {PostPath}", html);
        Assert.Contains("&quot;domain&quot;: &quot;x.test&quot;", html);
        Assert.Contains("hosted&lt;b&gt;client", html);
        Assert.DoesNotContain("<b>client", html);

        var approved = await DecideAsync(h, IdOn(html));
        Assert.Equal(HttpStatusCode.SeeOther, approved.StatusCode);
        Assert.Equal("/approvals", approved.Headers.Location!.OriginalString);
        Assert.Equal(0, Posts(h)); // the page sends nothing itself

        Assert.Contains("new", await CallAsync(mcp));
        Assert.Equal(1, Posts(h));
        Assert.Contains(h.Logs.Lines, l => l.Contains($"{Tool} POST {PostPath} -> 201 (approved on the approvals page via ", StringComparison.Ordinal));
        Assert.Contains($"{PublicHarness.GoogleEmail} {Tool} approved on the approvals page", h.Logs.Lines);
        Assert.Contains("No changes are waiting", await PageAsync(h));

        // Spent: the same call again needs a new yes.
        Assert.Contains(Page, await CallAsync(mcp));
        Assert.Equal(1, Posts(h));
    }

    [Fact]
    public async Task An_approval_holds_only_for_the_exact_change()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "cancels, mrtr");
        await CallAsync(mcp);
        await DecideAsync(h, IdOn(await PageAsync(h)));

        await CallAsync(mcp, "evil.test");

        Assert.Equal(0, Posts(h));
    }

    [Fact]
    public async Task A_client_that_never_answers_leaves_the_change_on_the_page_and_the_waiting_call_goes_on()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        var shown = new TaskCompletionSource();
        await using var mcp = await ConnectAsync(h, token, "silent, session", async ct =>
        {
            shown.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new ElicitResult { Action = "cancel" };
        });

        var call = CallAsync(mcp);
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.SeeOther, (await DecideAsync(h, IdOn(await PageAsync(h)))).StatusCode);

        Assert.Contains("new", await call.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, Posts(h));
    }

    [Fact]
    public async Task A_form_approved_after_the_page_s_approval_was_used_does_not_send_the_change_again()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        var shown = new TaskCompletionSource();
        var tick = new TaskCompletionSource();
        var forms = 0;
        await using var slow = await ConnectAsync(h, token, "slow, mrtr", async _ =>
        {
            if (Interlocked.Increment(ref forms) > 1) return new ElicitResult { Action = "cancel" };
            shown.TrySetResult();
            await tick.Task;
            return Harness.Owner("accept");
        });
        await using var other = await ConnectAsync(h, token, "cancels, mrtr");

        var call = CallAsync(slow);
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await DecideAsync(h, IdOn(await PageAsync(h)));
        await CallAsync(other);
        Assert.Equal(1, Posts(h));

        tick.SetResult();
        await call.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, Posts(h));
    }

    [Fact]
    public async Task A_change_approved_on_the_form_leaves_the_page()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "ticks, mrtr", _ => new(Harness.Owner("accept")));
        await CallAsync(mcp);
        Assert.Equal(1, Posts(h));
        Assert.Contains("No changes are waiting", await PageAsync(h));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // taken back after an approval that was not used yet
    public async Task A_decline_on_the_page_is_told_once_and_sends_nothing(bool approvedFirst)
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "cancels, mrtr");
        await CallAsync(mcp);
        var id = IdOn(await PageAsync(h));
        if (approvedFirst) await DecideAsync(h, id);
        Assert.Equal(HttpStatusCode.SeeOther, (await DecideAsync(h, id, "decline")).StatusCode);
        Assert.Contains("No changes are waiting", await PageAsync(h));
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(h, id)).StatusCode); // a no cannot be turned round

        Assert.Contains("The owner declined", await CallAsync(mcp));
        Assert.Equal(0, Posts(h));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changes_and_approvals_lapse_after_ten_minutes(bool approved)
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "cancels, mrtr");
        await CallAsync(mcp);
        var id = IdOn(await PageAsync(h));
        if (approved) await DecideAsync(h, id);

        h.TimeProvider.Advance(WriteApproval.Lifetime + TimeSpan.FromSeconds(1));

        Assert.Contains("No changes are waiting", await PageAsync(h));
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(h, id)).StatusCode);
        await CallAsync(mcp);
        Assert.Equal(0, Posts(h));
    }

    [Fact]
    public async Task Only_the_signed_in_owner_s_own_page_can_approve()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "cancels, mrtr");
        await CallAsync(mcp);
        var id = IdOn(await PageAsync(h));

        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(h, id, origin: "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(h, id, origin: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(h, id, origin: "null")).StatusCode);
        // What the model's side holds, the access token, opens neither the page nor the approval.
        using var bearer = h.NewClient();
        bearer.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DecideAsync(h, id, browser: bearer)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await bearer.GetAsync("/approvals")).StatusCode);

        // Another allowed owner neither sees nor approves it.
        File.AppendAllText(h.AllowedGoogleEmailsFile, "second@example.test\n");
        h.Http.DefaultRequestHeaders.Clear();
        h.Http.DefaultRequestHeaders.Host = PublicHarness.Host;
        await h.Http.GetAsync("/connections");
        await SignInAfreshAsync(h, "second@example.test");
        Assert.Contains("No changes are waiting", await PageAsync(h));
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(h, id)).StatusCode);

        await CallAsync(mcp);
        Assert.Equal(0, Posts(h));
    }

    /// <summary>Signs out (the first owner is taken off the list for a moment) and signs in as <paramref name="email"/>.</summary>
    private static async Task SignInAfreshAsync(PublicHarness h, string email)
    {
        File.WriteAllText(h.AllowedGoogleEmailsFile, email + "\n");
        await h.SignInAsync(email, start: "/approvals");
        File.WriteAllText(h.AllowedGoogleEmailsFile, PublicHarness.GoogleEmail + "\n" + email + "\n");
    }

    [Fact]
    public async Task A_visit_without_the_cookie_goes_to_sign_in()
    {
        await using var h = await PublicHarness.StartAsync(writes: true);
        var response = await h.Http.GetAsync("/approvals");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("https://google.test/", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task The_fixed_access_token_has_no_owner_so_it_gets_no_page()
    {
        const string fixedToken = "fixed-access-token-0123456789abcdef";
        var (h, _) = await StartAsync(accessToken: fixedToken);
        await using var _1 = h;
        await using var mcp = await ConnectAsync(h, fixedToken, "cancels, mrtr");
        var text = await CallAsync(mcp);
        Assert.DoesNotContain("/approvals", text);
        Assert.Contains("UNIFI_ALLOW_CONFIRM_FALLBACK does not help", text);
        Assert.Contains("No changes are waiting", await PageAsync(h));
    }

    [Fact]
    public async Task With_the_confirm_fallback_on_a_client_without_the_form_still_uses_confirm()
    {
        var (h, token) = await StartAsync(s => s with { AllowConfirmFallback = true });
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "no form, mrtr");
        await CallAsync(mcp);
        Assert.Equal(1, Posts(h));
    }

    [Theory]
    [InlineData("cancels, mrtr", "This client says it can show the owner's confirmation form")]
    [InlineData("no form, mrtr", "This client cannot show the owner's confirmation form")]
    public async Task Getting_started_names_the_page(string kind, string expected)
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, kind);
        var r = await mcp.CallToolAsync("getting_started");
        var text = string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text));
        Assert.Contains(expected, text);
        Assert.Contains(Page, text);
    }

    [Fact]
    public async Task The_page_keeps_a_bounded_number_of_changes()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "no form, mrtr");
        for (var i = 0; i <= WaitingChanges.Max; i++) await CallAsync(mcp, $"d{i}.test");
        var html = await PageAsync(h);
        Assert.Equal(WaitingChanges.Max, Regex.Count(html, "/approve\""));
        Assert.DoesNotContain("&quot;d0.test&quot;", html); // the oldest made way
    }
}
