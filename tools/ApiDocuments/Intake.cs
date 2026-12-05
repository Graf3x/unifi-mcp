using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using UnifiMcp;

namespace ApiDocumentsTool;

/// <summary>
/// <c>add &lt;version&gt;</c>: takes one UniFi Network version's API document into openapi/network/. It prefers an official
/// copy (developer.ui.com, then apidoc-cdn.ui.com) and falls back to the community mirror, pinned to the commit that
/// last changed the file. The bundle keeps one document per contract: a new contract adds a file; the same contract
/// only maps the version, and swaps the kept file when this copy is official and the kept one is not, or is a newer
/// copy from the same kind of source. It then regenerates the manifest's lists, fails if the copy that went marked a
/// field secret that nothing now hides, and runs <see cref="Verifier"/>. The result is a change for the maintainer to
/// review in a pull request; nothing here commits or merges.
/// </summary>
public sealed class Intake(BundleFolder folder, HttpClient http, TextWriter output)
{
    public const string GitHubApi = "https://api.github.com/repos/" + Verifier.Mirror;

    /// <summary>The client the tool fetches with: a plain user agent, and the caller's GITHUB_TOKEN for GitHub's API limit.</summary>
    public static HttpClient Client()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("unifi-mcp-api-documents", "1"));
        return client;
    }

    private sealed record Fetched(DocumentFile File, string Source, string Url, string? Commit);

    public async Task<int> AddAsync(string version, CancellationToken ct = default)
    {
        if (NetworkVersion.Parse(version)?.ToString() != version)
        {
            output.WriteLine($"'{version}' is not a major.minor.patch version.");
            return 2;
        }
        var manifest = folder.ReadManifest();
        var documents = manifest?.Documents.ToList() ?? [];
        var versions = new Dictionary<string, string>(manifest?.Versions ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        // The floor is the oldest known version, which the oldest document serves (it can be a newer copy of that contract).
        var floor = versions.Keys.Select(v => NetworkVersion.Parse(v)!.Value).Concat(documents.Select(d => d.Parsed)).DefaultIfEmpty().Min();
        if (documents.Count > 0 && NetworkVersion.Parse(version) < floor)
        {
            output.WriteLine($"{version} is older than {floor}, the oldest version this server supports.");
            return 2;
        }
        var serving = versions.TryGetValue(version, out var target) ? documents.First(d => d.Version == target) : null;
        if (serving is { IsOfficial: true })
        {
            output.WriteLine($"{version} is already served by the official document {serving.Version}; nothing to do.");
            return 0;
        }

        var fetched = await FetchOfficialAsync(version, ct);
        if (fetched is null && serving is not null)
        {
            if (serving.Version != version || serving.IsOfficial)
            {
                output.WriteLine($"{version} is already served by {serving.Version} ({serving.SourceText}), and there is still no official copy; nothing to do.");
                return 0;
            }
            // This version's own community copy: the daily check reports when the mirror's file changes, and this takes it
            // again so the change is classified and reviewed. Most such changes are reformatting.
            var again = await FetchMirrorAsync(version, ct);
            if (again is null || again.File.Blob == serving.Blob)
            {
                output.WriteLine(again is null
                    ? $"{version}: the mirror no longer has it, and there is no official copy; the pinned copy stays."
                    : $"{version} is already served by its own community copy, and the mirror's copy is unchanged; nothing to do.");
                return 0;
            }
            output.WriteLine($"{version}: the mirror's copy changed since it was pinned (blob {serving.Blob} is now {again.File.Blob}).");
            // Other versions this copy serves would take a new contract with it, never checked against their consoles.
            var aliases = versions.Where(v => v.Value == version && v.Key != version).Select(v => v.Key).ToList();
            if (aliases.Count > 0 && DocumentComparison.Compare(folder.Read(version), again.File) is { SameContract: false } change)
            {
                output.WriteLine($"Refused: the new copy has a different contract, and {version}.json also serves {string.Join(", ", aliases)}, "
                                 + "whose consoles would get it unchecked. Nothing was changed.");
                foreach (var line in change.Lines()) output.WriteLine("  " + line);
                // Not "run add for the alias": its copy has this pinned contract, so add would map it straight back, and an alias
                // that is the oldest version cannot be added once it is out of the versions map. The way on is by hand.
                output.WriteLine($"The pinned copy stays. To take the new one, first give {(aliases.Count == 1 ? "that version" : "each of those versions")} "
                                 + "a document entry of its own by hand: its own copy in openapi/network, an entry in manifest.json's documents, "
                                 + $"and itself as its value in versions. Then run regenerate and verify, and run add {version} again.");
                return 1;
            }
            output.WriteLine("Taking it again.");
            fetched = again;
        }
        fetched ??= await FetchMirrorAsync(version, ct);
        if (fetched is null)
        {
            output.WriteLine($"No source has a document for {version}.");
            return 1;
        }
        var file = fetched.File;
        if (file.Version != version)
        {
            output.WriteLine($"{fetched.Url} says info.version {file.Version}, not {version}: refused.");
            return 1;
        }

        var entry = new ManifestDocument(version, fetched.Source, fetched.Url, fetched.Commit, file.Blob, file.Sha256, file.Contract,
            DateTime.UtcNow.ToString("yyyy-MM-dd"));
        // Read before any file below is replaced or removed.
        var comparisons = await ClassifyAsync(documents, version, fetched, ct);
        // An official copy of a version a community copy already is: replace that entry first, keeping what maps to it.
        // Copies of one version should share a contract; when they do not, say so loudly for the review.
        var previous = documents.FirstOrDefault(d => d.Version == version);
        // The documents this change takes out, with what each marks secret, read before their files go.
        var displaced = new List<(ManifestDocument Document, IReadOnlyDictionary<string, IReadOnlyList<SecretField>> Marks)>();
        if (previous is not null)
        {
            displaced.Add((previous, Redaction.Scan(folder.Read(previous.Version).Json)));
            documents.Remove(previous);
            if (previous.Contract != file.Contract)
                output.WriteLine($"WARNING: {version}: this copy ({entry.SourceText}) has a different contract from the one it replaces "
                                 + $"({previous.SourceText}). Review the difference before this comes in.");
        }
        var same = documents.FirstOrDefault(d => d.Contract == file.Contract);
        string kept;
        if (same is null)
        {
            documents.Add(entry);
            kept = version;
            output.WriteLine(previous is null
                ? $"{version}: a new contract; added {version}.json ({entry.SourceText})."
                : $"{version}: this copy ({entry.SourceText}) replaces the one pinned before, "
                  + (previous.Contract == file.Contract ? "with the same contract." : "with a different contract."));
        }
        else if (Better(entry, same))
        {
            displaced.Add((same, Redaction.Scan(folder.Read(same.Version).Json)));
            documents.Remove(same);
            documents.Add(entry);
            foreach (var key in versions.Where(v => v.Value == same.Version).Select(v => v.Key).ToList()) versions[key] = version;
            kept = version;
            output.WriteLine($"{version}: the same contract as {same.Version} ({same.SourceText}); this copy ({entry.SourceText}) replaces it.");
        }
        else
        {
            kept = same.Version;
            output.WriteLine($"{version}: the same contract as {same.Version} ({same.SourceText}), which stays; only the versions map changes.");
        }
        foreach (var (title, comparison) in comparisons)
        {
            output.WriteLine();
            output.WriteLine(title);
            foreach (var line in comparison.Lines()) output.WriteLine("  " + line);
        }
        // The entry this copy replaced is gone, and another document keeps its contract: every version it served moves
        // to the document that stays.
        if (kept != version && previous is not null)
            foreach (var key in versions.Where(v => v.Value == version).Select(v => v.Key).ToList()) versions[key] = kept;
        versions[version] = kept;

        var ordered = documents.OrderBy(d => d.Parsed).ToList();
        var next = new DocumentManifest
        {
            Default = ordered.LastOrDefault(d => d.IsOfficial)?.Version ?? ordered[^1].Version,
            Documents = ordered,
            Versions = Generator.Ordered(versions),
            Renames = manifest?.Renames ?? [],
            RedactionExceptions = manifest?.RedactionExceptions ?? [],
            Removals = manifest?.Removals ?? [],
            Generated = new GeneratedLists([], new Dictionary<string, IReadOnlyList<SecretField>>()),
        };
        // The lists come from the bundle as it would be, this copy read from memory, before anything on disk changes:
        // a refusal that left the bundle rewritten would let a re-run find the version served and verify pass.
        next = next with { Generated = Generator.Lists(next, v => v == entry.Version ? file : folder.Read(v)) };
        var unmarked = Unmarked(manifest, next, displaced, entry, file, kept);
        if (unmarked.Count > 0)
        {
            foreach (var line in unmarked) output.WriteLine($"redaction: {line}");
            output.WriteLine("Refused; the bundle is unchanged.");
            return 1;
        }

        if (same is not null && kept == version) File.Delete(Path.Combine(folder.Directory, same.Version + ".json"));
        if (kept == version) await File.WriteAllBytesAsync(Path.Combine(folder.Directory, version + ".json"), file.Bytes, ct);
        else if (previous is not null) File.Delete(Path.Combine(folder.Directory, version + ".json"));
        folder.WriteManifest(next);

        Report(manifest, next, version, kept);
        var problems = Verifier.Run(folder);
        foreach (var problem in problems) output.WriteLine($"verify: {problem}");
        return problems.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// The comparisons the review needs: with the nearest lower document, with the copy of this version it replaces, and,
    /// for an official copy, with the mirror's copy of the same version when the mirror has one.
    /// </summary>
    private async Task<List<(string Title, DocumentComparison Comparison)>> ClassifyAsync(List<ManifestDocument> documents, string version,
        Fetched fetched, CancellationToken ct)
    {
        var parsed = NetworkVersion.Parse(version);
        var result = new List<(string, DocumentComparison)>();
        if (documents.Where(d => d.Parsed < parsed).MaxBy(d => d.Parsed) is { } lower)
            result.Add(($"Compared with {lower.Version}, the nearest lower document:", DocumentComparison.Compare(folder.Read(lower.Version), fetched.File)));
        if (documents.FirstOrDefault(d => d.Version == version) is not null)
            result.Add(("Compared with the copy it replaces:", DocumentComparison.Compare(folder.Read(version), fetched.File)));
        if (fetched.Source == ManifestDocument.Official)
        {
            Fetched? mirror = null;
            try { mirror = await FetchMirrorAsync(version, ct); }
            catch (Exception e) when (e is HttpRequestException or InvalidDataException or JsonException
                || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                output.WriteLine($"Could not compare with the mirror's copy of {version}: {e.Message}");
            }
            // The mirror's copy is only compared, never taken in: nothing wrong with it may stop the official copy coming in.
            // The server's reading (missing components or paths, say) is what fails on a copy that is no usable document.
            if (mirror is not null)
            {
                try { result.Add(($"The official copy compared with the mirror's copy of {version}:", DocumentComparison.Compare(mirror.File, fetched.File))); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    output.WriteLine($"Could not compare with the mirror's copy of {version}: it does not read as an API document ({e.Message}).");
                }
            }
        }
        return result;
    }

    /// <summary>Official over community; between two of the same kind, the newer version.</summary>
    private static bool Better(ManifestDocument candidate, ManifestDocument kept) =>
        candidate.IsOfficial != kept.IsOfficial ? candidate.IsOfficial : candidate.Parsed > kept.Parsed;

    /// <summary>
    /// The fields this change would stop hiding. The contract leaves descriptions out, so the copy that goes (one this
    /// replaces or folds away, or this one when the kept document stays) can differ from the one that stays only there,
    /// and a description can mark a field secret. Verify cannot see it, as it compares only the documents left. So every
    /// field the manifest's list hid before must still be on it, and so must every field this copy marks; verify's own
    /// check covers the rest. A field the name rule hides anyway is not lost, nor one the operation's list still has under
    /// another schema, as its answers hide a listed field by name; but a list that has it only in the voucher schema shows
    /// it when UNIFI_REVEAL_SECRETS=voucher-codes, so that does not stand in for a marking elsewhere. A marking under the
    /// name a listed rename gives the operation does not stand in either: the list is found by operation ID across the
    /// bundle, and verify wants a document that still serves the old name, whose consoles only the old name's list covers.
    /// </summary>
    private static List<string> Unmarked(DocumentManifest? before, DocumentManifest after,
        List<(ManifestDocument Document, IReadOnlyDictionary<string, IReadOnlyList<SecretField>> Marks)> displaced,
        ManifestDocument incoming, DocumentFile file, string kept)
    {
        const string Remedy = "extend Redaction's name rule to cover it, or review the document, before this comes in";
        bool Hidden(string operationId, SecretField field) =>
            Redaction.IsSecretName(field.Field)
            || after.Generated.Secrets.GetValueOrDefault(operationId)?.Any(f => f.Field == field.Field
                   && (f.Schema != Redaction.VoucherSchema || field.Schema == Redaction.VoucherSchema)) == true;
        static string Name(SecretField field) => field.Schema.Length == 0 ? field.Field : $"{field.Schema}.{field.Field}";

        var lines = new List<string>();
        foreach (var (operationId, fields) in before?.Generated.Secrets ?? new Dictionary<string, IReadOnlyList<SecretField>>())
            foreach (var field in fields.Where(f => !Hidden(operationId, f)))
            {
                var by = displaced.Where(d => d.Marks.GetValueOrDefault(operationId)?.Contains(field) == true)
                    .Select(d => $"{d.Document.Version} ({d.Document.SourceText})").ToList();
                lines.Add($"{operationId}'s {Name(field)} would no longer be hidden: "
                          + $"{(by.Count == 0 ? "a document this change takes out" : string.Join(" and ", by))} marked it secret, "
                          + $"and no document that stays does; {Remedy}");
            }
        foreach (var (operationId, fields) in Redaction.Scan(file.Json))
            foreach (var field in fields.Where(f => !after.RedactionExceptions.Any(e => e.Schema == f.Schema && e.Field == f.Field)
                                                    && !Hidden(operationId, f)))
                lines.Add($"{incoming.Version} ({incoming.SourceText}) marks {operationId}'s {Name(field)} secret, but {kept}, "
                          + $"which serves it, does not, and no other document does; {Remedy}");
        return lines;
    }

    /// <summary>What changed, for the pull request: the operations the new contract adds, and the README's write table.</summary>
    private void Report(DocumentManifest? before, DocumentManifest after, string version, string kept)
    {
        var known = (before?.Generated.Operations ?? []).Select(o => o.Tool).ToHashSet(StringComparer.Ordinal);
        var added = after.Generated.Operations.Where(o => !known.Contains(o.Tool)).ToList();
        output.WriteLine();
        output.WriteLine("Draft CHANGELOG entry:");
        output.WriteLine(added.Count == 0
            ? $"- UniFi Network {version} is matched to API document {kept}; no operations are added."
            : $"- UniFi Network {version} (API document {kept}) adds: {string.Join(", ", added.Select(o => $"`{o.Tool}`{(o.IsWrite ? " (write)" : "")}"))}.");
        output.WriteLine();
        output.WriteLine("README write tools table (between the write-tools markers):");
        // The server's load check refuses a manifest verify would fault; verify, run next, lists why.
        try { output.WriteLine(WriteToolsTable.Markdown(BundledDocuments.FromDirectory(folder.Directory))); }
        catch (InvalidOperationException e) { output.WriteLine($"(none: the bundle does not load: {e.Message})"); }
    }

    private async Task<Fetched?> FetchOfficialAsync(string version, CancellationToken ct)
    {
        foreach (var url in new[]
                 {
                     $"https://developer.ui.com/network/v{version}/openapi.json",
                     $"https://apidoc-cdn.ui.com/network/v{version}/integration.json",
                 })
            if (await GetAsync(url, ct) is { } bytes && TryRead(bytes, url) is { } file)
                return new(file, ManifestDocument.Official, url, null);
        return null;
    }

    private async Task<Fetched?> FetchMirrorAsync(string version, CancellationToken ct)
    {
        var path = $"unifi-network/{version}.json";
        var commits = await GetAsync($"{GitHubApi}/commits?path={Uri.EscapeDataString(path)}&per_page=1", ct, github: true);
        if (commits is null) return null;
        using var list = JsonDocument.Parse(commits);
        if (list.RootElement.ValueKind != JsonValueKind.Array || list.RootElement.GetArrayLength() == 0) return null;
        var commit = list.RootElement[0].GetProperty("sha").GetString()!;
        var url = $"{Verifier.MirrorRaw}{commit}/{path}";
        if (await GetAsync(url, ct) is not { } bytes || TryRead(bytes, url) is not { } file) return null;
        // The mirror's own id for the file at that commit must be what was fetched.
        if (await GetAsync($"{GitHubApi}/contents/{path}?ref={commit}", ct, github: true) is { } contents)
        {
            using var meta = JsonDocument.Parse(contents);
            var blob = meta.RootElement.GetProperty("sha").GetString();
            if (blob != file.Blob) throw new InvalidDataException($"{url}: the mirror lists blob {blob}, the bytes fetched are {file.Blob}");
        }
        return new(file, ManifestDocument.Community, url, commit);
    }

    private DocumentFile? TryRead(byte[] bytes, string url)
    {
        try { return new DocumentFile(bytes); }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException)
        {
            output.WriteLine($"{url}: not an OpenAPI document ({e.Message}); skipped.");
            return null;
        }
    }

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
        // The official sites answer 403 or 404 for a version they do not have; GitHub's 403 is its rate limit, an error.
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone || (!github && response.StatusCode == HttpStatusCode.Forbidden)) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }
}
