using System.Text;
using System.Text.Json;

namespace UnifiMcp.Tests;

/// <summary>
/// Parameters declared on a path item apply to every operation under it (OpenAPI 3.1, Path Item Object), and an
/// operation's own parameter with the same name and place overrides one. tools/ApiDocuments' verify reads them so; the
/// server must too, or a document that declares siteId on the path item gives a tool with no siteId and an unfilled URL.
/// </summary>
public sealed class PathItemParameterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("unifi-path-item").FullName;
    private readonly FakeUnifi _fake = new();

    public void Dispose() => Directory.Delete(_dir, true);

    private static OpenApiCatalog Catalog(string paths, string components = """, "components": { "schemas": {} }""") =>
        OpenApiCatalog.Parse(new MemoryStream(Encoding.UTF8.GetBytes(
            $$"""{ "openapi": "3.1.0", "info": { "title": "t", "version": "10.0.1" }, "paths": {{{paths}}}{{components}} }""")));

    private const string Devices = """
        "/v1/sites/{siteId}/devices/{deviceId}": {
          "parameters": [
            { "name": "siteId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } },
            { "name": "deviceId", "in": "path", "required": true, "schema": { "type": "string" }, "description": "From the path item." }
          ],
          "get": {
            "operationId": "getDevice",
            "parameters": [ { "name": "deviceId", "in": "path", "required": true, "schema": { "type": "string" }, "description": "The operation's own." } ],
            "responses": { "200": { "description": "ok" } }
          }
        }
        """;

    [Fact]
    public void A_path_item_parameter_becomes_a_tool_parameter()
    {
        var op = Catalog(Devices).Find("get_device")!;
        Assert.Equal(["siteId", "deviceId"], op.Params.Select(p => p.Name));
        var schema = op.InputSchema();
        Assert.NotNull(schema["properties"]!["siteId"]);
        Assert.DoesNotContain("siteId", schema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void An_operation_parameter_overrides_the_path_item_one_with_the_same_name_and_place()
    {
        var deviceId = Assert.Single(Catalog(Devices).Find("get_device")!.Params, p => p.Name == "deviceId");
        Assert.Equal("The operation's own.", deviceId.Schema["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_path_item_site_id_is_resolved_and_put_in_the_url()
    {
        var op = Catalog(Devices).Find("get_device")!;
        var settings = Harness.NewSettings(_dir);
        var client = new UnifiClient(settings, new ConsoleTransport(settings, _fake.WithSite()));
        var args = new Dictionary<string, JsonElement> { ["deviceId"] = JsonSerializer.SerializeToElement("d1") };

        var path = await ApiTool.BuildPathAsync(op, client, args, default);

        Assert.Equal($"/v1/sites/{Harness.SiteId}/devices/d1", path);
    }

    // A path parameter the document gives no uuid format or integer type is still one segment: nothing in it may be read
    // as a separator, or be decoded into one further on.
    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..%2Fb")]
    [InlineData("..")]
    public async Task An_untyped_path_value_may_not_carry_a_separator_or_an_escape(string value)
    {
        var op = Catalog(Devices).Find("get_device")!;
        var settings = Harness.NewSettings(_dir);
        var client = new UnifiClient(settings, new ConsoleTransport(settings, _fake.WithSite()));
        var args = new Dictionary<string, JsonElement> { ["deviceId"] = JsonSerializer.SerializeToElement(value) };

        var e = await Assert.ThrowsAsync<UnifiError>(() => ApiTool.BuildPathAsync(op, client, args, default));

        Assert.Equal("deviceId is not a valid value.", e.Message);
    }

    [Fact]
    public void A_document_without_components_is_refused_with_a_reason()
    {
        var e = Assert.Throws<InvalidOperationException>(() => Catalog(Devices, components: ""));
        Assert.Contains("components", e.Message);
    }

    [Fact]
    public void A_parameter_given_by_reference_is_read_through_it()
    {
        var op = Catalog("""
            "/v1/sites/{siteId}/devices": {
              "parameters": [ { "$ref": "#/components/parameters/SiteId" } ],
              "get": { "operationId": "getDevices", "responses": { "200": { "description": "ok" } } }
            }
            """, """, "components": { "schemas": {}, "parameters": { "SiteId": { "name": "siteId", "in": "path", "required": true, "schema": { "type": "string" } } } }""")
            .Find("get_devices")!;
        Assert.Equal(["siteId"], op.Params.Select(p => p.Name));
    }

    [Fact]
    public void A_reference_that_leads_nowhere_is_refused_with_a_reason()
    {
        var e = Assert.Throws<InvalidOperationException>(() => Catalog("""
            "/v1/info": { "get": { "operationId": "getInfo", "parameters": [ { "$ref": "#/components/parameters/Nothing" } ], "responses": {} } }
            """));
        Assert.Contains("#/components/parameters/Nothing", e.Message);
    }
}
