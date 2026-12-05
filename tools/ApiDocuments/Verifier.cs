using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using UnifiMcp;

namespace ApiDocumentsTool;

/// <summary>
/// Everything that must hold for openapi/network/, checked offline: CI runs it on every change, and the tests call it.
/// It needs no network, so it never depends on the sources still being up.
/// </summary>
public static partial class Verifier
{
    /// <summary>The community mirror: a copy of the documents consoles carry, credited in the README.</summary>
    public const string Mirror = "beezly/unifi-apis";
    public const string MirrorRaw = "https://raw.githubusercontent.com/" + Mirror + "/";
    public static readonly string[] OfficialHosts = ["https://developer.ui.com/", "https://apidoc-cdn.ui.com/"];

    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "get", "post", "put", "patch", "delete" };
    // What else an OpenAPI path item may hold that is not an operation.
    private static readonly HashSet<string> PathItemKeys = new(StringComparer.Ordinal) { "parameters", "summary", "description" };

    /// <summary>The tools the server defines itself, whose names no API operation may take.</summary>
    public static IReadOnlySet<string> BuiltInTools() =>
        new[] { typeof(GuideTools), typeof(FaqTools), typeof(DiagnosticTools) }
            .SelectMany(t => t.GetMethods())
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>()
            .Append(ReadOperationTool.ToolName)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Every problem found; none means the bundle is sound.</summary>
    public static List<string> Run(BundleFolder folder)
    {
        var problems = new List<string>();
        DocumentManifest manifest;
        try
        {
            manifest = folder.ReadManifest() ?? throw new FileNotFoundException("manifest.json is missing");
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            problems.Add($"manifest.json: {e.Message}");
            return problems;
        }

        var documents = manifest.Documents.OrderBy(d => NetworkVersion.Parse(d.Version)).ToList();
        if (documents.Count == 0) return ["manifest.json lists no documents"];
        var listed = documents.Select(d => d.Version + ".json").ToHashSet(StringComparer.Ordinal);
        foreach (var extra in folder.JsonFiles().Where(f => !listed.Contains(f)))
            problems.Add($"{extra} is in openapi/network/ but not in the manifest");

        var files = new Dictionary<string, DocumentFile>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            var name = document.Version + ".json";
            if (NetworkVersion.Parse(document.Version)?.ToString() != document.Version) problems.Add($"{name}: '{document.Version}' is not a major.minor.patch version");
            if (!File.Exists(Path.Combine(folder.Directory, name)))
            {
                problems.Add($"{name} is in the manifest but not in openapi/network/");
                continue;
            }
            DocumentFile file;
            try { file = folder.Read(document.Version); }
            catch (Exception e) when (e is JsonException or InvalidDataException) { problems.Add($"{name}: {e.Message}"); continue; }
            files[document.Version] = file;
            CheckOne(document, file, problems);
        }
        if (problems.Count > 0) return problems; // the rest compares documents, which needs each one sound

        foreach (var group in documents.GroupBy(d => d.Contract).Where(g => g.Count() > 1))
            problems.Add($"{string.Join(" and ", group.Select(d => d.Version))} have the same contract: keep one (official first, else the newest)");

        CheckAcross(manifest, documents, files, problems);
        CheckRemovals(manifest, documents, files, problems);
        CheckVersions(manifest, documents, problems);
        CheckRedaction(manifest, documents, files, problems);

        var generated = Generator.Lists(manifest, folder);
        if (JsonSerializer.Serialize(generated, BundledDocuments.ManifestJson) != JsonSerializer.Serialize(manifest.Generated, BundledDocuments.ManifestJson))
            problems.Add("manifest.json's generated lists differ from the documents: run `dotnet run --project tools/ApiDocuments -- regenerate` and review the change");
        return problems;
    }

    /// <summary>One document on its own: its pin, its source and what the server would make of it.</summary>
    private static void CheckOne(ManifestDocument document, DocumentFile file, List<string> problems)
    {
        var name = document.Version + ".json";
        if (file.Sha256 != document.Sha256) problems.Add($"{name}: sha256 {file.Sha256}, the manifest pins {document.Sha256}");
        if (file.Blob != document.Blob) problems.Add($"{name}: blob {file.Blob}, the manifest pins {document.Blob}");
        if (file.Contract != document.Contract) problems.Add($"{name}: contract {file.Contract}, the manifest says {document.Contract}");
        if (file.Version != document.Version) problems.Add($"{name}: info.version is {file.Version}");
        switch (document.Source)
        {
            case ManifestDocument.Official:
                if (!OfficialHosts.Any(h => document.Url.StartsWith(h, StringComparison.Ordinal)) || document.Commit is not null)
                    problems.Add($"{name}: an official document comes from {string.Join(" or ", OfficialHosts)} and has no commit");
                break;
            case ManifestDocument.Community:
                if (document.Commit is not { } commit || !Commit().IsMatch(commit)
                    || document.Url != $"{MirrorRaw}{commit}/unifi-network/{document.Version}.json")
                    problems.Add($"{name}: a community copy is pinned to a 40-hex commit of {Mirror}, and its URL names that commit and file");
                break;
            default:
                problems.Add($"{name}: source is {document.Source}, not {ManifestDocument.Official} or {ManifestDocument.Community}");
                break;
        }

        foreach (var (path, item) in file.Json["paths"]?.AsObject() ?? [])
        {
            if (!SafePath().IsMatch(path) || path.Contains("..", StringComparison.Ordinal))
                problems.Add($"{name}: path {path} is not /v1/ followed by letters, digits, braces, _, - and /");
            foreach (var (key, _) in item?.AsObject() ?? [])
                if (!Methods.Contains(key) && !PathItemKeys.Contains(key))
                    problems.Add($"{name}: {path} has '{key}'; only GET, POST, PUT, PATCH and DELETE operations are allowed");
        }

        OpenApiCatalog catalog;
        try { catalog = file.Catalog(); }
        catch (Exception e) { problems.Add($"{name}: the server cannot read it: {e.Message}"); return; }
        foreach (var dup in catalog.Operations.GroupBy(o => o.ToolName).Where(g => g.Count() > 1))
            problems.Add($"{name}: {dup.Count()} operations are named {dup.Key}");
        var builtIn = BuiltInTools();
        foreach (var op in catalog.Operations.Where(o => builtIn.Contains(o.ToolName)))
            problems.Add($"{name}: {op.ToolName} is the name of one of the server's own tools");
    }

    /// <summary>Names and paths that must hold still from one document to the next.</summary>
    private static void CheckAcross(DocumentManifest manifest, List<ManifestDocument> documents, Dictionary<string, DocumentFile> files, List<string> problems)
    {
        var renamed = manifest.Renames.Select(r => (r.From, r.To)).ToHashSet();
        var byName = new Dictionary<string, (string Route, string Document)>(StringComparer.Ordinal);
        var byRoute = new Dictionary<string, (string Name, string Document)>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            foreach (var op in files[document.Version].Catalog().Operations)
            {
                var route = $"{op.Method.Method} {op.Path}";
                if (byName.TryGetValue(op.ToolName, out var seen) && seen.Route != route)
                    problems.Add($"{op.ToolName} is {seen.Route} in {seen.Document} but {route} in {document.Version}");
                byName.TryAdd(op.ToolName, (route, document.Version));
                if (byRoute.TryGetValue(route, out var named) && named.Name != op.ToolName && !renamed.Contains((named.Name, op.ToolName)))
                    problems.Add($"{route} is {named.Name} in {named.Document} but {op.ToolName} in {document.Version}; list it under renames if that is right");
                byRoute[route] = (op.ToolName, document.Version);
            }
        }
        foreach (var rename in manifest.Renames.Where(r => !byName.ContainsKey(r.From) || !byName.ContainsKey(r.To)))
            problems.Add($"rename {rename.From} -> {rename.To}: no document has one of them");
    }

    /// <summary>
    /// Nothing a document has goes in the next one: no operation, no enum value, and no path parameter changes its type,
    /// unless the manifest's removals list says why. Each note must allow something, and give its reason.
    /// </summary>
    private static void CheckRemovals(DocumentManifest manifest, List<ManifestDocument> documents, Dictionary<string, DocumentFile> files, List<string> problems)
    {
        var used = new HashSet<RemovalNote>();
        for (var i = 1; i < documents.Count; i++)
        {
            var (older, newer) = (documents[i - 1].Version, documents[i].Version);
            var comparison = DocumentComparison.Compare(files[older], files[newer]);
            var removed = comparison.OperationsRemoved.Select(o => "operation " + o[..o.LastIndexOf(" (", StringComparison.Ordinal)])
                .Concat(comparison.EnumValuesRemoved.Select(e => "enum " + e))
                .Concat(comparison.PathParameterChanges.Select(p => "path parameter " + p));
            foreach (var item in removed)
            {
                if (manifest.Removals.FirstOrDefault(n => n.Item == item && n.At == newer) is { } note) { used.Add(note); continue; }
                problems.Add($"{item}: {older} has it and {newer} does not. Nothing is removed or changed unless manifest.json's "
                             + $"removals list it, with item \"{item}\", at \"{newer}\" and the reason");
            }
        }
        foreach (var note in manifest.Removals)
        {
            if (string.IsNullOrWhiteSpace(note.Reason)) problems.Add($"removals: {note.Item} at {note.At} has no reason");
            if (!used.Contains(note)) problems.Add($"removals: nothing removes {note.Item} at {note.At}; remove the note");
        }
    }

    /// <summary>The versions map, and the default.</summary>
    private static void CheckVersions(DocumentManifest manifest, List<ManifestDocument> documents, List<string> problems)
    {
        var versions = documents.Select(d => d.Version).ToHashSet(StringComparer.Ordinal);
        foreach (var document in documents.Where(d => manifest.Versions.GetValueOrDefault(d.Version) != d.Version))
            problems.Add($"versions: {document.Version} must map to its own document");
        foreach (var (console, target) in manifest.Versions)
        {
            if (NetworkVersion.Parse(console)?.ToString() != console) problems.Add($"versions: '{console}' is not a major.minor.patch version");
            if (!versions.Contains(target)) problems.Add($"versions: {console} maps to {target}, which is not a bundled document");
        }
        if (problems.Count > 0) return;
        // A document serves one unbroken run of versions: contracts never come back.
        var ordered = manifest.Versions.OrderBy(v => NetworkVersion.Parse(v.Key)).ToList();
        for (var i = 1; i < ordered.Count; i++)
            if (NetworkVersion.Parse(ordered[i].Value) < NetworkVersion.Parse(ordered[i - 1].Value))
                problems.Add($"versions: {ordered[i].Key} maps to {ordered[i].Value}, older than {ordered[i - 1].Key}'s {ordered[i - 1].Value}");
        // The oldest known version is served by the oldest document (which may be a newer copy of the same contract).
        if (ordered[0].Value != documents[0].Version)
            problems.Add($"versions: the oldest known version, {ordered[0].Key}, maps to {ordered[0].Value}, not the oldest document, {documents[0].Version}");
        var newestOfficial = documents.LastOrDefault(d => d.IsOfficial);
        if (manifest.Default != newestOfficial?.Version)
            problems.Add($"default is {manifest.Default}, but the newest official document is {newestOfficial?.Version ?? "none"}");
    }

    /// <summary>Every exception names a marking a document really has, and no newer document drops a marking.</summary>
    private static void CheckRedaction(DocumentManifest manifest, List<ManifestDocument> documents, Dictionary<string, DocumentFile> files, List<string> problems)
    {
        var scans = documents.ToDictionary(d => d.Version, d => Redaction.Scan(files[d.Version].Json), StringComparer.Ordinal);
        foreach (var exception in manifest.RedactionExceptions)
        {
            if (string.IsNullOrWhiteSpace(exception.Reason)) problems.Add($"redactionExceptions: {exception.Schema}.{exception.Field} has no reason");
            if (!scans.Values.Any(s => s.Values.Any(f => f.Contains(new SecretField(exception.Schema, exception.Field)))))
                problems.Add($"redactionExceptions: no document marks {exception.Schema}.{exception.Field}; remove the exception");
        }
        // By method and path, so an operation that is renamed is still compared with itself.
        Dictionary<string, (string Id, IReadOnlyList<SecretField> Fields)> ByRoute(ManifestDocument d) =>
            files[d.Version].Catalog().Operations.ToDictionary(o => $"{o.Method.Method} {o.Path}",
                o => (o.OperationId, scans[d.Version].GetValueOrDefault(o.OperationId) ?? []), StringComparer.Ordinal);
        for (var i = 1; i < documents.Count; i++)
        {
            var (older, newer) = (ByRoute(documents[i - 1]), ByRoute(documents[i]));
            foreach (var (route, (id, fields)) in older)
                if (newer.TryGetValue(route, out var now))
                    foreach (var dropped in fields.Select(f => f.Field).Except(now.Fields.Select(f => f.Field)))
                        problems.Add($"{documents[i].Version} no longer marks {now.Id}'s {dropped} secret, as {documents[i - 1].Version} does for {id}: review it before it comes in");
        }
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex Commit();

    [GeneratedRegex(@"^/v1/[A-Za-z0-9{}_\-/]*$")]
    private static partial Regex SafePath();
}
