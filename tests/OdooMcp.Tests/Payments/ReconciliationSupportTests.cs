using System.Net;
using System.Text.Json;
using OdooMcp.Payments;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Payments;

/// <summary>OMCB-09: the configuration, label reading, journal lookup, import changes and read tools. Figures are invented.</summary>
public sealed class ReconciliationSupportTests
{
    // ---- Configuration (ODOO_MCP_RECONCILIATION_CONFIG)

    [Fact]
    public void Load_NothingConfigured_RunsWithTheDefaults()
    {
        var (config, errors) = ReconciliationConfig.Load(null);

        new { config!.Profile.Name, config.Merchants.Count, config.TaxPaymentAccount, Errors = errors }.Should().BeEquivalentTo(new
        {
            Name = "none",
            Count = 0,
            TaxPaymentAccount = Array.Empty<string>(),
            Errors = Array.Empty<string>(),
        });
    }

    [Fact]
    public void Load_InlineJson_ReadsProfileCardsAccountsMerchantsAndTolerances()
    {
        var (config, _) = ReconciliationConfig.Load("""
            { // comments are allowed
              "bankProfile": "NONE", "cardJournals": ["CARD"], "accounts": { "writeOff": ["658000"] },
              "merchants": [{ "pattern": "^EXAMPLE CLOUD", "partner": "Example Cloud Ltd" }], "tolerances": { "paymentWindowDays": 5 } }
            """);

        new
        {
            config!.Profile.Name,
            config.CardJournals,
            config.WriteOffAccount,
            Partner = config.PartnerOfMerchant("EXAMPLE CLOUD INC"),
            config.PaymentWindowDays,
            config.BankFeeAccount,
        }.Should().BeEquivalentTo(new
        {
            Name = "none",
            CardJournals = new[] { "CARD" },
            WriteOffAccount = new[] { "658000" },
            Partner = "Example Cloud Ltd",
            PaymentWindowDays = 5,
            BankFeeAccount = new[] { "627%" },
        });
    }

