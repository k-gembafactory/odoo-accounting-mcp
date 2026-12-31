using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Payments;
using OdooMcp.Tests.Invoices;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Payments;

/// <summary>OMCB-06: import a bank statement. Figures are invented.</summary>
public sealed class StatementImportServiceTests
{
    private const string _tndIban = "TN5900000000000000000001";

    private const string _journals = """
        [{"id": 6, "name": "Bank TND", "code": "BNK", "type": "bank", "currency_id": false, "bank_account_id": [3, "TN5900000000000000000001"], "default_account_id": [60, "Bank"]},
         {"id": 7, "name": "Bank EUR", "code": "BEUR", "type": "bank", "currency_id": [126, "EUR"], "bank_account_id": [4, "TN5900000000000000000002"], "default_account_id": [61, "Foreign currency accounts"]},
         {"id": 8, "name": "Prepaid card", "code": "CARD", "type": "bank", "currency_id": false, "bank_account_id": [5, "1234567"], "default_account_id": [62, "Banque - Prepaid card"]},
         {"id": 9, "name": "Caisse", "code": "CAIS", "type": "cash", "currency_id": false, "bank_account_id": false}]
        """;

    private static readonly StatementLineInput[] _lines =
    [
        new(new DateOnly(2026, 10, 1), "VIREMENT RECU CLIENT ALPHA", "FT001", new DateOnly(2026, 10, 2), 2000.000m),
        new(new DateOnly(2026, 10, 6), "COMMISSION VIREMENT", "FT002", null, -20.000m),
        new(new DateOnly(2026, 10, 6), "TVA SUR COM", "FT002", null, -3.800m),
        new(new DateOnly(2026, 10, 20), "RETRAIT DAB", "FT003", null, -725.700m),
    ];

