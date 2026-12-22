using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UnifiMcp;

/// <summary>
/// Whether a write may run, and how the owner approved it. A client that can show a form (one that declares form
/// elicitation) gets one: the whole change, with one field, <c>approve</c>, that the owner must tick. Only an accept whose
/// <c>approve</c> is the JSON <c>true</c> sends the change; an accept without it (as a client sends when it answers a form
/// by itself), a decline and a cancel send nothing. <c>confirm</c> is ignored, so the model cannot approve its own write
/// with a tool call. The answer is the client's word: a modified client, or a program that holds the caller's access, can
/// send <c>approve: true</c> itself, and nothing here can tell (docs/adr/0003, a known limit in SECURITY.md).
/// A change too big to show whole on the form is refused. A client can say it shows forms and not do it, so a change from
/// a client the owner signed in also waits on the owner's approvals page (<see cref="WaitingChanges"/>), and the same call
/// made again picks the approval up. Any other client without the form is refused every write, unless the owner set
/// UNIFI_ALLOW_CONFIRM_FALLBACK=true (<see cref="Settings.AllowConfirmFallback"/>): then <c>confirm</c> set to the tool's
/// own name runs it, which means the model approves its own writes on that client.
/// </summary>
/// <remarks>
/// The form travels one of two ways (docs/adr/0003). A 2026-07-28 request has no session ("mrtr"): the first call answers
/// "input required" with the form and a sealed token, and the client calls again with the owner's answer and the token.
/// The token names this tool, the request it will send, these exact arguments (less <c>confirm</c>) and whom it was shown
/// to, and how (<see cref="Holder"/>): the way it went, and the caller's binding (its listener and identity,
/// <see cref="SessionBinding"/>) as well as the login, because one email can sign in on two listeners. It lapses after
/// <see cref="Lifetime"/> and is spent by the answer it carries. An approval whose token does not open, or is spent, gets a
/// fresh form; a decline or a cancel needs no token, since it sends nothing. Tokens are sealed with a key that lives only
/// as long as the process: they need no more, and the connector's keyring (which may be broken or absent) cannot then take
/// writes down with it. Because a token cannot outlive the process, its lifetime is kept on the process's monotonic clock,
/// so setting the system clock (either way) neither revives a token nor stops new ones from opening.
/// A client that used the initialize handshake has a session ("elicit"): this sends the same form as
/// <c>elicitation/create</c> on the held tools/call stream, under a request id of its own (<see cref="AskAsync"/>), and
/// waits for the answer in the same call. Nothing leaves the call but the form, so there is no token: the wait is bound to
/// <see cref="Lifetime"/> on the host's clock, after which the form is withdrawn and nothing is sent, and the form is asked
/// once. The tool waits on the session, not on the request: if the tools/call request is gone by the time the owner
/// approves (the client left, a proxy cut the stream), nothing is sent, because nobody would see the result.
/// </remarks>
public static class WriteApproval
{
    public abstract record Decision;

    /// <summary>Send it. <paramref name="How"/> goes on the audit line.</summary>
    public sealed record Run(string How) : Decision;

    /// <summary>Send nothing, answer this.</summary>
    public sealed record Stop(CallToolResult Result) : Decision;

