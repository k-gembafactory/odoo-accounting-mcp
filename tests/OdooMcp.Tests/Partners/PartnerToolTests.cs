using System.Text.Json;
using ModelContextProtocol.Protocol;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Partners;

/// <summary>OMCP-03 through the MCP protocol.</summary>
public sealed class PartnerToolTests
{
    [Fact]
    public async Task CallTool_SearchPartners_ReturnsMatchesAsJson()
    {
        var odoo = StubHttpHandler.Routes(new Dictionary<string, string>
        {
            ["/json/2/res.partner/search_read"] = """
                [{"id": 12, "name": "Société Alpha SARL", "vat": "1234567J", "email": false, "phone": false, "city": "Tunis",
                  "country_id": [224, "Tunisia"], "parent_id": false, "is_company": true, "customer_rank": 3, "supplier_rank": 0}]
                """,
            ["/json/2/res.partner/search_count"] = "1",
        });
        await using var server = await McpTestServer.StartAsync(odoo);

        var result = await server.Client.CallToolAsync("odoo_search_partners", new Dictionary<string, object?> { ["query"] = "alpha" });

        using var json = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        json.RootElement.GetProperty("partners")[0].GetProperty("name").GetString().Should().Be("Société Alpha SARL");
    }

    [Fact]
    public async Task CallTool_CreatePartnerWithOnlyNameAndCountry_Succeeds()
    {
        // Every parameter but the name must be optional over the protocol: a nullable parameter
        // without a default is reported as required, which broke AC4 (foreign, no matricule).
        var odoo = StubHttpHandler.Routes(new Dictionary<string, string>
        {
            ["/json/2/res.country/search_read"] = """[{"id": 75}]""",
            ["/json/2/res.partner/create"] = "[43]",
            ["/json/2/res.partner/message_post"] = "[102]",
            ["/json/2/res.partner/search_read"] = """
                [{"id": 43, "name": "Zeta SAS", "vat": false, "email": false, "phone": false, "city": false,
                  "country_id": [75, "France"], "parent_id": false, "is_company": true, "customer_rank": 0, "supplier_rank": 0}]
                """,
        });
        await using var server = await McpTestServer.StartAsync(odoo);

        var result = await server.Client.CallToolAsync("odoo_create_partner",
            new Dictionary<string, object?> { ["name"] = "Zeta SAS", ["countryCode"] = "FR" });

        result.IsError.Should().NotBe(true);
    }

    [Fact]
    public async Task ListTools_CreatePartnerWritesButIsNotDestructive()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        var tools = await server.Client.ListToolsAsync();

        tools.Single(t => t.Name == "odoo_create_partner").ProtocolTool.Annotations.Should()
            .BeEquivalentTo(new { ReadOnlyHint = (bool?)false, DestructiveHint = (bool?)false }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public async Task ListTools_SearchPartnersIsReadOnly()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        var tools = await server.Client.ListToolsAsync();

        tools.Single(t => t.Name == "odoo_search_partners").ProtocolTool.Annotations!.ReadOnlyHint.Should().BeTrue();
    }
}
