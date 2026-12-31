using System.ComponentModel;

namespace OdooMcp.Payments;

/// <summary>An unreconciled bank statement line. <paramref name="Amount"/> is in the journal's currency.</summary>
public sealed record BankLine(
    int Id,
    string Journal,
    string Currency,
    DateOnly Date,
    string Label,
    string? Reference,
    decimal Amount,
    string? JournalCode = null,
    int? PartnerId = null,
    string? Partner = null,
    string? Narration = null);

/// <summary>An open invoice, bill or refund. <paramref name="Due"/> is positive, in the document's currency.</summary>
/// <param name="Kind">invoice, credit_note, bill or refund.</param>
/// <param name="Total">The document's total (amount_total), for withholding checks; null means unknown.</param>
/// <param name="MoveLineIds">Its open receivable or payable journal items, to reconcile against.</param>
public sealed record OpenItem(
    string Number,
    string Kind,
    string? Partner,
    string Currency,
    decimal Due,
    DateOnly? Date,
    int Id = 0,
    int? PartnerId = null,
    decimal? Total = null,
    IReadOnlyList<int>? MoveLineIds = null);

/// <summary>A posted payment not yet matched to a bank line. <paramref name="Amount"/> is positive, in <paramref name="Currency"/>.</summary>
/// <param name="Direction">inbound (money received) or outbound (money paid).</param>
/// <param name="Documents">The invoices and bills it paid (numbers and supplier references).</param>
public sealed record PaymentCandidate(
    int Id,
    string Name,
    string Direction,
    int? PartnerId,
    string? Partner,
    string? JournalCode,
    string Journal,
    string Currency,
    decimal Amount,
    DateOnly Date,
    string? Memo,
    IReadOnlyList<string> Documents);

/// <summary>A posted foreign-currency supplier bill (open or already paid), for card payments abroad.</summary>
/// <param name="Total">amount_total in the bill's currency.</param>
public sealed record ForeignBill(int Id, string Number, string? Reference, int? PartnerId, string? Partner, string Currency, decimal Total, DateOnly? Date, bool Open);

public sealed record LedgerAccount(int Id, string Code, string Name)
{
    public override string ToString() => $"{Code} {Name}";
}

/// <summary>The accounts the rules book to; null when the chart has none of the configured codes.</summary>
public sealed record ProposalAccounts(
    LedgerAccount? BankFees = null,
    LedgerAccount? FeeVat = null,
    LedgerAccount? Interest = null,
    LedgerAccount? Cash = null,
    LedgerAccount? TaxPayment = null,
    LedgerAccount? CustomerWithholding = null,
    LedgerAccount? SupplierWithholding = null,
    LedgerAccount? WriteOff = null,
    LedgerAccount? FxLoss = null,
    LedgerAccount? FxGain = null);

/// <param name="BankFees">The bank fees account (627…), or null when the chart has none.</param>
/// <param name="FeeVat">Deductible VAT on services (4366…), or null.</param>
/// <param name="CashJournal">The cash journal's name, or null.</param>
public sealed record ProposalContext(LedgerAccount? BankFees, LedgerAccount? FeeVat, string? CashJournal, IReadOnlyList<OpenItem> OpenItems)
{
    public IReadOnlyList<PaymentCandidate> Payments { get; init; } = [];

    public IReadOnlyList<ForeignBill> ForeignBills { get; init; } = [];

    public ProposalAccounts Accounts { get; init; } = new();

    /// <summary>The company's currency, which tells local from foreign bank journals; empty treats every journal as local.</summary>
    public string CompanyCurrency { get; init; } = string.Empty;

    /// <summary>Odoo's rates by foreign currency and date (company currency per unit); the latest on or before a day applies.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, decimal>> Rates { get; init; } = new Dictionary<string, IReadOnlyDictionary<DateOnly, decimal>>();

    public ReconciliationConfig Config { get; init; } = ReconciliationConfig.Default;
}

/// <summary>A difference booked with the match: a write-off, an FX difference or a probable withholding.</summary>
/// <param name="Kind">write_off, fx_difference or probable_withholding.</param>
public sealed record ProposedDifference(string Kind, string Amount, string? Account);

/// <summary>Card payment details read from the label, so a missing receipt can be fetched.</summary>
public sealed record CardDetails(string Merchant, string? Partner, string? Currency, string? Amount, string? Date);

/// <summary>What a bank line is matched or booked to, in <c>odoo_reconcile_bank_lines</c>'s terms.</summary>
public sealed record ReconcileTarget(
    [property: Description("Posted payments not yet matched to a bank line (ids from odoo_search_payments or a proposal).")] IReadOnlyList<int>? PaymentIds = null,
    [property: Description("Open receivable or payable journal items (ids from a proposal).")] IReadOnlyList<int>? MoveLineIds = null,
    [property: Description("An account code (e.g. the bank fees account) that takes the line's whole amount, less any write-off.")] string? Account = null,
    [property: Description("Another unreconciled bank line on another of the company's journals: an internal transfer.")] int? InternalLineId = null);

/// <summary>A difference booked to an account so the line balances.</summary>
public sealed record WriteOff(
    [property: Description("Account code, e.g. the deductible VAT account.")] string Account,
    [property: Description("Amount in the bank line's currency, greater than 0; its sign follows from the difference.")] decimal Amount,
    [property: Description("Label of the journal item.")] string? Label = null);

/// <summary>One bank line to reconcile.</summary>
public sealed record ReconcileItem(
    [property: Description("The bank statement line's id.")] int LineId,
    [property: Description("What the line is matched or booked to: exactly one of paymentIds, moveLineIds, account or internalLineId.")] ReconcileTarget Target,
    [property: Description("A difference to book, e.g. the VAT of a commission, a stamp duty or rounding.")] WriteOff? WriteOff = null);

/// <param name="Kind">payment, document, internal_transfer, bank_fee, fee_vat, interest, cash_withdrawal, tax_payment, missing_document or none.</param>
/// <param name="Confidence">high, medium, low, or none when nothing is proposed.</param>
/// <param name="Target">The payment(s), document, account, other bank line or cash account proposed, for reading.</param>
public sealed record Proposal(
    int LineId,
    string Journal,
    string Date,
    string Label,
    string? Reference,
    string Amount,
    string Kind,
    string Confidence,
    string? Target,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<string> Alternatives)
{
    /// <summary>wrong_journal, date_mismatch.</summary>
    public IReadOnlyList<string> Flags { get; init; } = [];

    public ProposedDifference? Difference { get; init; }

    public CardDetails? Card { get; init; }

    /// <summary>The item to pass to odoo_reconcile_bank_lines to apply this proposal; null when there is nothing to apply.</summary>
    public ReconcileItem? Apply { get; init; }
}