    /// <summary>The name of the form among the call's input requests (and the answers that come back).</summary>
    internal const string InputKey = "owner_approval";
    /// <summary>The form's one field: a boolean the owner must set to true. It has no default, because the SDK copies a
    /// default into an accept that left the field out.</summary>
    internal const string ApproveField = "approve";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    /// <summary>The most the form may hold, in characters. A change that needs more is refused, never shown in part.</summary>
    internal const int MaxForm = 10_000;
    private static readonly IDataProtector Protector = new EphemeralDataProtectionProvider().CreateProtector("UnifiMcp.WriteApproval.v2");
    private static readonly ConditionalWeakTable<TimeProvider, Dictionary<string, long>> Ledgers = new();
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Run, stop with an answer, or ask the owner: on a session by sending the form and waiting for the answer, otherwise
    /// by throwing <see cref="InputRequiredException"/>. Called once the request is built and checked, so the owner
    /// approves the <paramref name="path"/> that will be sent.
    /// </summary>
    public static async Task<Decision> DecideAsync(ApiOperation op, string path, IDictionary<string, JsonElement> args,
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken)
    {
        var login = Audit.Login(request.User);
        var holder = Holder.Of(request);
        var audit = Audit.Logger(request.Services);
        // Which way a form goes on this request, and who the client says it is, for every line below.
        var via = Via(request.Server);
        var time = request.Services?.GetService<TimeProvider>() ?? TimeProvider.System;
        // The owner's approvals page, for a caller whose owner has one.
        var waiting = request.Services?.GetService<WaitingChanges>();
        var page = waiting?.PageFor(request.User);
        var key = PageKey(op.ToolName, path, args, holder);
        var form = Form(op, path, args);
        if (!CanAsk(request.Server))
        {
            // The fallback is the owner's choice alone; without settings to say so, it is off.
            if (request.Services?.GetService<Settings>()?.AllowConfirmFallback != true)
            {
                if (page is not null)
                {
                    if (FromPage() is { } there) return there;
                    if (form.Length > MaxForm) return TooBig();
                    if (waiting!.Ask(request.User!, key, op.ToolName, form, Client(request.Server), mustList: true) is null) return Full();
                    audit?.Log(Audit.Level(write: true), "{Login} {Tool} waits on the approvals page: the client cannot show a form ({Via})", login, op.ToolName, via);
                    return new Stop(ToolText.Ok(
                        $"Nothing was sent yet. {op.ToolName} ({op.Method} {path}) changes the live network, and this client cannot show the "
                        + $"owner the confirmation form, so the change waits for them at {page} for {Lifetime.TotalMinutes:0} minutes. {ThenCallAgain}"));
                }
                audit?.Log(Audit.Level(write: true), "{Login} {Tool} refused: the client cannot show a form ({Via})", login, op.ToolName, via);
                return new Stop(ToolText.Error(
                    $"Nothing was sent. {op.ToolName} ({op.Method} {path}) changes the live network, and the owner approves each "
                    + "change on a confirmation form. This client cannot show one (it does not declare form elicitation), so "
                    + "the write is refused; confirm does not change that. Do not retry. Tell the owner: they can use a client "
                    + "that shows the form, or set UNIFI_ALLOW_CONFIRM_FALLBACK=true on the server, which lets the model "
                    + "approve its own writes on clients without one."));
            }
            return Confirm(args) == op.ToolName ? new Run($"approved by confirm argument {via}") : new Stop(ToolText.Ok(
                $"Nothing was sent. {op.Method} {path} changes the live network.\n"
                + $"Arguments: {JsonSerializer.Serialize(Approved(args))}\n"
                + $"To run it, call {op.ToolName} again with confirm set to exactly \"{op.ToolName}\"."));
        }

        if (form.Length > MaxForm) return TooBig();

        // What the owner's answer decides, once it is known to be the answer to this call's form.
        Decision Judge(ElicitResult answer)
        {
            if (Approves(answer))
            {
                if (!RequestGone(request)) return new Run($"approved by form {via}");
                audit?.Log(Audit.Level(write: true), "{Login} {Tool} not sent: approved by form after its request was gone ({Via})",
                    login, op.ToolName, via);
                return new Stop(ToolText.Error($"Nothing was sent ({op.Method} {path}): the request that showed the owner the "
                                               + "form had ended before they approved it, so nobody would have seen the result. "
                                               + "If the owner still wants this change, call the tool again; they will be asked again."));
            }
            var cancelled = string.Equals(answer.Action, "cancel", StringComparison.OrdinalIgnoreCase);
            var how = answer.IsAccepted ? "not approved: accepted without approve set to true" : cancelled ? "cancelled on form" : "declined by form";
            audit?.Log(Audit.Level(write: true), "{Login} {Tool} {How} ({Via})", login, op.ToolName, how, via);
            // A no on the page is the owner's own, whatever the client made of the form.
            if (page is not null && waiting!.Look(key) == WaitingChanges.Verdict.Declined && FromPage() is { } declined) return declined;
            // An accept without the tick is not a no: the owner may have missed the box, or the client answered by itself.
            return new Stop(ToolText.Ok(answer.IsAccepted
                ? $"The form came back without Approve ticked, so nothing was sent ({op.Method} {path}). "
                  + "Ask the owner whether to try again." + OnPage()
                // A client can decline or cancel a form without showing it (Codex does under some approval settings), so
                // this does not say the owner saw it.
                : $"The form was {(cancelled ? "cancelled" : "declined")}, by the owner or by their client "
                  + $"without showing it, so nothing was sent ({op.Method} {path}). Do not retry it unless the owner asks you to; "
                  + "if they say they saw no form, their client did not show it." + (page is null ? " " + NoPage : OnPage())));
        }

        // A session: the form goes out from here, under an id of its own, and only the answer to it counts. Whatever
        // answer the client put in the call itself (inputResponses, requestState) is not looked at. The form is asked once,
        // and withdrawn after Lifetime (the SDK sends notifications/cancelled for it): the call never waits longer than that,
        // and never asks again on a stream that may be gone.
        if (holder.Via == "elicit")
        {
            if (request.Params?.InputResponses is { Count: > 0 } || request.Params?.RequestState is not null)
                audit?.Log(Audit.Level(write: true), "{Login} {Tool} answer did not match its form; asked again", login, op.ToolName);
            if (FromPage() is { } there) return there;
            var change = page is null ? null : waiting!.Ask(request.User!, key, op.ToolName, form, Client(request.Server));
            if (page is not null && change is null) return Full();
            var decided = change?.Decided.Token ?? CancellationToken.None;
            var asked = time.GetTimestamp();
            ElicitResult? answer;
            using (var lapse = new CancellationTokenSource(Lifetime, time))
            using (var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lapse.Token, decided))
            {
                try { answer = await AskAsync(request.Server, form, bound.Token); }
                // The owner decided elsewhere while the form was out, so the form is withdrawn and the decision taken here.
                catch (OperationCanceledException) when (decided.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return FromPage() ?? DecidedElsewhere();
                }
                catch (OperationCanceledException) when (lapse.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return Lapsed();
                }
                catch (McpException e)
                {
                    var code = e is McpProtocolException protocol ? ((int)protocol.ErrorCode).ToString(CultureInfo.InvariantCulture) : "none";
                    audit?.Log(Audit.Level(write: true), "{Login} {Tool} not sent: its form was answered with an error, code {Code} ({Via})",
                        login, op.ToolName, code, via);
                    return new Stop(ToolText.Error($"Nothing was sent ({op.Method} {path}): the client answered the owner's "
                                                   + "confirmation form with an error, not with the owner's answer. "
                                                   + "Ask the owner whether to try again." + OnPage()));
                }
            }
            if (answer is null)
            {
                audit?.Log(Audit.Level(write: true), "{Login} {Tool} not sent: the answer to its form could not be read ({Via})",
                    login, op.ToolName, via);
                return new Stop(ToolText.Error($"Nothing was sent ({op.Method} {path}): the client's answer to the owner's "
                                               + "confirmation form could not be read. Ask the owner whether to try again." + OnPage()));
            }
            // A no sends nothing however late it comes; only an approval must come within Lifetime of the form.
            if (Approves(answer) && time.GetElapsedTime(asked) > Lifetime) return Lapsed();
            // A tick that crossed a decision elsewhere: that one stands, so two yeses never send one change twice.
            if (Approves(answer) && !RequestGone(request) && change is not null && !waiting!.Close(change)) return FromPage() ?? DecidedElsewhere();
            return Judge(answer);
        }

