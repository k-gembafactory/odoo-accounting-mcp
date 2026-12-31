using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Invoices;
using OdooMcp.Odoo;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>OMCP-09: prepare a draft customer invoice. Taxes as in production: 19%=1, 13%=2, 7%=3, 0%=7, timbre=8.</summary>
public sealed class DraftInvoiceServiceTests
{
    private const string _draft = """
        {"id": 8, "name": false, "move_type": "out_invoice", "partner_id": [13, "Client Alpha SARL"], "ref": false,
         "invoice_date": false, "invoice_date_due": "2026-11-28", "currency_id": [131, "TND"], "amount_untaxed": 1000.0,
         "amount_tax": 191.0, "amount_total": 1191.0, "amount_residual": 1191.0, "state": "draft", "payment_state": "not_paid"}
        """;

    private const string _draftLines = """
        [{"id": 30, "name": "Consulting", "display_type": "product", "quantity": 2.0, "price_unit": 500.0, "tax_ids": [1],
          "price_subtotal": 1000.0, "amount_currency": -1000.0, "tax_line_id": false},
         {"id": 31, "name": "Timbre fiscal", "display_type": "product", "quantity": 1.0, "price_unit": 0.0, "tax_ids": [8],
          "price_subtotal": 0.0, "amount_currency": 0.0, "tax_line_id": false},
         {"id": 32, "name": "19%", "display_type": "tax", "quantity": 0.0, "price_unit": 0.0, "tax_ids": [], "price_subtotal": 0.0,
          "amount_currency": -190.0, "tax_line_id": [1, "19%"]},
         {"id": 33, "name": "1DT TS", "display_type": "tax", "quantity": 0.0, "price_unit": 0.0, "tax_ids": [], "price_subtotal": 0.0,
          "amount_currency": -1.0, "tax_line_id": [8, "1DT TS"]}]
        """;

    private static StubHttpHandler Odoo(string partnerCountry = "TN", HttpStatusCode createStatus = HttpStatusCode.OK, bool timbreConfigured = true) => new((request, _) =>
    {
        var body = request.Body ?? string.Empty;
        string? taxId(string rate) => rate switch { "19" => "1", "13" => "2", "7" => "3", "0" => "7", _ => null };
        var (status, response) = request.Uri.AbsolutePath switch
        {
            "/json/2/res.partner/search_read" when body.Contains("[\"id\",\"=\",13]", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, $$"""[{"id": 13, "name": "Client Alpha SARL", "country_code": "{{partnerCountry}}"}]"""),
            "/json/2/res.partner/search_read" => (HttpStatusCode.OK, "[]"),
            "/json/2/account.tax/search_read" when body.Contains("\"fixed\"", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, timbreConfigured ? """[{"id": 8, "name": "1DT TS"}]""" : "[]"),
            "/json/2/account.tax/search_read" when body.Contains("\"percent\"", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, RateOf(body) is { } rate && taxId(rate) is { } id ? $$"""[{"id": {{id}}, "name": "{{rate}}%"}]""" : "[]"),
            "/json/2/account.tax/search_read" => (HttpStatusCode.OK, InvoiceFixtures.Taxes),
            "/json/2/res.currency/search_read" when body.Contains("\"EUR\"", StringComparison.Ordinal) && body.Contains("\"active\"", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, """[{"id": 126, "name": "EUR"}]"""),
            "/json/2/res.currency/search_read" when body.Contains("\"XXX\"", StringComparison.Ordinal) => (HttpStatusCode.OK, "[]"),
            "/json/2/res.currency/search_read" => (HttpStatusCode.OK, InvoiceFixtures.Currencies),
            "/json/2/account.move/create" => (createStatus, createStatus == HttpStatusCode.OK
                ? "[8]" : """{"name": "odoo.exceptions.ValidationError", "message": "Ligne invalide"}"""),
            "/json/2/account.move/message_post" => (HttpStatusCode.OK, "[200]"),
            "/json/2/account.move/search_read" => (HttpStatusCode.OK, $"[{_draft}]"),
            "/json/2/account.move.line/search_read" => (HttpStatusCode.OK, _draftLines),
            _ => (HttpStatusCode.NotFound, """{"name": "NotFound", "message": "no stub"}"""),
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(status, response));
    });

