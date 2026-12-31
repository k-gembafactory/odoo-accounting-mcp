using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Invoices;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>OMCP-05: find and read customer invoices.</summary>
public sealed class InvoiceServiceTests
{
    private static InvoiceService Service(StubHttpHandler odoo) => new(TestOdoo.Client(odoo));

    private static string SearchDomain(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.First(r => r.Uri.AbsolutePath == "/json/2/account.move/search_read").Body!)
            .RootElement.GetProperty("domain").GetRawText();

    [Fact]
    public async Task SearchAsync_Posted_ReturnsTheInvoiceSummary()
    {
        var result = await Service(InvoiceFixtures.Odoo($"[{InvoiceFixtures.Inv1}]")).SearchAsync(
            MoveDirection.Customer, new InvoiceSearch(State: "posted"), CancellationToken.None);

        result.Invoices.Single().Should().Be(new InvoiceSummary(
            Id: 1, Number: "INV/2026/00001", Type: "invoice", PartnerId: 13, Partner: "Client Alpha SARL", Reference: null,
            InvoiceDate: "2026-09-14", DueDate: "2026-10-14", Currency: "TND",
            Untaxed: "1000.000", Tax: "192.000", Total: "1192.000", AmountDue: "1192.000",
            State: "posted", PaymentState: "not_paid"));
    }

    [Fact]
    public async Task SearchAsync_AllFilters_BuildTheOdooDomain()
    {
        var odoo = InvoiceFixtures.Odoo("[]");
        var filters = new InvoiceSearch(PartnerId: 13, State: "posted", PaymentState: "partial",
            DateFrom: new DateOnly(2026, 1, 1), DateTo: new DateOnly(2026, 10, 31), Type: "invoice");

        await Service(odoo).SearchAsync(MoveDirection.Customer, filters, CancellationToken.None);

        SearchDomain(odoo).Should().Be(
            """[["move_type","in",["out_invoice"]],["partner_id","child_of",13],["state","=","posted"],["payment_state","=","partial"],["invoice_date",">=","2026-01-01"],["invoice_date","<=","2026-10-31"]]""");
    }

    [Fact]
    public async Task SearchAsync_NoFilters_CoversInvoicesAndCreditNotes()
    {
        var odoo = InvoiceFixtures.Odoo("[]");

        await Service(odoo).SearchAsync(MoveDirection.Customer, new InvoiceSearch(), CancellationToken.None);

        SearchDomain(odoo).Should().Be("""[["move_type","in",["out_invoice","out_refund"]]]""");
    }

    [Fact]
    public async Task SearchAsync_EuroInvoice_HasTwoDecimals()
    {
        var result = await Service(InvoiceFixtures.Odoo($"[{InvoiceFixtures.EuroInvoice}]")).SearchAsync(
            MoveDirection.Customer, new InvoiceSearch(), CancellationToken.None);

        result.Invoices.Single().Should().BeEquivalentTo(new { Currency = "EUR", Total = "1200.00" });
    }

    [Fact]
    public async Task SearchAsync_CreditNote_IsTypedCreditNote()
    {
        var result = await Service(InvoiceFixtures.Odoo($"[{InvoiceFixtures.Refund}]")).SearchAsync(
            MoveDirection.Customer, new InvoiceSearch(), CancellationToken.None);

        result.Invoices.Single().Should().BeEquivalentTo(new { Type = "credit_note", Reference = "Erreur de prix" });
    }

    [Fact]
    public async Task SearchAsync_Draft_HasNoNumber()
    {
        var result = await Service(InvoiceFixtures.Odoo($"[{InvoiceFixtures.Draft}]")).SearchAsync(
            MoveDirection.Customer, new InvoiceSearch(), CancellationToken.None);

        result.Invoices.Single().Should().BeEquivalentTo(new { Number = (string?)null, State = "draft", InvoiceDate = (string?)null });
    }

    [Fact]
    public async Task SearchAsync_NothingFound_SaysSo()
    {
        var result = await Service(InvoiceFixtures.Odoo("[]")).SearchAsync(MoveDirection.Customer, new InvoiceSearch(), CancellationToken.None);

        result.Message.Should().Be("No customer invoice or credit note matches these filters");
    }

    [Fact]
    public async Task SearchAsync_FullPage_ReportsTotalAndTruncation()
    {
        var fifty = "[" + string.Join(",", Enumerable.Repeat(InvoiceFixtures.Inv1, 50)) + "]";

        var result = await Service(InvoiceFixtures.Odoo(fifty, count: 120)).SearchAsync(MoveDirection.Customer, new InvoiceSearch(), CancellationToken.None);

        new { result.Total, result.Truncated }.Should().BeEquivalentTo(new { Total = 120, Truncated = true });
    }

    [Theory]
    [InlineData("open", null, null)]
    [InlineData(null, "unpaid", null)]
    [InlineData(null, null, "bill")]
    public async Task SearchAsync_UnknownFilterValue_IsRejectedWithTheAllowedValues(string? state, string? paymentState, string? type)
    {
        var odoo = InvoiceFixtures.Odoo("[]");

        var act = () => Service(odoo).SearchAsync(MoveDirection.Customer, new InvoiceSearch(State: state, PaymentState: paymentState, Type: type), CancellationToken.None);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("must be one of");
    }

    [Fact]
    public async Task SearchAsync_DateFromAfterDateTo_IsRejected()
    {
        var act = () => Service(InvoiceFixtures.Odoo("[]")).SearchAsync(MoveDirection.Customer,
            new InvoiceSearch(DateFrom: new DateOnly(2026, 10, 1), DateTo: new DateOnly(2026, 9, 1)), CancellationToken.None);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Be("dateFrom 2026-10-01 is after dateTo 2026-09-01");
    }

    [Fact]
    public async Task GetAsync_ByNumber_ReturnsLinesWithTaxNames()
    {
        var detail = await Service(InvoiceFixtures.Odoo($"[{InvoiceFixtures.Inv1}]")).GetAsync(MoveDirection.Customer, "INV/2026/00001", CancellationToken.None);

        detail.Lines.Should().Equal(new InvoiceLine(1, "Consulting", "2", "500.000", ["19%", "1DT TS"], "1000.000"));
    }

    [Fact]
    public async Task GetAsync_ByNumber_ReturnsTaxAmountsIncludingTheTimbre()
    {
        var detail = await Service(InvoiceFixtures.Odoo($"[{InvoiceFixtures.Inv1}]")).GetAsync(MoveDirection.Customer, "INV/2026/00001", CancellationToken.None);

        detail.Taxes.Should().Equal(new InvoiceTax("19%", "190.000"), new InvoiceTax("1DT TS", "2.000"));
    }

    [Fact]
    public async Task GetAsync_ById_LooksTheInvoiceUpById()
    {
        var odoo = InvoiceFixtures.Odoo($"[{InvoiceFixtures.Inv1}]");

        await Service(odoo).GetAsync(MoveDirection.Customer, "1", CancellationToken.None);

        SearchDomain(odoo).Should().Be("""[["move_type","in",["out_invoice","out_refund"]],["id","=",1]]""");
    }

    [Fact]
    public async Task GetAsync_UnknownNumber_IsAToolError()
    {
        var act = () => Service(InvoiceFixtures.NotFound()).GetAsync(MoveDirection.Customer, "INV/2026/09999", CancellationToken.None);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Be("No customer invoice or credit note 'INV/2026/09999'");
    }
}
