using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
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
    /// <summary>The subject the fake Google gives the owner that <see cref="StartAsync"/> signs in.</summary>
    private static readonly string OwnerSubject = "google-sub-" + PublicHarness.GoogleEmail.ToLowerInvariant();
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
    public async Task A_full_page_turns_new_changes_away_and_keeps_the_owner_s_yes()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "no form, mrtr");
        await CallAsync(mcp, "first.test");
        await DecideAsync(h, IdOn(await PageAsync(h)));
        for (var i = 1; i < WaitingChanges.Max; i++) await CallAsync(mcp, $"d{i}.test");

        var refused = await CallAsync(mcp, "late.test");
        Assert.Contains("not on the owner's approvals page", refused);
        var html = await PageAsync(h);
        Assert.Equal(WaitingChanges.Max, Regex.Count(html, "/decline\""));
        Assert.DoesNotContain("late.test", html);

        // A client with the form is still asked on it, and is not told that the change waits on the page.
        await using var form = await ConnectAsync(h, token, "cancels, mrtr");
        Assert.Contains("This change is not waiting at", await CallAsync(form, "late.test"));

        Assert.Contains("new", await CallAsync(mcp, "first.test"));
        Assert.Equal(1, Posts(h));
    }

    /// <summary>A call whose form is on the owner's screen. Its end answers the form: the client's end waits for that.</summary>
    private sealed record OpenForm(McpClient Client, Task<string> Call, TaskCompletionSource<ElicitResult> Answer) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Answer.TrySetResult(Harness.Owner("cancel"));
            await Client.DisposeAsync();
        }
    }

    /// <summary>A client whose first form stays open until the test ticks it; it cancels any later one.</summary>
    private static async Task<OpenForm> OpenFormAsync(PublicHarness h, string token, string path)
    {
        var shown = new TaskCompletionSource();
        var answer = new TaskCompletionSource<ElicitResult>();
        var forms = 0;
        var mcp = await ConnectAsync(h, token, "slow, " + path, async _ =>
        {
            if (Interlocked.Increment(ref forms) > 1) return new ElicitResult { Action = "cancel" };
            shown.TrySetResult();
            return await answer.Task;
        });
        var call = CallAsync(mcp);
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return new(mcp, call, answer);
    }

    [Theory]
    [InlineData("mrtr", "accept")]
    [InlineData("mrtr", "cancel")]
    [InlineData("session", "accept")]
    public async Task A_no_on_the_page_beats_whatever_the_open_form_then_says(string path, string then)
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var open = await OpenFormAsync(h, token, path);
        var (call, answer) = (open.Call, open.Answer);
        await DecideAsync(h, IdOn(await PageAsync(h)), "decline");
        answer.SetResult(Harness.Owner(then));

        Assert.Contains("The owner declined this change on the approvals page", await call.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(0, Posts(h));
    }

    [Theory]
    [InlineData("mrtr")]
    [InlineData("session")]
    public async Task Approving_one_form_ends_the_other_forms_for_the_same_change(string path)
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var open = await OpenFormAsync(h, token, path);
        var (call, answer) = (open.Call, open.Answer);
        await using var other = await ConnectAsync(h, token, "ticks, mrtr", _ => new(Harness.Owner("accept")));
        Assert.Contains("new", await CallAsync(other));
        // A session's form is withdrawn: its call ends with nobody answering. A form in a result stays on the screen, and
        // its tick counts for nothing: the owner is asked again, and this client cancels that.
        if (path == "mrtr") answer.SetResult(Harness.Owner("accept"));
        Assert.Contains(path == "mrtr" ? "The form was cancelled" : "the owner decided this same change on another form",
            await call.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, Posts(h));

        // The change was sent, so no later line says it was not.
        h.TimeProvider.Advance(WriteApproval.Lifetime + TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("not sent: no answer to its form in time", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("mrtr", "bare accept")]
    [InlineData("session", "bare accept")]
    [InlineData("session", "error")]
    public async Task Every_answer_without_a_yes_names_the_page_where_the_change_waits(string path, string how)
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "odd, " + path,
            _ => how == "error" ? throw new InvalidOperationException("no form here") : new(new ElicitResult { Action = "accept" }));
        Assert.Contains("the same change waits for them at " + Page, await CallAsync(mcp));
    }

    [Fact]
    public async Task A_cancelled_form_says_when_the_page_already_has_the_owner_s_yes()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var open = await OpenFormAsync(h, token, "mrtr");
        var (call, answer) = (open.Call, open.Answer);
        await DecideAsync(h, IdOn(await PageAsync(h)));
        answer.SetResult(Harness.Owner("cancel"));
        Assert.Contains("The owner has approved this same change at " + Page, await call.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(0, Posts(h));
    }

    [Fact]
    public async Task A_cancel_that_comes_after_the_change_lapsed_does_not_send_the_owner_to_an_empty_page()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var open = await OpenFormAsync(h, token, "mrtr");
        var (call, answer) = (open.Call, open.Answer);
        h.TimeProvider.Advance(WriteApproval.Lifetime + TimeSpan.FromSeconds(1));
        answer.SetResult(Harness.Owner("cancel"));
        Assert.Contains("This change is not waiting at " + Page, await call.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task An_approval_has_its_own_ten_minutes_and_a_second_click_does_not_stretch_them()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "cancels, mrtr");
        await CallAsync(mcp);
        var id = IdOn(await PageAsync(h));
        h.TimeProvider.Advance(TimeSpan.FromMinutes(9));
        await DecideAsync(h, id);
        h.TimeProvider.Advance(TimeSpan.FromMinutes(9)); // 18 after the asking, 9 after the yes
        Assert.Contains("Approved, not sent yet", await PageAsync(h));
        await DecideAsync(h, id);
        h.TimeProvider.Advance(TimeSpan.FromMinutes(2));
        Assert.Contains("No changes are waiting", await PageAsync(h));
    }

    [Fact]
    public async Task Asking_again_does_not_stretch_an_approval()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        var waiting = h.App.Services.GetRequiredService<WaitingChanges>();
        var user = Signed("sub-1");
        var id = waiting.Ask(user, "k", "t", "f", "c")!.Id;
        Assert.NotNull(waiting.Decide(new OAuthUser { Subject = "sub-1" }, id, approve: true));
        h.TimeProvider.Advance(TimeSpan.FromMinutes(9));
        waiting.Ask(user, "k", "t", "f", "c");
        h.TimeProvider.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(WaitingChanges.Verdict.None, waiting.Take("k"));
    }

    [Theory]
    [InlineData("mrtr")]
    [InlineData("session")]
    public async Task A_form_sent_while_the_page_was_full_ends_with_the_change_too(string path)
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "no form, mrtr");
        await CallAsync(mcp, "first.test");
        await DecideAsync(h, IdOn(await PageAsync(h)));
        for (var i = 1; i < WaitingChanges.Max; i++) await CallAsync(mcp, $"d{i}.test");
        await using var open = await OpenFormAsync(h, token, path);
        Assert.DoesNotContain("x.test", await PageAsync(h));

        // A place comes free, and the same change is listed and approved on the page.
        Assert.Contains("new", await CallAsync(mcp, "first.test"));
        Assert.Contains("waits for them at " + Page, await CallAsync(mcp));
        Assert.Contains("x.test", await PageAsync(h));
        var waiting = h.App.Services.GetRequiredService<WaitingChanges>();
        var owner = new OAuthUser { Subject = OwnerSubject };
        var id = waiting.For(owner).Single(c => c.Change.Form.Contains("x.test", StringComparison.Ordinal)).Change.Id;
        Assert.NotNull(waiting.Decide(owner, id, approve: true));

        // On a session the open call takes the approval; otherwise the next call does, and the old form's tick is too late.
        if (path == "session") Assert.Contains("new", await open.Call.WaitAsync(TimeSpan.FromSeconds(30)));
        else
        {
            Assert.Contains("new", await CallAsync(mcp));
            open.Answer.SetResult(Harness.Owner("accept"));
            await open.Call.WaitAsync(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(2, Posts(h)); // first.test and x.test, once each
    }

    [Fact]
    public async Task A_decline_frees_its_place_on_the_page()
    {
        var (h, _) = await StartAsync();
        await using var _1 = h;
        var waiting = h.App.Services.GetRequiredService<WaitingChanges>();
        var owner = new OAuthUser { Subject = "sub-1" };
        var user = Signed("sub-1");
        for (var i = 0; i < WaitingChanges.Max; i++) Assert.NotNull(waiting.Ask(user, $"k{i}", "t", "f", "c", mustList: true));
        Assert.Null(waiting.Ask(user, "new", "t", "f", "c", mustList: true));
        Assert.NotNull(waiting.Ask(Signed("sub-2"), "theirs", "t", "f", "c", mustList: true)); // the limit is each owner's own
        Assert.NotNull(waiting.Decide(owner, waiting.For(owner)[0].Change.Id, approve: false));
        Assert.NotNull(waiting.Ask(user, "new", "t", "f", "c", mustList: true));
        Assert.Equal(WaitingChanges.Max, waiting.For(owner).Count);
    }

    [Fact]
    public async Task With_too_many_changes_open_no_form_goes_out_that_could_not_be_ended()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        var waiting = h.App.Services.GetRequiredService<WaitingChanges>();
        for (var i = 0; i < WaitingChanges.MaxOpen; i++) Assert.NotNull(waiting.Ask(Signed(OwnerSubject), $"k{i}", "t", "f", "c"));
        foreach (var path in new[] { "mrtr", "session" })
        {
            var asked = false;
            await using var mcp = await ConnectAsync(h, token, "ticks, " + path, _ => { asked = true; return new(Harness.Owner("accept")); });
            Assert.Contains("too many changes", await CallAsync(mcp));
            Assert.False(asked);
        }
        Assert.Equal(0, Posts(h));

        // The answer tells the owner to decline something, so that has to make room.
        Assert.NotNull(waiting.Decide(new OAuthUser { Subject = OwnerSubject }, waiting.For(new OAuthUser { Subject = OwnerSubject })[0].Change.Id, approve: false));
        Assert.NotNull(waiting.Ask(Signed(OwnerSubject), "one more", "t", "f", "c"));
    }

    [Fact]
    public async Task A_form_listed_just_after_the_owner_s_no_cannot_send_the_change()
    {
        var (h, _) = await StartAsync();
        await using var _1 = h;
        var waiting = h.App.Services.GetRequiredService<WaitingChanges>();
        var user = Signed("sub-1");
        var id = waiting.Ask(user, "k", "t", "f", "c")!.Id;
        Assert.NotNull(waiting.Decide(new OAuthUser { Subject = "sub-1" }, id, approve: false));
        var late = "late\n" + (h.TimeProvider.GetTimestamp() + h.TimeProvider.TimestampFrequency * 60);
        waiting.Ask(user, "k", "t", "f", "c", late);
        Assert.False(waiting.SpendForm(late, "k"));
        Assert.Equal(WaitingChanges.Verdict.Declined, waiting.Take("k"));
    }

    [Fact]
    public async Task The_page_names_the_client_that_asked_last()
    {
        var (h, _) = await StartAsync();
        await using var _1 = h;
        var waiting = h.App.Services.GetRequiredService<WaitingChanges>();
        waiting.Ask(Signed("sub-1"), "k", "t", "f", "first app");
        waiting.Ask(Signed("sub-1"), "k", "t", "f", "second app");
        Assert.Equal("second app", Assert.Single(waiting.For(new OAuthUser { Subject = "sub-1" })).Change.Client);
    }

    [Fact]
    public async Task A_change_too_big_to_show_whole_is_refused_without_the_form_too()
    {
        var (h, token) = await StartAsync();
        await using var _ = h;
        await using var mcp = await ConnectAsync(h, token, "no form, mrtr");
        Assert.Contains("Make a smaller change", await CallAsync(mcp, new string('x', WriteApproval.MaxForm)));
        Assert.Contains("No changes are waiting", await PageAsync(h));
    }

    private static ClaimsPrincipal Signed(string sub, Listener listener = Listener.Public, string? bound = null) =>
        new(new ClaimsIdentity([new Claim("sub", sub), SessionBinding.Claim(listener, bound ?? sub)], "test"));

    [Fact]
    public async Task Only_a_caller_signed_in_on_the_public_side_has_a_page()
    {
        await using var h = await PublicHarness.StartAsync(writes: true);
        var waiting = h.App.Services.GetRequiredService<WaitingChanges>();
        Assert.Equal(Page, waiting.PageFor(Signed("sub-1")));
        Assert.Null(waiting.PageFor(Signed("sub-1", Listener.Tailnet)));
        Assert.Null(waiting.PageFor(Signed("sub-1", Listener.Lan)));
        Assert.Null(waiting.PageFor(Signed("sub-1", bound: "sub-2")));
        Assert.Null(waiting.PageFor(Signed(AccessTokenHandler.Subject)));
        Assert.Null(waiting.PageFor(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "sub-1")], "test"))));
        Assert.Null(waiting.PageFor(null));
    }

    [Fact]
    public void An_approval_is_bound_to_the_tool_the_request_the_arguments_and_the_caller()
    {
        static Dictionary<string, JsonElement> Args(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        var me = new WriteApproval.Holder("mrtr", "", "public:a", "a@example.test");
        var args = Args("""{"body":{"domain":"x.test"}}""");
        var key = WriteApproval.PageKey(Tool, PostPath, args, me);
        Assert.Equal(key, WriteApproval.PageKey(Tool, PostPath, Args("""{"confirm":"x","body":{"domain":"x.test"}}"""), me with { Via = "elicit", Session = "s" }));
        Assert.NotEqual(key, WriteApproval.PageKey("delete_dns_policy", PostPath, args, me));
        Assert.NotEqual(key, WriteApproval.PageKey(Tool, PostPath + "/1", args, me));
        Assert.NotEqual(key, WriteApproval.PageKey(Tool, PostPath, Args("""{"body":{"domain":"y.test"}}"""), me));
        Assert.NotEqual(key, WriteApproval.PageKey(Tool, PostPath, args, me with { Binding = "public:b" }));
        Assert.NotEqual(key, WriteApproval.PageKey(Tool, PostPath, args, me with { Login = "b@example.test" }));
    }
}
