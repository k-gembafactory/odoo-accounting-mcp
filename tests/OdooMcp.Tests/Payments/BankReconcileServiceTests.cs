using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Payments;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Payments;

/// <summary>OMCB-09: odoo_reconcile_bank_lines. Dry run by default; real runs drive OCA for the listed lines only.</summary>
public sealed class BankReconcileServiceTests
{
    private const string _journals = """
        [{"id": 6, "name": "Bank TND", "code": "BNK", "type": "bank", "currency_id": false, "bank_account_id": false, "default_account_id": [60, "532101 Bank"]},
         {"id": 7, "name": "Bank EUR", "code": "BNKE", "type": "bank", "currency_id": [126, "EUR"], "bank_account_id": false, "default_account_id": [61, "532400 Bank EUR"]}]
        """;

    private const string _lines = """
        [{"id": 101, "journal_id": [6, "Bank TND"], "date": "2026-03-08", "payment_ref": "COM TVA REF : 9999999999", "amount": -5.95, "is_reconciled": false, "move_id": [3141, "BNK/2026/0101"], "partner_id": false},
         {"id": 102, "journal_id": [6, "Bank TND"], "date": "2026-03-03", "payment_ref": "VIREMENT TN AUTRE BQ", "amount": 1200.5, "is_reconciled": false, "move_id": [3088, "BNK/2026/0102"], "partner_id": false},
         {"id": 103, "journal_id": [6, "Bank TND"], "date": "2026-03-04", "payment_ref": "VIREMENT TN AUTRE BQ", "amount": 100.0, "is_reconciled": true, "move_id": [3090, "BNK/2026/0103"], "partner_id": false}]
        """;

    private const string _payments = """
        [{"id": 1, "name": "PBNK/2026/00001", "state": "in_process", "is_matched": false},
         {"id": 2, "name": "PBNK/2026/00002", "state": "paid", "is_matched": true}]
        """;

    private const string _outstanding = """
        [{"id": 900, "name": "Customer payment", "move_name": "PBNK/2026/00001", "account_id": [103, "532103 Outstanding receipts"], "amount_residual": 1200.5,
          "amount_residual_currency": 1200.5, "currency_id": [131, "TND"], "reconciled": false, "parent_state": "posted", "payment_id": [1, "PBNK/2026/00001"]}]
        """;

    private const string _liquidityOnly = """
        {"data": [{"reference": "account.move.line;1", "id": 1, "account_id": [60, "532101 Bank"], "amount": -5.95, "debit": 0, "credit": 5.95, "kind": "liquidity",
                   "currency_id": 131, "line_currency_id": 131, "currency_amount": -5.95}],
         "counterparts": [], "reconcile_auxiliary_id": 2, "can_reconcile": false}
        """;

    private sealed class LineState
    {
        public bool Written { get; set; }

        public bool Reconciled { get; set; }
    }

