using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Invoices;
using OdooMcp.Odoo;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>OMCP-10: edit a draft customer invoice. Taxes: 19%=1, 13%=2, 7%=3, 0%=7, timbre=8.</summary>
public sealed class DraftInvoiceEditServiceTests
{
    private static string Move(string state, string? number = null) => $$"""
        {"id": 13, "name": {{(number is null ? "false" : $"\"{number}\"")}}, "move_type": "out_invoice", "partner_id": [13, "Client Alpha SARL"],
         "ref": "PO-118", "invoice_date": false, "invoice_date_due": "2026-11-28", "currency_id": [131, "TND"], "amount_untaxed": 1100.0,
         "amount_tax": 210.0, "amount_total": 1310.0, "amount_residual": 1310.0, "state": "{{state}}", "payment_state": "not_paid"}
        """;

    // Formation ×3 (19 %), Audit ×1 (19 % + timbre): the carrier is line 41.
    private const string _lines = """
        [{"id": 40, "name": "Formation Lean", "display_type": "product", "quantity": 3.0, "price_unit": 100.0, "tax_ids": [1],
          "price_subtotal": 300.0, "amount_currency": -300.0, "tax_line_id": false},
         {"id": 41, "name": "Audit sur site", "display_type": "product", "quantity": 1.0, "price_unit": 800.0, "tax_ids": [1, 8],
          "price_subtotal": 800.0, "amount_currency": -800.0, "tax_line_id": false}]
        """;

    private const string _linesWithTimbreLine = """
        [{"id": 50, "name": "Consulting", "display_type": "product", "quantity": 2.0, "price_unit": 500.0, "tax_ids": [1],
          "price_subtotal": 1000.0, "amount_currency": -1000.0, "tax_line_id": false},
         {"id": 51, "name": "Timbre fiscal", "display_type": "product", "quantity": 1.0, "price_unit": 0.0, "tax_ids": [8],
          "price_subtotal": 0.0, "amount_currency": 0.0, "tax_line_id": false}]
        """;

    private static StubHttpHandler Odoo(string state = "draft", string lines = _lines, string exportPartnerCountry = "DE", HttpStatusCode writeStatus = HttpStatusCode.OK) => new((request, _) =>
    {
        var body = request.Body ?? string.Empty;
        var (status, response) = request.Uri.AbsolutePath switch
        {
            "/json/2/account.move/search_read" => (HttpStatusCode.OK, $"[{Move(state, state == "posted" ? "INV-2026-00012" : null)}]"),
            "/json/2/account.move.line/search_read" => (HttpStatusCode.OK, lines),
            "/json/2/res.partner/search_read" when body.Contains("[\"id\",\"=\",13]", StringComparison.Ordinal) => (HttpStatusCode.OK, """[{"id": 13, "name": "Client Alpha SARL", "country_code": "TN"}]"""),
            "/json/2/res.partner/search_read" when body.Contains("[\"id\",\"=\",14]", StringComparison.Ordinal) => (HttpStatusCode.OK, $$"""[{"id": 14, "name": "Omega GmbH", "country_code": "{{exportPartnerCountry}}"}]"""),
            "/json/2/res.partner/search_read" => (HttpStatusCode.OK, "[]"),
            "/json/2/account.tax/search_read" when body.Contains("\"fixed\"", StringComparison.Ordinal) => (HttpStatusCode.OK, """[{"id": 8, "name": "1DT TS"}]"""),
            "/json/2/account.tax/search_read" when body.Contains("\"amount\",\"=\",13", StringComparison.Ordinal) => (HttpStatusCode.OK, """[{"id": 2, "name": "13%"}]"""),
            "/json/2/account.tax/search_read" when body.Contains("\"amount\",\"=\",19", StringComparison.Ordinal) => (HttpStatusCode.OK, """[{"id": 1, "name": "19%"}]"""),
            "/json/2/account.tax/search_read" => (HttpStatusCode.OK, InvoiceFixtures.Taxes),
            "/json/2/res.currency/search_read" => (HttpStatusCode.OK, InvoiceFixtures.Currencies),
            "/json/2/account.move/write" => (writeStatus, writeStatus == HttpStatusCode.OK ? "true"
                : """{"name": "odoo.exceptions.UserError", "message": "You cannot modify a posted entry of this journal."}"""),
            "/json/2/account.move/message_post" => (HttpStatusCode.OK, "[300]"),
            _ => (HttpStatusCode.NotFound, """{"name": "NotFound", "message": "no stub"}"""),
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(status, response));
    });

