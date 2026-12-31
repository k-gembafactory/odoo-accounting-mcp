using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Invoices;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>OMCP-11: prepare a draft credit note against a posted invoice. Taxes: 19%=1, timbre=8.</summary>
public sealed class DraftCreditNoteServiceTests
{
    private static string Origin(string state = "posted", string type = "out_invoice") => $$"""
        {"id": 4, "name": "INV-2026-00012", "move_type": "{{type}}", "partner_id": [13, "Client Alpha SARL"], "ref": false,
         "invoice_date": "2026-11-23", "invoice_date_due": "2026-12-23", "currency_id": [131, "TND"], "amount_untaxed": 1000.0,
         "amount_tax": 191.0, "amount_total": 1191.0, "amount_residual": 1191.0, "state": "{{state}}", "payment_state": "not_paid"}
        """;

    private const string _created = """
        {"id": 20, "name": false, "move_type": "out_refund", "partner_id": [13, "Client Alpha SARL"], "ref": "Erreur de prix",
         "invoice_date": false, "invoice_date_due": "2026-11-28", "currency_id": [131, "TND"], "amount_untaxed": 1000.0,
         "amount_tax": 191.0, "amount_total": 1191.0, "amount_residual": 1191.0, "state": "draft", "payment_state": "not_paid"}
        """;

    // Consulting ×1 carries 19 % + timbre; Formation ×2 carries 19 %.
    private const string _originLines = """
        [{"id": 60, "name": "Consulting", "display_type": "product", "quantity": 1.0, "price_unit": 600.0, "tax_ids": [1, 8],
          "price_subtotal": 600.0, "amount_currency": -600.0, "tax_line_id": false},
         {"id": 61, "name": "Formation", "display_type": "product", "quantity": 2.0, "price_unit": 200.0, "tax_ids": [1],
          "price_subtotal": 400.0, "amount_currency": -400.0, "tax_line_id": false}]
        """;