    private static StubHttpHandler Odoo(bool ocaInstalled = true, string outstanding = _outstanding, bool leaveSuspense = false)
    {
        var state = new LineState();
        return new((request, _) =>
        {
            var body = request.Body ?? string.Empty;
            var response = request.Uri.AbsolutePath switch
            {
                "/json/2/ir.module.module/search_read" => ocaInstalled ? """[{"id": 3, "name": "account_reconcile_oca", "state": "installed"}]""" : "[]",
                "/json/2/res.company/search_read" => """[{"id": 1, "currency_id": [131, "TND"], "transfer_account_id": [58, "581000 Virements internes"]}]""",
                "/json/2/account.journal/search_read" => _journals,
                "/json/2/account.bank.statement.line/search_read" when body.Contains("reconcile_data_info", StringComparison.Ordinal) => State(state, leaveSuspense),
                "/json/2/account.bank.statement.line/search_read" => _lines,
                "/json/2/account.bank.statement.line/write" => Mark(() => state.Written = true),
                "/json/2/account.bank.statement.line/reconcile_bank_line" => Mark(() => state.Reconciled = true),
                "/json/2/account.payment/search_read" => _payments,
                "/json/2/account.move.line/search_read" => outstanding,
                "/json/2/account.account/search_read" when body.Contains("\"627800\"", StringComparison.Ordinal) => """[{"id": 316, "code": "627800", "name": "Other fees"}]""",
                "/json/2/account.account/search_read" when body.Contains("\"436660\"", StringComparison.Ordinal) => """[{"id": 196, "code": "436660", "name": "VAT on services"}]""",
                "/json/2/account.account/search_read" when body.Contains("[\"id\",\"=\",58]", StringComparison.Ordinal) => """[{"id": 58, "code": "581000", "name": "Virements internes"}]""",
                _ => "true",
            };
            return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, response));
        });
    }

    private static string Mark(Action action)
    {
        action();
        return "true";
    }

    /// <summary>The fee line before the write (liquidity only), after it (balanced), after reconcile_bank_line (reconciled).</summary>
    private static string State(LineState state, bool leaveSuspense)
    {
        var info = state.Written
            ? leaveSuspense
                ? """{"data": [{"kind": "liquidity", "amount": -5.95}, {"kind": "other", "amount": 5.5}, {"kind": "suspense", "amount": 0.45}], "can_reconcile": false}"""
                : """{"data": [{"kind": "liquidity", "amount": -5.95}, {"kind": "other", "amount": 5.0}, {"kind": "other", "amount": 0.95}], "can_reconcile": true}"""
            : _liquidityOnly;
        var canReconcile = state.Written && !leaveSuspense ? "true" : "false";
        return $$"""[{"id": 101, "reconcile_data_info": {{info}}, "can_reconcile": {{canReconcile}}, "is_reconciled": {{(state.Reconciled ? "true" : "false")}}}]""";
    }

    private static readonly ReconcileItem _fee = new(101, new ReconcileTarget(Account: "627800"), new WriteOff("436660", 0.950m, "TVA sur commission"));
    private static readonly ReconcileItem _payment = new(102, new ReconcileTarget(PaymentIds: [1]));

    private static BankReconcileService Service(StubHttpHandler odoo) =>
        new(TestOdoo.Client(odoo), new FixedTimeProvider(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero)));

    private static IEnumerable<string> Methods(StubHttpHandler odoo) =>
        odoo.Requests.Select(r => r.Uri.AbsolutePath.Replace("/json/2/", string.Empty, StringComparison.Ordinal));

    private static bool Wrote(StubHttpHandler odoo) =>
        Methods(odoo).Any(m => m.EndsWith("/write", StringComparison.Ordinal) || m.EndsWith("/add_multiple_lines", StringComparison.Ordinal)
            || m.EndsWith("/reconcile_bank_line", StringComparison.Ordinal) || m.EndsWith("/message_post", StringComparison.Ordinal));

    [Fact]
    public async Task DryRun_CommissionWithVat_ShowsTheExactJournalItemsAndWritesNothing()
    {
        var odoo = Odoo();

        var result = await Service(odoo).ReconcileAsync([_fee], dryRun: true, CancellationToken.None);

        new { result.DryRun, Line = result.Lines.Single(), Wrote = Wrote(odoo) }.Should().BeEquivalentTo(new
        {
            DryRun = true,
            Line = new
            {
                LineId = 101,
                Status = "ready",
                Items = new[]
                {
                    new PlannedJournalItem("627800 Other fees", "5.000", "0.000", "TND", "COM TVA REF : 9999999999", null),
                    new PlannedJournalItem("436660 VAT on services", "0.950", "0.000", "TND", "TVA sur commission", null),
                },
            },
            Wrote = false,
        }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public async Task DryRun_Payment_MatchesItsOutstandingItem()
    {
        var result = await Service(Odoo()).ReconcileAsync([_payment], dryRun: true, CancellationToken.None);

        result.Lines.Single().Items.Should().Equal(
            new PlannedJournalItem("532103 Outstanding receipts", "0.000", "1200.500", "TND", "VIREMENT TN AUTRE BQ", "PBNK/2026/00001 (item 900)"));
    }

    [Fact]
    public async Task DryRunIsTheDefault_OfTheTool()
    {
        var parameter = typeof(PaymentTools).GetMethod(nameof(PaymentTools.ReconcileBankLinesAsync))!.GetParameters().Single(p => p.Name == "dryRun");

        parameter.DefaultValue.Should().Be(true);
    }

    [Theory]
    [InlineData(103, null, "the line is already reconciled")]
    [InlineData(102, 2, "payment PBNK/2026/00002 is already matched to a bank line")]
    [InlineData(555, null, "no bank statement line 555")]
    public async Task Refuses_ReconciledLinesAndMatchedPayments(int lineId, int? paymentId, string reason)
    {
        var item = new ReconcileItem(lineId, new ReconcileTarget(PaymentIds: [paymentId ?? 1]));

        var result = await Service(Odoo()).ReconcileAsync([item], dryRun: true, CancellationToken.None);

        result.Lines.Single().Should().BeEquivalentTo(new { Status = "refused", Reason = reason }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public async Task Refuses_TotalsThatDoNotBalance()
    {
        var item = new ReconcileItem(101, new ReconcileTarget(MoveLineIds: [900]));

        var result = await Service(Odoo(outstanding: _outstanding.Replace("1200.5", "-5.5", StringComparison.Ordinal))).ReconcileAsync([item], dryRun: true, CancellationToken.None);

        result.Lines.Single().Reason.Should().Be("totals don't balance: the line is -5.950 TND and its targets leave 0.450; add a writeOff of 0.450 or choose other targets");
    }

    [Fact]
    public async Task Refuses_AWriteOffThatIsNotTheDifference()
    {
        var item = new ReconcileItem(102, new ReconcileTarget(PaymentIds: [1]), new WriteOff("436660", 1m));

        var result = await Service(Odoo()).ReconcileAsync([item], dryRun: true, CancellationToken.None);

        result.Lines.Single().Reason.Should().Be("totals don't balance: the difference is 0.000 TND, not the write-off's 1.000");
    }

    [Fact]
    public async Task RealRun_OneInvalidItem_ReconcilesNothing()
    {
        var odoo = Odoo();

        var result = await Service(odoo).ReconcileAsync([_fee, new ReconcileItem(103, new ReconcileTarget(Account: "627800"))], dryRun: false, CancellationToken.None);

        new { result.Message, Wrote = Wrote(odoo) }.Should().Be(new { Message = "1 of 2 items refused; nothing was reconciled (all items must be valid)", Wrote = false });
    }

    [Fact]
    public async Task RealRun_WritesTheEntriesChecksOdoosBalanceReconcilesAndNotesIt()
    {
        var odoo = Odoo();

        var result = await Service(odoo).ReconcileAsync([_fee], dryRun: false, CancellationToken.None);

        new { Status = result.Lines.Single().Status, Calls = Methods(odoo).Where(m => !m.EndsWith("search_read", StringComparison.Ordinal)) }.Should().BeEquivalentTo(new
        {
            Status = "reconciled",
            Calls = new[] { "account.bank.statement.line/write", "account.bank.statement.line/reconcile_bank_line", "account.move/message_post" },
        }, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task RealRun_TheWrittenDataBalancesInOcasShape()
    {
        var odoo = Odoo();

        await Service(odoo).ReconcileAsync([_fee], dryRun: false, CancellationToken.None);

        var info = JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/write", StringComparison.Ordinal)).Body!)
            .RootElement.GetProperty("vals").GetProperty("reconcile_data_info");
        var data = info.GetProperty("data").EnumerateArray().ToList();
        new
        {
            Kinds = data.Select(d => d.GetProperty("kind").GetString()),
            Accounts = data.Skip(1).Select(d => d.GetProperty("account_id")[0].GetInt32()),
            Sum = data.Sum(d => d.GetProperty("amount").GetDecimal()),
            CanReconcile = info.GetProperty("can_reconcile").GetBoolean(),
        }.Should().BeEquivalentTo(new { Kinds = new[] { "liquidity", "other", "other" }, Accounts = new[] { 316, 196 }, Sum = 0m, CanReconcile = true });
    }

    [Fact]
    public async Task RealRun_Payment_AddsItsOutstandingItemThroughOca()
    {
        var odoo = Odoo();

        await Service(odoo).ReconcileAsync([_payment], dryRun: false, CancellationToken.None);

        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/add_multiple_lines", StringComparison.Ordinal)).Body!).RootElement.GetRawText()
            .Should().Be("""{"ids":[102],"domain":[["id","in",[900]]]}""");
    }

    [Fact]
    public async Task RealRun_OdooLeavesADifference_CleansUpAndDoesNotReconcile()
    {
        var odoo = Odoo(leaveSuspense: true);

        var result = await Service(odoo).ReconcileAsync([_fee], dryRun: false, CancellationToken.None);

        new { result.Lines.Single().Status, Cleaned = Methods(odoo).Contains("account.bank.statement.line/clean_reconcile"), Reconciled = Methods(odoo).Contains("account.bank.statement.line/reconcile_bank_line") }
            .Should().Be(new { Status = "failed", Cleaned = true, Reconciled = false });
    }

    [Fact]
    public async Task OcaNotInstalled_IsRefused()
    {
        await FluentActions.Awaiting(() => Service(Odoo(ocaInstalled: false)).ReconcileAsync([_fee], dryRun: true, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("account_reconcile_oca is not installed*");
    }

    [Fact]
    public async Task TheSameLineTwice_IsRefused()
    {
        await FluentActions.Awaiting(() => Service(Odoo()).ReconcileAsync([_fee, _fee], dryRun: true, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("A bank line appears twice*");
    }

    [Fact]
    public async Task TwoTargets_AreRefused()
    {
        var item = new ReconcileItem(101, new ReconcileTarget(PaymentIds: [1], Account: "627800"));

        var result = await Service(Odoo()).ReconcileAsync([item], dryRun: true, CancellationToken.None);

        result.Lines.Single().Reason.Should().Be("give exactly one target: paymentIds, moveLineIds, account or internalLineId");
    }
}