        if (Answer(request.Params) is { } carried)
        {
            // A no sends nothing, so it needs no token to be taken; one that opens is still spent, so it answers once.
            var opened = Open(Protector, time, request.Params!.RequestState, op.ToolName, path, args, holder);
            if (opened is not null) waiting?.Answered(opened);
            // An approval also takes the change off the owner's page, in the same step.
            var spent = opened is not null && (waiting is not null && Approves(carried) ? waiting.SpendForm(opened, key) : Spend(opened, time));
            if (spent || !Approves(carried)) return Judge(carried);
            audit?.Log(Audit.Level(write: true), "{Login} {Tool} answer did not match its form; asked again", login, op.ToolName);
        }

        if (FromPage() is { } decision) return decision;
        var token = Seal(Protector, time, op.ToolName, path, args, holder);
        if (waiting is not null && Open(Protector, time, token, op.ToolName, path, args, holder) is { } id)
        {
            if (page is not null && waiting.Ask(request.User!, key, op.ToolName, form, Client(request.Server), id) is null) return Full();
            waiting.Watch(id, login, op.ToolName, via);
        }
        throw new InputRequiredException(
            new Dictionary<string, InputRequest>
            {
                [InputKey] = InputRequest.ForElicitation(new ElicitRequestParams { Message = form, RequestedSchema = Schema() }),
            },
            token);

