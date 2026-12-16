using System.Globalization;
using System.Text;

namespace UnifiMcp;

/// <summary>
/// The owner's <c>/approvals</c> page: the changes that wait for them (<see cref="WaitingChanges"/>), each shown whole, as on
/// the confirmation form, with Approve and Decline. Cookie-only like <see cref="ConnectionsPage"/>, so no token a client
/// holds opens it, and a decision is taken only from the page's own origin. It sends nothing to the console.
/// </summary>
public static class ApprovalsPage
{
    public const string Path = "/approvals";

    public static void Map(WebApplication app)
    {
        app.MapGet(Path, async Task<IResult> (HttpContext http, WaitingChanges waiting) =>
            {
                if (OAuthUser.From(http.User) is not { } user) return Results.Unauthorized();
                await Pages.WriteAsync(http.Response, StatusCodes.Status200OK, Render(waiting.For(user), user));
                return Results.Empty;
            })
            .RequireAuthorization(GoogleSignIn.Policy).ExcludeFromDescription();
        app.MapPost(Path + "/{id}/approve", (string id, HttpContext http, WaitingChanges waiting, Settings settings) => DecideAsync(id, true, http, waiting, settings))
            .RequireAuthorization(GoogleSignIn.Policy).ExcludeFromDescription();
        app.MapPost(Path + "/{id}/decline", (string id, HttpContext http, WaitingChanges waiting, Settings settings) => DecideAsync(id, false, http, waiting, settings))
            .RequireAuthorization(GoogleSignIn.Policy).ExcludeFromDescription();
    }

    private static async Task<IResult> DecideAsync(string id, bool approve, HttpContext http, WaitingChanges waiting, Settings settings)
    {
        var audit = Audit.Logger(http.RequestServices);
        if (!Pages.FromOwnOrigin(http.Request, settings))
        {
            audit?.LogWarning("Approvals: refused, Origin '{Origin}' is not this server's", Pages.Short(LogText.Clean(http.Request.Headers.Origin.ToString())));
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (OAuthUser.From(http.User) is not { } user) return Results.Unauthorized();
        if (waiting.Decide(user, id, approve) is not { } change)
        {
            await Pages.WriteAsync(http.Response, StatusCodes.Status404NotFound, Pages.ErrorPage("No longer waiting",
                "This change is not waiting any more: it was already used or declined, its 10 minutes ran out, or the server restarted. If you still want it, ask for it again."));
            return Results.Empty;
        }
        audit?.Log(Audit.Level(write: true), "{Login} {Tool} {Verdict} on the approvals page", LogText.Clean(user.Label), change.Tool, approve ? "approved" : "declined");
        http.Response.StatusCode = StatusCodes.Status303SeeOther;
        http.Response.Headers.Location = Path;
        return Results.Empty;
    }

    /// <summary>The page. The form's text and the client's name come from the client: both are encoded.</summary>
    private static string Render(IReadOnlyList<(WaitingChanges.Change Change, bool Approved)> changes, OAuthUser user)
    {
        var minutes = WriteApproval.Lifetime.TotalMinutes.ToString("0", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append("<h1>Changes waiting for you</h1>");
        sb.Append($"<p>Signed in as {Pages.Encode(user.Label)}. If your application did not show you a confirmation form, approve its change here. "
                  + $"Read all of it first, and decline anything you did not ask for. A change waits {minutes} minutes.</p>");
        if (changes.Count == 0) sb.Append("<p>No changes are waiting.</p>");
        foreach (var (change, approved) in changes)
        {
            var action = $"{Path}/{change.Id}";
            sb.Append("<div class=\"app\"><b>").Append(Pages.Encode(change.Tool)).Append("</b><br><span class=\"muted\">Asked ")
                .Append(change.AskedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture))
                .Append(" by an application that calls itself ").Append(Pages.Encode(change.Client)).Append("</span>")
                .Append("<pre style=\"white-space:pre-wrap;overflow-wrap:anywhere\">").Append(Pages.Encode(change.Form)).Append("</pre>");
            if (approved)
                sb.Append("<p><b>Approved, not sent yet.</b> Go back to the application and tell it you approved. ")
                    .Append($"It can send this change once, within {minutes} minutes of your approval.</p>");
            else
                sb.Append($"<form method=\"post\" action=\"{action}/approve\"><button type=\"submit\">Approve this change</button></form>");
            sb.Append($"<form method=\"post\" action=\"{action}/decline\"><button type=\"submit\">{(approved ? "Take it back" : "Decline")}</button></form></div>");
        }
        sb.Append($"<p><a href=\"{Path}\">Check again</a> · <a href=\"/connections\">Connected applications</a></p>");
        return Pages.Html("Changes waiting for you", sb.ToString());
    }
}
