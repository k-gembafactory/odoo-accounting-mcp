using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Receivables;
using OdooMcp.Tests.Invoices;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Receivables;

/// <summary>OMCP-06: who owes us and how late. "Today" is 28/11/2026 in Tunis.</summary>
public sealed class ReceivableServiceTests
{
    // 23:30 UTC on the 27th is already the 28th in Tunis (UTC+1).
    private static readonly FixedTimeProvider _clock = new(new DateTimeOffset(2026, 11, 27, 23, 30, 0, TimeSpan.Zero));

    private const string _unpaid = """
        [{"id": 1, "name": "INV/2026/00001", "move_type": "out_invoice", "partner_id": [13, "Client Alpha SARL"], "ref": false,
          "invoice_date": "2026-09-14", "invoice_date_due": "2026-10-14", "currency_id": [131, "TND"], "amount_untaxed": 1000.0,
          "amount_tax": 192.0, "amount_total": 1192.0, "amount_residual": 1192.0, "state": "posted", "payment_state": "not_paid"},
         {"id": 2, "name": "INV/2026/00002", "move_type": "out_invoice", "partner_id": [13, "Client Alpha SARL"], "ref": false,
          "invoice_date": "2026-10-19", "invoice_date_due": "2026-11-18", "currency_id": [131, "TND"], "amount_untaxed": 1500.0,
          "amount_tax": 286.0, "amount_total": 1786.0, "amount_residual": 786.0, "state": "posted", "payment_state": "partial"},
         {"id": 4, "name": "INV/2026/00003", "move_type": "out_invoice", "partner_id": [13, "Client Alpha SARL"], "ref": false,
          "invoice_date": "2026-11-23", "invoice_date_due": "2026-12-23", "currency_id": [131, "TND"], "amount_untaxed": 800.0,
          "amount_tax": 153.0, "amount_total": 953.0, "amount_residual": 953.0, "state": "posted", "payment_state": "not_paid"}]
        """;

    // Open receivable lines: residuals in company currency, by maturity.
    private const string _openLines = """
        [{"id": 10, "partner_id": [13, "Client Alpha SARL"], "date": "2026-09-14", "date_maturity": "2026-10-14", "amount_residual": 1192.0, "company_currency_id": [131, "TND"]},
         {"id": 11, "partner_id": [13, "Client Alpha SARL"], "date": "2026-10-19", "date_maturity": "2026-11-18", "amount_residual": 786.0, "company_currency_id": [131, "TND"]},
         {"id": 12, "partner_id": [13, "Client Alpha SARL"], "date": "2026-11-23", "date_maturity": "2026-12-23", "amount_residual": 953.0, "company_currency_id": [131, "TND"]},
         {"id": 13, "partner_id": [13, "Client Alpha SARL"], "date": "2026-11-26", "date_maturity": "2026-12-26", "amount_residual": -239.0, "company_currency_id": [131, "TND"]},
         {"id": 14, "partner_id": [14, "Omega GmbH"], "date": "2026-07-21", "date_maturity": "2026-08-20", "amount_residual": 3900.0, "company_currency_id": [131, "TND"]}]
        """;

    private const string _ledgerLines = """
        [{"id": 10, "balance": 1192.0, "company_currency_id": [131, "TND"]}, {"id": 11, "balance": 1786.0, "company_currency_id": [131, "TND"]},
         {"id": 20, "balance": -1000.0, "company_currency_id": [131, "TND"]}, {"id": 12, "balance": 953.0, "company_currency_id": [131, "TND"]},
         {"id": 13, "balance": -239.0, "company_currency_id": [131, "TND"]}]
        """;

    private static (ReceivableService Service, StubHttpHandler Odoo) Create(string moves = _unpaid, string lines = _openLines)
    {
        var odoo = new StubHttpHandler((request, _) =>
        {
            var body = request.Body ?? string.Empty;
            var response = request.Uri.AbsolutePath switch
            {
                "/json/2/account.move/search_read" => moves,
                "/json/2/account.move.line/search_read" when body.Contains("\"balance\"", StringComparison.Ordinal) => _ledgerLines,
                "/json/2/account.move.line/search_read" => lines,
                "/json/2/res.currency/search_read" => InvoiceFixtures.Currencies,
                "/json/2/res.partner/search_read" => """[{"id": 13, "name": "Client Alpha SARL"}]""",
                _ => "[]",
            };
            return Task.FromResult(StubHttpHandler.JsonResponse(System.Net.HttpStatusCode.OK, response));
        });
        return (new ReceivableService(TestOdoo.Client(odoo), _clock), odoo);
    }

    private static string Domain(StubHttpHandler odoo, string path) =>
        JsonDocument.Parse(odoo.Requests.First(r => r.Uri.AbsolutePath == path).Body!).RootElement.GetProperty("domain").GetRawText();

    [Fact]
    public async Task UnpaidAsync_ListsPostedInvoicesWithAmountDue_MostOverdueFirst()
    {
        var (service, _) = Create();

        var result = await service.UnpaidAsync(null, CancellationToken.None);

        result.Invoices.Select(i => (i.Number, i.DaysOverdue)).Should().Equal(("INV/2026/00001", 45), ("INV/2026/00002", 10), ("INV/2026/00003", -25));
    }