        // What the owner decided on the approvals page, if they did; this uses it up. It stays there for the next call when
        // this call's request has ended, because nobody would see the result.
        Decision? FromPage() => page is null || RequestGone(request) ? null : waiting!.Take(key) switch
        {
            WaitingChanges.Verdict.Approved => new Run($"approved on the approvals page {via}"),
            WaitingChanges.Verdict.Declined => new Stop(ToolText.Ok(
                $"The owner declined this change on the approvals page, so nothing was sent ({op.Method} {path}). Do not retry it unless the owner asks you to.")),
            _ => null,
        };

        Stop DecidedElsewhere() => new(ToolText.Error($"This call sent nothing ({op.Method} {path}): the owner decided this same change on another form or on "
                                                      + "the approvals page, and another call used the decision or this call's request had ended. "
                                                      + "Check whether the change was made before you call again."));

        // What the owner can do on the approvals page about a form that brought no yes: only what is true of the page now.
        string OnPage() => page is null ? "" : waiting!.Look(key) switch
        {
            WaitingChanges.Verdict.Waiting => $" If they saw no form, the same change waits for them at {page} for up to {Lifetime.TotalMinutes:0} minutes. {ThenCallAgain}",
            WaitingChanges.Verdict.Approved => $" The owner has approved this same change at {page}, and it is not sent yet: if they still want it, "
                                               + "call the tool again with exactly the same arguments, and it is sent once.",
            _ => $" This change is not waiting at {page} now: it was used or declined, its time ran out, or the page was full. If the owner saw no form and "
                 + "still wants it, call the tool again, and they can approve it there once the page has room.",
        };

        Stop Full()
        {
            audit?.Log(Audit.Level(write: true), "{Login} {Tool} refused: too many changes are open ({Via})", login, op.ToolName, via);
            return new Stop(ToolText.Error($"Nothing was sent ({op.Method} {path}), and the change is not on the owner's approvals page: too many changes "
                                           + $"are open already. Ask the owner to look at {page}: a change leaves it when they decline it, when it is sent "
                                           + $"after they approve it, or after {Lifetime.TotalMinutes:0} minutes. Then call the tool again."));
        }

        Stop TooBig()
        {
            audit?.Log(Audit.Level(write: true), "{Login} {Tool} refused: too big for the form", login, op.ToolName);
            return new Stop(ToolText.Error(
                $"Nothing was sent ({op.Method} {path}). The owner must see the whole change on the confirmation form, and "
                + $"this one needs {form.Length.ToString("N0", CultureInfo.InvariantCulture)} characters; the form holds "
                + $"{MaxForm.ToString("N0", CultureInfo.InvariantCulture)}. Make a smaller change: split it into several calls "
                + "where the API allows it, or ask the owner to make this one in the UniFi console."));
        }