    private static StubHttpHandler Odoo(string existingLines = "[]", decimal journalBalance = 9250.5m) => new((request, _) =>
    {
        var body = request.Body ?? string.Empty;
        var response = request.Uri.AbsolutePath switch
        {
            "/json/2/account.journal/search_read" => _journals,
            "/json/2/res.company/search_read" => """[{"id": 1, "currency_id": [131, "TND"]}]""",
            "/json/2/res.currency/search_read" => InvoiceFixtures.Currencies,
            "/json/2/account.bank.statement.line/search_read" => existingLines,
            "/json/2/account.bank.statement/create" => "[12]",
            "/json/2/account.bank.statement.line/create" => "[101, 102]",
            "/json/2/account.move.line/formatted_read_group" =>
                $$"""[{"account_id": [60, "x"], "balance:sum": {{journalBalance.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "amount_currency:sum": {{journalBalance.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]""",
            _ => "[]",
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, response));
    });

    private static StatementImportService Service(StubHttpHandler odoo) => new(TestOdoo.Client(odoo));

    private static StatementImport Import(IReadOnlyList<StatementLineInput>? lines = null, decimal? opening = 8000.000m, decimal? closing = 9250.500m, string account = _tndIban) =>
        new(account, lines ?? _lines, opening, closing);

    private static JsonElement Body(StubHttpHandler odoo, string path) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == path).Body!).RootElement.Clone();

    private static bool Wrote(StubHttpHandler odoo) =>
        odoo.Requests.Any(r => r.Uri.AbsolutePath is "/json/2/account.bank.statement/create" or "/json/2/account.bank.statement.line/create");

    [Fact]
    public async Task ImportAsync_BalancedStatement_CreatesItWithEveryLineInTheIbansJournal()
    {
        var odoo = Odoo();

        await Service(odoo).ImportAsync(Import(), CancellationToken.None);

        Body(odoo, "/json/2/account.bank.statement/create").GetProperty("vals_list")[0].GetRawText().Should().Be(
            """{"name":"Bank TND 01/10/2026 – 20/10/2026","journal_id":6,"date":"2026-10-20","balance_start":8000.000,"balance_end_real":9250.500,"line_ids":[""" +
            """[0,0,{"journal_id":6,"date":"2026-10-01","payment_ref":"VIREMENT RECU CLIENT ALPHA","ref":"FT001","amount":2000.000,"transaction_details":{"value_date":"2026-10-02"}}],""" +
            """[0,0,{"journal_id":6,"date":"2026-10-06","payment_ref":"COMMISSION VIREMENT","ref":"FT002","amount":-20.000}],""" +
            """[0,0,{"journal_id":6,"date":"2026-10-06","payment_ref":"TVA SUR COM","ref":"FT002","amount":-3.800}],""" +
            """[0,0,{"journal_id":6,"date":"2026-10-20","payment_ref":"RETRAIT DAB","ref":"FT003","amount":-725.700}]]}""");
    }

    [Fact]
    public async Task ImportAsync_BalancedStatement_ReportsTheCheckAndTheJournalBalance()
    {
        var result = await Service(Odoo()).ImportAsync(Import(), CancellationToken.None);

        new { result.Journal, result.StatementId, result.Created, result.AlreadyImported, result.BalanceCheck, result.JournalBalance }.Should().BeEquivalentTo(new
        {
            Journal = "Bank TND",
            StatementId = (int?)12,
            Created = 4,
            AlreadyImported = 0,
            BalanceCheck = "passed: 8000.000 + 1250.500 = 9250.500",
            JournalBalance = "9250.500",
        });
    }

    [Fact]
    public async Task ImportAsync_LinesDoNotAddUpToTheClosingBalance_ImportsNothing()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).ImportAsync(Import(closing: 9250.600m), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage(
                "Opening 8000.000 + lines 1250.500 = 9250.500, but the closing balance is 9250.600 (difference 0.100); nothing was imported. Check the lines against the statement.");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task ImportAsync_SameStatementAgain_CreatesNothingAndSaysSo()
    {
        const string existing = """
            [{"id": 1, "date": "2026-10-01", "amount": 2000.0, "ref": "FT001", "payment_ref": "VIREMENT RECU CLIENT ALPHA"},
             {"id": 2, "date": "2026-10-06", "amount": -20.0, "ref": "FT002", "payment_ref": "COMMISSION VIREMENT"},
             {"id": 3, "date": "2026-10-06", "amount": -3.8, "ref": "FT002", "payment_ref": "TVA SUR COM"},
             {"id": 4, "date": "2026-10-20", "amount": -725.7, "ref": "FT003", "payment_ref": "RETRAIT DAB"}]
            """;
        var odoo = Odoo(existing);

        var result = await Service(odoo).ImportAsync(Import(), CancellationToken.None);

        new { result.Created, result.AlreadyImported, result.Message, Wrote = Wrote(odoo) }.Should().BeEquivalentTo(new
        {
            Created = 0,
            AlreadyImported = 4,
            Message = "All 4 lines were already imported; nothing was created",
            Wrote = false,
        });
    }

    [Fact]
    public async Task ImportAsync_SomeLinesAlreadyImported_AddsOnlyTheNewLines()
    {
        const string existing = """[{"id": 1, "date": "2026-10-01", "amount": 2000.0, "ref": "FT001", "payment_ref": "VIREMENT RECU CLIENT ALPHA"}]""";
        var odoo = Odoo(existing);

        var result = await Service(odoo).ImportAsync(Import(), CancellationToken.None);

        new { Lines = Body(odoo, "/json/2/account.bank.statement/create").GetProperty("vals_list")[0].GetProperty("line_ids").GetArrayLength(), result.AlreadyImported, result.StatementId }
            .Should().BeEquivalentTo(new { Lines = 3, AlreadyImported = 1, StatementId = (int?)12 });
    }

    [Fact]
    public async Task ImportAsync_DuplicateCheck_LooksAtThisJournalOverTheStatementsDates()
    {
        var odoo = Odoo();

        await Service(odoo).ImportAsync(Import(), CancellationToken.None);

        Body(odoo, "/json/2/account.bank.statement.line/search_read").GetProperty("domain").GetRawText().Should()
            .Be("""[["journal_id","=",6],["date",">=","2026-10-01"],["date","<=","2026-10-20"]]""");
    }

    [Fact]
    public async Task ImportAsync_UnknownAccount_IsRefusedListingTheKnownAccounts()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).ImportAsync(Import(account: "TN5999999999999999999999"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage(
                "No bank or cash journal 'TN5999999999999999999999' (available: Bank TND (TN5900000000000000000001), Bank EUR (TN5900000000000000000002), Prepaid card (1234567), Caisse)");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task ImportAsync_EuroStatement_GoesToTheEuroJournalWithTwoDecimals()
    {
        var odoo = Odoo(journalBalance: 590.48m);
        StatementLineInput[] lines = [new(new DateOnly(2026, 10, 1), "VIREMENT ETRANGER RECU", "FT010", null, 3705.00m), new(new DateOnly(2026, 10, 30), "ACHAT DEVISE", "FT011", null, -5000.00m)];

        var result = await Service(odoo).ImportAsync(new StatementImport("TN5900000000000000000002", lines, 1885.48m, 590.48m), CancellationToken.None);

        new { result.Journal, result.BalanceCheck, Journal_Id = Body(odoo, "/json/2/account.bank.statement/create").GetProperty("vals_list")[0].GetProperty("journal_id").GetInt32() }
            .Should().BeEquivalentTo(new { Journal = "Bank EUR", BalanceCheck = "passed: 1885.48 + -1295.00 = 590.48", Journal_Id = 7 });
    }

    [Fact]
    public async Task ImportAsync_CardExtractWithoutBalances_ImportsTheLinesAndSaysNoCheckWasPossible()
    {
        var odoo = Odoo(journalBalance: 397.89m);
        StatementLineInput[] lines = [new(new DateOnly(2026, 10, 1), "Achat/ AWS EMEA", "375624", null, -0.910m), new(new DateOnly(2026, 10, 11), "Achat/ ANTHROPIC* CLAUDE SUB", "491296", null, -100.000m)];

        var result = await Service(odoo).ImportAsync(new StatementImport("1234567", lines, null, null), CancellationToken.None);

        new { result.Journal, result.StatementId, result.Created, result.BalanceCheck, result.JournalBalance }.Should().BeEquivalentTo(new
        {
            Journal = "Prepaid card",
            StatementId = (int?)12,
            Created = 2,
            BalanceCheck = "not possible: no opening or closing balance given; compare the journal balance with the card's",
            JournalBalance = "397.890",
        });
    }

    [Fact]
    public async Task ImportAsync_CardExtract_GetsAStatementWhoseBalancesFollowTheJournal()
    {
        var odoo = Odoo(journalBalance: 500.000m);
        StatementLineInput[] lines = [new(new DateOnly(2026, 10, 1), "Achat/ AWS EMEA", "375624", null, -0.910m), new(new DateOnly(2026, 10, 11), "Achat/ ANTHROPIC* CLAUDE SUB", "491296", null, -100.000m)];

        await Service(odoo).ImportAsync(new StatementImport("1234567", lines, null, null), CancellationToken.None);

        var statement = Body(odoo, "/json/2/account.bank.statement/create").GetProperty("vals_list")[0];
        new { Start = statement.GetProperty("balance_start").GetDecimal(), End = statement.GetProperty("balance_end_real").GetDecimal() }
            .Should().BeEquivalentTo(new { Start = 500.000m, End = 399.090m });
    }

    [Fact]
    public async Task ImportAsync_NeverCreatesLinesOnTheirOwn()
    {
        var odoo = Odoo();

        await Service(odoo).ImportAsync(Import(opening: null, closing: null), CancellationToken.None);

        odoo.Requests.Should().NotContain(r => r.Uri.AbsolutePath == "/json/2/account.bank.statement.line/create");
    }

    [Fact]
    public async Task ImportAsync_JournalBalance_IsTheBankAccountsPostedBalance()
    {
        var odoo = Odoo();

        await Service(odoo).ImportAsync(Import(), CancellationToken.None);

        Body(odoo, "/json/2/account.move.line/formatted_read_group").GetProperty("domain").GetRawText().Should()
            .Be("""[["account_id","=",60],["parent_state","=","posted"]]""");
    }

    [Fact]
    public async Task ImportAsync_EuroJournalBalance_IsInEuro()
    {
        var odoo = Odoo(journalBalance: 590.48m);
        StatementLineInput[] lines = [new(new DateOnly(2026, 10, 1), "VIREMENT ETRANGER RECU", "FT010", null, 3705.00m), new(new DateOnly(2026, 10, 30), "ACHAT DEVISE", "FT011", null, -5000.00m)];

        await Service(odoo).ImportAsync(new StatementImport("TN5900000000000000000002", lines, 1885.48m, 590.48m), CancellationToken.None);

        Body(odoo, "/json/2/account.move.line/formatted_read_group").GetProperty("aggregates").GetRawText().Should().Be("""["amount_currency:sum"]""");
    }

    [Fact]
    public async Task ImportAsync_OnlyOneBalanceGiven_IsRefused()
    {
        var odoo = Odoo();

        await FluentActions.Awaiting(() => Service(odoo).ImportAsync(Import(closing: null), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Give both the opening and the closing balance, or neither (card extracts have none)");

        odoo.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportAsync_NoLines_IsRefused()
    {
        var act = () => Service(Odoo()).ImportAsync(Import(lines: []), CancellationToken.None);

        await act.Should().ThrowAsync<McpException>().WithMessage("A statement needs at least one line");
    }

    [Theory]
    [InlineData("", 10)]
    [InlineData("RETRAIT", 0)]
    public async Task ImportAsync_InvalidLine_IsRefused(string label, int amount)
    {
        var odoo = Odoo();
        StatementLineInput[] lines = [new(new DateOnly(2026, 10, 1), label, "FT1", null, amount)];

        await FluentActions.Awaiting(() => Service(odoo).ImportAsync(Import(lines: lines, opening: null, closing: null), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Line 1:*");

        odoo.Requests.Should().BeEmpty();
    }
}