    [Fact]
    public async Task UnpaidAsync_AsksOdooForPostedCustomerInvoicesStillDue()
    {
        var (service, odoo) = Create();

        await service.UnpaidAsync(13, CancellationToken.None);

        Domain(odoo, "/json/2/account.move/search_read").Should().Be(
            """[["move_type","=","out_invoice"],["state","=","posted"],["amount_residual",">",0],["partner_id","child_of",13]]""");
    }

    [Fact]
    public async Task UnpaidAsync_PartlyPaidInvoice_ShowsPartialAndTheRemainder()
    {
        var (service, _) = Create();

        var result = await service.UnpaidAsync(null, CancellationToken.None);

        result.Invoices.Single(i => i.Number == "INV/2026/00002").Should().BeEquivalentTo(new { PaymentState = "partial", AmountDue = "786.000" });
    }

    [Fact]
    public async Task UnpaidAsync_TotalsAmountDuePerCurrency()
    {
        var (service, _) = Create();

        var result = await service.UnpaidAsync(null, CancellationToken.None);

        result.TotalDue.Should().BeEquivalentTo(new Dictionary<string, string> { ["TND"] = "2931.000" });
    }

    [Fact]
    public async Task UnpaidAsync_NothingDue_SaysSo()
    {
        var (service, _) = Create(moves: "[]");

        var result = await service.UnpaidAsync(null, CancellationToken.None);

        result.Message.Should().Be("No unpaid customer invoices");
    }

    [Fact]
    public async Task BalanceAsync_SumsPostedReceivableLinesUpToTheDate()
    {
        var (service, _) = Create();

        var balance = await service.BalanceAsync(13, new DateOnly(2026, 11, 28), CancellationToken.None);

        balance.Should().Be(new PartnerBalance(13, "Client Alpha SARL", "2026-11-28", "TND", "2692.000"));
    }

    [Fact]
    public async Task BalanceAsync_FiltersLikeThePartnerLedger()
    {
        var (service, odoo) = Create();

        await service.BalanceAsync(13, new DateOnly(2026, 11, 28), CancellationToken.None);

        Domain(odoo, "/json/2/account.move.line/search_read").Should().Be(
            """[["account_type","=","asset_receivable"],["parent_state","=","posted"],["partner_id","child_of",13],["date","<=","2026-11-28"]]""");
    }

    [Fact]
    public async Task BalanceAsync_NoDate_UsesTodayInTunis()
    {
        var (service, _) = Create();

        var balance = await service.BalanceAsync(13, null, CancellationToken.None);

        balance.AsOf.Should().Be("2026-11-28");
    }

    [Fact]
    public async Task BalanceAsync_UnknownPartner_IsAToolError()
    {
        var odoo = StubHttpHandler.Routes(new Dictionary<string, string> { ["/json/2/res.partner/search_read"] = "[]" });
        var service = new ReceivableService(TestOdoo.Client(odoo), _clock);

        var act = () => service.BalanceAsync(999, null, CancellationToken.None);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Be("No partner with id 999");
    }

    [Fact]
    public async Task AgedAsync_SplitsEachPartnersBalanceIntoBuckets()
    {
        var (service, _) = Create();

        var aged = await service.AgedAsync(CancellationToken.None);

        aged.Partners.Single(p => p.PartnerId == 13).Should().Be(new AgedPartner(
            13, "Client Alpha SARL", Current: "714.000", Days1To30: "786.000", Days31To60: "1192.000", Days61To90: "0.000", Over90: "0.000", Total: "2692.000"));
    }

    [Fact]
    public async Task AgedAsync_OverNinetyDays_LandsInTheLastBucket()
    {
        var (service, _) = Create();

        var aged = await service.AgedAsync(CancellationToken.None);

        aged.Partners.Single(p => p.PartnerId == 14).Over90.Should().Be("3900.000");
    }

    [Fact]
    public async Task AgedAsync_BucketsSumToEachPartnersTotal()
    {
        var (service, _) = Create();

        var aged = await service.AgedAsync(CancellationToken.None);

        aged.Partners.Should().OnlyContain(p =>
            decimal.Parse(p.Current, System.Globalization.CultureInfo.InvariantCulture)
            + decimal.Parse(p.Days1To30, System.Globalization.CultureInfo.InvariantCulture)
            + decimal.Parse(p.Days31To60, System.Globalization.CultureInfo.InvariantCulture)
            + decimal.Parse(p.Days61To90, System.Globalization.CultureInfo.InvariantCulture)
            + decimal.Parse(p.Over90, System.Globalization.CultureInfo.InvariantCulture)
            == decimal.Parse(p.Total, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task AgedAsync_ReportsGrandTotals()
    {
        var (service, _) = Create();

        var aged = await service.AgedAsync(CancellationToken.None);

        aged.Totals.Should().Be(new AgedPartner(null, "Total", "714.000", "786.000", "1192.000", "0.000", "3900.000", "6592.000"));
    }
}
