using ApiDocumentsTool;
using UnifiMcp;

// The bundled API documents' intake and check. Run from the repository root:
//   dotnet run --project tools/ApiDocuments -- verify          offline; CI runs it on every change
//   dotnet run --project tools/ApiDocuments -- add 11.1.61     fetches, pins and dedupes one version (set GITHUB_TOKEN)
//   dotnet run --project tools/ApiDocuments -- regenerate      rewrites the contract hashes and generated lists from the files
//   dotnet run --project tools/ApiDocuments -- readme          prints the README's write tools table
//   dotnet run --project tools/ApiDocuments -- drift [--out d]  the daily check: names, blob shas and history only; reads no
//                                                               document. --out writes body.md (cut to fit an issue),
//                                                               report.md (every finding), comment.md, fingerprint,
//                                                               count and security for the workflow's issue step
// Options: --root <repository root> (default: the current directory).
var root = Directory.GetCurrentDirectory();
var rest = new List<string>();
for (var i = 0; i < args.Length; i++)
    if (args[i] == "--root" && i + 1 < args.Length) root = args[++i];
    else rest.Add(args[i]);

var folder = BundleFolder.Of(root);
switch (rest)
{
    case ["verify"]:
        var problems = Verifier.Run(folder);
        foreach (var problem in problems) Console.Error.WriteLine(problem);
        Console.WriteLine(problems.Count == 0
            ? $"openapi/network: {folder.ReadManifest()!.Documents.Count} documents, all checks passed."
            : $"openapi/network: {problems.Count} problem(s).");
        return problems.Count == 0 ? 0 : 1;

    case ["add", var version]:
        using (var http = Intake.Client())
            return await new Intake(folder, http, Console.Out).AddAsync(version);

    case ["regenerate"]:
        var manifest = folder.ReadManifest() ?? throw new InvalidOperationException("openapi/network/manifest.json is missing.");
        // Contract hashes too, for when the hash itself changes; pins (sha256, blob) are never rewritten here.
        manifest = manifest with { Documents = manifest.Documents.Select(d => d with { Contract = folder.Read(d.Version).Contract }).ToList() };
        folder.WriteManifest(manifest with { Generated = Generator.Lists(manifest, folder) });
        Console.WriteLine("Rewrote the manifest's contract hashes and generated lists; review the diff.");
        return 0;

    case ["drift", .. var options] when options is [] or ["--out", _]:
        DriftReport report;
        try
        {
            using var http = Intake.Client();
            report = await new Drift(folder.ReadManifest() ?? throw new InvalidOperationException("openapi/network/manifest.json is missing."), http).RunAsync();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidDataException or InvalidOperationException)
        {
            // A source that cannot be read is a broken check, never "no drift".
            Console.Error.WriteLine($"drift: the check could not run: {e.Message}");
            return 1;
        }
        Console.WriteLine(report.Markdown());
        if (options is [_, var outDirectory])
        {
            Directory.CreateDirectory(outDirectory);
            File.WriteAllText(Path.Combine(outDirectory, "body.md"), report.Body());
            File.WriteAllText(Path.Combine(outDirectory, "report.md"), report.Markdown());
            File.WriteAllText(Path.Combine(outDirectory, "comment.md"), report.Summary());
            File.WriteAllText(Path.Combine(outDirectory, "fingerprint"), report.Fingerprint + "\n");
            File.WriteAllText(Path.Combine(outDirectory, "count"), report.Findings.Count + "\n");
            File.WriteAllText(Path.Combine(outDirectory, "security"), (report.Security ? "true" : "false") + "\n");
        }
        return 0;

    case ["readme"]:
        try { Console.WriteLine(WriteToolsTable.Markdown(BundledDocuments.FromDirectory(folder.Directory))); }
        catch (InvalidOperationException e)
        {
            // The server's load check refuses a manifest verify would fault; verify lists why.
            Console.Error.WriteLine($"The bundle does not load: {e.Message} Run verify for every problem.");
            return 1;
        }
        return 0;

    default:
        Console.Error.WriteLine("usage: api-documents [--root <repo>] verify | add <version> | regenerate | readme | drift [--out <dir>]");
        return 2;
}
