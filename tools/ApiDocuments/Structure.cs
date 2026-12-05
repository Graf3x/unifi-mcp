using System.Text.Json;
using System.Text.Json.Nodes;

namespace ApiDocumentsTool;

/// <summary>
/// Readings of one document's structure that <see cref="DocumentComparison"/> compares: its enums, its prose, the request
/// fields each operation requires and each operation's path parameters. Places are JSON pointers into the document's paths
/// and components; <see cref="Place"/> says one in words.
/// </summary>
public static class Structure
{
    private static readonly HashSet<string> ProseKeys = new(StringComparer.Ordinal) { "description", "summary", "title" };
    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "get", "post", "put", "patch", "delete" };
    private const int MaxDepth = 12;

    /// <summary>
    /// Every enum, by place, with its values as text: "2.4" and 2.4 are the same value. A place never holds a position in
    /// a list (<see cref="Walk"/>), so enums that land on one place (two branches of a oneOf) share their values, and a
    /// path item's parameter is each of its operations' parameter, unless the operation declares its own.
    /// </summary>
    public static Dictionary<string, HashSet<string>> Enums(JsonObject document)
    {
        var found = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        Walk(document, (pointer, o) =>
        {
            if (o["enum"] is not JsonArray values) return;
            foreach (var place in OperationPlaces(document, pointer))
            {
                if (!found.TryGetValue(place, out var set)) found[place] = set = new HashSet<string>(StringComparer.Ordinal);
                set.UnionWith(values.Select(Text));
            }
        }, (_, _, _) => { });
        return found;
    }

    /// <summary>
    /// A path item's parameter ("/paths/P/parameters/query:kind/...") as the same parameter of each operation under it that
    /// does not declare its own; any other place as it is.
    /// </summary>
    private static IEnumerable<string> OperationPlaces(JsonObject document, string pointer)
    {
        var parts = pointer.Split('/');
        if (parts is not ["", "paths", var path, "parameters", var parameter, ..]) return [pointer];
        var item = document["paths"]?[Unescape(path)] as JsonObject;
        return (item ?? []).Where(m => Methods.Contains(m.Key) && m.Value is JsonObject)
            .Where(m => !(m.Value!["parameters"] as JsonArray ?? []).OfType<JsonObject>().Any(p => ParameterSegment(p) == parameter))
            .Select(m => string.Join('/', parts[..3].Append(m.Key).Concat(parts[3..])));
    }

    /// <summary>
    /// Every prose text (description, summary, title), by place. Unlike enums, the branches of an allOf, oneOf or anyOf keep
    /// their positions: two branches' descriptions are two texts, not one the last overwrites.
    /// </summary>
    public static Dictionary<string, string> Prose(JsonObject document)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        Walk(document, (_, _) => { }, (pointer, key, value) =>
        {
            if (ProseKeys.Contains(key) && value is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                found[pointer + "/" + Escape(key)] = v.GetValue<string>();
        }, shareBranches: false);
        return found;
    }

    /// <summary>
    /// For each operation ("METHOD /path"), the request body fields it requires, as dotted paths ("dhcp.leaseSeconds",
    /// "items[].name"), and its required query parameters as "?name". A field a part of oneOf or anyOf requires counts.
    /// </summary>
    public static Dictionary<string, HashSet<string>> Required(JsonObject document)
    {
        var schemas = document["components"]?["schemas"]?.AsObject();
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (route, item, operation) in OperationsOf(document))
        {
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parameter in ParametersOf(document, item, operation))
                if (parameter["in"]?.GetValue<string>() == "query" && parameter["required"]?.GetValue<bool>() == true)
                    fields.Add("?" + parameter["name"]?.GetValue<string>());
            if (operation["requestBody"]?["content"]?["application/json"]?["schema"] is { } schema)
                RequiredFields(schema, "", schemas, fields, [], 0);
            result[route] = fields;
        }
        return result;
    }

    /// <summary>For each operation ("METHOD /path"), its path parameters by name, each as "type" or "type/format".</summary>
    public static Dictionary<string, Dictionary<string, string>> PathParameters(JsonObject document)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (route, item, operation) in OperationsOf(document))
            result[route] = ParametersOf(document, item, operation)
                .Where(p => p["in"]?.GetValue<string>() == "path" && p["name"] is not null)
                .GroupBy(p => p["name"]!.GetValue<string>(), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => Signature(Resolve(document, g.Last()["schema"])), StringComparer.Ordinal);
        return result;
    }

    /// <summary>A place in words: "NetworkCreate.purpose", "Device.ports[].state", or "GET /v1/x query kind".</summary>
    public static string Place(string pointer)
    {
        var parts = pointer.Split('/').Skip(1).Select(Unescape).ToList();
        string head;
        int i;
        if (parts is ["components", "schemas", var schema, ..]) (head, i) = (schema, 3);
        else if (parts is ["paths", var path, var method, ..]) (head, i) = ($"{method.ToUpperInvariant()} {path}", 3);
        else return pointer;
        var words = new List<string>();
        var text = head;
        for (; i < parts.Count; i++)
            switch (parts[i])
            {
                case "properties" when i + 1 < parts.Count: text += "." + parts[++i]; break;
                case "items": text += "[]"; break;
                case "additionalProperties": text += "{}"; break;
                case "allOf" or "oneOf" or "anyOf":
                    if (i + 1 < parts.Count && int.TryParse(parts[i + 1], out _)) i++;
                    break;
                case "parameters" when i + 1 < parts.Count && parts[i + 1].IndexOf(':') is > 0 and var colon:
                    text += $" {parts[++i][..colon]} {parts[i][(colon + 1)..]}";
                    if (i + 1 < parts.Count && parts[i + 1] == "schema") i++;
                    break;
                default: words.Add(parts[i]); break;
            }
        return words.Count == 0 ? text : $"{text} {string.Join('/', words)}";
    }

    private static IEnumerable<(string Route, JsonObject Item, JsonObject Operation)> OperationsOf(JsonObject document)
    {
        foreach (var (path, item) in document["paths"]?.AsObject() ?? [])
            if (item is JsonObject i)
                foreach (var (method, node) in i)
                    if (Methods.Contains(method) && node is JsonObject operation)
                        yield return ($"{method.ToUpperInvariant()} {path}", i, operation);
    }

    /// <summary>The path item's parameters, then the operation's (which win on the same name and place), refs resolved.</summary>
    private static IEnumerable<JsonObject> ParametersOf(JsonObject document, JsonObject item, JsonObject operation) =>
        (item["parameters"]?.AsArray() ?? []).Concat(operation["parameters"]?.AsArray() ?? [])
            .Select(p => Resolve(document, p) as JsonObject).OfType<JsonObject>()
            .GroupBy(p => (p["name"]?.ToString(), p["in"]?.ToString())).Select(g => g.Last());

    private static string Signature(JsonNode? schema)
    {
        var type = schema?["type"] switch
        {
            JsonValue v => v.ToString(),
            JsonArray a => string.Join('|', a.Select(t => t?.ToString())),
            _ => "any",
        };
        return schema?["format"]?.ToString() is { } format ? $"{type}/{format}" : type;
    }

    private static JsonNode? Resolve(JsonObject document, JsonNode? node)
    {
        for (var hops = 0; hops < MaxDepth && (node as JsonObject)?["$ref"]?.GetValue<string>() is { } reference && reference.StartsWith("#/", StringComparison.Ordinal); hops++)
        {
            JsonNode? target = document;
            foreach (var part in reference[2..].Split('/'))
                target = target switch
                {
                    JsonObject o => o[Unescape(part)],
                    JsonArray a when int.TryParse(part, out var i) && i >= 0 && i < a.Count => a[i],
                    _ => null,
                };
            node = target;
        }
        return node;
    }

    private static void RequiredFields(JsonNode? schema, string prefix, JsonObject? schemas, HashSet<string> fields, HashSet<string> seen, int depth)
    {
        if (schema is not JsonObject o || depth > MaxDepth) return;
        if (o["$ref"]?.GetValue<string>() is { } reference)
        {
            var name = reference[(reference.LastIndexOf('/') + 1)..];
            if (!seen.Add(name)) return; // a schema that contains itself
            RequiredFields(schemas?[name], prefix, schemas, fields, seen, depth + 1);
            seen.Remove(name);
            return;
        }
        foreach (var required in o["required"]?.AsArray() ?? [])
            fields.Add(prefix + required);
        foreach (var (name, property) in o["properties"]?.AsObject() ?? [])
            RequiredFields(property, $"{prefix}{name}.", schemas, fields, seen, depth + 1);
        if (o["items"] is { } items)
            RequiredFields(items, prefix.Length == 0 ? "[]." : prefix[..^1] + "[].", schemas, fields, seen, depth + 1);
        foreach (var key in new[] { "allOf", "oneOf", "anyOf" })
            foreach (var part in o[key]?.AsArray() ?? [])
                RequiredFields(part, prefix, schemas, fields, seen, depth + 1);
    }

    /// <summary>
    /// Visits every object under paths and components with its pointer, and every keyword's value. Names the API defines
    /// (a property called "title", a schema called "enum") are not keywords, as in <see cref="Hashes"/>. A pointer holds no
    /// position in a list that a document may reorder or grow: a parameter is "in:name" (a reference keeps its index), and
    /// the parts of allOf, oneOf and anyOf share their keyword's pointer.
    /// </summary>
    private static void Walk(JsonObject document, Action<string, JsonObject> visitObject, Action<string, string, JsonNode?> visitKeyword,
        bool shareBranches = true)
    {
        Visit(document["paths"], "/paths", names: true);
        Visit(document["components"], "/components", names: false);

        void Visit(JsonNode? node, string pointer, bool names)
        {
            switch (node)
            {
                case JsonObject o:
                    if (!names) visitObject(pointer, o);
                    foreach (var (key, value) in o)
                    {
                        if (!names) visitKeyword(pointer, key, value);
                        if (!names && key is "example" or "examples") continue; // payloads, not schema, as in Hashes
                        Visit(value, pointer + "/" + Escape(key), names: !names && Hashes.NameMaps.Contains(key) && value is JsonObject);
                    }
                    break;
                case JsonArray a:
                    var list = pointer[(pointer.LastIndexOf('/') + 1)..];
                    for (var i = 0; i < a.Count; i++)
                        Visit(a[i], list switch
                        {
                            "parameters" when pointer.StartsWith("/paths/", StringComparison.Ordinal) && a[i] is JsonObject p && ParameterSegment(p) is { } segment
                                => $"{pointer}/{segment}",
                            "allOf" or "oneOf" or "anyOf" when shareBranches => pointer,
                            _ => $"{pointer}/{i}",
                        }, names: false);
                    break;
            }
        }
    }

    /// <summary>A parameter's place in a pointer, "in:name" escaped; null for a reference or one without both.</summary>
    private static string? ParameterSegment(JsonObject parameter) =>
        parameter["in"] is JsonValue place && place.GetValueKind() == JsonValueKind.String
        && parameter["name"] is JsonValue name && name.GetValueKind() == JsonValueKind.String
            ? Escape($"{place.GetValue<string>()}:{name.GetValue<string>()}")
            : null;

    private static string Text(JsonNode? value) =>
        value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : value?.ToJsonString() ?? "null";

    private static string Escape(string key) => key.Replace("~", "~0").Replace("/", "~1");

    private static string Unescape(string part) => part.Replace("~1", "/").Replace("~0", "~");
}
