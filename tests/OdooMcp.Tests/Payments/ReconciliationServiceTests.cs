using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Payments;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Payments;

/// <summary>OMCB-07/09: gathering unreconciled lines, unmatched payments and open items from Odoo, read-only.</summary>
public sealed class ReconciliationServiceTests
{
    private const string _journals = """
        [{"id": 6, "name": "Bank TND", "code": "BNK", "type": "bank", "currency_id": false, "bank_account_id": false, "default_account_id": [60, "Bank"]},
         {"id": 7, "name": "Bank EUR", "code": "BNKE", "type": "bank", "currency_id": [126, "EUR"], "bank_account_id": false, "default_account_id": [61, "FX"]},
         {"id": 9, "name": "Cash", "code": "CSH", "type": "cash", "currency_id": false, "bank_account_id": false, "default_account_id": [63, "Cash"]}]
        """;

    // Invented: two card debits each covered by a registered payment, an FX deal, a fee, a cash withdrawal.
    private const string _lines = """
        [{"id": 1, "journal_id": [6, "Bank TND"], "date": "2026-03-05", "payment_ref": "VENTE NEGOCIEE", "ref": "50000009", "amount": 3390.0, "partner_id": false, "narration": false},
         {"id": 2, "journal_id": [7, "Bank EUR"], "date": "2026-03-05", "payment_ref": "ACHAT NEGOCIE", "ref": "50000009", "amount": -1000.0, "partner_id": false, "narration": false},
         {"id": 3, "journal_id": [6, "Bank TND"], "date": "2026-03-11", "payment_ref": "REGLEMENT PAR CB", "ref": "11110002", "amount": -250.25, "partner_id": false, "narration": false},
         {"id": 4, "journal_id": [6, "Bank TND"], "date": "2026-03-25", "payment_ref": "REGLEMENT PAR CB", "ref": "11110003", "amount": -250.25, "partner_id": false, "narration": false},
         {"id": 5, "journal_id": [6, "Bank TND"], "date": "2026-10-30", "payment_ref": "FRAIS DE TENUE DE COMPTE", "ref": "C1", "amount": -7.0, "partner_id": false, "narration": false},
         {"id": 6, "journal_id": [6, "Bank TND"], "date": "2026-10-12", "payment_ref": "RETRAIT DAB : L1", "ref": "FT2", "amount": -200.0, "partner_id": false, "narration": false}]
        """;

    private const string _openMoves = """
        [{"id": 40, "name": "BILL/2026/03/0001", "move_type": "in_invoice", "commercial_partner_id": [21, "Supplier B"], "currency_id": [131, "TND"], "amount_residual": 250.25, "amount_total": 250.25, "invoice_date": "2026-03-05"}]
        """;

    private const string _payments = """
        [{"id": 914, "name": "PBNK/2026/00014", "payment_type": "outbound", "partner_id": [21, "Supplier B"], "amount": 250.25, "currency_id": [131, "TND"], "date": "2026-03-10", "memo": "F-001", "journal_id": [6, "Bank TND"], "reconciled_invoice_ids": [], "reconciled_bill_ids": [41]},
         {"id": 913, "name": "PBNK/2026/00013", "payment_type": "outbound", "partner_id": [21, "Supplier B"], "amount": 250.25, "currency_id": [131, "TND"], "date": "2026-03-24", "memo": "F-002", "journal_id": [6, "Bank TND"], "reconciled_invoice_ids": [], "reconciled_bill_ids": [42]}]
        """;

