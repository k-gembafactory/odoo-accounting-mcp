using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Invoices;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>
/// OMCP-13: prepare and edit draft vendor bills. Purchase taxes as in production:
/// 19% Assets=9, LE=13, IE=17, OLP=21 (company default), OIP=25; 7% LE=15, OLP=23; 0% OIP=28; timbre=29.
/// </summary>
public sealed class DraftBillServiceTests
{
    private static readonly Dictionary<string, string> _purchaseVat = new()
    {
        ["19"] = """[{"id": 9, "name": "19% Assets"}, {"id": 13, "name": "19% LE"}, {"id": 17, "name": "19% IE"}, {"id": 21, "name": "19% OLP"}, {"id": 25, "name": "19% OIP"}]""",
        ["7"] = """[{"id": 15, "name": "7% LE"}, {"id": 23, "name": "7% OLP"}]""",
        ["0"] = """[{"id": 28, "name": "0% OIP"}]""",
        ["13"] = "[]",
    };

    private static string Bill(string state = "draft", string lines = "[]") => $$"""
        {"id": 30, "name": {{(state == "posted" ? "\"BILL/2026/11/0002\"" : "false")}}, "move_type": "in_invoice", "partner_id": [15, "Fournisseur Sigma SARL"],
         "ref": "F-2026-118", "invoice_date": "2026-11-20", "invoice_date_due": "2026-11-20", "currency_id": [131, "TND"], "amount_untaxed": 1363.0,
         "amount_tax": 259.97, "amount_total": 1622.97, "amount_residual": 1622.97, "state": "{{state}}", "payment_state": "not_paid"}
        """;

    private static StubHttpHandler Odoo(string supplierCountry = "TN", string existingBills = "[]", string state = "draft", string billLines = "[]") => new((request, _) =>
    {
        var body = request.Body ?? string.Empty;
        var path = request.Uri.AbsolutePath;
        var (status, response) = path switch
        {
            "/json/2/res.partner/search_read" when body.Contains("[\"id\",\"=\",15]", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, $$"""[{"id": 15, "name": "Fournisseur Sigma SARL", "country_code": "{{supplierCountry}}"}]"""),
            "/json/2/res.partner/search_read" => (HttpStatusCode.OK, "[]"),
            "/json/2/res.company/search_read" => (HttpStatusCode.OK, """[{"id": 1, "account_purchase_tax_id": [21, "19% OLP"], "account_sale_tax_id": [1, "19%"]}]"""),
            "/json/2/account.tax/search_read" when body.Contains("\"fixed\"", StringComparison.Ordinal) => (HttpStatusCode.OK, """[{"id": 29, "name": "1DT TS"}]"""),
            "/json/2/account.tax/search_read" when body.Contains("\"percent\"", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, _purchaseVat[RateOf(body)]),
            "/json/2/account.tax/search_read" => (HttpStatusCode.OK, """[{"id": 21, "name": "19% OLP"}, {"id": 29, "name": "1DT TS"}, {"id": 9, "name": "19% Assets"}]"""),
            "/json/2/account.move/search_read" when body.Contains("\"ref\",\"=\"", StringComparison.Ordinal) => (HttpStatusCode.OK, existingBills),
            "/json/2/account.move/search_read" => (HttpStatusCode.OK, $"[{Bill(state)}]"),
            "/json/2/account.move.line/search_read" => (HttpStatusCode.OK, billLines),
            "/json/2/res.currency/search_read" => (HttpStatusCode.OK, InvoiceFixtures.Currencies),
            "/json/2/account.move/create" => (HttpStatusCode.OK, "[30]"),
            "/json/2/account.move/write" => (HttpStatusCode.OK, "true"),
            "/json/2/account.move/message_post" => (HttpStatusCode.OK, "[500]"),
            _ => (HttpStatusCode.NotFound, """{"name": "NotFound", "message": "no stub"}"""),
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(status, response));
    });

