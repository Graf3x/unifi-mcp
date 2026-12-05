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
/// <param name="OfficialFrom">Which official list was read: the version list, or llms.txt.</param>
public sealed partial record DriftReport(IReadOnlyList<Finding> Findings, string? MirrorHead, DateTimeOffset? MirrorDate, string OfficialFrom)
{
    private const string Add = "dotnet run --project tools/ApiDocuments -- add";

    public bool Security => Findings.Any(f => f.Security);

    /// <summary>The set of findings, in 16 hex digits ("none" for no findings): the issue gets a comment when it changes.</summary>
    public string Fingerprint => Findings.Count == 0 ? "none"
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Findings.Select(f => f.Key).Order(StringComparer.Ordinal)))))[..16];

    /// <summary>The issue's body: short, and nothing in it comes from upstream unchecked.</summary>
    public string Markdown()
    {
        var b = new StringBuilder();
        b.AppendLine("The daily check compares `openapi/network/manifest.json` with the community mirror's file names, blob shas and history, "
                     + "and with Ubiquiti's list of official versions. It only reports: intake is always your own pull request, started with "
                     + $"`{Add}` and the version.");
        b.AppendLine();
        b.AppendLine(MirrorHead is null ? "Mirror: not found." : $"Mirror head: `{MirrorHead[..7]}`{(MirrorDate is { } d ? $", committed {d.UtcDateTime:yyyy-MM-dd HH:mm} UTC" : "")}.");
        b.AppendLine($"Official versions read from {OfficialFrom}.");
        if (Findings.Count == 0)
        {
            b.AppendLine();
            b.AppendLine("No drift: the mirror and the official list match the manifest.");
        }
        foreach (var (kind, title) in new[] { (FindingKind.Security, "Security"), (FindingKind.Intake, "To take in"), (FindingKind.Information, "For information") })
        {
            var group = Findings.Where(f => f.Kind == kind).ToList();
            if (group.Count == 0) continue;
            b.AppendLine();
            b.AppendLine($"### {title}");
            foreach (var finding in group) b.AppendLine($"- {finding.Text}");
        }
        b.AppendLine();
        b.AppendLine($"Findings: `{Fingerprint}`");
        return b.ToString();
    }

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
/// official Network versions (llms.txt when the list cannot be read). It reads the manifest and nothing else of the bundle,
/// and never fetches a document: classifying one is <c>add</c>'s job, which runs where no write token is. A source that
/// cannot be read breaks the check (an exception); a mirror that answers 404 is a finding.
/// </summary>
public sealed partial class Drift(DocumentManifest manifest, HttpClient http)
{
    public const string OfficialVersions = "https://developer.ui.com/api/services/network/versions";
    public const string OfficialIndex = "https://developer.ui.com/llms.txt";
    private const string Add = "dotnet run --project tools/ApiDocuments -- add";

    public async Task<DriftReport> RunAsync(CancellationToken ct = default)
    {
        var findings = new List<Finding>();
        var floor = manifest.Versions.Keys.Select(NetworkVersion.Parse).OfType<NetworkVersion>()
            .Concat(manifest.Documents.Select(d => d.Parsed)).Min();
        var documents = manifest.Documents.ToDictionary(d => d.Version, StringComparer.Ordinal);

        var (head, date, mirror) = await MirrorAsync(ct);
        var (official, officialFrom) = await OfficialAsync(ct);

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
        return new DriftReport(findings.OrderBy(f => f.Key, StringComparer.Ordinal).ToList(), head, date, officialFrom);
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

    /// <summary>Ubiquiti's official Network versions: the version list, else the versions llms.txt links to.</summary>
    private async Task<(HashSet<string> Versions, string From)> OfficialAsync(CancellationToken ct)
    {
        var versions = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (await GetAsync(OfficialVersions, ct) is { } list)
            {
                using var json = JsonDocument.Parse(list);
                foreach (var item in json.RootElement.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                        AddVersion(versions, v.GetString()!.TrimStart('v'));
            }
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException
            || (e is OperationCanceledException && !ct.IsCancellationRequested)) { versions.Clear(); }
        if (versions.Count > 0) return (versions, "the version list");

        var index = await GetAsync(OfficialIndex, ct) ?? throw new HttpRequestException($"neither {OfficialVersions} nor {OfficialIndex} could be read");
        foreach (Match m in OfficialLink().Matches(Encoding.UTF8.GetString(index))) AddVersion(versions, m.Groups[1].Value);
        if (versions.Count == 0) throw new HttpRequestException($"{OfficialIndex} names no Network version");
        return (versions, "llms.txt (it names only the newest official version)");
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

    [GeneratedRegex(@"https://developer\.ui\.com/network/v(\d+\.\d+\.\d+)/")]
    private static partial Regex OfficialLink();
}
