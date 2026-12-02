using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnifiMcp;

namespace ApiDocumentsTool;

/// <summary>What one document's bytes are: their hashes, their contract and their parsed forms.</summary>
public sealed class DocumentFile
{
    public DocumentFile(byte[] bytes)
    {
        Bytes = bytes;
        Json = JsonNode.Parse(bytes)?.AsObject() ?? throw new InvalidDataException("not a JSON object");
        Version = Json["info"]?["version"]?.GetValue<string>() ?? throw new InvalidDataException("no info.version");
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Blob = GitBlob(bytes);
        Contract = Hashes.Contract(Json);
    }

    public byte[] Bytes { get; }
    public JsonObject Json { get; }

    /// <summary>info.version.</summary>
    public string Version { get; }

    public string Sha256 { get; }
    public string Blob { get; }
    public string Contract { get; }

    /// <summary>The server's own reading of it: the operations it would offer.</summary>
    public OpenApiCatalog Catalog() => OpenApiCatalog.Parse(new MemoryStream(Bytes));

    /// <summary>The git blob id of these bytes, as git and the GitHub contents API name a file's content.</summary>
    public static string GitBlob(byte[] bytes)
    {
        var header = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
        return Convert.ToHexStringLower(SHA1.HashData([.. header, .. bytes]));
    }
}

public static class Hashes
{
    /// <summary>Prose, which can differ between documents of one contract (and between a console's copy and Ubiquiti's).</summary>
    private static readonly HashSet<string> Prose = new(StringComparer.Ordinal) { "description", "summary", "title", "example", "examples" };

    /// <summary>
    /// Objects whose keys are names the API defines (a property, a schema, a path, a status code), not OpenAPI keywords:
    /// a property called "title" is part of the contract, and only keywords are prose.
    /// </summary>
    internal static readonly HashSet<string> NameMaps = new(StringComparer.Ordinal)
    {
        "properties", "patternProperties", "schemas", "paths", "responses", "content", "mapping", "headers",
        "parameters", "requestBodies", "securitySchemes", "links", "callbacks", "variables",
        "dependentRequired", "dependentSchemas", "$defs", "definitions",
    };

    /// <summary>
    /// A document's contract: its paths and components, prose left out, keys in order. Two documents with the same
    /// contract offer the same operations with the same request and response shapes, so the bundle keeps one of them.
    /// </summary>
    public static string Contract(JsonObject document)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("paths");
            Write(writer, document["paths"], names: true);
            writer.WritePropertyName("components");
            Write(writer, document["components"], names: false);
            writer.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    /// <param name="names">Whether this object's keys are names (see <see cref="NameMaps"/>), which are never prose.</param>
    private static void Write(Utf8JsonWriter writer, JsonNode? node, bool names = false)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject o:
                writer.WriteStartObject();
                foreach (var (key, value) in o.Where(p => names || !Prose.Contains(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    // A name map's values are schemas, items and the like, whose keys are keywords again.
                    Write(writer, value, names: !names && NameMaps.Contains(key) && value is JsonObject);
                }
                writer.WriteEndObject();
                break;
            case JsonArray a:
                writer.WriteStartArray();
                foreach (var item in a) Write(writer, item);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }
}

/// <summary>openapi/network/ on disk: the manifest and the files beside it.</summary>
public sealed class BundleFolder(string directory)
{
    public string Directory { get; } = directory;

    public string ManifestPath => Path.Combine(Directory, "manifest.json");

    public static BundleFolder Of(string repoRoot) => new(Path.Combine(repoRoot, "openapi", "network"));

    public DocumentManifest? ReadManifest()
    {
        if (!File.Exists(ManifestPath)) return null;
        using var stream = File.OpenRead(ManifestPath);
        return BundledDocuments.ReadManifest(stream);
    }

    public void WriteManifest(DocumentManifest manifest)
    {
        var text = JsonSerializer.Serialize(manifest, BundledDocuments.ManifestJson).Replace("\r\n", "\n") + "\n";
        File.WriteAllText(ManifestPath, text, new UTF8Encoding(false));
    }

    public DocumentFile Read(string version) => new(File.ReadAllBytes(Path.Combine(Directory, version + ".json")));

    /// <summary>The folder's document files by name, in ordinal order: the file system's own order differs by platform.</summary>
    public IEnumerable<string> JsonFiles() =>
        System.IO.Directory.EnumerateFiles(Directory, "*.json").Select(Path.GetFileName).Where(n => n != "manifest.json")
            .Select(n => n!).Order(StringComparer.Ordinal);
}