    private static string RateOf(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("domain").EnumerateArray()
            .Where(c => c.ValueKind == JsonValueKind.Array && c[0].GetString() == "amount")
            .Select(c => c[2].GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture)).First();
    }

    private static (DraftBillService Create, DraftInvoiceEditService Edit) Services(StubHttpHandler odoo)
    {
        var client = TestOdoo.Client(odoo);
        var invoices = new InvoiceService(client);
        var taxes = new TaxResolver(client);
        return (new DraftBillService(client, invoices, taxes, TestSettings.Create()), new DraftInvoiceEditService(client, invoices, taxes, TestSettings.Create()));
    }

    private static DraftBillRequest Request(params DraftBillLine[] lines) =>
        new(15, "F-2026-118", new DateOnly(2026, 11, 20), lines.Length == 0 ? [new DraftBillLine("VPS Linux L", 1, 1363m, 19)] : lines);

    private static JsonElement CreatedValues(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move/create").Body!).RootElement.GetProperty("vals_list")[0].Clone();

    private static IEnumerable<string> CreatedLines(StubHttpHandler odoo) =>
        CreatedValues(odoo).GetProperty("invoice_line_ids").EnumerateArray().Select(l => l.GetRawText());

    private static bool Created(StubHttpHandler odoo) => odoo.Requests.Any(r => r.Uri.AbsolutePath == "/json/2/account.move/create");

    [Fact]
    public async Task CreateAsync_DomesticSupplier_CreatesADraftBillWithTheCompanyDefaultTaxAndTimbre()
    {
        var odoo = Odoo();

        await Services(odoo).Create.CreateAsync(Request(), CancellationToken.None);

        CreatedValues(odoo).GetRawText().Should().Be(
            """{"move_type":"in_invoice","partner_id":15,"ref":"F-2026-118","invoice_date":"2026-11-20","invoice_line_ids":[""" +
            """[0,0,{"name":"VPS Linux L","quantity":1,"price_unit":1363,"tax_ids":[[6,0,[21,29]]]}]]}""");
    }

    [Fact]
    public async Task CreateAsync_Success_ReturnsTheDraftBillAndItsLink()
    {
        var result = await Services(Odoo()).Create.CreateAsync(Request(), CancellationToken.None);

        new { result.Invoice.Invoice.Type, result.Invoice.Invoice.State, result.TimbreApplied, result.Link }.Should().BeEquivalentTo(new
        {
            Type = "bill",
            State = "draft",
            TimbreApplied = true,
            Link = "https://odoo.test.local/odoo/action-account.action_move_in_invoice_type/30",
        });
    }

    [Fact]
    public async Task CreateAsync_SevenPercent_UsesTheVariantMatchingTheCompanyDefault()
    {
        var odoo = Odoo();

        await Services(odoo).Create.CreateAsync(Request(new DraftBillLine("Fournitures", 2, 50m, 7)), CancellationToken.None);

        CreatedLines(odoo).First().Should().Contain("\"tax_ids\":[[6,0,[23]]]");
    }

    [Fact]
    public async Task CreateAsync_NamedTax_IsUsed()
    {
        var odoo = Odoo();

        await Services(odoo).Create.CreateAsync(Request(new DraftBillLine("Laptop", 1, 3000m, 19, TaxName: "19% Assets")), CancellationToken.None);

        CreatedLines(odoo).Single().Should().Contain("\"tax_ids\":[[6,0,[9,29]]]");
    }

    [Fact]
    public async Task CreateAsync_NamedTaxOfAnotherRate_IsRejectedAndNothingCreated()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Services(odoo).Create.CreateAsync(Request(new DraftBillLine("Laptop", 1, 3000m, 7, TaxName: "19% Assets")), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("No purchase tax '19% Assets' at 7% (available: 7% LE, 7% OLP)");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_DuplicateSupplierReference_IsRefusedAndNothingCreated()
    {
        var odoo = Odoo(existingBills: """[{"id": 18, "name": "BILL/2026/11/0001"}]""");

        await FluentActions.Awaiting(() => Services(odoo).Create.CreateAsync(Request(), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Bill F-2026-118 already exists for Fournisseur Sigma SARL (id 18)");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_DuplicateCheck_LooksAtThisSuppliersNonCancelledBills()
    {
        var odoo = Odoo();

        await Services(odoo).Create.CreateAsync(Request(), CancellationToken.None);

        JsonDocument.Parse(odoo.Requests.First(r => r.Uri.AbsolutePath == "/json/2/account.move/search_read").Body!).RootElement.GetProperty("domain").GetRawText()
            .Should().Be("""[["move_type","=","in_invoice"],["partner_id","=",15],["ref","=","F-2026-118"],["state","!=","cancel"]]""");
    }

    [Fact]
    public async Task CreateAsync_UnknownVatRate_IsRejected()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Services(odoo).Create.CreateAsync(Request(new DraftBillLine("X", 1, 10m, 10)), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("VAT rate must be one of 0, 7, 13, 19*");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_BlankReference_IsRejected()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Services(odoo).Create.CreateAsync(Request() with { Reference = " " }, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("The supplier's bill number (reference) is required*");

        odoo.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateAsync_BillWithoutTimbre_GetsNone()
    {
        var odoo = Odoo();

        var result = await Services(odoo).Create.CreateAsync(Request() with { IncludeTimbre = false }, CancellationToken.None);

        new { Lines = CreatedLines(odoo).Single(), result.TimbreApplied }.Should().BeEquivalentTo(new
        {
            Lines = """[0,0,{"name":"VPS Linux L","quantity":1,"price_unit":1363,"tax_ids":[[6,0,[21]]]}]""",
            TimbreApplied = false,
        });
    }

    [Fact]
    public async Task CreateAsync_ForeignSupplier_GetsNoTimbre()
    {
        var odoo = Odoo(supplierCountry: "FR");

        var result = await Services(odoo).Create.CreateAsync(Request(new DraftBillLine("Licence", 1, 500m, 0)), CancellationToken.None);

        new { Lines = CreatedLines(odoo).Single(), result.TimbreApplied }.Should().BeEquivalentTo(new
        {
            Lines = """[0,0,{"name":"Licence","quantity":1,"price_unit":500,"tax_ids":[[6,0,[28]]]}]""",
            TimbreApplied = false,
        });
    }

    [Fact]
    public async Task CreateAsync_NoQuantityOneLine_AddsASeparateTimbreLine()
    {
        var odoo = Odoo();

        await Services(odoo).Create.CreateAsync(Request(new DraftBillLine("Papier A4", 10, 12m, 19)), CancellationToken.None);

        CreatedLines(odoo).Should().Equal(
            """[0,0,{"name":"Papier A4","quantity":10,"price_unit":12,"tax_ids":[[6,0,[21]]]}]""",
            """[0,0,{"name":"Timbre fiscal","quantity":1,"price_unit":0,"tax_ids":[[6,0,[29]]]}]""");
    }

    [Fact]
    public async Task UpdateAsync_DraftBill_WritesTheChange()
    {
        const string lines = """
            [{"id": 80, "name": "VPS Linux L", "quantity": 1.0, "price_unit": 1363.0, "tax_ids": [21, 29]}]
            """;
        var odoo = Odoo(billLines: lines);

        await Services(odoo).Edit.UpdateAsync(MoveDirection.Vendor, new DraftInvoiceEdit("30", Update: [new(80, UnitPrice: 1400m)]), CancellationToken.None);

        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move/write").Body!).RootElement
            .GetProperty("vals").GetProperty("invoice_line_ids").GetRawText().Should().Be("""[[1,80,{"price_unit":1400,"tax_ids":[[6,0,[21,29]]]}]]""");
    }

    [Fact]
    public async Task UpdateAsync_DraftBillWithoutTimbre_StaysWithout()
    {
        const string lines = """
            [{"id": 80, "name": "VPS Linux L", "quantity": 1.0, "price_unit": 1363.0, "tax_ids": [21]}]
            """;
        var odoo = Odoo(billLines: lines);

        await Services(odoo).Edit.UpdateAsync(MoveDirection.Vendor, new DraftInvoiceEdit("30", Update: [new(80, UnitPrice: 1400m)]), CancellationToken.None);

        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move/write").Body!).RootElement
            .GetProperty("vals").GetProperty("invoice_line_ids").GetRawText().Should().Be("""[[1,80,{"price_unit":1400,"tax_ids":[[6,0,[21]]]}]]""");
    }

    [Fact]
    public async Task UpdateAsync_PostedBill_IsRefused()
    {
        var odoo = Odoo(state: "posted");

        await FluentActions.Awaiting(() => Services(odoo).Edit.UpdateAsync(MoveDirection.Vendor, new DraftInvoiceEdit("30", Remove: [80]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("BILL/2026/11/0002 is posted; only draft bills can be edited");

        odoo.Requests.Should().NotContain(r => r.Uri.AbsolutePath == "/json/2/account.move/write");
    }

    [Fact]
    public async Task CreateAsync_Refund_DraftsASupplierCreditNote()
    {
        var odoo = Odoo(supplierCountry: "US");

        var result = await Services(odoo).Create.CreateAsync(Request(new DraftBillLine("Refund of a subscription", 1, 50m, 0)) with { MoveType = "refund", Currency = null }, CancellationToken.None);

        new { MoveType = CreatedValues(odoo).GetProperty("move_type").GetString(), Link = result.Link.Contains("action_move_in_refund_type", StringComparison.Ordinal), result.Message }
            .Should().Be(new { MoveType = (string?)"in_refund", Link = true, Message = "Draft refund created; check it against the supplier's document and post it in Odoo" });
    }

    [Fact]
    public async Task CreateAsync_Refund_LooksForDuplicatesAmongRefunds()
    {
        var odoo = Odoo(supplierCountry: "US");

        await Services(odoo).Create.CreateAsync(Request() with { MoveType = "refund" }, CancellationToken.None);

        odoo.Requests.First(r => r.Uri.AbsolutePath == "/json/2/account.move/search_read").Body.Should().Contain("[\"move_type\",\"=\",\"in_refund\"]");
    }

    [Fact]
    public async Task CreateAsync_UnknownMoveType_IsRefused()
    {
        await FluentActions.Awaiting(() => Services(Odoo()).Create.CreateAsync(Request() with { MoveType = "invoice" }, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("moveType must be bill or refund, not 'invoice'");
    }
}
