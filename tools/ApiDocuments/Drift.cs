using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UnifiMcp;

namespace ApiDocumentsTool;

/// <summary>What a finding asks of the owner.</summary>
public enum FindingKind
{
    /// <summary>A pinned file's bytes or the history it is pinned in changed upstream: look before anything else.</summary>
    Security,

    /// <summary>A version to take in with <c>add</c>.</summary>
    Intake,

    /// <summary>Nothing to do yet.</summary>
    Information,
}

/// <param name="Key">Stable and made only of checked values: the fingerprint is built from the keys.</param>
/// <param name="Text">Markdown, built only from checked values (versions, 40-hex shas, fixed words): no upstream text.</param>
public sealed record Finding(string Key, FindingKind Kind, string Text)
{
    public bool Security => Kind == FindingKind.Security;
}

/// <summary>One run of the check: its findings, and what it read.</summary>
/// <param name="MirrorHead">The mirror's main commit the run compared against; null when the mirror is gone.</param>
public sealed partial record DriftReport(IReadOnlyList<Finding> Findings, string? MirrorHead, DateTimeOffset? MirrorDate)
{
    private const string Add = "dotnet run --project tools/ApiDocuments -- add";

    public bool Security => Findings.Any(f => f.Security);

    /// <summary>The set of findings, in 16 hex digits ("none" for no findings): the issue gets a comment when it changes.</summary>
    public string Fingerprint => Findings.Count == 0 ? "none"
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Findings.Select(f => f.Key).Order(StringComparer.Ordinal)))))[..16];

    /// <summary>
    /// The first line of every body: a hidden mark that says the issue is this check's own. tools/api-documents-issue.sh
    /// keeps only an issue whose body has it, so another issue under the same label is never overwritten.
    /// </summary>
    public const string Marker = "<!-- unifi-mcp:api-documents-drift -->";

    /// <summary>
    /// The most UTF-8 bytes the issue's body or comment may have. GitHub refuses one over 65,536 characters; bytes are
    /// never fewer than characters, and the rest is room to spare. tools/api-documents-issue.sh refuses a longer one.
    /// </summary>
    public const int BodyLimit = 60_000;

    /// <summary>The whole report, every finding listed: the run's artifact (report.md) and its log.</summary>
    public string Markdown() => Render(int.MaxValue);

    /// <summary>
    /// The issue's body: the report, cut to <see cref="BodyLimit"/> with security findings first and a line saying how many
    /// more the artifact has. The fingerprint on its last line is still over every finding. Nothing in it comes from
    /// upstream unchecked.
    /// </summary>
    public string Body() => Render(BodyLimit);

    private string Render(int limit)
    {
        var b = new StringBuilder();
        void Line(string text = "") => b.Append(text).Append('\n');
        Line(Marker);
        Line("The daily check compares `openapi/network/manifest.json` with the community mirror's file names, blob shas and history, "
             + "and with Ubiquiti's list of official versions. It only reports: intake is always your own pull request, started with "
             + $"`{Add}` and the version.");
        Line();
        Line(MirrorHead is null ? "Mirror: not found." : $"Mirror head: `{MirrorHead[..7]}`{(MirrorDate is { } d ? $", committed {d.UtcDateTime:yyyy-MM-dd HH:mm} UTC" : "")}.");
        if (Findings.Count == 0)
        {
            Line();
            Line("No drift: the mirror and the official list match the manifest.");
        }
        static string More(int count) => $"- \u2026and {count} more; see the run's artifact (report.md).\n";
        var end = $"\nFindings: `{Fingerprint}`\n";
        // Room kept for the last lines: how many findings were left out, and the fingerprint.
        var reserve = Bytes(More(Findings.Count)) + Bytes(end);
        var size = Bytes(b.ToString());
        var shown = 0;
        var full = false;
        foreach (var (kind, title) in new[] { (FindingKind.Security, "Security"), (FindingKind.Intake, "To take in"), (FindingKind.Information, "For information") })
        {
            var header = $"\n### {title}\n";
            foreach (var finding in Findings.Where(f => f.Kind == kind))
            {
                var line = $"- {finding.Text}\n";
                var more = Bytes(header) + Bytes(line);
                // Once one does not fit, none after it is shown, so no later kind takes the place of a security finding.
                if (size + more + reserve > limit) { full = true; break; }
                b.Append(header).Append(line);
                size += more;
                header = "";
                shown++;
            }
            if (full) break;
        }
        if (shown < Findings.Count) b.Append(More(Findings.Count - shown));
        b.Append(end);
        return b.ToString();
    }

    private static int Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>The comment for a change in the findings: one line each, at most ten.</summary>
    public string Summary()
    {
        if (Findings.Count == 0) return "The findings changed: there is no drift now.";
        var b = new StringBuilder($"The findings changed ({Findings.Count(f => f.Security)} security, {Findings.Count(f => f.Kind == FindingKind.Intake)} to take in, "
                                  + $"{Findings.Count(f => f.Kind == FindingKind.Information)} for information):\n");
        foreach (var finding in Findings.OrderBy(f => f.Kind).Take(10)) b.AppendLine($"- {finding.Text}");
        if (Findings.Count > 10) b.AppendLine($"- and {Findings.Count - 10} more, in the issue's body.");
        return b.ToString();
    }
}

