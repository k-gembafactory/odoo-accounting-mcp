using System.Globalization;
using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Reports;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Reports;

/// <summary>
/// OMCP-14: trial balance and general ledger. Fiscal year = calendar year; period 01/03 – 31/10/2026.
/// Accounts: 411100 customers (164), 512000 bank (200), 706000 sales (300, P&amp;L), 120000 undistributed (400).
/// Before 01/03: 411 +500, 512 +700, 706 −1200 of which −200 since 01/01 (so −1000 from 2025).
/// In the period: 411 D2000 C800, 706 C1200.
/// </summary>
public sealed class ReportServiceTests
{
    private const string _accounts = """
        [{"id": 164, "code": "411100", "name": "Customers", "include_initial_balance": true, "account_type": "asset_receivable"},
         {"id": 200, "code": "512000", "name": "Bank", "include_initial_balance": true, "account_type": "asset_cash"},
         {"id": 300, "code": "706000", "name": "Services sales", "include_initial_balance": false, "account_type": "income"},
         {"id": 400, "code": "120000", "name": "Undistributed profits", "include_initial_balance": true, "account_type": "equity_unaffected"}]
        """;

    private static string Group(params (int Id, decimal Debit, decimal Credit)[] rows) =>
        "[" + string.Join(",", rows.Select(r => string.Create(CultureInfo.InvariantCulture,
            $$"""{"account_id": [{{r.Id}}, "x"], "debit:sum": {{r.Debit}}, "credit:sum": {{r.Credit}}, "balance:sum": {{r.Debit - r.Credit}}}"""))) + "]";