    private static DraftInvoiceEditService Service(StubHttpHandler odoo)
    {
        var client = TestOdoo.Client(odoo);
        return new DraftInvoiceEditService(client, new InvoiceService(client), new TaxResolver(client), TestSettings.Create());
    }

    private static JsonElement Written(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move/write").Body!).RootElement.Clone();

    private static IEnumerable<string> Commands(StubHttpHandler odoo) =>
        Written(odoo).GetProperty("vals").GetProperty("invoice_line_ids").EnumerateArray().Select(c => c.GetRawText());

    private static bool Wrote(StubHttpHandler odoo) => odoo.Requests.Any(r => r.Uri.AbsolutePath == "/json/2/account.move/write");

    [Fact]
    public async Task UpdateAsync_ChangeQuantity_WritesTheLineInOneCall()
    {
        var odoo = Odoo();

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Update: [new(40, Quantity: 4)]), CancellationToken.None);

        Commands(odoo).Should().Contain("""[1,40,{"quantity":4,"tax_ids":[[6,0,[1]]]}]""");
    }

    [Fact]
    public async Task UpdateAsync_ChangeQuantity_ReturnsTheDraftAsOdooRecomputedIt()
    {
        var result = await Service(Odoo()).UpdateAsync(new DraftInvoiceEdit("13", Update: [new(40, Quantity: 4)]), CancellationToken.None);

        new { result.Invoice.Invoice.State, result.Invoice.Invoice.Total }.Should().BeEquivalentTo(new { State = "draft", Total = "1310.000" });
    }

    [Fact]
    public async Task UpdateAsync_AddLine_CreatesItWithItsVat()
    {
        var odoo = Odoo();

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Add: [new DraftInvoiceLine("Coaching", 2, 250m, 13)]), CancellationToken.None);

        Commands(odoo).Should().Contain("""[0,0,{"name":"Coaching","quantity":2,"price_unit":250,"tax_ids":[[6,0,[2]]]}]""");
    }

    [Fact]
    public async Task UpdateAsync_RemoveTheTimbreCarrier_MovesTheTimbreToASeparateLine()
    {
        var odoo = Odoo();

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Remove: [41]), CancellationToken.None);

        Commands(odoo).Should().Equal(
            "[2,41]",
            """[1,40,{"tax_ids":[[6,0,[1]]]}]""",
            """[0,0,{"name":"Timbre fiscal","quantity":1,"price_unit":0,"tax_ids":[[6,0,[8]]]}]""");
    }

    [Fact]
    public async Task UpdateAsync_CarrierQuantityNoLongerOne_MovesTheTimbreToASeparateLine()
    {
        var odoo = Odoo();

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Update: [new(41, Quantity: 2)]), CancellationToken.None);

        Commands(odoo).Should().Contain("""[1,41,{"quantity":2,"tax_ids":[[6,0,[1]]]}]""")
            .And.Contain("""[0,0,{"name":"Timbre fiscal","quantity":1,"price_unit":0,"tax_ids":[[6,0,[8]]]}]""");
    }

    [Fact]
    public async Task UpdateAsync_LineBecomesQuantityOne_TakesTheTimbreAndTheSeparateLineGoes()
    {
        var odoo = Odoo(lines: _linesWithTimbreLine);

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Update: [new(50, Quantity: 1)]), CancellationToken.None);

        Commands(odoo).Should().Equal("[2,51]", """[1,50,{"quantity":1,"tax_ids":[[6,0,[1,8]]]}]""");
    }

    [Fact]
    public async Task UpdateAsync_ChangeToAnExportCustomer_RemovesTheTimbre()
    {
        var odoo = Odoo();

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", PartnerId: 14), CancellationToken.None);

        new { Partner = Written(odoo).GetProperty("vals").GetProperty("partner_id").GetInt32(), Commands = Commands(odoo).ToList() }
            .Should().BeEquivalentTo(new { Partner = 14, Commands = new[] { """[1,40,{"tax_ids":[[6,0,[1]]]}]""", """[1,41,{"tax_ids":[[6,0,[1]]]}]""" } });
    }

    [Fact]
    public async Task UpdateAsync_ChangeVatRate_KeepsTheTimbreOnTheCarrier()
    {
        var odoo = Odoo();

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Update: [new(41, VatRate: 13)]), CancellationToken.None);

        Commands(odoo).Should().Contain("""[1,41,{"tax_ids":[[6,0,[2,8]]]}]""");
    }

    [Fact]
    public async Task UpdateAsync_PostedInvoice_IsRefusedAndNothingWritten()
    {
        var odoo = Odoo(state: "posted");

        await FluentActions.Awaiting(() => Service(odoo).UpdateAsync(new DraftInvoiceEdit("INV-2026-00012", Update: [new(40, Quantity: 4)]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("INV-2026-00012 is posted; only draft invoices can be edited");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task UpdateAsync_PostedBetweenReadAndWrite_IsRefusedByOdoo()
    {
        var odoo = Odoo(writeStatus: HttpStatusCode.UnprocessableEntity);

        await FluentActions.Awaiting(() => Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Update: [new(40, Quantity: 4)]), CancellationToken.None))
            .Should().ThrowAsync<OdooRequestException>().WithMessage("*cannot modify a posted entry*");

        odoo.Requests.Should().NotContain(r => r.Uri.AbsolutePath == "/json/2/account.move/message_post");
    }

    [Fact]
    public async Task UpdateAsync_UnknownLine_IsRefusedAndNothingWritten()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Remove: [99]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Line 99 is not a line of this invoice (lines: 40, 41)");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task UpdateAsync_NothingToChange_IsRefused()
    {
        var act = () => Service(Odoo()).UpdateAsync(new DraftInvoiceEdit("13"), CancellationToken.None);

        await act.Should().ThrowAsync<McpException>().WithMessage("Nothing to change*");
    }

    [Fact]
    public async Task UpdateAsync_InvalidVatRate_IsRefusedAndNothingWritten()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Update: [new(40, VatRate: 10)]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("VAT rate must be one of 0, 7, 13, 19*");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task UpdateAsync_RemovingEveryLine_IsRefused()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Remove: [40, 41]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("An invoice needs at least one line");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task UpdateAsync_ReferenceAndDate_AreWritten()
    {
        var odoo = Odoo();

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Reference: "PO-119", InvoiceDate: new DateOnly(2026, 12, 1)), CancellationToken.None);

        new { Ref = Written(odoo).GetProperty("vals").GetProperty("ref").GetString(), Date = Written(odoo).GetProperty("vals").GetProperty("invoice_date").GetString() }
            .Should().BeEquivalentTo(new { Ref = "PO-119", Date = "2026-12-01" });
    }

    [Fact]
    public async Task UpdateAsync_Success_NotesTheEditInTheChatter()
    {
        var odoo = Odoo();

        await Service(odoo).UpdateAsync(new DraftInvoiceEdit("13", Update: [new(40, Quantity: 4)]), CancellationToken.None);

        odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move/message_post").Body.Should().Contain("Brouillon modifié via Claude (MCP)");
    }
}
