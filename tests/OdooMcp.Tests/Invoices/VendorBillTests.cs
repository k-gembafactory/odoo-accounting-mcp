using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using OdooMcp.Invoices;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>OMCP-12: find and read vendor bills (captured from a local Odoo 19).</summary>
public sealed class VendorBillTests
{
    private const string _bill = """
        {"id": 18, "name": "BILL/2026/11/0001", "move_type": "in_invoice", "partner_id": [21, "Fournisseur Sigma SARL"], "ref": "F-2026-118",
         "invoice_date": "2026-11-08", "invoice_date_due": "2026-11-08", "currency_id": [131, "TND"], "amount_untaxed": 1363.0,
         "amount_tax": 259.97, "amount_total": 1622.97, "amount_residual": 1622.97, "state": "posted", "payment_state": "not_paid"}
        """;

    private const string _refund = """
        {"id": 19, "name": "RBILL/2026/11/0001", "move_type": "in_refund", "partner_id": [21, "Fournisseur Sigma SARL"], "ref": "AV-2026-007",
         "invoice_date": "2026-11-25", "invoice_date_due": "2026-11-25", "currency_id": [131, "TND"], "amount_untaxed": 100.0,
         "amount_tax": 19.0, "amount_total": 119.0, "amount_residual": 119.0, "state": "posted", "payment_state": "not_paid"}
        """;

    private const string _billLines = """
        [{"id": 70, "name": "VPS Linux L", "display_type": "product", "quantity": 1.0, "price_unit": 1363.0, "tax_ids": [9, 29],
          "price_subtotal": 1363.0, "amount_currency": 1363.0, "tax_line_id": false},
         {"id": 71, "name": "19% Assets", "display_type": "tax", "quantity": 0.0, "price_unit": 0.0, "tax_ids": [], "price_subtotal": 0.0,
          "amount_currency": 258.97, "tax_line_id": [9, "19% Assets"]},
         {"id": 72, "name": "1DT TS", "display_type": "tax", "quantity": 0.0, "price_unit": 0.0, "tax_ids": [], "price_subtotal": 0.0,
          "amount_currency": 1.0, "tax_line_id": [29, "1DT TS"]}]
        """;

    private static StubHttpHandler Odoo(string moves) => StubHttpHandler.Routes(new Dictionary<string, string>
    {
        ["/json/2/account.move/search_read"] = moves,
        ["/json/2/account.move.line/search_read"] = _billLines,
        ["/json/2/res.currency/search_read"] = InvoiceFixtures.Currencies,
        ["/json/2/account.tax/search_read"] = """[{"id": 9, "name": "19% Assets"}, {"id": 29, "name": "1DT TS"}]""",
    });

    private static InvoiceService Service(StubHttpHandler odoo) => new(TestOdoo.Client(odoo));

    private static string Domain(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.First(r => r.Uri.AbsolutePath == "/json/2/account.move/search_read").Body!).RootElement.GetProperty("domain").GetRawText();

    [Fact]
    public async Task SearchAsync_Vendor_CoversBillsAndRefunds()
    {
        var odoo = Odoo("[]");

        await Service(odoo).SearchAsync(MoveDirection.Vendor, new InvoiceSearch(), CancellationToken.None);

        Domain(odoo).Should().Be("""[["move_type","in",["in_invoice","in_refund"]]]""");
    }

    [Fact]
    public async Task SearchAsync_VendorTypeBill_IsOnlyBills()
    {
        var odoo = Odoo("[]");

        await Service(odoo).SearchAsync(MoveDirection.Vendor, new InvoiceSearch(Type: "bill", State: "posted"), CancellationToken.None);

        Domain(odoo).Should().Be("""[["move_type","in",["in_invoice"]],["state","=","posted"]]""");
    }

    [Fact]
    public async Task SearchAsync_Bill_CarriesTheSuppliersOwnReference()
    {
        var result = await Service(Odoo($"[{_bill}]")).SearchAsync(MoveDirection.Vendor, new InvoiceSearch(), CancellationToken.None);

        result.Invoices.Single().Should().BeEquivalentTo(new
        {
            Number = "BILL/2026/11/0001",
            Type = "bill",
            Partner = "Fournisseur Sigma SARL",
            Reference = "F-2026-118",
            Total = "1622.970",
            AmountDue = "1622.970",
        });
    }

    [Fact]
    public async Task SearchAsync_SupplierRefund_IsTypedRefund()
    {
        var result = await Service(Odoo($"[{_refund}]")).SearchAsync(MoveDirection.Vendor, new InvoiceSearch(), CancellationToken.None);

        result.Invoices.Single().Type.Should().Be("refund");
    }

    [Fact]
    public async Task SearchAsync_VendorWithCustomerType_IsRejected()
    {
        var act = () => Service(Odoo("[]")).SearchAsync(MoveDirection.Vendor, new InvoiceSearch(Type: "credit_note"), CancellationToken.None);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Be("type must be one of bill, refund, all; got 'credit_note'");
    }

    [Fact]
    public async Task SearchAsync_NothingFound_SpeaksOfBills()
    {
        var result = await Service(Odoo("[]")).SearchAsync(MoveDirection.Vendor, new InvoiceSearch(), CancellationToken.None);

        result.Message.Should().Be("No vendor bill or refund matches these filters");
    }

    [Fact]
    public async Task GetAsync_Bill_ReturnsLinesAndTaxesIncludingTheTimbre()
    {
        var detail = await Service(Odoo($"[{_bill}]")).GetAsync(MoveDirection.Vendor, "BILL/2026/11/0001", CancellationToken.None);

        new { Line = detail.Lines.Single(), detail.Taxes }.Should().BeEquivalentTo(new
        {
            Line = new InvoiceLine(70, "VPS Linux L", "1", "1363.000", ["19% Assets", "1DT TS"], "1363.000"),
            Taxes = new[] { new InvoiceTax("19% Assets", "258.970"), new InvoiceTax("1DT TS", "1.000") },
        });
    }

    [Fact]
    public async Task CallTool_SearchVendorBills_ReturnsBills()
    {
        await using var server = await McpTestServer.StartAsync(Odoo($"[{_bill}]"));

        var result = await server.Client.CallToolAsync("odoo_search_vendor_bills", new Dictionary<string, object?> { ["type"] = "bill" });

        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement
            .GetProperty("invoices")[0].GetProperty("reference").GetString().Should().Be("F-2026-118");
    }

    [Fact]
    public async Task ListTools_VendorBillToolsAreReadOnly()
    {
        await using var server = await McpTestServer.StartAsync(Odoo("[]"));

        var tools = await server.Client.ListToolsAsync();

        tools.Where(t => t.Name is "odoo_search_vendor_bills" or "odoo_get_vendor_bill")
            .Select(t => t.ProtocolTool.Annotations!.ReadOnlyHint).Should().Equal(true, true);
    }
}
