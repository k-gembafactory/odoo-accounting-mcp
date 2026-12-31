using OdooMcp.Payments;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Payments;

/// <summary>OMCB-07: what each unreconciled bank line matches. Pure rules, no Odoo. Figures are invented.</summary>
public sealed class ReconciliationProposerTests
{
    private static readonly ProposalContext _context = new(
        BankFees: new LedgerAccount(627, "627100", "Bank services"),
        FeeVat: new LedgerAccount(436, "436660", "VAT on other goods and services"),
        CashJournal: "Caisse",
        OpenItems:
        [
            new OpenItem("INV-2026-00012", "invoice", "Client Alpha SARL", "TND", 1190.000m, new DateOnly(2026, 10, 1)),
            new OpenItem("INV-2026-00013", "invoice", "Omega GmbH", "EUR", 3705.00m, new DateOnly(2026, 9, 20)),
            new OpenItem("BILL/2026/10/0004", "bill", "Topnet", "TND", 96.400m, new DateOnly(2026, 10, 5)),
            new OpenItem("BILL/2026/10/0007", "bill", "Ooredoo", "TND", 59.500m, new DateOnly(2026, 10, 8)),
            new OpenItem("BILL/2026/10/0009", "bill", "Ooredoo", "TND", 59.500m, new DateOnly(2026, 10, 9)),
        ])
    {
        Accounts = new ProposalAccounts(Cash: new LedgerAccount(541, "541100", "Caisse")),
        Config = ReconciliationConfig.Default with { Profile = SampleBankProfile.Profile },
        CompanyCurrency = "TND",
    };

