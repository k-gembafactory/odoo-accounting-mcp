using System.Text.Json;
using ModelContextProtocol.Protocol;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>OMCP-05 through the MCP protocol.</summary>
public sealed class InvoiceToolTests
{
    private static JsonElement Json(CallToolResult result) =>
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement.Clone();

    [Fact]
    public async Task CallTool_SearchCustomerInvoices_FiltersByDateAndState()
    {
        await using var server = await McpTestServer.StartAsync(InvoiceFixtures.Odoo($"[{InvoiceFixtures.Inv1}]"));

        var result = await server.Client.CallToolAsync("odoo_search_customer_invoices",
            new Dictionary<string, object?> { ["state"] = "posted", ["dateFrom"] = "2026-01-01" });

        Json(result).GetProperty("invoices")[0].GetProperty("total").GetString().Should().Be("1192.000");
    }

    [Fact]
    public async Task CallTool_GetCustomerInvoice_ReturnsLines()
    {
        await using var server = await McpTestServer.StartAsync(InvoiceFixtures.Odoo($"[{InvoiceFixtures.Inv1}]"));

        var result = await server.Client.CallToolAsync("odoo_get_customer_invoice", new Dictionary<string, object?> { ["invoice"] = "INV/2026/00001" });

        Json(result).GetProperty("lines")[0].GetProperty("description").GetString().Should().Be("Consulting");
    }

    [Fact]
    public async Task CallTool_SearchWithoutArguments_Succeeds()
    {
        await using var server = await McpTestServer.StartAsync(InvoiceFixtures.Odoo("[]"));

        var result = await server.Client.CallToolAsync("odoo_search_customer_invoices", new Dictionary<string, object?>());

        result.IsError.Should().NotBe(true);
    }
}
