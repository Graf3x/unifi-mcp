using System.Text;
using System.Text.Json.Nodes;
using ApiDocumentsTool;

namespace UnifiMcp.Tests;

/// <summary>
/// tools/ApiDocuments' comparison of two API documents: what <c>add</c> reports against the nearest lower document, and
/// what <c>verify</c> forbids between neighbours (removed operations, removed enum values, changed path parameters).
/// </summary>
public sealed class DocumentComparisonTests
{
    /// <summary>A small document: a site read, a network create, and the schemas they use.</summary>
    internal static JsonObject Base() => JsonNode.Parse("""
        {
          "openapi": "3.1.0",
          "info": { "title": "t", "version": "10.0.1" },
          "paths": {
            "/v1/sites/{siteId}": {
              "get": {
                "operationId": "getSite",
                "summary": "Get a site",
                "parameters": [ { "name": "siteId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } } ],
                "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Site" } } } } }
              }
            },
            "/v1/sites/{siteId}/networks": {
              "post": {
                "operationId": "createNetwork",
                "description": "Creates a network.",
                "parameters": [ { "name": "siteId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } } ],
                "requestBody": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/NetworkCreate" } } } },
                "responses": { "201": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Network" } } } } }
              }
            }
          },
          "components": {
            "schemas": {
              "Site": { "type": "object", "description": "A site.", "properties": { "id": { "type": "string" }, "name": { "type": "string" } } },
              "NetworkCreate": {
                "type": "object",
                "required": ["name"],
                "properties": {
                  "name": { "type": "string" },
                  "purpose": { "type": "string", "enum": ["CORPORATE", "GUEST", "VLAN_ONLY"] },
                  "dhcp": { "type": "object", "properties": { "leaseSeconds": { "type": "integer" } } }
                }
              },
              "Network": { "type": "object", "properties": { "id": { "type": "string" }, "name": { "type": "string" } } }
            }
          }
        }
        """)!.AsObject();

    internal static DocumentFile File(JsonObject json, string version = "10.0.1")
    {
        json["info"]!["version"] = version;
        return new DocumentFile(Encoding.UTF8.GetBytes(json.ToJsonString()));
    }

    private static DocumentComparison Compare(Action<JsonObject> change)
    {
        var newer = Base();
        change(newer);
        return DocumentComparison.Compare(File(Base()), File(newer, "10.0.2"));
    }

    private static JsonObject Schema(JsonObject doc, string name) => doc["components"]!["schemas"]![name]!.AsObject();

    [Fact]
    public void Two_copies_of_one_contract_differ_only_in_prose()
    {
        var c = Compare(d => d["paths"]!["/v1/sites/{siteId}/networks"]!["post"]!["description"] = "Makes a network.");
        Assert.True(c.SameContract);
        Assert.False(c.HasStructuralChanges);
        Assert.Equal(1, c.Prose.Changed);
        Assert.Contains("1 of 3 prose texts changed", c.Lines().Last());
    }

    [Fact]
    public void Two_copies_that_differ_in_nothing_say_so()
    {
        var c = Compare(_ => { });
        Assert.Equal("Contract: the same, and so is the prose.", c.Lines().First());
    }

    [Fact]
    public void Operations_added_and_removed_are_named_by_route_and_tool()
    {
        var c = Compare(d =>
        {
            var paths = d["paths"]!.AsObject();
            paths.Remove("/v1/sites/{siteId}");
            paths["/v1/info"] = JsonNode.Parse("""{ "get": { "operationId": "getInfo", "responses": { "200": { "description": "ok" } } } }""");
        });
        Assert.False(c.SameContract);
        Assert.Equal(["GET /v1/info (get_info)"], c.OperationsAdded);
        Assert.Equal(["GET /v1/sites/{siteId} (get_site)"], c.OperationsRemoved);
        Assert.Contains(c.Lines(), l => l.StartsWith("Operations removed: GET /v1/sites/{siteId}", StringComparison.Ordinal));
    }

    [Fact]
    public void A_request_field_that_becomes_required_is_reported_with_its_path()
    {
        var c = Compare(d =>
        {
            var create = Schema(d, "NetworkCreate");
            create["required"] = new JsonArray("name", "purpose", "dhcp");
            create["properties"]!["dhcp"]!["required"] = new JsonArray("leaseSeconds");
        });
        Assert.Equal(["POST /v1/sites/{siteId}/networks: dhcp", "POST /v1/sites/{siteId}/networks: dhcp.leaseSeconds",
            "POST /v1/sites/{siteId}/networks: purpose"], c.NewlyRequired);
    }

