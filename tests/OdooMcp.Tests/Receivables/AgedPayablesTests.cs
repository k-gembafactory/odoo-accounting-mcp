using System.Text.Json;
using OdooMcp.Receivables;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Receivables;

/// <summary>OMCB-01: aged payables. "Today" is 28/11/2026 in Tunis.</summary>
public sealed class AgedPayablesTests
{
    private static readonly FixedTimeProvider _clock = new(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero));

    // Payable residuals are negative (credit): a bill owed shows as -1622.97, a supplier refund as +119
    // (due 3 days ago, so it reduces the 1–30 bucket).
    private const string _openPayables = """
        [{"id": 30, "partner_id": [15, "Fournisseur Sigma SARL"], "date": "2026-11-08", "date_maturity": "2026-11-08", "amount_residual": -1622.97, "company_currency_id": [131, "TND"]},
         {"id": 31, "partner_id": [15, "Fournisseur Sigma SARL"], "date": "2026-11-25", "date_maturity": "2026-11-25", "amount_residual": 119.0, "company_currency_id": [131, "TND"]},
         {"id": 32, "partner_id": [16, "Topnet"], "date": "2026-07-01", "date_maturity": "2026-07-31", "amount_residual": -96.4, "company_currency_id": [131, "TND"]},
         {"id": 33, "partner_id": [17, "Ooredoo"], "date": "2026-11-20", "date_maturity": "2026-12-20", "amount_residual": -59.5, "company_currency_id": [131, "TND"]}]
        """;

    private static (ReceivableService Service, StubHttpHandler Odoo) Create(string lines = _openPayables)
    {
        var odoo = StubHttpHandler.Routes(new Dictionary<string, string>
        {
            ["/json/2/account.move.line/search_read"] = lines,
            ["/json/2/res.currency/search_read"] = """[{"id": 131, "name": "TND", "decimal_places": 3}]""",
        });
        return (new ReceivableService(TestOdoo.Client(odoo), _clock), odoo);
    }

    [Fact]
    public async Task AgedPayablesAsync_SplitsWhatWeOweEachSupplierIntoBuckets()
    {
        var (service, _) = Create();

        var aged = await service.AgedPayablesAsync(CancellationToken.None);

        aged.Partners.Should().Equal(
            new AgedPartner(15, "Fournisseur Sigma SARL", "0.000", "1503.970", "0.000", "0.000", "0.000", "1503.970"),
            new AgedPartner(16, "Topnet", "0.000", "0.000", "0.000", "0.000", "96.400", "96.400"),
            new AgedPartner(17, "Ooredoo", "59.500", "0.000", "0.000", "0.000", "0.000", "59.500"));
    }

    [Fact]
    public async Task AgedPayablesAsync_ReportsGrandTotals()
    {
        var (service, _) = Create();

        var aged = await service.AgedPayablesAsync(CancellationToken.None);

        aged.Totals.Should().Be(new AgedPartner(null, "Total", "59.500", "1503.970", "0.000", "0.000", "96.400", "1659.870"));
    }

    [Fact]
    public async Task AgedPayablesAsync_ReadsOpenPostedPayableLines()
    {
        var (service, odoo) = Create();

        await service.AgedPayablesAsync(CancellationToken.None);

        JsonDocument.Parse(odoo.Requests.First(r => r.Uri.AbsolutePath == "/json/2/account.move.line/search_read").Body!)
            .RootElement.GetProperty("domain").GetRawText().Should()
            .Be("""[["account_type","=","liability_payable"],["parent_state","=","posted"],["reconciled","=",false],["amount_residual","!=",0]]""");
    }

    [Fact]
    public async Task AgedPayablesAsync_NothingOwed_SaysSo()
    {
        var (service, _) = Create(lines: "[]");

        var aged = await service.AgedPayablesAsync(CancellationToken.None);

        aged.Message.Should().Be("Nothing owed to suppliers");
    }

    [Fact]
    public async Task AgedAsync_Receivables_AreUnchanged()
    {
        var odoo = StubHttpHandler.Routes(new Dictionary<string, string>
        {
            ["/json/2/account.move.line/search_read"] = """[{"id": 1, "partner_id": [13, "Client Alpha SARL"], "date": "2026-11-01", "date_maturity": "2026-11-01", "amount_residual": 500.0, "company_currency_id": [131, "TND"]}]""",
            ["/json/2/res.currency/search_read"] = """[{"id": 131, "name": "TND", "decimal_places": 3}]""",
        });

        var aged = await new ReceivableService(TestOdoo.Client(odoo), _clock).AgedAsync(CancellationToken.None);

        new { Days = aged.Partners.Single().Days1To30, Domain = JsonDocument.Parse(odoo.Requests[0].Body!).RootElement.GetProperty("domain")[0].GetRawText() }
            .Should().BeEquivalentTo(new { Days = "500.000", Domain = """["account_type","=","asset_receivable"]""" });
    }
}