    private static StubHttpHandler Odoo(string ledgerLines = "[]", int ledgerCount = 0) => new((request, _) =>
    {
        var body = request.Body ?? string.Empty;
        var period = body.Contains("[\"date\",\">=\",\"2026-03-01\"]", StringComparison.Ordinal);
        var yearToFrom = body.Contains("[\"date\",\">=\",\"2026-01-01\"]", StringComparison.Ordinal);
        var response = request.Uri.AbsolutePath switch
        {
            "/json/2/account.move.line/formatted_read_group" when period => Group((164, 2000m, 800m), (300, 0m, 1200m)),
            "/json/2/account.move.line/formatted_read_group" when yearToFrom => Group((300, 0m, 200m)),
            "/json/2/account.move.line/formatted_read_group" => Group((164, 500m, 0m), (200, 700m, 0m), (300, 0m, 1200m)),
            "/json/2/account.account/search_read" when body.Contains("equity_unaffected", StringComparison.Ordinal) => """[{"id": 400}]""",
            "/json/2/account.account/search_read" when body.Contains("=like", StringComparison.Ordinal) && body.Contains("\"411%\"", StringComparison.Ordinal) =>
                """[{"id": 164, "code": "411100", "name": "Customers", "include_initial_balance": true, "account_type": "asset_receivable"}]""",
            "/json/2/account.account/search_read" when body.Contains("=like", StringComparison.Ordinal) => "[]",
            "/json/2/account.account/search_read" => _accounts,
            "/json/2/account.move.line/search_read" => ledgerLines,
            "/json/2/account.move.line/search_count" => ledgerCount.ToString(CultureInfo.InvariantCulture),
            "/json/2/res.company/search_read" => """[{"id": 1, "fiscalyear_last_day": 31, "fiscalyear_last_month": "12", "currency_id": [131, "TND"]}]""",
            "/json/2/res.currency/search_read" => """[{"id": 131, "name": "TND", "decimal_places": 3}]""",
            _ => "[]",
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, response));
    });

    private static ReportService Service(StubHttpHandler odoo) => new(TestOdoo.Client(odoo));

    private static readonly DateOnly _from = new(2026, 3, 1);
    private static readonly DateOnly _to = new(2026, 10, 31);

    [Fact]
    public async Task TrialBalanceAsync_GivesOpeningDebitCreditAndClosingPerAccount()
    {
        var report = await Service(Odoo()).TrialBalanceAsync(_from, _to, null, CancellationToken.None);

        report.Accounts.Should().Equal(
            new TrialBalanceAccount("120000", "Undistributed profits", "-1000.000", "0.000", "0.000", "-1000.000"),
            new TrialBalanceAccount("411100", "Customers", "500.000", "2000.000", "800.000", "1700.000"),
            new TrialBalanceAccount("512000", "Bank", "700.000", "0.000", "0.000", "700.000"),
            new TrialBalanceAccount("706000", "Services sales", "-200.000", "0.000", "1200.000", "-1400.000"));
    }

    [Fact]
    public async Task TrialBalanceAsync_TotalDebitEqualsTotalCredit()
    {
        var report = await Service(Odoo()).TrialBalanceAsync(_from, _to, null, CancellationToken.None);

        report.Totals.Should().Be(new TrialBalanceAccount("", "Total", "0.000", "2000.000", "2000.000", "0.000"));
    }

    [Fact]
    public async Task TrialBalanceAsync_IncomeAccountsRestartAtTheFiscalYear()
    {
        var odoo = Odoo();

        await Service(odoo).TrialBalanceAsync(_from, _to, null, CancellationToken.None);

        odoo.Requests.Should().Contain(r => r.Uri.AbsolutePath == "/json/2/account.move.line/formatted_read_group"
            && r.Body!.Contains("[\"date\",\">=\",\"2026-01-01\"]", StringComparison.Ordinal) && r.Body.Contains("[\"date\",\"<\",\"2026-03-01\"]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TrialBalanceAsync_CountsPostedEntriesOnly()
    {
        var odoo = Odoo();

        await Service(odoo).TrialBalanceAsync(_from, _to, null, CancellationToken.None);

        odoo.Requests.Where(r => r.Uri.AbsolutePath == "/json/2/account.move.line/formatted_read_group")
            .Should().OnlyContain(r => r.Body!.Contains("[\"parent_state\",\"=\",\"posted\"]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TrialBalanceAsync_AccountPrefix_KeepsOnlyThoseAccounts()
    {
        var report = await Service(Odoo()).TrialBalanceAsync(_from, _to, "41", CancellationToken.None);

        report.Accounts.Select(a => a.Code).Should().Equal("411100");
    }

    [Fact]
    public async Task TrialBalanceAsync_StartAfterEnd_IsRejectedBeforeAnyQuery()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).TrialBalanceAsync(_to, _from, null, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("dateFrom 2026-10-31 is after dateTo 2026-03-01");

        odoo.Requests.Should().BeEmpty();
    }

    private const string _ledger = """
        [{"id": 1, "date": "2026-03-05", "journal_id": [1, "Customer Invoices"], "move_id": [10, "INV-2026-00003"], "partner_id": [13, "Client Alpha SARL"], "name": "Audit", "debit": 1190.0, "credit": 0.0, "balance": 1190.0},
         {"id": 2, "date": "2026-04-10", "journal_id": [6, "Bank"], "move_id": [11, "BNK1/2026/00004"], "partner_id": [13, "Client Alpha SARL"], "name": "Paiement", "debit": 0.0, "credit": 800.0, "balance": -800.0},
         {"id": 3, "date": "2026-06-02", "journal_id": [1, "Customer Invoices"], "move_id": [12, "INV-2026-00005"], "partner_id": false, "name": false, "debit": 810.0, "credit": 0.0, "balance": 810.0}]
        """;

    [Fact]
    public async Task GeneralLedgerAsync_RunsTheBalanceFromTheOpening()
    {
        var ledger = await Service(Odoo(_ledger, 3)).GeneralLedgerAsync("411", _from, _to, CancellationToken.None);

        ledger.Lines.Select(l => (l.Entry, l.Debit, l.Credit, l.Balance)).Should().Equal(
            ("INV-2026-00003", "1190.000", "0.000", "1690.000"),
            ("BNK1/2026/00004", "0.000", "800.000", "890.000"),
            ("INV-2026-00005", "810.000", "0.000", "1700.000"));
    }

    [Fact]
    public async Task GeneralLedgerAsync_ReportsAccountsOpeningAndClosing()
    {
        var ledger = await Service(Odoo(_ledger, 3)).GeneralLedgerAsync("411", _from, _to, CancellationToken.None);

        new { ledger.Accounts, ledger.Opening, ledger.Closing, ledger.Truncated }.Should().BeEquivalentTo(new
        {
            Accounts = new[] { "411100 Customers" },
            Opening = "500.000",
            Closing = "1700.000",
            Truncated = false,
        });
    }

    [Fact]
    public async Task GeneralLedgerAsync_LineDetails_AreReadable()
    {
        var ledger = await Service(Odoo(_ledger, 3)).GeneralLedgerAsync("411", _from, _to, CancellationToken.None);

        ledger.Lines[0].Should().BeEquivalentTo(new { Date = "2026-03-05", Journal = "Customer Invoices", Partner = "Client Alpha SARL", Label = "Audit" });
    }

    [Fact]
    public async Task GeneralLedgerAsync_MoreThan2000Lines_IsTruncatedWithTheCount()
    {
        var ledger = await Service(Odoo(_ledger, 2500)).GeneralLedgerAsync("411", _from, _to, CancellationToken.None);

        new { ledger.Truncated, ledger.TotalLines, ledger.Message }.Should().BeEquivalentTo(new
        {
            Truncated = true,
            TotalLines = 2500,
            Message = "Showing the first 3 of 2500 lines; narrow the dates to see the others. Opening and closing cover all of them.",
        });
    }

    [Fact]
    public async Task GeneralLedgerAsync_AsksForAtMost2000Lines()
    {
        var odoo = Odoo(_ledger, 3);

        await Service(odoo).GeneralLedgerAsync("411", _from, _to, CancellationToken.None);

        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.move.line/search_read").Body!).RootElement
            .GetProperty("limit").GetInt32().Should().Be(2000);
    }

    [Fact]
    public async Task GeneralLedgerAsync_UnknownAccount_IsRejected()
    {
        var act = () => Service(Odoo()).GeneralLedgerAsync("999", _from, _to, CancellationToken.None);

        await act.Should().ThrowAsync<McpException>().WithMessage("No account with a code starting with 999");
    }

    [Fact]
    public async Task GeneralLedgerAsync_StartAfterEnd_IsRejected()
    {
        var act = () => Service(Odoo()).GeneralLedgerAsync("411", _to, _from, CancellationToken.None);

        await act.Should().ThrowAsync<McpException>().WithMessage("dateFrom 2026-10-31 is after dateTo 2026-03-01");
    }
}