    [Fact]
    public void Load_AFilePath_ReadsTheFile()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, """{ "cardJournals": ["CARD"] }""");
        try
        {
            ReconciliationConfig.Load(path).Config!.CardJournals.Should().Equal("CARD");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("""{ "bankProfile": "NOPE" }""", "ODOO_MCP_RECONCILIATION_CONFIG: unknown bankProfile 'NOPE' (known: none)")]
    [InlineData("""{ "merchants": [{ "pattern": "([", "partner": "X" }] }""", "ODOO_MCP_RECONCILIATION_CONFIG: invalid configuration:*")]
    [InlineData("""{ "bankProfile": """, "ODOO_MCP_RECONCILIATION_CONFIG: invalid configuration:*")]
    [InlineData("does-not-exist.json", "ODOO_MCP_RECONCILIATION_CONFIG: cannot read 'does-not-exist.json'*")]
    public void Load_Invalid_ReportsWhyAndGivesNoConfig(string value, string error)
    {
        var (config, errors) = ReconciliationConfig.Load(value);

        config.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Match(error);
    }

    [Fact]
    public void RoleOf_CardsFromTheConfiguration_LocalOrForeignFromTheCurrency()
    {
        var config = ReconciliationConfig.Default with { CardJournals = ["CARD"] };

        new[] { config.RoleOf("CARD", "TND", "TND"), config.RoleOf("BNK", "TND", "TND"), config.RoleOf("BNKE", "EUR", "TND") }
            .Should().Equal(JournalRole.Card, JournalRole.BankLocal, JournalRole.BankForeign);
    }

    // ---- Labels (sample profile)

    [Theory]
    [InlineData(@"FT26000000000001\TN1", "FT26000000000001")]
    [InlineData(@"ft2600 0000000001\trt", "FT26000000000001")]
    [InlineData("12345678", "12345678")]
    [InlineData("  ", null)]
    public void NormalizeReference_DropsSpacesCaseAndTheBankSuffix(string reference, string? expected)
    {
        BankLabels.NormalizeReference(reference, SampleBankProfile.Profile).Should().Be(expected);
    }

    [Theory]
    [InlineData("12345678", "FT26000012345678", true)]
    [InlineData("1234567", "FT26000001234567", false)]
    [InlineData("12345678", "12345679", false)]
    public void SameOperation_EqualOrTheLongerEndsWithAnEightCharacterReference(string a, string b, bool expected)
    {
        BankLabels.SameOperation(a, b).Should().Be(expected);
    }

    [Fact]
    public void ParseCardPayment_ReadsCurrencyAmountDateMerchantAndOperation()
    {
        BankLabels.ParseCardPayment("REGLEMENT PAR CARTE BANCAIRE USD 18.9 LE 20 01 2026 : EXAMPLE#G100 : 6600000001", SampleBankProfile.Profile)
            .Should().Be(new CardPayment("USD", 18.9m, new DateOnly(2026, 1, 20), "EXAMPLE#G100", "6600000001"));
    }

    [Fact]
    public void ParseCardPayment_WithoutAProfilePattern_IsNull()
    {
        BankLabels.ParseCardPayment("REGLEMENT PAR CARTE BANCAIRE USD 18.9 LE 20 01 2026 : EXAMPLE : 1", BankProfile.None).Should().BeNull();
    }

    // ---- Journals: a RIB finds the journal whose IBAN ends with it

    private const string _journals = """
        [{"id": 6, "name": "Bank TND", "code": "BNK", "type": "bank", "currency_id": false, "bank_account_id": [3, "TN59 1234 5678 9012 3456 7890"], "default_account_id": [60, "Bank"]},
         {"id": 7, "name": "Bank EUR", "code": "BNKE", "type": "bank", "currency_id": [126, "EUR"], "bank_account_id": false, "default_account_id": [61, "Bank EUR"]}]
        """;

    [Fact]
    public async Task FindJournal_ByRib_MatchesTheEndOfTheIban()
    {
        var odoo = StubHttpHandler.Routes(new Dictionary<string, string>
        {
            ["/json/2/account.journal/search_read"] = _journals,
            ["/json/2/res.company/search_read"] = """[{"id": 1, "currency_id": [131, "TND"]}]""",
        });

        var journal = await new BankJournals(TestOdoo.Client(odoo)).FindAsync("12 345 67890 12 34567 8 90", CancellationToken.None);

        journal.Code.Should().Be("BNK");
    }

    // ---- Import: identical lines, hints, continuity

    private static StubHttpHandler ImportOdoo(string existing = "[]", string partners = "[]") => new((request, _) =>
    {
        var body = request.Body ?? string.Empty;
        var response = request.Uri.AbsolutePath switch
        {
            "/json/2/account.journal/search_read" => _journals,
            "/json/2/res.company/search_read" => """[{"id": 1, "currency_id": [131, "TND"]}]""",
            "/json/2/res.currency/search_read" => """[{"id": 131, "name": "TND", "decimal_places": 3}]""",
            "/json/2/res.partner/search_read" => partners,
            "/json/2/account.bank.statement.line/search_read" => existing,
            "/json/2/account.bank.statement/create" => "[12]",
            "/json/2/account.bank.statement/search_read" => """
                [{"id": 11, "name": "Bank TND 09/2026", "journal_id": [6, "Bank TND"], "balance_start": 7000.0, "balance_end_real": 8000.0},
                 {"id": 12, "name": "Bank TND 10/2026", "journal_id": [6, "Bank TND"], "balance_start": 8000.0, "balance_end_real": 8100.0}]
                """,
            "/json/2/account.bank.statement.line/formatted_read_group" when body.Contains("statement_id", StringComparison.Ordinal) => """
                [{"statement_id": [11, "x"], "date:min": "2026-09-01", "date:max": "2026-09-30", "__count": 4},
                 {"statement_id": [12, "y"], "date:min": "2026-10-01", "date:max": "2026-10-02", "__count": 2}]
                """,
            _ => "[]",
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, response));
    });

    private static readonly StatementLineInput _twin = new(new DateOnly(2026, 10, 1), "RETRAIT DAB", "R1", null, -50.000m);

    private static StatementImport TwoIdenticalLines() =>
        new("BNK", [_twin, _twin with { Date = new DateOnly(2026, 10, 2), Amount = 150.000m, Label = "VIREMENT RECU", Reference = "R2" }, _twin], 8000.000m, 7950.000m + 100.000m);

    private static JsonElement CreatedLines(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.bank.statement/create").Body!).RootElement
            .GetProperty("vals_list")[0].GetProperty("line_ids").Clone();

    [Fact]
    public async Task Import_TwoIdenticalLinesInOneStatement_AreBothImported()
    {
        var odoo = ImportOdoo();

        var result = await new StatementImportService(TestOdoo.Client(odoo)).ImportAsync(TwoIdenticalLines(), CancellationToken.None);

        new { result.Created, result.AlreadyImported }.Should().Be(new { Created = 3, AlreadyImported = 0 });
    }

    [Fact]
    public async Task Import_OneOfTwoIdenticalLinesAlreadyThere_AddsTheOther()
    {
        const string existing = """[{"id": 1, "date": "2026-10-01", "amount": -50.0, "ref": "R1", "payment_ref": "RETRAIT DAB"}]""";
        var odoo = ImportOdoo(existing);

        var result = await new StatementImportService(TestOdoo.Client(odoo)).ImportAsync(TwoIdenticalLines(), CancellationToken.None);

        new { result.Created, result.AlreadyImported }.Should().Be(new { Created = 2, AlreadyImported = 1 });
    }

    [Fact]
    public async Task Import_PartnerHintAndNarration_AreKeptWithoutChangingTheLabel()
    {
        var odoo = ImportOdoo(partners: """[{"id": 44, "name": "Example Cloud Ltd"}]""");
        var line = new StatementLineInput(new DateOnly(2026, 10, 1), "ACHAT TPE A L ETRANGE", "R9", null, -80.000m, "Example Cloud Ltd", "receipt EC-001");

        await new StatementImportService(TestOdoo.Client(odoo)).ImportAsync(new StatementImport("BNK", [line], null, null), CancellationToken.None);

        CreatedLines(odoo)[0][2].GetRawText().Should().Be(
            """{"journal_id":6,"date":"2026-10-01","payment_ref":"ACHAT TPE A L ETRANGE","ref":"R9","amount":-80.000,"partner_name":"Example Cloud Ltd","partner_id":44,"narration":"receipt EC-001"}""");
    }

    [Fact]
    public async Task Import_ReportsContinuityWithThePreviousStatement()
    {
        var result = await new StatementImportService(TestOdoo.Client(ImportOdoo())).ImportAsync(TwoIdenticalLines(), CancellationToken.None);

        result.Continuity.Should().Be("continuous: Bank TND 09/2026 closed at 8000.000, this statement opens at 8000.000");
    }

    // ---- Read tools

    [Fact]
    public async Task StatementStatus_ReportsBalanceBreaksAndMissingMonths()
    {
        var odoo = new StubHttpHandler((request, _) => Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, request.Uri.AbsolutePath switch
        {
            "/json/2/account.journal/search_read" => _journals,
            "/json/2/res.company/search_read" => """[{"id": 1, "currency_id": [131, "TND"]}]""",
            "/json/2/account.bank.statement/search_read" => """
                [{"id": 11, "name": "S-07", "journal_id": [6, "Bank TND"], "balance_start": 100.0, "balance_end_real": 200.0},
                 {"id": 12, "name": "S-09", "journal_id": [6, "Bank TND"], "balance_start": 210.0, "balance_end_real": 300.0}]
                """,
            "/json/2/account.bank.statement.line/formatted_read_group" when request.Body!.Contains("statement_id", StringComparison.Ordinal) => """
                [{"statement_id": [11, "S-07"], "date:min": "2026-07-01", "date:max": "2026-07-31", "__count": 5},
                 {"statement_id": [12, "S-09"], "date:min": "2026-09-01", "date:max": "2026-09-30", "__count": 6}]
                """,
            "/json/2/account.bank.statement.line/formatted_read_group" => """[{"journal_id": [6, "Bank TND"], "__count": 3}]""",
            _ => "[]",
        })));

        var status = (await new BankQueryService(TestOdoo.Client(odoo)).StatementStatusAsync(CancellationToken.None)).Journals[0];

        new { status.Gaps, status.LastLineDate, status.Unreconciled }.Should().BeEquivalentTo(new
        {
            Gaps = new[] { "S-07 closes at 200.000 TND, S-09 opens at 210.000 TND", "no statement between 08/2026 and 08/2026" },
            LastLineDate = "2026-09-30",
            Unreconciled = 3,
        });
    }

    [Fact]
    public async Task SearchBankLines_FiltersByTextAndAmountOfEitherSign()
    {
        var odoo = new StubHttpHandler((request, _) => Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, request.Uri.AbsolutePath switch
        {
            "/json/2/account.journal/search_read" => _journals,
            "/json/2/res.company/search_read" => """[{"id": 1, "currency_id": [131, "TND"]}]""",
            "/json/2/account.bank.statement.line/search_count" => "1",
            "/json/2/account.bank.statement.line/search_read" => """
                [{"id": 5, "journal_id": [6, "Bank TND"], "date": "2026-10-01", "payment_ref": "REGLEMENT PAR CB", "ref": "R5", "amount": -42.5, "partner_id": false, "is_reconciled": false, "statement_id": [12, "S"]}]
                """,
            _ => "[]",
        })));

        var result = await new BankQueryService(TestOdoo.Client(odoo)).SearchLinesAsync(new BankLineSearch(Text: "cb", Amount: 42.5m, Reconciled: false), CancellationToken.None);

        new
        {
            Domain = JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("search_read", StringComparison.Ordinal) && r.Uri.AbsolutePath.Contains("statement.line", StringComparison.Ordinal)).Body!)
                .RootElement.GetProperty("domain").GetRawText(),
            result.Total,
            Line = result.Lines.Single(),
        }.Should().BeEquivalentTo(new
        {
            Domain = """[["journal_id","in",[6,7]],"|",["payment_ref","ilike","cb"],["ref","ilike","cb"],"|",["amount","=",42.5],["amount","=",-42.5],["is_reconciled","=",false]]""",
            Total = 1,
            Line = new BankLineSummary(5, "Bank TND", "2026-10-01", "REGLEMENT PAR CB", "R5", "-42.500", null, false, "S"),
        });
    }

    [Fact]
    public async Task SearchPayments_ShowsWhetherMatchedAndTheDocumentsPaid()
    {
        var odoo = new StubHttpHandler((request, _) => Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, request.Uri.AbsolutePath switch
        {
            "/json/2/account.payment/search_count" => "1",
            "/json/2/account.payment/search_read" => """
                [{"id": 3, "name": "PBNK/2026/00003", "date": "2026-10-01", "journal_id": [6, "Bank TND"], "payment_type": "outbound", "amount": 42.5, "currency_id": [131, "TND"],
                  "memo": "F-9", "partner_id": [9, "Partner 9"], "state": "in_process", "is_matched": false, "reconciled_invoice_ids": [], "reconciled_bill_ids": [70]}]
                """,
            "/json/2/account.move/search_read" => """[{"id": 70, "name": "BILL/2026/10/0001"}]""",
            _ => "[]",
        })));

        var result = await new BankQueryService(TestOdoo.Client(odoo)).SearchPaymentsAsync(new PaymentSearch(Matched: false), CancellationToken.None);

        result.Payments.Single().Should().BeEquivalentTo(new { Name = "PBNK/2026/00003", Matched = false, Amount = "42.500", Documents = new[] { "BILL/2026/10/0001" } },
            o => o.ExcludingMissingMembers());
    }
}
