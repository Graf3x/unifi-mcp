using System.Security.Cryptography;
using System.Text;

namespace UnifiMcp;

internal sealed record LogQueryEcho(int Hours, string? Category, string? Event, string? Severity, string? Search,
    int Limit, long Page, long? Until, string? SiteId);

internal sealed record LogTokens(IReadOnlyList<string> Category, IReadOnlyList<string> Event, IReadOnlyList<string> Severity);
internal sealed record LogEntry(string? Id, string? At, string Time, string Severity, string Category, string Event, string Message);
internal sealed record NameCount(string Name, long Count, bool Aggregate = false);
internal sealed record LogCounts(IReadOnlyList<NameCount> Categories, IReadOnlyList<NameCount> Events);
internal sealed record LogView(string SiteId, string BuiltAt, long Seq, LogQueryEcho Query, int Hours, long From, long To,
    long Page, long Total, long Pages, string Zone, IReadOnlyList<LogEntry> Items, LogCounts? Counts, bool Partial, string? Message = null)
{
    public string View => "log";
    public LogTokens Tokens => ViewTokens.Log;

    internal ViewPayload Fit(ViewCaps caps)
    {
        int original = Query.Limit, limit = Math.Min(original, caps.LogLimit);
        var page = Query.Page * original / limit;
        var items = Items.Take(limit).Select(e => e with
        {
            Id = BoundedId(e.Id), Severity = ViewText.Clip(e.Severity, ViewText.Name), Category = ViewText.Clip(e.Category, ViewText.Name),
            Event = ViewText.Clip(e.Event, ViewText.Name), Message = ViewText.Clip(e.Message, ViewText.Note),
        }).ToList();
        var counts = Counts is null ? null : new LogCounts(Top(Counts.Categories, caps.LogCounts), Top(Counts.Events, caps.LogCounts));
        var reasons = new List<string>();
        if (limit < original)
            reasons.Add($"The view shows {items.Count} of {(Partial ? "at least " : "")}{Total} events. The user can load older events there.");
        if (counts is not null && (counts.Categories.Any(c => c.Aggregate) || counts.Events.Any(c => c.Aggregate)))
            reasons.Add("Less common counts are grouped as other in the view.");
        var note = reasons.Count == 0 ? null : string.Join(" ", reasons);
        var model = this with { Query = Query with { Limit = limit, Page = page }, Page = page,
            Pages = Total / limit + (Total % limit > 0 ? 1 : 0), Items = items, Counts = counts, Message = note };

        // Try every divisor in descending order. Halving (e.g. 75 to 37) changes the starting offset.
        var next = limit - 1;
        while (next > 1 && original % next != 0) next--;
        // On a failed fit, group bulky count labels before giving up any events. A thousand UTF-16
        // code units can occupy up to 6 KB in escaped JSON. Keep short count lists while trying divisors.
        var bulkyCounts = counts is not null && counts.Categories.Concat(counts.Events).Sum(c => c.Name.Length) > 1000;
        var smaller = next > 0 && !bulkyCounts ? caps with { LogLimit = next }
            : caps with { LogLimit = limit, LogCounts = Math.Max(1, caps.LogCounts / 2) };
        return new(model, note, NextCaps: smaller);
    }

    // A prefix of an opaque id is not an identity. Preserve ordinary ids and use a distinct, bounded namespace for long ones.
    private static string? BoundedId(string? id) => id is null || (id.Length <= 200 && !id.StartsWith("sha256:", StringComparison.Ordinal))
        ? id : "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private static List<NameCount> Top(IReadOnlyList<NameCount> all, int cap)
    {
        if (all.Count <= cap && all.All(c => c.Name.Length <= 200)) return [.. all];
        var kept = all.Where(c => c.Name.Length <= 200).Take(cap - 1).ToList();
        var other = all.Sum(c => (decimal)c.Count) - kept.Sum(c => (decimal)c.Count);
        kept.Add(new("other", (long)Math.Clamp(other, 0, long.MaxValue), Aggregate: true));
        return kept;
    }
}