        Stop Lapsed()
        {
            audit?.Log(Audit.Level(write: true), "{Login} {Tool} not sent: no answer to its form in time ({Via})", login, op.ToolName, via);
            return new Stop(ToolText.Error($"Nothing was sent ({op.Method} {path}): the owner's form was not answered within "
                                           + $"{Lifetime.TotalMinutes:0} minutes, so it was withdrawn. Ask the owner whether to try again." + OnPage()));
        }
    }

    /// <summary>
    /// Shows the form on a session as <c>elicitation/create</c>, on the held tools/call stream, and waits for the answer;
    /// null for one that cannot be read. The request id is a fresh GUID string, not the SDK's: the SDK (2.4.0) numbers a
    /// session's requests from 1, so every session's first form would be id 1, and an answer a client carried over from
    /// another session (to another change) would be paired with this form. A GUID matches only the form it was made for.
    /// Cancelling <paramref name="ct"/> withdraws the form: the SDK sends <c>notifications/cancelled</c> for its id. An
    /// error answer throws <see cref="McpProtocolException"/>.
    /// </summary>
    private static async Task<ElicitResult?> AskAsync(McpServer server, string form, CancellationToken ct)
    {
        var response = await server.SendRequestAsync(new JsonRpcRequest
        {
            Id = new RequestId(Guid.NewGuid().ToString("N")),
            Method = RequestMethods.ElicitationCreate,
            Params = JsonSerializer.SerializeToNode(new ElicitRequestParams { Message = form, RequestedSchema = Schema() }, McpJsonUtilities.DefaultOptions),
        }, ct);
        try { return response.Result?.Deserialize<ElicitResult>(McpJsonUtilities.DefaultOptions); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The form's fields: one boolean, required, with no default. A client that answers a form by itself sends an accept
    /// with no content, which this turns away; a default would be copied into that accept by the SDK and approve it.
    /// </summary>
    internal static ElicitRequestParams.RequestSchema Schema() => new()
    {
        Properties =
        {
            [ApproveField] = new ElicitRequestParams.BooleanSchema
            {
                Title = "Approve this change",
                Description = "Tick to send this change to your network. Leave it unticked, or decline, to send nothing.",
            },
        },
        Required = [ApproveField],
    };

    /// <summary>An accept whose <c>approve</c> is the JSON <c>true</c>: not the string "true", not a missing value.</summary>
    internal static bool Approves(ElicitResult answer) =>
        answer.IsAccepted && answer.Content?.TryGetValue(ApproveField, out var approve) == true && approve.ValueKind == JsonValueKind.True;

    /// <summary>
    /// A form can be shown: the request declares form elicitation (a bare declaration means form), and a form can reach the
    /// client, which <see cref="McpServer.IsMrtrSupported"/> says for a 2026-07-28 request and for every session.
    /// </summary>
    internal static bool CanAsk(McpServer server) => server.IsMrtrSupported && server.ClientCapabilities?.Elicitation?.Form is not null;

    /// <summary>What an approval on the page holds for: this tool, request, arguments (less <c>confirm</c>), binding and login.
    /// Not the session: the same caller may come back on another.</summary>
    internal static string PageKey(string tool, string path, IDictionary<string, JsonElement> args, Holder holder) =>
        JsonSerializer.Serialize<string[]>([tool, path, Digest(args), holder.Binding, holder.Login]);

    /// <summary>What the model does about a change that waits on the approvals page.</summary>
    internal const string ThenCallAgain = "Tell the owner to open that page, read the change and approve it there; only they can. "
        + "Once they say they approved it, call the tool again with exactly the same arguments, and it is sent once. Do not call it again before that.";

    /// <summary>What the owner can do when the form does not show and they have no approvals page.</summary>
    internal const string NoPage = "UNIFI_ALLOW_CONFIRM_FALLBACK does not help there, because it applies only to clients that say they cannot show the form. "
        + "The owner can use a client that shows it, or make the change in the UniFi console.";

    /// <summary>Which way a form goes on this request and who the client says it is, for the audit lines.</summary>
    internal static string Via(McpServer server) => $"via {PathTaken(server)}, client {Client(server)}";

    /// <summary>How a form goes on this request: "elicit" on a session, "mrtr" on a 2026-07-28 request, which has none.</summary>
    internal static string PathTaken(McpServer server) => string.IsNullOrEmpty(server.SessionId) ? "mrtr" : "elicit";

    /// <summary>The client's name and version as it gives them, cleaned for one log line.</summary>
    private static string Client(McpServer server)
    {
        var text = server.ClientInfo is { } info ? LogText.Clean($"{info.Name} {info.Version}".Trim()) : "";
        return text.Length == 0 ? "unknown" : text.Length <= 80 ? text : text[..80];
    }

    /// <summary>
    /// Whether the HTTP request this call came in on has ended or been aborted. On a session the tool waits for the owner's
    /// answer on the tools/call request's own flow; once that request is over, the accessor has no context. Outside HTTP
    /// there is nothing to ask, and the call goes ahead.
    /// </summary>
    private static bool RequestGone(RequestContext<CallToolRequestParams> request) =>
        request.Services?.GetService<IHttpContextAccessor>() is { } accessor
        && (accessor.HttpContext is not { } http || http.RequestAborted.IsCancellationRequested);

    /// <summary>The owner's answer, or null for none or one that cannot be read.</summary>
    private static ElicitResult? Answer(CallToolRequestParams? p)
    {
        if (p?.InputResponses?.TryGetValue(InputKey, out var response) != true || response is null) return null;
        try { return response.Deserialize(InputResponse.ElicitResultJsonTypeInfo); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// What the owner sees: the change and the exact request, every argument, then the body, all in full. Nothing is cut:
    /// the model chooses the order of the body's fields, so the one that decides the change could sit past any cut.
    /// <see cref="DecideAsync"/> refuses a form longer than <see cref="MaxForm"/>.
    /// </summary>
    internal static string Form(ApiOperation op, string path, IDictionary<string, JsonElement> args)
    {
        var sb = new StringBuilder();
        sb.Append(op.Summary).Append("\n\nThis changes your live network: ").Append(op.Method).Append(' ').Append(path).Append('\n');
        var named = Approved(args).Where(a => a.Key != "body").ToList();
        if (named.Count > 0)
        {
            sb.Append('\n');
            foreach (var (name, value) in named)
                sb.Append(name).Append(": ").Append(Shown(value)).Append('\n');
        }
        if (args.TryGetValue("body", out var body))
            sb.Append("\nBody:\n").Append(JsonSerializer.Serialize(body, Indented));
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// A value as JSON escapes it (a string without its quotes), so no value can break a line or carry a character that
    /// reads as one, and the model cannot write lines of its own onto the form.
    /// </summary>
    private static string Shown(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? JsonSerializer.Serialize(value.GetString())[1..^1] : JsonSerializer.Serialize(value);

    /// <summary>
    /// Whom a form was shown to, and how: the way it went (<c>mrtr</c> or <c>elicit</c>), the session it went on (none on
    /// mrtr), the caller's binding claim (its listener and identity, <see cref="SessionBinding"/>; none outside HTTP) and
    /// the login. An answer opens only for the same four, so a token shown on one listener does not open on another for
    /// the same email. Only MRTR seals tokens (a session waits for its answer within the call), and a session never opens
    /// one; the way and the session stay in the token so that, should one ever be opened there, it would not match.
    /// </summary>
    internal sealed record Holder(string Via, string Session, string Binding, string Login)
    {
        internal static Holder Of(RequestContext<CallToolRequestParams> request) =>
            new(PathTaken(request.Server), request.Server.SessionId ?? "",
                request.User?.FindFirst(c => c.Type == ClaimTypes.NameIdentifier && c.Issuer == SessionBinding.Issuer)?.Value ?? "",
                Audit.Login(request.User));
    }

    /// <summary>A token for this tool, request, arguments and holder, good once and for <see cref="Lifetime"/>.</summary>
    internal static string Seal(IDataProtector protector, TimeProvider time, string tool, string path, IDictionary<string, JsonElement> args, Holder holder) =>
        protector.Protect(JsonSerializer.Serialize<string[]>([Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), tool, path, Digest(args),
            holder.Via, holder.Session, holder.Binding, holder.Login,
            (time.GetTimestamp() + (long)(Lifetime.TotalSeconds * time.TimestampFrequency)).ToString(CultureInfo.InvariantCulture)]));

    /// <summary>
    /// The token's id when it is ours, unexpired, and names exactly this tool, request, arguments and holder: the same way,
    /// session, binding and login. Any difference refuses it.
    /// </summary>
    internal static string? Open(IDataProtector protector, TimeProvider time, string? token, string tool, string path, IDictionary<string, JsonElement> args, Holder holder)
    {
        if (string.IsNullOrEmpty(token)) return null;
        string[]? parts;
        try { parts = JsonSerializer.Deserialize<string[]>(protector.Unprotect(token)); }
        catch (Exception e) when (e is CryptographicException or JsonException) { return null; }
        return parts is [var id, var t, var p, var digest, var via, var session, var binding, var login, var expiry]
               && t == tool && p == path && digest == Digest(args)
               && via == holder.Via && session == holder.Session && binding == holder.Binding && login == holder.Login
               && long.TryParse(expiry, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var expires)
               && time.GetTimestamp() <= expires
            ? id + "\n" + expiry
            : null;
    }

    /// <summary>
    /// The spent token ids of one clock, with their expiry; <see cref="Spend"/> locks it. An id is dropped once its token
    /// has expired, and the clock it is judged by never goes back. Each clock has its own (the host has one), so a fake
    /// clock in one test cannot clean up another's.
    /// </summary>
    internal static object LedgerFor(TimeProvider time) => Ledgers.GetValue(time, _ => new Dictionary<string, long>(StringComparer.Ordinal));

    /// <summary>
    /// Marks an opened token used; false when it already was or has expired. The clock read, the expiry check, the clean-up
    /// and the mark happen under one lock, on the monotonic clock the token was sealed with, so a call that stalls cannot
    /// act on an old time and a spent id is never dropped while its token could still open.
    /// </summary>
    internal static bool Spend(string opened, TimeProvider time)
    {
        var expires = Expires(opened);
        var spent = (Dictionary<string, long>)LedgerFor(time);
        lock (spent)
        {
            var now = time.GetTimestamp();
            if (now > expires) return false;
            foreach (var old in spent.Where(s => s.Value < now).Select(s => s.Key).ToList()) spent.Remove(old);
            return spent.TryAdd(opened, expires);
        }
    }

    /// <summary>The opened token's time has run out, so no answer with it counts any more.</summary>
    internal static bool Expired(string opened, TimeProvider time) => time.GetTimestamp() > Expires(opened);

    private static long Expires(string opened) =>
        long.Parse(opened[(opened.IndexOf('\n') + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    /// <summary>The arguments the owner approves: everything but <c>confirm</c>, by name.</summary>
    private static SortedDictionary<string, JsonElement> Approved(IDictionary<string, JsonElement> args) =>
        new(args.Where(a => a.Key != "confirm").ToDictionary(), StringComparer.Ordinal);

    private static string Digest(IDictionary<string, JsonElement> args) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Approved(args)))));

    private static string? Confirm(IDictionary<string, JsonElement> args) =>
        args.TryGetValue("confirm", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
