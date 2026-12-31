using System.Globalization;
using System.Text.RegularExpressions;
using OdooMcp.Payments;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Payments;

/// <summary>
/// OMCB-09: the matching rules with the sample bank profile. Figures, partners, references and
/// journals are invented; a company's real cases belong in the gitignored Local suite.
/// </summary>
public sealed class ReconciliationRulesTests
{
    private static readonly ReconciliationConfig _config = ReconciliationConfig.Default with
    {
        Profile = SampleBankProfile.Profile,
        CardJournals = ["CARD"],
        Merchants = [new MerchantAlias(new Regex("^EXAMPLE CLOUD\\b", RegexOptions.IgnoreCase), "Example Cloud Ltd")],
    };

    private static readonly ProposalAccounts _accounts = new(
        Interest: new LedgerAccount(651, "651100", "Interest"),
        Cash: new LedgerAccount(541, "541100", "Cash"),
        CustomerWithholding: new LedgerAccount(434, "434100", "Customer withholding"),
        SupplierWithholding: new LedgerAccount(435, "435300", "Supplier withholding"),
        WriteOff: new LedgerAccount(658, "658000", "Other expenses"),
        FxLoss: new LedgerAccount(655, "655000", "Exchange losses"),
        FxGain: new LedgerAccount(756, "756000", "Exchange gains"));

    private static ProposalContext Context(IReadOnlyList<PaymentCandidate>? payments = null, IReadOnlyList<OpenItem>? items = null, IReadOnlyList<ForeignBill>? bills = null) =>
        new(new LedgerAccount(627, "627800", "Bank fees"), new LedgerAccount(436, "436660", "Deductible VAT"), "Cash", items ?? [])
        {
            Payments = payments ?? [],
            ForeignBills = bills ?? [],
            Accounts = _accounts,
            CompanyCurrency = "TND",
            Rates = new Dictionary<string, IReadOnlyDictionary<DateOnly, decimal>>
            {
                ["EUR"] = new Dictionary<DateOnly, decimal> { [Day("2026-03-01")] = 3.4000m },
            },
            Config = _config,
        };

    private static BankLine Bank(int id, string date, string label, string? reference, decimal amount, int? partnerId = null) =>
        new(id, "Bank", "TND", Day(date), label, reference, amount, "BNK", partnerId);

    private static BankLine BankEur(int id, string date, string label, string? reference, decimal amount) =>
        new(id, "Bank EUR", "EUR", Day(date), label, reference, amount, "BNKE");

    private static BankLine Card(int id, string date, string label, string? reference, decimal amount) =>
        new(id, "Prepaid card", "TND", Day(date), label, reference, amount, "CARD");

    private static PaymentCandidate Pay(int id, string direction, int partnerId, decimal amount, string date, string journal = "BNK", string? memo = null, params string[] documents) =>
        new(id, $"P{journal}/2026/{id:00000}", direction, partnerId, $"Partner {partnerId}", journal, journal, journal == "BNKE" ? "EUR" : "TND", amount, Day(date), memo, documents);

    private static OpenItem Bill(string number, int partnerId, decimal due, string date, int moveLineId) =>
        new(number, "bill", $"Partner {partnerId}", "TND", due, Day(date), moveLineId, partnerId, due, [moveLineId]);

    private static DateOnly Day(string date) => DateOnly.Parse(date, CultureInfo.InvariantCulture);

    private static IReadOnlyList<Proposal> Propose(ProposalContext context, params BankLine[] lines) => ReconciliationProposer.Propose(lines, context);

    private static Proposal One(ProposalContext context, BankLine line, params BankLine[] others) =>
        Propose(context, [line, .. others]).Single(p => p.LineId == line.Id);

