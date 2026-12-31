using System.Text.RegularExpressions;

namespace OdooMcp.Payments;

/// <summary>What a bank journal is for the rules, from Odoo: its type, its currency, and whether it is a prepaid card.</summary>
public enum JournalRole
{
    Unknown,

    /// <summary>A bank account in the company's currency.</summary>
    BankLocal,

    /// <summary>A bank account in a foreign currency.</summary>
    BankForeign,

    /// <summary>A prepaid card (named in the company configuration).</summary>
    Card,

    Cash,
}

/// <summary>What a bank line is, from its label (and its reference group).</summary>
public enum LineCategory
{
    /// <summary>A bank commission whose amount includes VAT: split into fee and VAT.</summary>
    FeeInclVat,

    /// <summary>VAT on a bank commission only.</summary>
    Vat,

    /// <summary>A bank fee before VAT.</summary>
    Fee,

    /// <summary>Overdraft interest.</summary>
    Interest,

    /// <summary>A cash withdrawal.</summary>
    Cash,

    /// <summary>A foreign-currency withdrawal: the largest line of its group is cash, the others commission and VAT.</summary>
    CashForeignGroup,

    /// <summary>A tax or administration direct debit.</summary>
    TaxPayment,

    /// <summary>A supplier refunding a card payment.</summary>
    SupplierRefund,

    /// <summary>A purchase paid with the prepaid card.</summary>
    CardPurchase,

    /// <summary>Money sent to the prepaid card (or the card's cover debit).</summary>
    TransferOut,

    /// <summary>Money received by the prepaid card.</summary>
    TransferIn,

    /// <summary>A negotiated FX deal between two of the company's accounts.</summary>
    FxDeal,
}

/// <summary>A label rule: the first one whose pattern, journal role and sign fit a line classifies it.</summary>
/// <param name="Journals">The journal roles it applies to; empty for every bank journal.</param>
/// <param name="Debit">true: debits only; false: credits only; null: both.</param>
public sealed record LabelRule(string Name, Regex Pattern, LineCategory Category, IReadOnlyList<JournalRole> Journals, bool? Debit = true, decimal? MinAmount = null)
{
    public bool Applies(JournalRole role, decimal amount, string label) =>
        (Journals.Count == 0 || Journals.Contains(role))
        && (Debit is null || (Debit.Value ? amount < 0 : amount > 0))
        && (MinAmount is null || Math.Abs(amount) >= MinAmount)
        && Pattern.IsMatch(label);
}

/// <summary>
/// How one bank writes its statements: label patterns, reference formats and the card payment
/// label. It describes the bank, not a company, so any company banking there can use it. Chosen
/// by name in the company configuration; <see cref="None"/> (the default) classifies no label.
/// No bank's profile ships with the code: define yours and add it to <see cref="BuiltIn"/>. The
/// tests' <c>SampleBankProfile</c> is a complete example.
/// </summary>
/// <param name="ReferenceSuffix">A suffix the bank appends to references and that is not part of the operation (removed before comparing).</param>
/// <param name="OperationNumber">The operation number some labels end with (group <c>number</c>), shared with the counterpart on another account.</param>
/// <param name="CardPayment">A card payment label with groups currency, amount, day, month, year, merchant (and optional operation).</param>
/// <param name="SmallFeeMainLabel">Old-format operations whose small sibling lines (same reference) are their fee, VAT included.</param>
/// <param name="DealToken">Deal or transfer numbers printed on both sides of a transfer between own accounts.</param>
/// <param name="VatRate">VAT included in commissions, for splitting them; null leaves them unsplit.</param>
public sealed record BankProfile(
    string Name,
    IReadOnlyList<LabelRule> LabelRules,
    Regex? ReferenceSuffix = null,
    Regex? OperationNumber = null,
    Regex? CardPayment = null,
    Regex? SmallFeeMainLabel = null,
    Regex? DealToken = null,
    decimal? VatRate = null,
    decimal SmallFeeMax = 0m)
{
    public static BankProfile None { get; } = new("none", []);

    /// <summary>The profiles a configuration can name.</summary>
    public static IReadOnlyDictionary<string, BankProfile> BuiltIn { get; } = new Dictionary<string, BankProfile>(StringComparer.OrdinalIgnoreCase)
    {
        [None.Name] = None,
    };
}