    [Fact]
    public void Enum_values_added_and_removed_are_reported_per_place()
    {
        var c = Compare(d => Schema(d, "NetworkCreate")["properties"]!["purpose"]!["enum"] = new JsonArray("CORPORATE", "GUEST", "IOT"));
        Assert.Equal(["NetworkCreate.purpose: IOT"], c.EnumValuesAdded);
        Assert.Equal(["NetworkCreate.purpose: VLAN_ONLY"], c.EnumValuesRemoved);
    }

    [Fact]
    public void An_enum_value_that_changes_from_string_to_number_is_not_removed()
    {
        // 10.1.68 turned the radio frequencies "2.4", "5", "6" into numbers: the same values, a new type.
        var older = Base();
        Schema(older, "NetworkCreate")["properties"]!["purpose"] = JsonNode.Parse("""{ "type": "string", "enum": ["2.4", "5"] }""");
        var newer = Base();
        Schema(newer, "NetworkCreate")["properties"]!["purpose"] = JsonNode.Parse("""{ "type": "number", "enum": [2.4, 5] }""");
        var c = DocumentComparison.Compare(File(older), File(newer, "10.0.2"));
        Assert.Empty(c.EnumValuesRemoved);
        Assert.Empty(c.EnumValuesAdded);
    }

    [Fact]
    public void A_field_the_newer_document_marks_secret_is_new()
    {
        var c = Compare(d => Schema(d, "Network")["properties"]!["passphrase"] = JsonNode.Parse("""{ "type": "string", "format": "password" }"""));
        Assert.Equal(["createNetwork: Network.passphrase"], c.NewSecretFields);
    }

    [Fact]
    public void A_path_parameter_whose_type_changes_is_reported()
    {
        var c = Compare(d => d["paths"]!["/v1/sites/{siteId}"]!["get"]!["parameters"]![0]!["schema"] = JsonNode.Parse("""{ "type": "integer" }"""));
        Assert.Equal(["GET /v1/sites/{siteId}: {siteId} was string/uuid, is integer"], c.PathParameterChanges);
    }

    [Fact]
    public void A_path_parameter_declared_on_the_path_item_counts_too()
    {
        var c = Compare(d =>
        {
            var item = d["paths"]!["/v1/sites/{siteId}"]!.AsObject();
            item["get"]!.AsObject().Remove("parameters");
            item["parameters"] = JsonNode.Parse("""[ { "name": "siteId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } } ]""");
        });
        Assert.Empty(c.PathParameterChanges);
    }

    [Fact]
    public void A_reference_into_an_array_resolves_instead_of_crashing()
    {
        // A path-item parameter that points at an operation's parameter list by index.
        var c = Compare(d =>
        {
            var item = d["paths"]!["/v1/sites/{siteId}/networks"]!.AsObject();
            item["post"]!.AsObject().Remove("parameters");
            item["parameters"] = JsonNode.Parse("""[ { "$ref": "#/paths/~1v1~1sites~1{siteId}/get/parameters/0" } ]""");
        });
        Assert.Empty(c.PathParameterChanges);
    }

    [Fact]
    public void A_payload_in_an_example_is_not_read_as_schema()
    {
        var c = Compare(d => Schema(d, "NetworkCreate")["example"] = JsonNode.Parse(
            """{ "name": "x", "purpose": { "enum": ["SOMETHING"] }, "required": ["purpose"] }"""));
        Assert.Empty(c.EnumValuesAdded);
        Assert.Empty(c.NewlyRequired);
    }

    // ---- Enums are keyed by what they belong to, never by a position in a list -------------------------------------

    /// <summary>A client list with two enum-bearing query parameters, in this order.</summary>
    private static void AddClientList(JsonObject d, params string[] parameters) =>
        d["paths"]!["/v1/sites/{siteId}/clients"] = JsonNode.Parse($$"""
            { "get": { "operationId": "getClients", "parameters": [ {{string.Join(", ", parameters)}} ],
                       "responses": { "200": { "description": "ok" } } } }
            """);

    private const string SiteId = """{ "name": "siteId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } }""";
    private const string State = """{ "name": "state", "in": "query", "schema": { "type": "string", "enum": ["ONLINE", "OFFLINE"] } }""";
    private const string Kind = """{ "name": "kind", "in": "query", "schema": { "type": "string", "enum": ["WIRED", "WIRELESS", "VPN"] } }""";
    private const string Limit = """{ "name": "limit", "in": "query", "schema": { "type": "integer" } }""";