    [Fact]
    public void Payment_SameJournalWithTheBankReferenceInItsMemo_IsHigh()
    {
        var proposal = One(Context([Pay(1, "inbound", 7, 1200.500m, "2026-03-01", memo: "INV/1 VIR 11112222")]),
            Bank(10, "2026-03-03", "VIREMENT TUNISIE AUTRE BANQUE", @"FT2606011112222\TN1", 1200.500m));

        proposal.Should().BeEquivalentTo(new
        {
            Kind = "payment",
            Confidence = "high",
            Target = "PBNK/2026/00001 (Partner 7)",
            Apply = new ReconcileItem(10, new ReconcileTarget(PaymentIds: [1])),
        }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Payment_UniqueOnTheSameJournalWithinTheWindow_IsHigh_AndEuroLinesCompareInEuro()
    {
        var proposals = Propose(Context([Pay(2, "inbound", 7, 800.000m, "2026-03-01"), Pay(3, "inbound", 8, 950.00m, "2026-03-02", "BNKE")]),
            Bank(11, "2026-03-04", "VIREMENT RECU", "11110001", 800.000m), BankEur(12, "2026-03-04", "VIREMENT ETRANGER REC", "33L00001", 950.00m));

        proposals.Select(p => (p.Kind, p.Confidence, p.Target)).Should().Equal(
            ("payment", "high", "PBNK/2026/00002 (Partner 7)"), ("payment", "high", "PBNKE/2026/00003 (Partner 8)"));
    }

    [Fact]
    public void Payment_AlwaysWinsOverTheOpenBill()
    {
        var context = Context([Pay(4, "outbound", 9, 250.250m, "2026-03-10"), Pay(5, "outbound", 9, 250.250m, "2026-03-24")],
            [Bill("BILL/2026/03/0001", 9, 250.250m, "2026-03-05", 501)]);

        var proposals = Propose(context, Bank(13, "2026-03-11", "REGLEMENT PAR CB", "11110002", -250.250m), Bank(14, "2026-03-25", "REGLEMENT PAR CB", "11110003", -250.250m));

        proposals.Select(p => (p.Kind, p.Target)).Should().Equal(("payment", "PBNK/2026/00004 (Partner 9)"), ("payment", "PBNK/2026/00005 (Partner 9)"));
    }

    [Fact]
    public void ALineWhosePaymentWentToAnotherLine_GetsNoBill()
    {
        var context = Context([Pay(4, "outbound", 9, 250.250m, "2026-03-10")], [Bill("BILL/2026/03/0001", 9, 250.250m, "2026-03-05", 501)]);

        var proposal = One(context, Bank(15, "2026-03-14", "REGLEMENT PAR CB", "11110004", -250.250m), Bank(13, "2026-03-11", "REGLEMENT PAR CB", "11110002", -250.250m));

        new { proposal.Kind, proposal.Target }.Should().Be(new { Kind = "none", Target = (string?)null });
    }

    [Fact]
    public void Payment_RecordedOnAnotherJournal_IsMediumWithWrongJournal()
    {
        var proposal = One(Context([Pay(6, "outbound", 9, 120.000m, "2026-03-10", "CASH")]), Bank(16, "2026-03-10", "REGLEMENT PAR CB", "11110005", -120.000m));

        new { proposal.Confidence, proposal.Flags }.Should().BeEquivalentTo(new { Confidence = "medium", Flags = new[] { "wrong_journal" } });
    }

    [Fact]
    public void Payment_FarFromTheBankDate_IsLowWithDateMismatch()
    {
        var proposal = One(Context([Pay(7, "outbound", 9, 333.333m, "2026-01-05")]), Bank(17, "2026-03-10", "REGLEMENT PAR CB", "11110006", -333.333m));

        new { proposal.Confidence, proposal.Flags }.Should().BeEquivalentTo(new { Confidence = "low", Flags = new[] { "date_mismatch" } });
    }

    [Fact]
    public void Payments_TwoOfOnePartnerAddingUpExactly_AreProposedTogether()
    {
        var proposal = One(Context([Pay(8, "outbound", 9, 999.999m, "2026-03-10"), Pay(9, "outbound", 9, 0.001m, "2026-03-12"), Pay(10, "outbound", 3, 0.001m, "2026-03-12")]),
            Bank(18, "2026-03-11", "VIREMENT TN AUTRE BQ", "11110007", -1000.000m));

        new { proposal.Confidence, proposal.Apply }.Should().BeEquivalentTo(new
        {
            Confidence = "high",
            Apply = new ReconcileItem(18, new ReconcileTarget(PaymentIds: [8, 9])),
        });
    }

    [Fact]
    public void Payments_ThreeOfOnePartner_AreFound()
    {
        var proposal = One(Context([Pay(11, "outbound", 9, 10.000m, "2026-03-10"), Pay(12, "outbound", 9, 20.000m, "2026-03-10"), Pay(13, "outbound", 9, 30.500m, "2026-03-10")]),
            Bank(19, "2026-03-11", "REGLEMENT PAR CB", "11110008", -60.500m));

        proposal.Apply!.Target.PaymentIds.Should().Equal(11, 12, 13);
    }

    [Fact]
    public void Payment_SmallDifference_IsAWriteOff()
    {
        var proposal = One(Context([Pay(14, "outbound", 9, 74.000m, "2026-03-10")]), Bank(20, "2026-03-10", "REGLEMENT PAR CB", "11110009", -75.000m));

        new { proposal.Confidence, proposal.Difference, proposal.Apply }.Should().BeEquivalentTo(new
        {
            Confidence = "medium",
            Difference = new ProposedDifference("write_off", "1.000", "658000 Other expenses"),
            Apply = new ReconcileItem(20, new ReconcileTarget(PaymentIds: [14]), new WriteOff("658000", 1.000m, "Écart timbre / arrondi")),
        });
    }

    [Fact]
    public void Transfer_ForeignToLocalAtOdoosRateWithinTolerance_IsMedium_EvenWhenOnlyOneJournalIsAsked()
    {
        var proposals = Propose(Context(), BankEur(21, "2026-03-02", "VIREMENT TN MEME BQ", "40000001", -500.00m), Bank(22, "2026-03-02", "VIREMENT RECU", "40000002", 1660.000m));

        proposals.Select(p => (p.Kind, p.Confidence)).Should().Equal(("internal_transfer", "medium"), ("internal_transfer", "medium"));
    }

    [Fact]
    public void Transfer_FarFromOdoosRate_IsNotATransfer()
    {
        var proposals = Propose(Context(), BankEur(21, "2026-03-02", "VIREMENT TN MEME BQ", "40000001", -500.00m), Bank(22, "2026-03-02", "VIREMENT RECU", "40000002", 1500.000m));

        proposals.Should().OnlyContain(p => p.Kind != "internal_transfer");
    }

    [Fact]
    public void Transfer_FxDealWithTheSameReference_IsHigh_AndAppliedFromTheOutgoingLine()
    {
        var proposal = One(Context(), BankEur(23, "2026-03-05", "ACHAT NEGOCIE", "50000001", -1000.00m), Bank(24, "2026-03-05", "VENTE NEGOCIEE", "50000001", 3390.000m));

        proposal.Should().BeEquivalentTo(new { Kind = "internal_transfer", Confidence = "high", Apply = new ReconcileItem(23, new ReconcileTarget(InternalLineId: 24)) },
            o => o.ExcludingMissingMembers());
    }

    [Theory]
    [InlineData("VIR ORD CARTE PREPAYE", "60000001", "ANN VIR ORD CART PREP", "60000001")]
    [InlineData("VIR ORD CARTE PREPAYE", "60000002", "CHARGEMENT CARTE PREPAYEE 400000XXXXXX0000", "FT26060060000002")]
    public void Transfer_CardTopUpOnBothAccounts_IsHigh_AndItsFeeIsSplit(string bankLabel, string bankRef, string cardLabel, string cardRef)
    {
        var proposals = Propose(Context(), Bank(25, "2026-03-06", bankLabel, bankRef, -1.190m), Bank(26, "2026-03-06", bankLabel, bankRef, -150.000m),
            Card(27, "2026-03-06", cardLabel, cardRef, 150.000m));

        proposals.Select(p => (p.Kind, p.Confidence)).Should().Equal(("bank_fee", "high"), ("internal_transfer", "high"), ("internal_transfer", "high"));
    }

    [Fact]
    public void Transfer_CardCoverDebit_IsHigh()
    {
        var proposals = Propose(Context(), Bank(28, "2026-03-07", "VIRE", "Q100 70000001", -12.345m),
            Card(29, "2026-03-07", "VIREMENT OPERATIONS DIVERSES COUVERTURE DEBIT DE COMPTE CARTE PREPAYEE : 0170000001", "FT26066070000009", 12.345m));

        proposals.Should().OnlyContain(p => p.Kind == "internal_transfer" && p.Confidence == "high");
    }

    [Fact]
    public void Fee_CommissionIncludingVat_IsSplit()
    {
        var proposal = One(Context(), Bank(30, "2026-03-08", "COM TVA REF : 9999999999", "FT26067000000001", -5.950m));

        proposal.Should().BeEquivalentTo(new
        {
            Kind = "bank_fee",
            Target = "627800 Bank fees 5.000 + 436660 Deductible VAT 0.950",
            Apply = new ReconcileItem(30, new ReconcileTarget(Account: "627800"), new WriteOff("436660", 0.950m, "TVA sur commission")),
        }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Fee_ForeignWithdrawalGroup_IsVatFeeAndCash()
    {
        var proposals = Propose(Context(),
            BankEur(31, "2026-03-09", "RETRAIT DEVISE", "70000002", -0.95m), BankEur(32, "2026-03-09", "RETRAIT DEVISE", "70000002", -5.00m), BankEur(33, "2026-03-09", "RETRAIT DEVISE", "70000002", -400.00m));

        proposals.Select(p => (p.Kind, p.Apply!.Target.Account)).Should().Equal(("fee_vat", "436660"), ("bank_fee", "627800"), ("cash_withdrawal", "541100"));
    }

    [Fact]
    public void Fee_AndItsVatUnderTheSameLabel_TheNineteenPercentLineIsVat()
    {
        var proposals = Propose(Context(), Bank(34, "2026-03-31", "FRAIS TENUE CPTE AVA", "80000001", -1.900m), Bank(35, "2026-03-31", "FRAIS TENUE CPTE AVA", "80000001", -10.000m));

        proposals.Select(p => p.Kind).Should().Equal("fee_vat", "bank_fee");
    }

    [Theory]
    [InlineData("INTERETS DEBITEURS", "interest", "651100")]
    [InlineData("COMM PEREQ CHANGE 100 EUR", "bank_fee", "627800")]
    [InlineData("COTISATION OU COMMISSION CARTE", "bank_fee", "627800")]
    [InlineData("RETRAIT/DAB BANQUE", "cash_withdrawal", "541100")]
    [InlineData("RETRAIT /DAB B C", "cash_withdrawal", "541100")]
    [InlineData("RETRAIT CHEQUE", "cash_withdrawal", "541100")]
    public void LabelRules_BookToTheirAccount(string label, string kind, string account)
    {
        var proposal = One(Context(), Bank(36, "2026-03-31", label, "80000002", -0.500m));

        new { proposal.Kind, proposal.Apply!.Target.Account }.Should().Be(new { Kind = kind, Account = (string?)account });
    }

    [Fact]
    public void AchatTpe_IsAnFxCommissionOnTheBank_ButAPurchaseOnTheCard()
    {
        var proposals = Propose(Context(), Bank(37, "2026-03-10", "ACHAT TPE A L ETRANGE", "90000001", -4.165m), Card(38, "2026-03-10", "ACHAT TPE A L ETRANGE", "90000001", -80.000m));

        proposals.Select(p => p.Kind).Should().Equal("bank_fee", "missing_document");
    }

    [Fact]
    public void TaxDebit_NeverProposesABill_AndSaysTheAccountIsNotConfigured()
    {
        var proposal = One(Context(items: [Bill("BILL/2026/03/0002", 9, 444.444m, "2026-03-01", 502)]),
            Bank(39, "2026-03-20", "PAIEMENT PRELEVEMENT MIN FIN 00000000000000000001", @"FT26079000000001\S98", -444.444m));

        new { proposal.Kind, proposal.Apply, NotConfigured = proposal.Evidence.Contains("no account configured for it") }
            .Should().BeEquivalentTo(new { Kind = "tax_payment", Apply = (ReconcileItem?)null, NotConfigured = true });
    }

    [Fact]
    public void OldFormatDirectDebit_FeeIsSplitAndTheDebitIsATax()
    {
        var proposals = Propose(Context(), Bank(40, "2026-03-21", "PRELEVEMENT BANCAIRE", "90000002", -2.975m), Bank(41, "2026-03-21", "PRELEVEMENT BANCAIRE", "90000002", -45.000m));

        proposals.Select(p => p.Kind).Should().Equal("bank_fee", "tax_payment");
    }

    [Fact]
    public void SupplierRefund_MatchesOnlyAnOpenSupplierRefund()
    {
        var proposal = One(Context(items: [new OpenItem("RBILL/2026/03/0001", "refund", "Partner 9", "TND", 55.500m, Day("2026-03-01"), 70, 9, 55.500m, [700])]),
            Bank(42, "2026-03-22", "REMBOURSEMENT/DEPENSE", "90000003", 55.500m));

        new { proposal.Kind, proposal.Target }.Should().Be(new { Kind = "document", Target = (string?)"RBILL/2026/03/0001" });
    }

    [Fact]
    public void CardPaymentAbroad_IsItsBillsPaymentWithAnFxDifference()
    {
        var context = Context([Pay(15, "outbound", 12, 61.000m, "2026-03-11", "CARD", null, "BILL/2026/03/0003", "EC-001")],
            bills: [new ForeignBill(80, "BILL/2026/03/0003", "EC-001", 12, "Example Cloud Ltd", "USD", 20m, Day("2026-03-11"), false)]);

        var proposal = One(context, Card(43, "2026-03-13", "REGLEMENT PAR CARTE BANCAIRE USD 20 LE 11 03 2026 : EXAMPLE CLOUD INC : 1000000001", "FT26072000000001", -62.500m));

        proposal.Should().BeEquivalentTo(new
        {
            Kind = "payment",
            Difference = new ProposedDifference("fx_difference", "1.500", "655000 Exchange losses"),
            Apply = new ReconcileItem(43, new ReconcileTarget(PaymentIds: [15]), new WriteOff("655000", 1.500m, "Différence de change")),
        }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void CardPaymentWithoutABill_IsAMissingDocumentWithTheReceiptDetails()
    {
        var proposal = One(Context(), Card(44, "2026-03-14", "REGLEMENT PAR CARTE BANCAIRE EUR 9.5 LE 12 03 2026 : EXAMPLE CLOUD : 1000000002", "FT26073000000002", -32.300m));

        proposal.Should().BeEquivalentTo(new
        {
            Kind = "missing_document",
            Alternatives = Array.Empty<string>(),
            Card = new CardDetails("EXAMPLE CLOUD", "Example Cloud Ltd", "EUR", "9.5", "12/03/2026"),
        }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Withholding_SupplierPaidNet_IsTheOldestOpenBillOfThatPartner_Medium()
    {
        var items = new[] { Bill("BILL/2026/02/0001", 9, 2380.000m, "2026-02-20", 801), Bill("BILL/2026/03/0004", 9, 2380.000m, "2026-03-15", 802) };

        var proposal = One(Context(items: items), Bank(45, "2026-03-02", "VIREMENT TN AUTRE BQ", "90000004", -2358.200m));

        proposal.Should().BeEquivalentTo(new
        {
            Kind = "document",
            Confidence = "medium",
            Target = "BILL/2026/02/0001",
            Difference = new ProposedDifference("probable_withholding", "21.800", "435300 Supplier withholding"),
            Apply = new ReconcileItem(45, new ReconcileTarget(MoveLineIds: [801]), new WriteOff("435300", 21.800m, "Retenue à la source")),
        }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Withholding_CustomerPaidNet_GoesToTheCustomerAccount()
    {
        var proposal = One(Context(items: [new OpenItem("INV/2026/00009", "invoice", "Partner 5", "TND", 3000.000m, Day("2026-03-01"), 90, 5, 3000.000m, [900])]),
            Bank(46, "2026-03-20", "VIREMENT TN AUTRE BQ", "90000005", 2970.000m, 5));

        new { proposal.Confidence, proposal.Difference }.Should().BeEquivalentTo(new
        {
            Confidence = "medium",
            Difference = new ProposedDifference("probable_withholding", "30.000", "434100 Customer withholding"),
        });
    }

    [Fact]
    public void NoBankProfile_ClassifiesNoLabel()
    {
        var proposal = One(Context() with { Config = ReconciliationConfig.Default }, Bank(47, "2026-03-31", "FRAIS TENUE DE COMPTE", "80000003", -7.000m));

        proposal.Kind.Should().Be("none");
    }
}
