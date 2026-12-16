using System.Security.Claims;
using System.Security.Cryptography;

namespace UnifiMcp;

/// <summary>
/// The changes that wait for the owner, for a client that does not show the confirmation form (docs/adr/0004). A client can
/// say it shows forms and never do so, and then nothing it is sent reaches the owner; so every change a signed-in client
/// asks for is also listed on the owner's <c>/approvals</c> page (<see cref="ApprovalsPage"/>), behind the sign-in cookie
/// that no client holds. An approval there sends nothing itself: the next call with the same tool, request, arguments and
/// caller takes it (<see cref="Take"/>), once, within <see cref="WriteApproval.Lifetime"/>. In memory only: a restart
/// forgets every change and approval. It also logs a form nobody answered (<see cref="Watch"/>), which otherwise leaves
/// no trace on a request without a session.
/// </summary>
public sealed class WaitingChanges(Settings settings, ConnectorState connector, TimeProvider time, ILoggerFactory logs) : IDisposable
{
    /// <summary>The most changes kept; past it the oldest makes way, so a client that keeps asking cannot fill the memory.</summary>
    internal const int Max = 50;

    internal enum Verdict { Waiting, Approved, Declined }

    /// <summary>One change as the owner sees it. What it would send never changes; the rest changes only under the lock.</summary>
    internal sealed class Change(string owner, string key, string tool, string form, string client)
    {
        public string Id { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        /// <summary>The subject of the owner whose client asked: the only one who sees it or decides it.</summary>
        public string Owner { get; } = owner;
        public string Key { get; } = key;
        public string Tool { get; } = tool;
        public string Form { get; } = form;
        /// <summary>The client's own name for itself.</summary>
        public string Client { get; } = client;
        public DateTimeOffset AskedAt { get; set; }
        /// <summary>When its time started, on the monotonic clock: the last time it was asked, or its approval.</summary>
        public long Since { get; set; }
        public Verdict Verdict { get; set; }
        /// <summary>The MRTR tokens of the forms that showed it, spent with an approval from the page.</summary>
        public HashSet<string> Tokens { get; } = [];
        /// <summary>Cancelled once the owner decides on the page, so a call that waits for the form on a session goes on.
        /// Never disposed: it has no timer, and a waiting call may still hold it.</summary>
        public CancellationTokenSource Decided { get; } = new();
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Change> _changes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ITimer> _unanswered = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>
    /// The page's address for this caller, or null when it has none: only a client the owner signed in to the public
    /// connector has an owner with a page. A tailnet login, the LAN token and MCP_ACCESS_TOKEN name nobody who can sign in there.
    /// </summary>
    public string? PageFor(ClaimsPrincipal? user) => OwnerOf(user) is null ? null : new Uri(settings.PublicBaseUrl!, ApprovalsPage.Path).ToString();

    private string? OwnerOf(ClaimsPrincipal? user) =>
        connector.Ready && settings.PublicBaseUrl is not null
        && user?.FindFirst("sub")?.Value is { Length: > 0 } sub && sub != AccessTokenHandler.Subject
        && user.HasClaim(c => c.Type == ClaimTypes.NameIdentifier && c.Issuer == SessionBinding.Issuer
                              && c.Value == SessionBinding.Claim(Listener.Public, sub).Value)
            ? sub : null;

    /// <summary>Lists a change for its owner, or starts its ten minutes again when it already waits.</summary>
    /// <param name="key">The tool, request, arguments and caller, as one string: an approval holds for exactly this.</param>
    internal Change Ask(ClaimsPrincipal user, string key, string tool, string form, string client)
    {
        lock (_lock)
        {
            Prune();
            if (!_changes.TryGetValue(key, out var change))
            {
                while (_changes.Count >= Max) _changes.Remove(_changes.Values.MinBy(c => c.Since)!.Key);
                _changes[key] = change = new Change(OwnerOf(user) ?? throw new InvalidOperationException("This caller has no owner's page."), key, tool, form, client);
            }
            // An approval keeps its own ten minutes: asking again must not stretch it.
            if (change.Verdict == Verdict.Waiting)
            {
                change.AskedAt = time.GetUtcNow();
                change.Since = time.GetTimestamp();
            }
            return change;
        }
    }

    /// <summary>The owner's decision on the page, handed out once; <see cref="Verdict.Waiting"/> when there is none.</summary>
    internal Verdict Take(string key)
    {
        lock (_lock)
        {
            Prune();
            if (!_changes.TryGetValue(key, out var change) || change.Verdict == Verdict.Waiting) return Verdict.Waiting;
            _changes.Remove(key);
            // The forms that showed this change are done with it, so a late tick on one cannot send it again.
            foreach (var token in change.Tokens)
            {
                WriteApproval.Spend(token, time);
                Answered(token);
            }
            return change.Verdict;
        }
    }

    /// <summary>
    /// The owner approved the change on the form that this token belongs to: spends the token and takes the change off the
    /// page, with any approval there still unused, in one step, so a form and the page never both send it. False when the
    /// token was already spent or has expired; the page then keeps what it has.
    /// </summary>
    internal bool SpendForm(string token, string key)
    {
        lock (_lock)
        {
            if (!WriteApproval.Spend(token, time)) return false;
            _changes.Remove(key);
            return true;
        }
    }

    /// <summary>
    /// The owner approved the change on a session's form: takes it off the page. False when the owner has decided it on the
    /// page already, and then the page's decision stands.
    /// </summary>
    internal bool Close(Change change)
    {
        lock (_lock)
        {
            if (change.Verdict != Verdict.Waiting) return false;
            if (_changes.TryGetValue(change.Key, out var listed) && listed == change) _changes.Remove(change.Key);
            return true;
        }
    }

    /// <summary>Records the token of a form that shows the change.</summary>
    internal void Shown(Change change, string token)
    {
        lock (_lock) change.Tokens.Add(token);
    }

    /// <summary>What waits for this owner, or is approved and not used yet, newest first.</summary>
    internal IReadOnlyList<(Change Change, bool Approved)> For(OAuthUser owner)
    {
        lock (_lock)
        {
            Prune();
            return [.. _changes.Values.Where(c => c.Owner == owner.Subject && c.Verdict != Verdict.Declined)
                .OrderByDescending(c => c.AskedAt).Select(c => (c, c.Verdict == Verdict.Approved))];
        }
    }

    /// <summary>
    /// The owner's yes or no to the change with this id; null when it is not theirs, has lapsed or was used or declined. A
    /// yes not used yet can be taken back; a no stands.
    /// </summary>
    internal Change? Decide(OAuthUser owner, string id, bool approve)
    {
        Change? change;
        lock (_lock)
        {
            Prune();
            change = _changes.Values.FirstOrDefault(c => c.Id == id && c.Owner == owner.Subject && c.Verdict != Verdict.Declined);
            if (change is null) return null;
            if (approve && change.Verdict == Verdict.Approved) return change; // a second click changes nothing
            change.Verdict = approve ? Verdict.Approved : Verdict.Declined;
            change.Since = time.GetTimestamp();
        }
        change.Decided.Cancel(); // outside the lock: it can run the waiting call's continuation
        return change;
    }

    private void Prune()
    {
        foreach (var old in _changes.Values.Where(c => time.GetElapsedTime(c.Since) > WriteApproval.Lifetime).ToList()) _changes.Remove(old.Key);
    }

    /// <summary>Logs that a form was not answered, unless <see cref="Answered"/> hears of its token within its lifetime.</summary>
    internal void Watch(string token, string login, string tool, string via)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _unanswered[token] = time.CreateTimer(_ =>
            {
                if (Answered(token))
                    logs.CreateLogger(Audit.Category).Log(Audit.Level(write: true), "{Login} {Tool} not sent: no answer to its form in time ({Via})", login, tool, via);
            }, null, WriteApproval.Lifetime, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Stops watching a form; false when it was not watched any more.</summary>
    internal bool Answered(string token)
    {
        lock (_lock)
        {
            if (!_unanswered.Remove(token, out var timer)) return false;
            timer.Dispose();
            return true;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var timer in _unanswered.Values) timer.Dispose();
            _unanswered.Clear();
        }
    }
}