    private static BankLine Line(int id, string journal, string currency, string date, string label, string? reference, decimal amount) =>
        new(id, journal, currency, DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), label, reference, amount);

    private static Proposal ProposeOne(BankLine line, params BankLine[] others) =>
        ReconciliationProposer.Propose([line, .. others], _context).Single(p => p.LineId == line.Id);

    [Fact]
    public void Propose_AmountAndPartnerMatchAnOpenInvoice_IsHighConfidence()
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-14", "VIREMENT RECU CLIENT ALPHA SARL", "FT1", 1190.000m));

        proposal.Should().BeEquivalentTo(new { Kind = "document", Confidence = "high", Target = "INV-2026-00012" }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Propose_DocumentMatch_GivesTheEvidence()
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-14", "VIREMENT RECU CLIENT ALPHA SARL", "FT1", 1190.000m));

        proposal.Evidence.Should().Contain(["amount 1190.000 TND equals the amount due", "partner Client Alpha SARL named in the label"]);
    }

    [Fact]
    public void Propose_DocumentNumberInTheReference_IsHighConfidence()
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-14", "VIREMENT", "INV-2026-00012", 1190.000m));

        proposal.Confidence.Should().Be("high");
    }

    [Fact]
    public void Propose_UniqueAmountOnly_IsMediumConfidence()
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-14", "REGLEMENT PAR CARTE BANCAIRE : 1000000036", "FT2", -96.400m));

        proposal.Should().BeEquivalentTo(new { Kind = "document", Confidence = "medium", Target = "BILL/2026/10/0004" }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Propose_SeveralDocumentsWithTheAmount_IsLowConfidenceWithAlternatives()
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-14", "PRELEVEMENT", "FT3", -59.500m));

        new { proposal.Kind, proposal.Confidence, proposal.Alternatives }.Should().BeEquivalentTo(new
        {
            Kind = "document",
            Confidence = "low",
            Alternatives = new[] { "BILL/2026/10/0009" },
        });
    }

    [Fact]
    public void Propose_SignMustFit_ACreditNeverMatchesABill()
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-14", "VIREMENT RECU", "FT4", 96.400m));

        proposal.Kind.Should().Be("none");
    }

    [Fact]
    public void Propose_CurrencyMustFit_AnEuroLineMatchesTheEuroInvoice()
    {
        var proposal = ProposeOne(Line(1, "Bank EUR", "EUR", "2026-10-01", "VIREMENT ETRANGER RECU I05D26273L00001", "FT5", 3705.00m));

        proposal.Should().BeEquivalentTo(new { Kind = "document", Target = "INV-2026-00013" }, o => o.ExcludingMissingMembers());
    }

    [Theory]
    [InlineData("COMMISSION VIR ETR I05D26273L00001 **")]
    [InlineData("COM RTR VRS DVS 1250.00 EUR")]
    [InlineData("COMMISSION PAYEE AV2500000003")]
    [InlineData("FRAIS DE TENUE DE COMPTE FTC CPT DVS-0000000002")]
    public void Propose_BankFee_GoesToTheBankFeesAccount(string label)
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-30", label, "CHG1", -20.000m));

        proposal.Should().BeEquivalentTo(new { Kind = "bank_fee", Target = "627100 Bank services" }, o => o.ExcludingMissingMembers());
    }

    [Theory]
    [InlineData("TVA SUR COM REF :")]
    [InlineData("TVA SUR COM 1250.00 EUR")]
    public void Propose_VatOnAFee_GoesToDeductibleVat(string label)
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-30", label, "CHG1", -3.800m));

        proposal.Should().BeEquivalentTo(new { Kind = "fee_vat", Target = "436660 VAT on other goods and services" }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Propose_SameFxDealOnBothAccounts_IsAnInternalTransfer()
    {
        var eur = Line(1, "Bank EUR", "EUR", "2026-10-30", "ACHAT NEGOCIE SUR LE MARCHE FX2600000001 **", "FT6", -5000.00m);
        var tnd = Line(2, "Bank TND", "TND", "2026-10-30", "VENTE NEGOCIE SUR MARCHE FX2600000001", "FT7", 16700.000m);

        var proposals = ReconciliationProposer.Propose([eur, tnd], _context);

        proposals.Select(p => (p.LineId, p.Kind, p.Confidence, p.Target)).Should().Equal(
            (1, "internal_transfer", "high", "line 2 on Bank TND"),
            (2, "internal_transfer", "high", "line 1 on Bank EUR"));
    }

    [Fact]
    public void Propose_FeeSharingTheReferenceOfAReceiptOnAnotherAccount_StaysAFee()
    {
        // Seen on real statements: the TND account's commission on an incoming foreign transfer carries
        // the same bank reference as the EUR receipt itself.
        var fee = Line(1, "Bank TND", "TND", "2026-10-01", "COMMISSION VIR ETR I05D26273L00001 **", @"FT26273000000002\TRT", -73.423m);
        var receipt = Line(2, "Bank EUR", "EUR", "2026-10-01", "VIREMENT ETRANGER RECU I05D26273L00001", @"FT26273000000002\TRT", 3705.00m);

        var proposals = ReconciliationProposer.Propose([fee, receipt], _context);

        proposals.Select(p => (p.LineId, p.Kind)).Should().Equal((1, "bank_fee"), (2, "document"));
    }

    [Fact]
    public void Propose_SameBankReferenceOnBothAccounts_IsAnInternalTransfer()
    {
        var eur = Line(1, "Bank EUR", "EUR", "2026-10-20", "VIREMENT TUNISIE MEME BANQUE MYBT000000000002", @"FT26293000000001\A01", -300.00m);
        var tnd = Line(2, "Bank TND", "TND", "2026-10-20", "VIREMENT TUNISIE MEME BANQUE REF : DE EXAMPLE COMPANY", @"FT26293000000001\A01", 965.250m);

        var proposal = ReconciliationProposer.Propose([eur, tnd], _context).Single(p => p.LineId == 2);

        proposal.Should().BeEquivalentTo(new { Kind = "internal_transfer", Confidence = "high", Target = "line 1 on Bank EUR" }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Propose_CardTopUp_SameAmountOppositeSign_IsAnInternalTransfer()
    {
        var tnd = Line(1, "Bank TND", "TND", "2026-10-30", "VIREMENT TUNISIE MEME BANQUE MYBT000000000003", "FT8", -2000.000m);
        var card = Line(2, "Prepaid card", "TND", "2026-10-31", "Recharge carte", "R1", 2000.000m);

        var proposal = ReconciliationProposer.Propose([tnd, card], _context).Single(p => p.LineId == 1);

        proposal.Should().BeEquivalentTo(new { Kind = "internal_transfer", Confidence = "medium", Target = "line 2 on Prepaid card" }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Propose_OppositeLinesTooFarApart_AreNotATransfer()
    {
        var tnd = Line(1, "Bank TND", "TND", "2026-10-01", "VIREMENT", "FT9", -2000.000m);
        var card = Line(2, "Prepaid card", "TND", "2026-10-20", "Recharge carte", "R2", 2000.000m);

        ReconciliationProposer.Propose([tnd, card], _context).Should().OnlyContain(p => p.Kind != "internal_transfer");
    }

    [Theory]
    [InlineData("RETRAIT DAB : L000000001")]
    [InlineData("RETRAIT TND")]
    [InlineData("RETRAIT DEVISE 1250.00 EUR")]
    public void Propose_CashWithdrawal_IsATransferToCash(string label)
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-12", label, "FT10", -200.000m));

        proposal.Should().BeEquivalentTo(new { Kind = "cash_withdrawal", Target = "541100 Caisse" }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public void Propose_NoCandidate_ListsOnlyOpenItemsCloseInAmount()
    {
        // Issue 8: every line used to list the same three unrelated bills.
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-21", "VIREMENT TN AUTRE BQ", "FT11", -97.500m));

        new { proposal.Kind, proposal.Confidence, proposal.Alternatives }.Should().BeEquivalentTo(new
        {
            Kind = "none",
            Confidence = "none",
            Alternatives = new[] { "BILL/2026/10/0004 (96.400 TND, Topnet)" },
        });
    }

    [Fact]
    public void Propose_NoCandidateAtAll_ListsNoAlternatives()
    {
        var proposal = ProposeOne(Line(1, "Bank TND", "TND", "2026-10-21", "VIREMENT TN AUTRE BQ", "FT11", -588.571m));

        proposal.Alternatives.Should().BeEmpty();
    }

    [Fact]
    public void Propose_FeeAccountMissing_SaysWhichCodeWasLookedFor()
    {
        var proposal = ReconciliationProposer.Propose([Line(1, "Bank TND", "TND", "2026-10-30", "FRAIS DE TENUE DE COMPTE", "C1", -7.000m)],
            _context with { BankFees = null }).Single();

        proposal.Should().BeEquivalentTo(new { Kind = "bank_fee", Target = (string?)null }, o => o.ExcludingMissingMembers());
    }
}