    private static string? RateOf(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("domain").EnumerateArray()
            .Where(c => c.ValueKind == JsonValueKind.Array && c[0].GetString() == "amount")
            .Select(c => c[2].GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
    }

    private static DraftInvoiceService Service(StubHttpHandler odoo)
    {
        var client = TestOdoo.Client(odoo, TestSettings.Create() with { PublicUrl = new Uri("https://odoo.example.com") });
        return new DraftInvoiceService(client, new InvoiceService(client), new TaxResolver(client), TestSettings.Create() with { PublicUrl = new Uri("https://odoo.example.com") });
    }

    private static DraftInvoiceRequest Request(params DraftInvoiceLine[] lines) => new(13, lines.Length == 0 ? [new("Consulting", 2, 500.000m, 19)] : lines);

    private static JsonElement CreatedLines(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move/create").Body!)
            .RootElement.GetProperty("vals_list")[0].GetProperty("invoice_line_ids").Clone();

    private static JsonElement CreatedValues(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move/create").Body!)
            .RootElement.GetProperty("vals_list")[0].Clone();

    private static bool Created(StubHttpHandler odoo) => odoo.Requests.Any(r => r.Uri.AbsolutePath == "/json/2/account.move/create");

    [Fact]
    public async Task CreateAsync_DomesticCustomer_CreatesOneDraftWithLinesAndVat()
    {
        var odoo = Odoo();

        await Service(odoo).CreateAsync(Request(), CancellationToken.None);

        CreatedValues(odoo).GetRawText().Should().StartWith(
            """{"move_type":"out_invoice","partner_id":13,"invoice_line_ids":[[0,0,{"name":"Consulting","quantity":2,"price_unit":500.000,"tax_ids":[[6,0,[1]]]}]""");
    }

    [Fact]
    public async Task CreateAsync_DomesticCustomerWithoutQuantityOneLine_AddsASeparateTimbreLine()
    {
        var odoo = Odoo();

        await Service(odoo).CreateAsync(Request(), CancellationToken.None);

        CreatedLines(odoo)[1].GetRawText().Should().Be("""[0,0,{"name":"Timbre fiscal","quantity":1,"price_unit":0,"tax_ids":[[6,0,[8]]]}]""");
    }

    [Fact]
    public async Task CreateAsync_FirstQuantityOneLine_CarriesTheTimbre()
    {
        var odoo = Odoo();

        await Service(odoo).CreateAsync(Request(new DraftInvoiceLine("Formation", 3, 100m, 19), new("Audit", 1, 800m, 19)), CancellationToken.None);

        CreatedLines(odoo).EnumerateArray().Select(l => l[2].GetProperty("tax_ids")[0][2].GetRawText())
            .Should().Equal("[1]", "[1,8]");
    }

    [Fact]
    public async Task CreateAsync_FirstQuantityOneLine_AddsNoSeparateTimbreLine()
    {
        var odoo = Odoo();

        await Service(odoo).CreateAsync(Request(new DraftInvoiceLine("Formation", 3, 100m, 19), new("Audit", 1, 800m, 19)), CancellationToken.None);

        CreatedLines(odoo).GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task CreateAsync_ExportCustomer_GetsNoTimbre()
    {
        var odoo = Odoo(partnerCountry: "DE");

        var result = await Service(odoo).CreateAsync(Request(new DraftInvoiceLine("Export consulting", 1, 1200m, 0)), CancellationToken.None);

        new { Lines = CreatedLines(odoo).GetRawText(), result.TimbreApplied }.Should().BeEquivalentTo(new
        {
            Lines = """[[0,0,{"name":"Export consulting","quantity":1,"price_unit":1200,"tax_ids":[[6,0,[7]]]}]]""",
            TimbreApplied = false,
        });
    }

    [Fact]
    public async Task CreateAsync_Success_ReturnsTheDraftWithTotalsTimbreAndLink()
    {
        var result = await Service(Odoo()).CreateAsync(Request(), CancellationToken.None);

        new { result.Invoice.Invoice.Number, result.Invoice.Invoice.State, result.Invoice.Invoice.Untaxed, result.Invoice.Invoice.Tax, result.TimbreApplied, result.Link }
            .Should().BeEquivalentTo(new
            {
                Number = (string?)null,
                State = "draft",
                Untaxed = "1000.000",
                Tax = "191.000",
                TimbreApplied = true,
                Link = "https://odoo.example.com/odoo/action-account.action_move_out_invoice_type/8",
            });
    }

    [Fact]
    public async Task CreateAsync_Success_ShowsExactlyOneTndOfTimbre()
    {
        var result = await Service(Odoo()).CreateAsync(Request(), CancellationToken.None);

        result.Invoice.Taxes.Should().ContainEquivalentOf(new InvoiceTax("1DT TS", "1.000"));
    }

    [Fact]
    public async Task CreateAsync_Success_NotesItInTheChatter()
    {
        var odoo = Odoo();

        await Service(odoo).CreateAsync(Request(), CancellationToken.None);

        odoo.Requests.Should().Contain(r => r.Uri.AbsolutePath == "/json/2/account.move/message_post");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(18)]
    [InlineData(-19)]
    public async Task CreateAsync_UnknownVatRate_IsRejectedAndNothingCreated(int rate)
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(Request(new DraftInvoiceLine("Consulting", 1, 100m, rate)), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("VAT rate must be one of 0, 7, 13, 19*");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_UnknownPartner_IsRejectedAndNothingCreated()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftInvoiceRequest(999, [new DraftInvoiceLine("Consulting", 1, 100m, 19)]), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("No partner with id 999");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_Euro_SetsTheCurrency()
    {
        var odoo = Odoo();

        await Service(odoo).CreateAsync(Request() with { Currency = "eur" }, CancellationToken.None);

        CreatedValues(odoo).GetProperty("currency_id").GetInt32().Should().Be(126);
    }

    [Fact]
    public async Task CreateAsync_UnknownCurrency_IsRejectedAndNothingCreated()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(Request() with { Currency = "XXX" }, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Unknown or inactive currency 'XXX'");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_OdooRejectsALine_FailsAndPostsNoChatterNote()
    {
        var odoo = Odoo(createStatus: HttpStatusCode.UnprocessableEntity);

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(Request(), CancellationToken.None))
            .Should().ThrowAsync<OdooRequestException>();

        odoo.Requests.Should().NotContain(r => r.Uri.AbsolutePath == "/json/2/account.move/message_post");
    }

    [Fact]
    public async Task CreateAsync_DateAndReference_AreSent()
    {
        var odoo = Odoo();

        await Service(odoo).CreateAsync(Request() with { InvoiceDate = new DateOnly(2026, 11, 30), Reference = "PO-2026-118" }, CancellationToken.None);

        new { Date = CreatedValues(odoo).GetProperty("invoice_date").GetString(), Ref = CreatedValues(odoo).GetProperty("ref").GetString() }
            .Should().BeEquivalentTo(new { Date = "2026-11-30", Ref = "PO-2026-118" });
    }

    [Theory]
    [InlineData("", 1, 100)]
    [InlineData("Consulting", 0, 100)]
    [InlineData("Consulting", 1, -5)]
    public async Task CreateAsync_InvalidLine_IsRejectedAndNothingSent(string description, int quantity, int unitPrice)
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(Request(new DraftInvoiceLine(description, quantity, unitPrice, 19)), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Line 1:*");

        odoo.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateAsync_NoLines_IsRejected()
    {
        var act = () => Service(Odoo()).CreateAsync(new DraftInvoiceRequest(13, []), CancellationToken.None);

        await act.Should().ThrowAsync<McpException>().WithMessage("An invoice needs at least one line");
    }

    [Fact]
    public async Task CreateAsync_TimbreTaxMissingInOdoo_IsRejectedAndNothingCreated()
    {
        var odoo = Odoo(timbreConfigured: false);

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(Request(), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("No fixed 1 TND sale tax (timbre fiscal) is configured in Odoo");

        Created(odoo).Should().BeFalse();
    }
}