    private static StubHttpHandler Odoo(string lines = _lines, bool ocaInstalled = true) => new((request, _) =>
    {
        var body = request.Body ?? string.Empty;
        var response = request.Uri.AbsolutePath switch
        {
            "/json/2/account.journal/search_read" => _journals,
            "/json/2/res.company/search_read" => """[{"id": 1, "currency_id": [131, "TND"], "income_currency_exchange_account_id": false, "expense_currency_exchange_account_id": false}]""",
            "/json/2/account.bank.statement.line/search_read" => lines,
            "/json/2/account.move/search_read" when body.Contains("payment_state", StringComparison.Ordinal) && body.Contains("not_paid", StringComparison.Ordinal) => _openMoves,
            "/json/2/account.move/search_read" when body.Contains("\"id\",\"in\"", StringComparison.Ordinal) =>
                """[{"id": 41, "name": "BILL/2026/03/0002", "ref": "F-001"}, {"id": 42, "name": "BILL/2026/03/0003", "ref": "F-002"}]""",
            "/json/2/account.move.line/search_read" => """[{"id": 400, "move_id": [40, "BILL/2026/03/0001"]}]""",
            "/json/2/account.payment/search_read" => _payments,
            "/json/2/ir.module.module/search_read" => ocaInstalled ? """[{"id": 3, "name": "account_reconcile_oca", "state": "installed"}]""" : "[]",
            "/json/2/res.currency.rate/search_read" => """[{"id": 1, "name": "2026-03-01", "inverse_company_rate": 3.40, "rate": 0.2941}]""",
            "/json/2/account.account/search_read" when body.Contains("\"627800\"", StringComparison.Ordinal) => """[{"id": 316, "code": "627800", "name": "Other fees and commissions on services"}]""",
            "/json/2/account.account/search_read" when body.Contains("\"541100\"", StringComparison.Ordinal) => """[{"id": 541, "code": "541100", "name": "Cash"}]""",
            _ => "[]",
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, response));
    });

    private static readonly ReconciliationConfig _config = ReconciliationConfig.Default with
    {
        Profile = SampleBankProfile.Profile,
        BankFeeAccount = ["627800"],
        CashAccount = ["541100"],
    };

    private static ReconciliationService Service(StubHttpHandler odoo) => new(TestOdoo.Client(odoo), _config);

    private static Task<ReconciliationProposals> Propose(StubHttpHandler odoo, ProposalQuery? query = null) =>
        Service(odoo).ProposeAsync(query ?? new ProposalQuery(), CancellationToken.None);

    [Fact]
    public async Task ProposeAsync_ListsEveryUnreconciledLineWithAProposal()
    {
        var result = await Propose(Odoo());

        result.Proposals!.Select(p => (p.LineId, p.Kind, p.Target)).Should().Equal(
            (1, "internal_transfer", "line 2 on Bank EUR"),
            (2, "internal_transfer", "line 1 on Bank TND"),
            (3, "payment", "PBNK/2026/00014 (Supplier B)"),
            (4, "payment", "PBNK/2026/00013 (Supplier B)"),
            (5, "bank_fee", "627800 Other fees and commissions on services"),
            (6, "cash_withdrawal", "541100 Cash"));
    }

    [Fact]
    public async Task ProposeAsync_PaymentAlreadyRegistered_NeverProposesTheOpenBill()
    {
        // Accepting the bill would pay it twice.
        var result = await Propose(Odoo());

        result.Proposals!.Where(p => p.LineId is 3 or 4).Should().OnlyContain(p => p.Kind == "payment" && p.Confidence == "high"
            && !p.Alternatives.Contains("BILL/2026/03/0001"));
    }

    [Fact]
    public async Task ProposeAsync_PaymentCandidates_AreThePostedPaymentsNotYetMatchedToABankLine()
    {
        var odoo = Odoo();

        await Propose(odoo);

        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.payment/search_read").Body!)
            .RootElement.GetProperty("domain").GetRawText().Should().Be("""[["state","not in",["draft","canceled","rejected"]],["is_matched","=",false]]""");
    }

    [Fact]
    public async Task ProposeAsync_OneJournal_StillFindsTheCounterpartOnAnotherJournal()
    {
        // Filtering on one journal must not hide the counterpart on another.
        var result = await Propose(Odoo(), new ProposalQuery(Journal: "BNKE"));

        result.Proposals!.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { LineId = 2, Kind = "internal_transfer", Confidence = "high", Target = "line 1 on Bank TND" }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public async Task ProposeAsync_ReadsTheUnreconciledLinesOfEveryBankJournal()
    {
        var odoo = Odoo();

        await Propose(odoo, new ProposalQuery(Journal: "BNKE"));

        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.bank.statement.line/search_read").Body!)
            .RootElement.GetProperty("domain").GetRawText().Should().Be("""[["is_reconciled","=",false],["journal_id","in",[6,7]]]""");
    }

    [Fact]
    public async Task ProposeAsync_Filters_KindConfidenceDatesAndPaging()
    {
        var result = await Propose(Odoo(), new ProposalQuery(DateFrom: new DateOnly(2026, 3, 10), Kinds: ["payment", "bank_fee"], MinConfidence: "high", Limit: 1, Offset: 1));

        new { result.Total, result.Offset, Ids = result.Proposals!.Select(p => p.LineId) }.Should().BeEquivalentTo(new { Total = 3, Offset = 1, Ids = new[] { 4 } });
    }

    [Fact]
    public async Task ProposeAsync_SummarisesByKindAndConfidence_OverTheFilteredTotal()
    {
        var result = await Propose(Odoo(), new ProposalQuery(Limit: 1));

        new { result.Summary, result.ByConfidence }.Should().BeEquivalentTo(new
        {
            Summary = new Dictionary<string, int> { ["internal_transfer"] = 2, ["payment"] = 2, ["bank_fee"] = 1, ["cash_withdrawal"] = 1 },
            ByConfidence = new Dictionary<string, int> { ["high"] = 6 },
        });
    }

    [Fact]
    public async Task ProposeAsync_Compact_GivesOneLinePerProposal()
    {
        var result = await Propose(Odoo(), new ProposalQuery(Kinds: ["payment"], Compact: true));

        new { result.Proposals, result.Lines }.Should().BeEquivalentTo(new
        {
            Proposals = (IReadOnlyList<Proposal>?)null,
            Lines = new[]
            {
                "3 | 2026-03-11 | Bank TND | -250.250 | REGLEMENT PAR CB | payment | high | PBNK/2026/00014 (Supplier B)",
                "4 | 2026-03-25 | Bank TND | -250.250 | REGLEMENT PAR CB | payment | high | PBNK/2026/00013 (Supplier B)",
            },
        });
    }

    [Theory]
    [InlineData(0, 0, null, "limit must be between 1 and 500")]
    [InlineData(501, 0, null, "limit must be between 1 and 500")]
    [InlineData(50, -1, null, "offset cannot be negative")]
    [InlineData(50, 0, "sure", "minConfidence must be one of high, medium, low, none")]
    public async Task ProposeAsync_InvalidPaging_IsRefused(int limit, int offset, string? minConfidence, string message)
    {
        await FluentActions.Awaiting(() => Propose(Odoo(), new ProposalQuery(Limit: limit, Offset: offset, MinConfidence: minConfidence)))
            .Should().ThrowAsync<McpException>().WithMessage(message);
    }

    [Fact]
    public async Task ProposeAsync_WritesNothing()
    {
        var odoo = Odoo();

        await Propose(odoo);

        odoo.Requests.Select(r => r.Uri.AbsolutePath.Split('/').Last()).Should()
            .OnlyContain(method => method == "search_read" || method == "search_count" || method == "formatted_read_group");
    }

    [Fact]
    public async Task ProposeAsync_NothingToReconcile_SaysSo()
    {
        var result = await Propose(Odoo(lines: "[]"));

        result.Message.Should().Be("No unreconciled bank lines");
    }

    [Fact]
    public async Task ProposeAsync_OcaInstalled_SaysHowToApply()
    {
        var result = await Propose(Odoo());

        result.Message.Should().Be("6 unreconciled lines across every bank journal; 6 match the filters, 6 shown from 0. Nothing was reconciled. " +
            "Apply a proposal by passing its 'apply' item to odoo_reconcile_bank_lines (dry run first), or validate it in OCA's reconciliation screen (open the bank journal → Reconcile).");
    }

    [Fact]
    public async Task ProposeAsync_OcaMissing_SaysCommunityHasNoReconciliationScreen()
    {
        var result = await Propose(Odoo(ocaInstalled: false));

        result.Message.Should().EndWith("Odoo 19 Community has no bank reconciliation screen and account_reconcile_oca is not installed on this database: " +
            "install it (docker/odoo/README.md) to validate these matches; odoo_reconcile_bank_lines needs it too.");
    }
}