/// <summary>
/// <c>drift</c>: the daily check (.github/workflows/api-documents.yml). It compares the manifest with the community mirror,
/// through GitHub's commits, contents and compare answers (file names, blob shas and history), and with Ubiquiti's list of
/// official Network versions. It reads the manifest and nothing else of the bundle, and never fetches a document:
/// classifying one is <c>add</c>'s job, which runs where no write token is. A source that cannot be read breaks the check
/// (an exception), the version list included, since a partial list would drop findings; a mirror that answers 404 is a
/// finding.
/// </summary>
public sealed partial class Drift(DocumentManifest manifest, HttpClient http)
{
    public const string OfficialVersions = "https://developer.ui.com/api/services/network/versions";
    private const string Add = "dotnet run --project tools/ApiDocuments -- add";

    public async Task<DriftReport> RunAsync(CancellationToken ct = default)
    {
        var findings = new List<Finding>();
        var floor = manifest.Versions.Keys.Select(NetworkVersion.Parse).OfType<NetworkVersion>()
            .Concat(manifest.Documents.Select(d => d.Parsed)).Min();
        var documents = manifest.Documents.ToDictionary(d => d.Version, StringComparer.Ordinal);

        var (head, date, mirror) = await MirrorAsync(ct);
        var official = await OfficialAsync(ct);

        if (head is null)
            findings.Add(new("mirror-gone", FindingKind.Information,
                $"The mirror `{Verifier.Mirror}` answers 404: it is gone or private. The bundled copies stay; new versions need another source."));
        else
        {
            foreach (var document in manifest.Documents.Where(d => !d.IsOfficial))
            {
                var v = document.Version;
                if (!mirror.TryGetValue(v, out var blob))
                    findings.Add(new($"gone:{v}", FindingKind.Information, $"`{v}`: the mirror no longer lists it. The bundled copy stays, pinned."));
                else if (blob != document.Blob)
                    findings.Add(new($"changed:{v}:{blob ?? "unreadable"}", FindingKind.Security,
                        $"`{v}`: the mirror's file changed since it was pinned (blob `{Short(document.Blob)}` is now `{(blob is null ? "unreadable" : Short(blob))}`). "
                        + $"Many such changes are just reformatting: re-run `add` to classify (`{Add} {v}`)."));
                if (Sha(document.Commit) is { } commit && await InHistoryAsync(commit, head, ct) is { } status)
                    findings.Add(new($"history:{v}:{commit}", FindingKind.Security,
                        $"`{v}`: its pinned commit `{Short(commit)}` is no longer in the mirror's main history ({status}). "
                        + "The history was rewritten: find out why before taking anything more from the mirror."));
            }
            foreach (var v in mirror.Keys.Where(v => !manifest.Versions.ContainsKey(v) && NetworkVersion.Parse(v) >= floor))
                findings.Add(new($"new:{v}", FindingKind.Intake,
                    $"`{v}`: new in the mirror{(official.Contains(v) ? ", and Ubiquiti has an official copy" : "")}. To take it in: `{Add} {v}`."));
        }
        foreach (var v in official)
        {
            if (manifest.Versions.TryGetValue(v, out var target))
            {
                if (documents.TryGetValue(target, out var serving) && !serving.IsOfficial)
                    findings.Add(new($"official:{v}", FindingKind.Intake,
                        $"`{v}`: Ubiquiti now publishes an official copy; today the community copy `{target}` serves it. To take it in: `{Add} {v}`."));
            }
            else if (NetworkVersion.Parse(v) >= floor && (head is null || !mirror.ContainsKey(v)))
                findings.Add(new($"official-only:{v}", FindingKind.Information,
                    $"`{v}`: Ubiquiti has an official copy and the mirror has none. For information; `{Add} {v}` would take the official copy."));
        }
        return new DriftReport(findings.OrderBy(f => f.Key, StringComparer.Ordinal).ToList(), head, date);
    }

