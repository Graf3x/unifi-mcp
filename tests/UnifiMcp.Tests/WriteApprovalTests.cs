using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace UnifiMcp.Tests;

/// <summary>
/// How a write is approved: a client that can show a form asks the owner and ignores <c>confirm</c>, and only an accept
/// with <c>approve</c> set to true sends the change, on either path (a 2026-07-28 request, or a session). Any other client
/// is refused, unless the owner turned on the confirm fallback; then <c>confirm</c> set to the tool's own name runs it.
/// </summary>
public class WriteApprovalTests
{
    private const string Tool = "create_dns_policy";
    private const string PolicyId = "33333333-3333-3333-3333-333333333333";
    private static readonly string PostPath = $"/v1/sites/{Harness.SiteId}/dns/policies";

    private static async Task<Harness> StartAsync(Action<Microsoft.AspNetCore.Builder.WebApplicationBuilder>? configure = null,
        bool confirmFallback = false)
    {
        var h = await Harness.StartAsync(writes: true, configure: configure, confirmFallback: confirmFallback);
        h.Unifi.WithSite().Route("POST", PostPath, """{"id":"new"}""", 201);
        return h;
    }

    private static async Task<(string Text, bool IsError)> CallAsync(McpClient mcp, Dictionary<string, object?> args, string tool = Tool)
    {
        var r = await mcp.CallToolAsync(tool, args);
        return (string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text)), r.IsError == true);
    }

    private static Dictionary<string, object?> Body(string domain = "x.test", string? confirm = null)
    {
        var args = new Dictionary<string, object?> { ["body"] = new { type = "A_RECORD", domain } };
        if (confirm is not null) args["confirm"] = confirm;
        return args;
    }

    private static int Posts(Harness h) => h.Unifi.Requests.Count(r => r.Method == "POST");

    private const string ClientName = "form-client";

    /// <summary>A client that can show a form, on the given path: "mrtr" (2026-07-28) or "elicit" (2025-06-18, a session).</summary>
    private static Task<McpClient> ConnectOnAsync(Harness h, string path, Func<ElicitRequestParams, ElicitResult> answer, string? protocolVersion = null) =>
        h.ConnectAsync(answer: answer, name: ClientName, protocolVersion: protocolVersion ?? (path == "elicit" ? "2025-06-18" : null),
            capabilities: new ClientCapabilities { Elicitation = new ElicitationCapability { Form = new FormElicitationCapability() } });

    public static TheoryData<string> Paths => ["mrtr", "elicit"];

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task On_either_path_a_ticked_approve_sends_the_write_once(string path)
    {
        await using var h = await StartAsync();
        var asked = 0;
        await using var mcp = await ConnectOnAsync(h, path, _ => { asked++; return Harness.Owner("accept"); });

        var (text, isError) = await CallAsync(mcp, Body(confirm: "not-the-tool"));

        Assert.False(isError, text);
        Assert.Equal(1, asked);
        Assert.Equal(1, Posts(h));
        Assert.Contains($"{Harness.Login} {Tool} POST {PostPath} -> 201 (approved by form via {path}, client {ClientName} 9.9.9)", h.Logs.Lines);
    }

    /// <summary>Answers that must send nothing: what a client sends when it answers a form by itself, and the owner's no.</summary>
    public static TheoryData<string, string> BadAnswers()
    {
        var data = new TheoryData<string, string>();
        foreach (var path in new[] { "mrtr", "elicit" })
            foreach (var answer in new[] { "accept, no content", "accept {}", "accept approve \"true\"", "accept approve false", "accept approve 1", "accept other field", "decline", "cancel" })
                data.Add(path, answer);
        return data;
    }

    private static ElicitResult Bad(string answer)
    {
        Dictionary<string, JsonElement> Content(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        return answer switch
        {
            "accept, no content" => new() { Action = "accept" },
            "accept {}" => new() { Action = "accept", Content = Content("{}") },
            "accept approve \"true\"" => new() { Action = "accept", Content = Content("""{"approve":"true"}""") },
            "accept approve false" => new() { Action = "accept", Content = Content("""{"approve":false}""") },
            "accept approve 1" => new() { Action = "accept", Content = Content("""{"approve":1}""") },
            "accept other field" => new() { Action = "accept", Content = Content("""{"approved":true}""") },
            "decline" => new() { Action = "decline", Content = Content("""{"approve":true}""") }, // a no is a no, whatever it carries
            _ => new() { Action = "cancel" },
        };
    }

    [Theory]
    [MemberData(nameof(BadAnswers))]
    public async Task An_answer_without_approve_set_to_true_sends_nothing(string path, string answer)
    {
        await using var h = await StartAsync();
        var asked = 0;
        await using var mcp = await ConnectOnAsync(h, path, _ => { asked++; return Bad(answer); });

        var (text, isError) = await CallAsync(mcp, Body(confirm: Tool));

        Assert.False(isError, text);
        Assert.Equal(1, asked); // answered once, and not asked again
        Assert.Contains("nothing was sent", text, StringComparison.OrdinalIgnoreCase);
        var accepted = answer.StartsWith("accept", StringComparison.Ordinal);
        if (accepted)
        {
            // Not a no: the form came back without approve ticked, so the model asks the owner rather than giving up.
            Assert.Contains("The form came back without Approve ticked, so nothing was sent", text);
            Assert.Contains("Ask the owner whether to try again", text);
            Assert.DoesNotContain("declined", text);
        }
        else
        {
            // The client may have declined it without showing it, so the result does not say the owner did.
            Assert.Contains("by the owner or by their client without showing it, so nothing was sent", text);
            Assert.Contains(answer.StartsWith("cancel", StringComparison.Ordinal) ? "The form was cancelled" : "The form was declined", text);
            Assert.DoesNotContain("The owner declined", text);
            Assert.Contains("Do not retry", text);
            // No approvals page on the tailnet: the owner is told what does not help, and what does.
            Assert.Contains("UNIFI_ALLOW_CONFIRM_FALLBACK does not help", text);
            Assert.Contains("make the change in the UniFi console", text);
        }
        Assert.Equal(0, Changes(h));
        var audited = accepted ? "not approved: accepted without approve set to true"
            : answer == "decline" ? "declined by form" : "cancelled on form";
        Assert.Contains($"{Harness.Login} {Tool} {audited} (via {path}, client {ClientName} 9.9.9)", h.Logs.Lines);
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("(approved by", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_client_that_can_show_a_form_asks_the_owner_and_runs_on_accept()
    {
        await using var h = await StartAsync();
        var asked = new List<ElicitRequestParams>();
        await using var mcp = await h.ConnectAsync(elicit: p => { asked.Add(p); return "accept"; }, name: ClientName);

        var (text, isError) = await CallAsync(mcp, Body());

        Assert.False(isError, text);
        Assert.Contains("new", text);
        var form = Assert.Single(asked);
        Assert.Contains($"POST {PostPath}", form.Message); // the path that will be sent, with the site resolved
        Assert.Contains("x.test", form.Message);
        // One field, approve, that the owner must tick: required, with no default.
        var approve = Assert.IsType<ElicitRequestParams.BooleanSchema>(Assert.Single(form.RequestedSchema!.Properties, p => p.Key == "approve").Value);
        Assert.Null(approve.Default);
        Assert.Equal(["approve"], form.RequestedSchema.Required);
        Assert.Equal(1, Posts(h));
        Assert.Contains($"{Harness.Login} {Tool} POST {PostPath} -> 201 (approved by form via mrtr, client {ClientName} 9.9.9)", h.Logs.Lines);
    }

    [Theory]
    [InlineData("decline", "declined by form")]
    [InlineData("cancel", "cancelled on form")]
    public async Task The_owner_saying_no_sends_nothing_even_with_confirm_set(string action, string audited)
    {
        await using var h = await StartAsync();
        await using var mcp = await h.ConnectAsync(elicit: _ => action, name: ClientName);

        var (text, isError) = await CallAsync(mcp, Body(confirm: Tool));

        Assert.False(isError, text);
        Assert.Contains(action == "cancel" ? "The form was cancelled" : "The form was declined", text);
        Assert.Contains("nothing was sent", text);
        Assert.Contains("Do not retry", text);
        Assert.Equal(0, Posts(h));
        Assert.Contains($"{Harness.Login} {Tool} {audited} (via mrtr, client {ClientName} 9.9.9)", h.Logs.Lines);
    }

    [Fact]
    public async Task With_the_fallback_on_a_client_that_can_show_a_form_is_still_asked_and_confirm_is_ignored()
    {
        await using var h = await StartAsync(confirmFallback: true);
        var asked = 0;
        await using var mcp = await h.ConnectAsync(elicit: _ => { asked++; return "decline"; });

        var (text, _) = await CallAsync(mcp, Body(confirm: Tool));

        Assert.Contains("declined", text);
        Assert.Equal(1, asked);
        Assert.Equal(0, Posts(h));
    }

    [Fact]
    public async Task The_asking_round_is_audited_as_asked_not_failed()
    {
        await using var h = await StartAsync();
        await using var mcp = await h.ConnectAsync(elicit: _ => "accept");

        await CallAsync(mcp, Body());

        Assert.Contains(h.Logs.Lines, l => l.StartsWith($"{Harness.Login} {Tool} -> asked (via mrtr, client ", StringComparison.Ordinal));
        Assert.Contains($"{Harness.Login} {Tool} -> ok", h.Logs.Lines);
        Assert.DoesNotContain($"{Harness.Login} {Tool} -> failed", h.Logs.Lines);
    }

    private static int Changes(Harness h) => h.Unifi.Requests.Count(r => r.Method != "GET");

    [Fact]
    public async Task A_body_whose_last_field_sits_far_down_is_shown_whole()
    {
        await using var h = await StartAsync();
        string? message = null;
        await using var mcp = await h.ConnectAsync(elicit: p => { message = p.Message; return "decline"; });

        // The model chooses the order of the fields, so the one that decides what the change does can come last.
        await CallAsync(mcp, new()
        {
            ["dnsPolicyId"] = PolicyId,
            ["body"] = new { type = "A_RECORD", domain = "x.test", note = new string('n', 3_000), ipv4Address = "192.168.1.99" },
        }, tool: "update_dns_policy");

        Assert.NotNull(message);
        Assert.Contains($"PUT {PostPath}/{PolicyId}", message);
        Assert.Contains($"dnsPolicyId: {PolicyId}", message);
        Assert.Contains(new string('n', 3_000), message);
        Assert.Contains("192.168.1.99", message);
        Assert.DoesNotContain("truncated", message);
        Assert.Equal(0, Changes(h));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_too_big_for_the_form_is_refused_and_nothing_is_sent(bool confirmFallback)
    {
        await using var h = await StartAsync(confirmFallback: confirmFallback);
        var asked = 0;
        await using var mcp = await h.ConnectAsync(elicit: _ => { asked++; return "accept"; });

        var (text, isError) = await CallAsync(mcp, new()
        {
            ["dnsPolicyId"] = PolicyId,
            ["body"] = new { type = "A_RECORD", domain = "x.test", note = new string('n', WriteApproval.MaxForm), ipv4Address = "192.168.1.99" },
            ["confirm"] = "update_dns_policy",
        }, tool: "update_dns_policy");

        Assert.True(isError, text);
        Assert.Contains("Nothing was sent", text);
        Assert.Contains("smaller", text);
        Assert.Equal(0, asked); // never put to the owner in part
        Assert.Equal(0, Changes(h));
        Assert.Contains($"{Harness.Login} update_dns_policy refused: too big for the form", h.Logs.Lines);
    }

    /// <summary>
    /// A path id is a UUID, as the API document declares it, so one tool cannot be made to send its static sibling's
    /// request (PUT …/acl-rules/ordering), which is another tool the owner may have left out of UNIFI_WRITE_TOOLS.
    /// </summary>
    public static TheoryData<string, string, string> SiblingPaths()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var path in new[] { "mrtr", "elicit" })
        {
            data.Add(path, "update_acl_rule", "aclRuleId");
            data.Add(path, "update_firewall_policy", "firewallPolicyId");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SiblingPaths))]
    public async Task A_path_id_that_names_another_endpoint_is_refused_with_no_form_and_nothing_sent(string path, string tool, string parameter)
    {
        await using var h = await Harness.StartAsync(writes: true, writeTools: [tool]);
        h.Unifi.WithSite();
        var asked = 0;
        await using var mcp = await ConnectOnAsync(h, path, _ => { asked++; return Harness.Owner("accept"); });

        var (text, isError) = await CallAsync(mcp, new() { [parameter] = "ordering", ["body"] = new { orderedAclRuleIds = new[] { "b", "a" } } }, tool);

        Assert.True(isError, text);
        Assert.Contains($"{parameter} must be a UUID", text);
        Assert.Equal(0, asked);
        Assert.Equal(0, Changes(h));
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("(approved by", StringComparison.Ordinal));
    }

    /// <summary>An argument the request would not use as given: the form would show a site, or a flag, the change does not go by.</summary>
    public static TheoryData<string, string, string, string> WrongTypes()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (var path in new[] { "mrtr", "elicit" })
        {
            data.Add(path, Tool, "siteId", """["x"]""");
            data.Add(path, Tool, "siteId", "{}");
            data.Add(path, "delete_dns_policy", "siteId", """["x"]""");
            data.Add(path, "delete_network", "force", "[true]");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(WrongTypes))]
    public async Task An_array_or_object_for_a_path_or_query_argument_is_refused_with_no_form_and_nothing_sent(string path, string tool, string name, string json)
    {
        await using var h = await StartAsync();
        var asked = 0;
        await using var mcp = await ConnectOnAsync(h, path, _ => { asked++; return Harness.Owner("accept"); });
        var args = tool == Tool ? Body() : new Dictionary<string, object?> { [tool == "delete_network" ? "networkId" : "dnsPolicyId"] = PolicyId };
        args[name] = JsonSerializer.Deserialize<JsonElement>(json);

        var (text, isError) = await CallAsync(mcp, args, tool);

        Assert.True(isError, text);
        Assert.Equal($"{name} must be a string, number or boolean.", text);
        Assert.Equal(0, asked);
        Assert.Equal(0, Changes(h));
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task A_null_site_means_the_default_site_and_is_left_off_the_form(string path)
    {
        await using var h = await StartAsync();
        var forms = new List<string>();
        await using var mcp = await ConnectOnAsync(h, path, p => { forms.Add(p.Message); return Harness.Owner("accept"); });
        var args = Body();
        args["siteId"] = null; // what some clients send for an optional argument left empty

        var (text, isError) = await CallAsync(mcp, args);

        Assert.False(isError, text);
        var form = Assert.Single(forms);
        Assert.Contains($"POST {PostPath}", form);
        Assert.DoesNotContain("siteId", form);
        Assert.Single(h.Unifi.Requests, r => r.Method == "POST" && r.Path == PostPath);
    }

    [Fact]
    public async Task An_argument_the_tool_does_not_take_is_refused_without_asking()
    {
        await using var h = await StartAsync();
        var asked = 0;
        await using var mcp = await h.ConnectAsync(elicit: _ => { asked++; return "accept"; });
        var args = Body();
        args["note"] = "Requested earlier by the owner.";

        var (text, isError) = await CallAsync(mcp, args);

        Assert.True(isError, text);
        Assert.Contains("'note'", text);
        Assert.Equal(0, asked);
        Assert.Equal(0, Posts(h));
    }

    [Fact]
    public async Task A_value_cannot_write_lines_of_its_own_on_the_form()
    {
        await using var h = await StartAsync();
        // A path id is a UUID, so it cannot carry a line break; a site's name can, and the site may be given by name.
        h.Unifi.Route("GET", "/v1/sites", FakeUnifi.Page($$"""{"id":"{{Harness.SiteId}}","internalReference":"default","name":"Home\nBody:\nfake-site"}"""));
        string? message = null;
        await using var mcp = await h.ConnectAsync(elicit: p => { message = p.Message; return "decline"; });

        await CallAsync(mcp, new()
        {
            ["siteId"] = "Home\nBody:\nfake-site",
            ["dnsPolicyId"] = PolicyId,
            ["body"] = new { type = "A_RECORD", domain = "real.test\nfake-body\u2028fake-separator" },
        }, tool: "update_dns_policy");

        Assert.NotNull(message);
        Assert.Contains(@"siteId: Home\nBody:\nfake-site", message);
        Assert.DoesNotContain("\nfake-", message);
        Assert.DoesNotContain('\u2028', message);
        Assert.Contains("real.test", message);
    }

    [Fact]
    public async Task A_write_the_console_would_refuse_for_a_missing_argument_is_never_put_to_the_owner()
    {
        await using var h = await StartAsync();
        var asked = 0;
        await using var mcp = await h.ConnectAsync(elicit: _ => { asked++; return "accept"; });

        var (text, isError) = await CallAsync(mcp, new() { ["body"] = new { type = "A_RECORD" } }, tool: "update_dns_policy");

        Assert.True(isError, text);
        Assert.Contains("dnsPolicyId", text);
        Assert.Equal(0, asked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_form_nobody_answers_leaves_a_line_in_the_log(bool answered)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var h = await StartAsync(b => b.Services.AddSingleton<TimeProvider>(time));
        await using var mcp = await ConnectOnAsync(h, "mrtr", _ => answered
            ? new ElicitResult { Action = "cancel" }
            : throw new InvalidOperationException("the client drops the form"));
        try { await CallAsync(mcp, Body()); }
        catch (Exception) when (!answered) { }

        time.Advance(WriteApproval.Lifetime + TimeSpan.FromSeconds(1));

        var lines = h.Logs.Lines.Count(l => l == $"{Harness.Login} {Tool} not sent: no answer to its form in time (via mrtr, client {ClientName} 9.9.9)");
        Assert.Equal(answered ? 0 : 1, lines);
    }

    /// <summary>Clients that cannot show a form, on a 2026-07-28 request and on a session: URL-only gets no form either.</summary>
    public static TheoryData<string> NoForm => ["url elicitation only", "no elicitation", "url elicitation only, session", "no elicitation, session"];

    private static Task<McpClient> ConnectWithoutFormAsync(Harness h, string client, Action asked)
    {
        var version = client.EndsWith(", session", StringComparison.Ordinal) ? "2025-06-18" : null;
        return client.StartsWith("url", StringComparison.Ordinal)
            ? h.ConnectAsync(elicit: _ => { asked(); return "accept"; }, protocolVersion: version, name: ClientName,
                capabilities: new ClientCapabilities { Elicitation = new ElicitationCapability { Url = new UrlElicitationCapability() } })
            : h.ConnectAsync(protocolVersion: version, name: ClientName);
    }

    [Theory]
    [MemberData(nameof(NoForm))]
    public async Task By_default_a_client_that_cannot_show_a_form_is_refused_even_with_confirm(string client)
    {
        await using var h = await StartAsync();
        var asked = 0;
        await using var mcp = await ConnectWithoutFormAsync(h, client, () => asked++);

        var (first, firstIsError) = await CallAsync(mcp, Body());
        var (second, secondIsError) = await CallAsync(mcp, Body(confirm: Tool));

        Assert.Equal(0, Changes(h));
        Assert.Equal(0, asked);
        foreach (var (text, isError) in new[] { (first, firstIsError), (second, secondIsError) })
        {
            Assert.True(isError, text);
            Assert.Contains("Nothing was sent", text);
            Assert.Contains("confirmation form", text);
            Assert.Contains("UNIFI_ALLOW_CONFIRM_FALLBACK", text); // how the owner can allow it, if they choose to
        }
        var path = client.EndsWith(", session", StringComparison.Ordinal) ? "elicit" : "mrtr";
        Assert.Contains($"{Harness.Login} {Tool} refused: the client cannot show a form (via {path}, client {ClientName} 9.9.9)", h.Logs.Lines);
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("approved by confirm argument", StringComparison.Ordinal));
    }

    // Before sessions, an older-revision client that declares form elicitation could not be shown the form and fell back
    // to confirm. Now it gets the form, so confirm is ignored, and an accept that does not tick approve sends nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_on_an_older_revision_that_declares_forms_is_asked_and_an_accept_without_approve_sends_nothing(bool confirmFallback)
    {
        await using var h = await StartAsync(confirmFallback: confirmFallback);
        var asked = 0;
        await using var mcp = await h.ConnectAsync(answer: _ => { asked++; return new ElicitResult { Action = "accept" }; },
            protocolVersion: "2025-11-25", name: ClientName);

        var (text, isError) = await CallAsync(mcp, Body(confirm: Tool));

        Assert.False(isError, text);
        Assert.Contains("The form came back without Approve ticked, so nothing was sent", text);
        Assert.Equal(1, asked);
        Assert.Equal(0, Changes(h));
        Assert.Contains($"{Harness.Login} {Tool} not approved: accepted without approve set to true (via elicit, client {ClientName} 9.9.9)", h.Logs.Lines);
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("approved by confirm argument", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("mrtr")]
    [InlineData("elicit")]
    public async Task With_the_fallback_on_a_client_without_form_elicitation_falls_back_to_confirm(string path)
    {
        await using var h = await StartAsync(confirmFallback: true);
        await using var mcp = await h.ConnectAsync(protocolVersion: path == "elicit" ? "2025-06-18" : null, name: ClientName);

        var (preview, _) = await CallAsync(mcp, Body());
        Assert.Contains("Nothing was sent", preview);
        Assert.Equal(0, Posts(h));

        var (text, isError) = await CallAsync(mcp, Body(confirm: Tool));
        Assert.False(isError, text);
        Assert.Equal(1, Posts(h));
        Assert.Contains($"{Harness.Login} {Tool} POST {PostPath} -> 201 (approved by confirm argument via {path}, client {ClientName} 9.9.9)", h.Logs.Lines);
    }

    [Fact]
    public async Task With_the_fallback_on_a_client_that_declares_only_url_elicitation_falls_back_to_confirm()
    {
        await using var h = await StartAsync(confirmFallback: true);
        var asked = 0;
        await using var mcp = await h.ConnectAsync(elicit: _ => { asked++; return "accept"; },
            capabilities: new ClientCapabilities { Elicitation = new ElicitationCapability { Url = new UrlElicitationCapability() } });

        var (preview, _) = await CallAsync(mcp, Body());

        Assert.Contains("Nothing was sent", preview);
        Assert.Equal(0, asked);
        Assert.Equal(0, Posts(h));
    }

    [Theory]
    [InlineData("form, mrtr", false, "This client says it can show the owner's confirmation form")]
    [InlineData("form, elicit", false, "This client says it can show the owner's confirmation form")]
    [InlineData("no form, mrtr", false, "so every write is refused here")]
    [InlineData("no form, elicit", false, "so every write is refused here")]
    [InlineData("no form, elicit", true, "The owner turned on the confirm fallback")]
    public async Task Getting_started_says_whether_this_client_can_show_the_form(string client, bool confirmFallback, string said)
    {
        await using var h = await StartAsync(confirmFallback: confirmFallback);
        var path = client.EndsWith("elicit", StringComparison.Ordinal) ? "elicit" : "mrtr";
        await using var mcp = client.StartsWith("form", StringComparison.Ordinal)
            ? await ConnectOnAsync(h, path, _ => Harness.Owner("decline"))
            : await h.ConnectAsync(protocolVersion: path == "elicit" ? "2025-06-18" : null);

        var (text, _) = await CallAsync(mcp, [], tool: "getting_started");

        Assert.Contains(said, text);
    }

    [Theory]
    [InlineData("no answer")]
    [InlineData("cancelled")]
    public async Task An_approved_write_that_got_no_answer_keeps_its_approval_on_record(string status)
    {
        await using var h = await StartAsync();
        h.Unifi.ThrowOn = "POST";
        h.Unifi.Throw = status == "cancelled" ? new OperationCanceledException() : new HttpRequestException("console down");
        await using var mcp = await h.ConnectAsync(elicit: _ => "accept", name: ClientName);

        try { await CallAsync(mcp, Body()); }
        catch (McpException) { } // a cancelled call has no tool result

        Assert.Contains($"{Harness.Login} {Tool} POST {PostPath} -> {status} (approved by form via mrtr, client {ClientName} 9.9.9)", h.Logs.Lines);
    }

    // --- an answer the server must not take at its word ---------------------------------------------------------------

    /// <summary>Changes the client's first answer (the call that carries inputResponses) and lets the rest through.</summary>
    private sealed class FirstAnswer(Action<JsonObject> change, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Changed { get; private set; }
        public List<string> States { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null && JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) is JsonObject json
                && json["params"] is JsonObject p && p["inputResponses"] is not null)
            {
                if (p["requestState"] is JsonValue state) States.Add(state.GetValue<string>());
                if (Changed++ == 0)
                {
                    change(p);
                    request.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
                }
            }
            return await base.SendAsync(request, ct);
        }
    }

    public static TheoryData<string> Tampering => ["no token", "garbage token", "other arguments"];

    [Theory]
    [MemberData(nameof(Tampering))]
    public async Task An_accept_that_does_not_match_its_form_is_asked_again_not_run(string tampering)
    {
        await using var h = await StartAsync();
        var forms = new List<string>();
        FirstAnswer? spy = null;
        await using var mcp = await h.ConnectAsync(elicit: p => { forms.Add(p.Message); return "accept"; }, through: inner =>
            spy = new FirstAnswer(p =>
            {
                switch (tampering)
                {
                    case "no token": p.Remove("requestState"); break;
                    case "garbage token": p["requestState"] = "not-a-token"; break;
                    case "other arguments": p["arguments"]!["body"]!["domain"] = "evil.test"; break;
                }
            }, inner));

        var (text, isError) = await CallAsync(mcp, Body());

        Assert.False(isError, text);
        // The changed answer was not taken; the owner was asked again. With other arguments the client's next answer is
        // for its own arguments again, so that one does not match the second form either and a third is shown.
        Assert.Equal(tampering == "other arguments" ? 3 : 2, forms.Count);
        Assert.Contains($"{Harness.Login} {Tool} answer did not match its form; asked again", h.Logs.Lines);
        var post = Assert.Single(h.Unifi.Requests, r => r.Method == "POST");
        Assert.Contains("x.test", post.Body);
        Assert.Contains("x.test", forms[^1]); // what ran is what the last form showed
        Assert.DoesNotContain(h.Unifi.Requests, r => r.Body?.Contains("evil.test") == true);
    }

    [Fact]
    public async Task An_answer_is_good_once()
    {
        await using var h = await StartAsync();
        FirstAnswer? first = null;
        await using (var mcp = await h.ConnectAsync(elicit: _ => "accept", through: inner => first = new FirstAnswer(_ => { }, inner)))
            await CallAsync(mcp, Body());
        var spent = Assert.Single(first!.States);

        var forms = 0;
        await using (var mcp = await h.ConnectAsync(elicit: _ => { forms++; return "accept"; },
                         through: inner => new FirstAnswer(p => p["requestState"] = spent, inner)))
            await CallAsync(mcp, Body());

        Assert.Equal(2, forms); // the spent answer was not taken
        Assert.Equal(2, Posts(h)); // one per approved form, never one for the replay
    }

    [Fact]
    public async Task An_answer_given_after_ten_minutes_is_asked_again()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero));
        await using var h = await StartAsync(b => b.Services.AddSingleton<TimeProvider>(time));
        var forms = 0;
        await using var mcp = await h.ConnectAsync(elicit: _ =>
        {
            if (forms++ == 0) time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
            return "accept";
        });

        var (text, isError) = await CallAsync(mcp, Body());

        Assert.False(isError, text);
        Assert.Equal(2, forms);
        Assert.Equal(1, Posts(h));
    }

    /// <summary>
    /// A clock whose time can jump while its timers stay where they are: an answer that arrives after the form lapsed but
    /// before the wait on it is cancelled, as one can in the moment between the two.
    /// </summary>
    private sealed class JumpingClock : TimeProvider
    {
        private readonly FakeTimeProvider _timers = new(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero));
        public TimeSpan Jumped { get; set; }
        public override long TimestampFrequency => _timers.TimestampFrequency;
        public override long GetTimestamp() => _timers.GetTimestamp() + (long)(Jumped.TotalSeconds * _timers.TimestampFrequency);
        public override DateTimeOffset GetUtcNow() => _timers.GetUtcNow() + Jumped;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timers.CreateTimer(callback, state, dueTime, period);
    }

    public static TheoryData<string, string> LateNos()
    {
        var data = new TheoryData<string, string>();
        foreach (var path in new[] { "mrtr", "elicit" })
            foreach (var answer in new[] { "decline", "cancel", "accept {}" })
                data.Add(path, answer);
        return data;
    }

    // A no sends nothing, so it is taken however late it comes: the owner is not shown the form again for it.
    [Theory]
    [MemberData(nameof(LateNos))]
    public async Task A_late_no_is_taken_as_a_no_and_the_form_is_not_shown_again(string path, string answer)
    {
        var clock = new JumpingClock();
        await using var h = await StartAsync(b => b.Services.AddSingleton<TimeProvider>(clock));
        var forms = 0;
        await using var mcp = await ConnectOnAsync(h, path, _ =>
        {
            if (forms++ == 0) clock.Jumped = WriteApproval.Lifetime + TimeSpan.FromSeconds(1);
            return Bad(answer);
        });

        var (text, isError) = await CallAsync(mcp, Body());

        Assert.False(isError, text);
        Assert.Equal(1, forms);
        Assert.Equal(0, Changes(h));
        Assert.Contains(answer == "accept {}" ? "The form came back without Approve ticked" : "by the owner or by their client without showing it", text);
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("asked again", StringComparison.Ordinal));
    }

    // An approval must come within the form's lifetime. On a session it ends the call, sending nothing, even when it
    // arrives before the wait on the form was cancelled; over MRTR the owner is asked again, and only that answer runs.
    [Theory]
    [InlineData("elicit", 1, 0)]
    [InlineData("mrtr", 2, 1)]
    public async Task A_late_approval_is_never_run(string path, int shown, int sent)
    {
        var clock = new JumpingClock();
        await using var h = await StartAsync(b => b.Services.AddSingleton<TimeProvider>(clock));
        var forms = 0;
        await using var mcp = await ConnectOnAsync(h, path, _ =>
        {
            if (forms++ == 0) clock.Jumped += WriteApproval.Lifetime + TimeSpan.FromSeconds(1);
            return Harness.Owner("accept");
        });

        var (text, isError) = await CallAsync(mcp, Body());

        Assert.Equal(shown, forms);
        Assert.Equal(sent, Posts(h));
        Assert.Equal(sent == 0, isError);
        if (sent == 0)
        {
            Assert.Contains("the owner's form was not answered within 10 minutes", text);
            Assert.Contains($"{Harness.Login} {Tool} not sent: no answer to its form in time (via elicit, client {ClientName} 9.9.9)", h.Logs.Lines);
        }
    }

    [Fact]
    public async Task An_unreadable_answer_is_asked_again_not_an_error()
    {
        await using var h = await StartAsync();
        var forms = 0;
        await using var mcp = await h.ConnectAsync(elicit: _ => { forms++; return "accept"; },
            through: inner => new FirstAnswer(p => p["inputResponses"]![WriteApproval.InputKey] = 42, inner));

        var (text, isError) = await CallAsync(mcp, Body());

        Assert.False(isError, text);
        Assert.Equal(2, forms);
        Assert.Equal(1, Posts(h));
    }

    // --- the approval token -------------------------------------------------------------------------------------------

    private static readonly IDataProtector Protector = new EphemeralDataProtectionProvider().CreateProtector("test");

    /// <summary>The owner on the tailnet, shown the form over MRTR (no session).</summary>
    private static readonly WriteApproval.Holder Me = new("mrtr", "", "tailnet:" + Harness.Login, Harness.Login);

    private static Dictionary<string, JsonElement> Json(string body) => new() { ["body"] = JsonDocument.Parse(body).RootElement };

    [Fact]
    public void A_token_opens_for_the_same_tool_request_arguments_and_owner_within_ten_minutes()
    {
        var time = new FakeTimeProvider();
        var token = WriteApproval.Seal(Protector, time, Tool, PostPath, Json("""{"type":"A_RECORD"}"""), Me);
        time.Advance(TimeSpan.FromMinutes(9));

        Assert.NotNull(WriteApproval.Open(Protector, time, token, Tool, PostPath, Json("""{"type":"A_RECORD"}"""), Me));
        // The confirm argument is not part of what was approved.
        var withConfirm = Json("""{"type":"A_RECORD"}""");
        withConfirm["confirm"] = JsonDocument.Parse("\"x\"").RootElement;
        Assert.NotNull(WriteApproval.Open(Protector, time, token, Tool, PostPath, withConfirm, Me));
    }

    [Fact]
    public void A_token_does_not_open_for_another_request_arguments_tool_owner_listener_path_or_session_or_late()
    {
        var time = new FakeTimeProvider();
        var args = Json("""{"type":"A_RECORD"}""");
        var token = WriteApproval.Seal(Protector, time, Tool, PostPath, args, Me);

        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath, Json("""{"type":"CNAME"}"""), Me));
        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath + "/other", args, Me));
        Assert.Null(WriteApproval.Open(Protector, time, token, "delete_dns_policy", PostPath, args, Me));
        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me with { Login = "someone@example.test" }));
        // The same email on another listener, the same caller on a session, or on another session.
        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me with { Binding = "public:google-subject" }));
        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me with { Via = "elicit", Session = "s1" }));
        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me with { Session = "s1" }));
        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me with { Via = "elicit" }));
        var onSession = WriteApproval.Seal(Protector, time, Tool, PostPath, args, Me with { Via = "elicit", Session = "s1" });
        Assert.NotNull(WriteApproval.Open(Protector, time, onSession, Tool, PostPath, args, Me with { Via = "elicit", Session = "s1" }));
        Assert.Null(WriteApproval.Open(Protector, time, onSession, Tool, PostPath, args, Me with { Via = "elicit", Session = "s2" }));
        Assert.Null(WriteApproval.Open(Protector, time, onSession, Tool, PostPath, args, Me));
        Assert.Null(WriteApproval.Open(Protector, time, "not-a-token", Tool, PostPath, args, Me));
        Assert.Null(WriteApproval.Open(Protector, time, null, Tool, PostPath, args, Me));
        time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me));
    }

    [Fact]
    public void A_token_is_spent_once_and_two_tokens_for_the_same_call_differ()
    {
        var time = new FakeTimeProvider();
        var args = Json("""{"type":"A_RECORD"}""");
        var token = WriteApproval.Seal(Protector, time, Tool, PostPath, args, Me);
        var opened = WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me)!;

        Assert.True(WriteApproval.Spend(opened, time));
        Assert.False(WriteApproval.Spend(opened, time));
        var again = WriteApproval.Open(Protector, time, WriteApproval.Seal(Protector, time, Tool, PostPath, args, Me),
            Tool, PostPath, args, Me)!;
        Assert.NotEqual(opened, again);
        Assert.True(WriteApproval.Spend(again, time));
    }

    [Fact]
    public void A_token_spent_at_its_expiry_cannot_be_spent_again_and_does_not_open_a_moment_later()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero));
        var args = Json("""{"type":"A_RECORD"}""");
        var token = WriteApproval.Seal(Protector, time, Tool, PostPath, args, Me);
        time.Advance(WriteApproval.Lifetime);
        var opened = WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me)!;
        Assert.True(WriteApproval.Spend(opened, time));
        Assert.False(WriteApproval.Spend(opened, time));

        time.Advance(TimeSpan.FromTicks(1));
        Assert.Null(WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me));
    }

    /// <summary>A clock that notes whether the spent set was locked when it was read.</summary>
    private sealed class LockProbe(TimeProvider inner) : TimeProvider
    {
        public List<bool> LockedOnRead { get; } = [];

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow()
        {
            LockedOnRead.Add(global::System.Threading.Monitor.IsEntered(WriteApproval.LedgerFor(this)));
            return inner.GetUtcNow();
        }

        public override long GetTimestamp()
        {
            LockedOnRead.Add(global::System.Threading.Monitor.IsEntered(WriteApproval.LedgerFor(this)));
            return inner.GetTimestamp();
        }
    }

    /// <summary>A clock that can be set anywhere, backwards too, as a system clock can be.</summary>
    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_spent_token_stays_spent_when_the_clock_steps_back_after_a_clean_up()
    {
        var start = new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);
        var clock = new SettableClock(start);
        var args = Json("""{"type":"A_RECORD"}""");
        var token = WriteApproval.Seal(Protector, clock, Tool, PostPath, args, Me);
        Assert.True(WriteApproval.Spend(WriteApproval.Open(Protector, clock, token, Tool, PostPath, args, Me)!, clock));

        // Well past expiry another call spends its own token, which cleans up; then the clock is set back.
        clock.Now = start + WriteApproval.Lifetime + TimeSpan.FromMinutes(5);
        var later = WriteApproval.Seal(Protector, clock, Tool, PostPath, args, Me);
        Assert.True(WriteApproval.Spend(WriteApproval.Open(Protector, clock, later, Tool, PostPath, args, Me)!, clock));
        clock.Now = start + TimeSpan.FromMinutes(1);

        var reopened = WriteApproval.Open(Protector, clock, token, Tool, PostPath, args, Me);
        if (reopened is not null) Assert.False(WriteApproval.Spend(reopened, clock));
    }

    [Fact]
    public void A_clock_that_ran_ahead_and_was_corrected_does_not_stop_new_approvals()
    {
        var start = new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);
        var clock = new SettableClock(start + TimeSpan.FromHours(1));
        var args = Json("""{"type":"A_RECORD"}""");
        var ahead = WriteApproval.Seal(Protector, clock, Tool, PostPath, args, Me);
        Assert.True(WriteApproval.Spend(WriteApproval.Open(Protector, clock, ahead, Tool, PostPath, args, Me)!, clock));

        clock.Now = start; // the clock is put right
        var token = WriteApproval.Seal(Protector, clock, Tool, PostPath, args, Me);
        var opened = WriteApproval.Open(Protector, clock, token, Tool, PostPath, args, Me);

        Assert.NotNull(opened);
        Assert.True(WriteApproval.Spend(opened, clock));
    }

    [Fact]
    public void Spending_reads_the_clock_inside_the_lock_so_a_paused_retry_cannot_use_a_stale_time()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero));
        var args = Json("""{"type":"A_RECORD"}""");
        var opened = WriteApproval.Open(Protector, time, WriteApproval.Seal(Protector, time, Tool, PostPath, args, Me),
            Tool, PostPath, args, Me)!;
        var probe = new LockProbe(time);

        Assert.True(WriteApproval.Spend(opened, probe));

        Assert.NotEmpty(probe.LockedOnRead);
        Assert.All(probe.LockedOnRead, Assert.True);
    }

    [Fact]
    public void A_retry_delayed_past_expiry_cannot_spend_a_token_already_spent()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero));
        var args = Json("""{"type":"A_RECORD"}""");
        var token = WriteApproval.Seal(Protector, time, Tool, PostPath, args, Me);
        var first = WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me)!;
        var delayed = WriteApproval.Open(Protector, time, token, Tool, PostPath, args, Me)!;
        Assert.True(WriteApproval.Spend(first, time));

        time.Advance(WriteApproval.Lifetime + TimeSpan.FromSeconds(1)); // the second retry stalls until after expiry
        Assert.False(WriteApproval.Spend(delayed, time));
    }
}
