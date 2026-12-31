using System.Text.RegularExpressions;
using OdooMcp.Payments;

// The patterns are data: they are built at run time on purpose.
#pragma warning disable SYSLIB1045

namespace OdooMcp.Tests.Support;

/// <summary>
/// A complete bank profile for the tests, and a model for writing your own: French-language
/// statement labels, short 8-character references and long ones with a suffix
/// (<c>FT26103000000003\TN1</c>).
/// </summary>
internal static class SampleBankProfile
{
    private const RegexOptions _options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    public static BankProfile Profile { get; } = new(
        "sample",
        [
            new("COM TVA", new(@"^COM TVA\b", _options), LineCategory.FeeInclVat, []),
            new("TVA SUR COM", new(@"^TVA SUR COM\b", _options), LineCategory.Vat, []),
            new("Bank fee", new(@"^(FRAIS\b|COMMISSION|COMM\b|COM\b|COTISATION\b|AGIOS\b)", _options), LineCategory.Fee, []),
            new("Overdraft interest", new(@"^INTERETS DEBITEURS", _options), LineCategory.Interest, []),
            new("FX commission on a card purchase", new(@"^ACHAT TPE A L ETRANGE", _options), LineCategory.FeeInclVat, [JournalRole.BankLocal]),
            new("Card purchase abroad", new(@"^ACHAT TPE A L ETRANGE", _options), LineCategory.CardPurchase, [JournalRole.Card]),
            new("Card payment", new(@"^REGLEMENT PAR CARTE BANCAIRE\b", _options), LineCategory.CardPurchase, [JournalRole.Card]),
            new("Foreign-currency withdrawal", new(@"^RETRAIT DEVISE", _options), LineCategory.CashForeignGroup, []),
            new("Cash withdrawal", new(@"^(RETRAIT ?/? ?DAB|RETRAIT CHEQUE|RETRAIT TND)", _options), LineCategory.Cash, []),
            new("Tax direct debit", new(@"^PAIEMENT PRELEVEMENT MIN FIN", _options), LineCategory.TaxPayment, []),
            new("Old-format tax direct debit", new(@"^PRELEVEMENT BANCAIRE", _options), LineCategory.TaxPayment, [JournalRole.BankLocal], MinAmount: 30m),
            new("Supplier refund", new(@"^REMBOURSEMENT ?/ ?DEPENSE", _options), LineCategory.SupplierRefund, [], Debit: false),
            new("Card top-up sent", new(@"^(VIR ORD CARTE PREPAYE|CHARGEMENT CARTE PREPAYEE|VIRE$)", _options), LineCategory.TransferOut, [JournalRole.BankLocal]),
            new("Card top-up received", new(@"^(ANN VIR ORD CART PREP|CHARGEMENT CARTE PREPAYEE|VIREMENT OPERATIONS DIVERSES COUVERTURE DEBIT DE COMPTE CARTE PREPAYEE)", _options),
                LineCategory.TransferIn, [JournalRole.Card], Debit: false),
            new("FX deal", new(@"^(ACHAT NEGOCIE|VENTE NEGOCIE)", _options), LineCategory.FxDeal, [JournalRole.BankLocal, JournalRole.BankForeign], Debit: null),
        ],
        ReferenceSuffix: new(@"\\[A-Z0-9]{2,3}$", _options),
        OperationNumber: new(@":\s*(?<number>\d{8,})\s*$", RegexOptions.CultureInvariant),
        CardPayment: new(@"^REGLEMENT PAR CARTE BANCAIRE\s+(?<currency>[A-Z]{3})\s+(?<amount>\d+(?:[.,]\d+)?)\s+LE\s+(?<day>\d{2})\s+(?<month>\d{2})\s+(?<year>\d{4})\s*:\s*(?<merchant>.+?)\s*(?::\s*(?<operation>\d+))?\s*$", _options),
        SmallFeeMainLabel: new(@"^(VIREMENT TN\b|VIR ORD CARTE PREPAYE|PRELEVEMENT BANCAIRE)", _options),
        DealToken: new(@"\b(FX\d{6,}|MYBT\d{6,})\b", _options),
        VatRate: 0.19m,
        SmallFeeMax: 5.000m);
}