    private static StubHttpHandler Odoo(string origin) => new((request, _) =>
    {
        var body = request.Body ?? string.Empty;
        var response = request.Uri.AbsolutePath switch
        {
            "/json/2/account.move/search_read" when body.Contains("[\"id\",\"=\",20]", StringComparison.Ordinal) => $"[{_created}]",
            "/json/2/account.move/search_read" => $"[{origin}]",
            "/json/2/account.move.line/search_read" when body.Contains("[\"move_id\",\"=\",20]", StringComparison.Ordinal) => "[]",
            "/json/2/account.move.line/search_read" => _originLines,
            "/json/2/account.tax/search_read" when body.Contains("\"fixed\"", StringComparison.Ordinal) => """[{"id": 8, "name": "1DT TS"}]""",
            "/json/2/account.tax/search_read" => InvoiceFixtures.Taxes,
            "/json/2/res.currency/search_read" => InvoiceFixtures.Currencies,
            "/json/2/account.move/create" => "[20]",
            "/json/2/account.move/message_post" => "[400]",
            _ => "null",
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, response));
    });

    private static DraftCreditNoteService Service(StubHttpHandler odoo)
    {
        var client = TestOdoo.Client(odoo);
        return new DraftCreditNoteService(client, new InvoiceService(client), new TaxResolver(client), TestSettings.Create());
    }

    private static JsonElement CreatedValues(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move/create").Body!)
            .RootElement.GetProperty("vals_list")[0].Clone();

    private static bool Created(StubHttpHandler odoo) => odoo.Requests.Any(r => r.Uri.AbsolutePath == "/json/2/account.move/create");

    [Fact]
    public async Task CreateAsync_Full_MirrorsTheInvoiceIncludingTheTimbre()
    {
        var odoo = Odoo(Origin());

        await Service(odoo).CreateAsync(new DraftCreditNoteRequest("INV-2026-00012", "Erreur de prix"), CancellationToken.None);

        CreatedValues(odoo).GetRawText().Should().Be(
            """{"move_type":"out_refund","partner_id":13,"currency_id":131,"reversed_entry_id":4,"invoice_origin":"INV-2026-00012","ref":"Erreur de prix","invoice_line_ids":[""" +
            """[0,0,{"name":"Consulting","quantity":1,"price_unit":600,"tax_ids":[[6,0,[1,8]]]}],""" +
            """[0,0,{"name":"Formation","quantity":2,"price_unit":200,"tax_ids":[[6,0,[1]]]}]]}""");
    }

    [Fact]
    public async Task CreateAsync_Full_ReturnsTheDraftCreditNoteAndItsLink()
    {
        var result = await Service(Odoo(Origin())).CreateAsync(new DraftCreditNoteRequest("INV-2026-00012", "Erreur de prix"), CancellationToken.None);

        new { result.CreditNote.Invoice.Type, result.CreditNote.Invoice.State, result.CreditNote.Invoice.Reference, result.Link }.Should().BeEquivalentTo(new
        {
            Type = "credit_note",
            State = "draft",
            Reference = "Erreur de prix",
            Link = "https://odoo.test.local/odoo/action-account.action_move_out_refund_type/20",
        });
    }

    [Fact]
    public async Task CreateAsync_Partial_CreditsOnlyTheChosenLinesWithoutTimbre()
    {
        var odoo = Odoo(Origin());

        await Service(odoo).CreateAsync(new DraftCreditNoteRequest("INV-2026-00012", "Remise", [new(60, UnitPrice: 100m), new(61, Quantity: 1m)]), CancellationToken.None);

        CreatedValues(odoo).GetProperty("invoice_line_ids").GetRawText().Should().Be(
            """[[0,0,{"name":"Consulting","quantity":1,"price_unit":100,"tax_ids":[[6,0,[1]]]}],[0,0,{"name":"Formation","quantity":1,"price_unit":200,"tax_ids":[[6,0,[1]]]}]]""");
    }

    [Fact]
    public async Task CreateAsync_PartialQuantityAboveInvoiced_IsRefused()
    {
        var odoo = Odoo(Origin());

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftCreditNoteRequest("INV-2026-00012", "Remise", [new(61, Quantity: 3m)]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Line 61: cannot credit 3 of the 2 invoiced");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_PartialPriceAboveInvoiced_IsRefused()
    {
        var odoo = Odoo(Origin());

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftCreditNoteRequest("INV-2026-00012", "Remise", [new(60, UnitPrice: 700m)]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Line 60: cannot credit a unit price of 700 above the invoiced 600");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_PartialUnknownLine_IsRefused()
    {
        var odoo = Odoo(Origin());

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftCreditNoteRequest("INV-2026-00012", "Remise", [new(99)]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Line 99 is not a line of INV-2026-00012 (lines: 60, 61)");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_DraftInvoice_IsRefused()
    {
        var odoo = Odoo(Origin(state: "draft"));

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftCreditNoteRequest("4", "Erreur"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Only posted invoices can be credited*");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_AgainstACreditNote_IsRefused()
    {
        var odoo = Odoo(Origin(type: "out_refund"));

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftCreditNoteRequest("4", "Erreur"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("INV-2026-00012 is a credit note; only invoices can be credited");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_BlankReason_IsRefused()
    {
        var odoo = Odoo(Origin());

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftCreditNoteRequest("INV-2026-00012", " "), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("A reason is required*");

        odoo.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateAsync_NeverWritesToTheOriginalInvoice()
    {
        var odoo = Odoo(Origin());

        await Service(odoo).CreateAsync(new DraftCreditNoteRequest("INV-2026-00012", "Erreur de prix"), CancellationToken.None);

        odoo.Requests.Where(r => r.Uri.AbsolutePath is "/json/2/account.move/write" or "/json/2/account.move.line/write")
            .Should().BeEmpty();
    }
}