    /// <summary>The mirror's head commit and, at that commit, each version file's blob (null when it is no sha); no head when the mirror is gone.</summary>
    private async Task<(string? Head, DateTimeOffset? Date, Dictionary<string, string?> Files)> MirrorAsync(CancellationToken ct)
    {
        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (await GetAsync($"{Intake.GitHubApi}/commits?sha=main&per_page=1", ct, github: true) is not { } commits) return (null, null, files);
        string head;
        DateTimeOffset? date = null;
        using (var list = JsonDocument.Parse(commits))
        {
            var first = list.RootElement.EnumerateArray().FirstOrDefault();
            head = Sha(first.ValueKind == JsonValueKind.Object && first.TryGetProperty("sha", out var sha) ? sha.GetString() : null)
                   ?? throw new InvalidDataException("the mirror's commits answer has no head commit sha");
            if (first.TryGetProperty("commit", out var c) && c.TryGetProperty("committer", out var who) && who.TryGetProperty("date", out var when)
                && DateTimeOffset.TryParse(when.GetString(), out var parsed))
                date = parsed;
        }
        var contents = await GetAsync($"{Intake.GitHubApi}/contents/unifi-network?ref={head}", ct, github: true)
                       ?? throw new HttpRequestException("the mirror has no unifi-network folder at its head");
        using var listing = JsonDocument.Parse(contents);
        foreach (var entry in listing.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("type", out var type) || type.GetString() != "file") continue;
            if (!entry.TryGetProperty("name", out var name) || VersionFile().Match(name.GetString() ?? "") is not { Success: true } m) continue;
            var version = m.Groups[1].Value;
            if (NetworkVersion.Parse(version)?.ToString() != version) continue;
            files[version] = Sha(entry.TryGetProperty("sha", out var blob) ? blob.GetString() : null);
        }
        return (head, date, files);
    }

    /// <summary>Null when the commit is in the history of <paramref name="head"/>; otherwise why not.</summary>
    private async Task<string?> InHistoryAsync(string commit, string head, CancellationToken ct)
    {
        if (await GetAsync($"{Intake.GitHubApi}/compare/{commit}...{head}", ct, github: true) is not { } answer) return "GitHub does not know the commit";
        using var compare = JsonDocument.Parse(answer);
        var status = compare.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
        return status switch
        {
            "ahead" or "identical" => null,
            "behind" => "main is behind it",
            "diverged" => "main has diverged from it",
            _ => "GitHub gives no known status",
        };
    }

    /// <summary>
    /// Ubiquiti's official Network versions, from its version list. There is no fallback: llms.txt names only the newest
    /// version, and a partial list would drop every other version's official findings, change the fingerprint, and comment
    /// on, close or reopen the issue for nothing. A list that cannot be read, or names no version, stops the check.
    /// </summary>
    private async Task<HashSet<string>> OfficialAsync(CancellationToken ct)
    {
        var versions = new HashSet<string>(StringComparer.Ordinal);
        string? why = null;
        try
        {
            if (await GetAsync(OfficialVersions, ct) is not { } list) why = "it answered 403, 404 or 410";
            else
            {
                using var json = JsonDocument.Parse(list);
                foreach (var item in json.RootElement.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                        AddVersion(versions, v.GetString()!.TrimStart('v'));
                if (versions.Count == 0) why = "it names no Network version";
            }
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException
            || (e is OperationCanceledException && !ct.IsCancellationRequested)) // a timeout, not the caller giving up
        {
            why = e is OperationCanceledException ? "it timed out" : e.Message;
        }
        return why is null ? versions
            : throw new InvalidDataException($"Ubiquiti's version list ({OfficialVersions}) could not be read ({why}), and without the "
                                             + "whole list the check cannot tell which versions are official.");
    }

    private static void AddVersion(HashSet<string> versions, string candidate)
    {
        if (NetworkVersion.Parse(candidate)?.ToString() == candidate) versions.Add(candidate);
    }

    /// <summary>The answer's bytes; null for a 404 (and, outside GitHub, a 403 or 410). Anything else that fails throws.</summary>
    private async Task<byte[]?> GetAsync(string url, CancellationToken ct, bool github = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (github)
        {
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (Environment.GetEnvironmentVariable("GITHUB_TOKEN") is { Length: > 0 } token)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound || (!github && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private static string? Sha(string? value) => value is not null && ShaPattern().IsMatch(value) ? value : null;

    private static string Short(string sha) => sha[..7];

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex ShaPattern();

    [GeneratedRegex(@"^(\d+\.\d+\.\d+)\.json$")]
    private static partial Regex VersionFile();
}