    private static DocumentComparison CompareLists(string[] older, string[] newer)
    {
        var (o, n) = (Base(), Base());
        AddClientList(o, older);
        AddClientList(n, newer);
        return DocumentComparison.Compare(File(o), File(n, "10.0.2"));
    }

    [Fact]
    public void A_parameter_inserted_between_two_enum_parameters_removes_nothing()
    {
        var c = CompareLists([SiteId, State, Kind], [SiteId, State, Limit, Kind]);
        Assert.Empty(c.EnumValuesRemoved);
        Assert.Empty(c.EnumValuesAdded);
    }

    [Fact]
    public void Two_enum_parameters_that_swap_places_remove_nothing()
    {
        var c = CompareLists([SiteId, State, Kind], [SiteId, Kind, State]);
        Assert.Empty(c.EnumValuesRemoved);
        Assert.Empty(c.EnumValuesAdded);
    }

    [Fact]
    public void A_value_removed_from_a_parameter_enum_is_still_reported()
    {
        var c = CompareLists([SiteId, State, Kind], [SiteId, Kind.Replace(", \"VPN\"", ""), Limit, State]);
        Assert.Equal(["GET /v1/sites/{siteId}/clients query kind: VPN"], c.EnumValuesRemoved);
        Assert.Empty(c.EnumValuesAdded);
    }

    [Fact]
    public void A_parameter_enum_that_moves_to_the_path_item_keeps_its_values()
    {
        var older = Base();
        AddClientList(older, SiteId, State, Kind);
        var newer = Base();
        AddClientList(newer, SiteId, State);
        newer["paths"]!["/v1/sites/{siteId}/clients"]!["parameters"] = JsonNode.Parse($"[ {Kind.Replace(", \"VPN\"", "")} ]");
        var c = DocumentComparison.Compare(File(older), File(newer, "10.0.2"));
        Assert.Equal(["GET /v1/sites/{siteId}/clients query kind: VPN"], c.EnumValuesRemoved);
    }

    [Fact]
    public void An_enum_in_a_branch_of_all_of_keeps_its_key_when_a_branch_is_added_before_it()
    {
        static void Branches(JsonObject d, bool extra)
        {
            var purpose = """{ "properties": { "purpose": { "type": "string", "enum": ["CORPORATE", "GUEST"] } } }""";
            Schema(d, "NetworkCreate")["allOf"] = JsonNode.Parse(extra ? $$"""[ { "properties": { "vlan": { "type": "integer" } } }, {{purpose}} ]""" : $"[ {purpose} ]");
        }
        var (older, newer) = (Base(), Base());
        Branches(older, extra: false);
        Branches(newer, extra: true);
        var c = DocumentComparison.Compare(File(older), File(newer, "10.0.2"));
        Assert.Empty(c.EnumValuesRemoved);
        Assert.Empty(c.EnumValuesAdded);
    }

    [Fact]
    public void Two_branches_with_the_same_enum_place_share_their_values()
    {
        // oneOf's branches both describe purpose: their values are one set, so a value that moves between them stays.
        static void Branches(JsonObject d, string first, string second) =>
            Schema(d, "NetworkCreate")["oneOf"] = JsonNode.Parse($$"""
                [ { "properties": { "purpose": { "enum": [{{first}}] } } }, { "properties": { "purpose": { "enum": [{{second}}] } } } ]
                """);
        var (older, newer) = (Base(), Base());
        Branches(older, "\"A\", \"B\"", "\"C\"");
        Branches(newer, "\"A\"", "\"B\", \"C\"");
        var c = DocumentComparison.Compare(File(older), File(newer, "10.0.2"));
        Assert.Empty(c.EnumValuesRemoved);
    }

    [Fact]
    public void A_changed_description_in_one_branch_of_several_is_a_prose_change()
    {
        // Branches keep their positions for prose: the first branch's text is not hidden behind the last one's.
        static void Branches(JsonObject d, string first) =>
            Schema(d, "NetworkCreate")["oneOf"] = JsonNode.Parse($$"""
                [ { "description": "{{first}}" }, { "description": "Second." } ]
                """);
        var (older, newer) = (Base(), Base());
        Branches(older, "First.");
        Branches(newer, "First, reworded.");
        var c = DocumentComparison.Compare(File(older), File(newer, "10.0.2"));
        Assert.Equal(1, c.Prose.Changed);
    }
}
