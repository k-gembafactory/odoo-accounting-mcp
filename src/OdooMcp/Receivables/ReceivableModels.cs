namespace OdooMcp.Receivables;

/// <param name="DaysOverdue">Days past the due date as of today in Tunis; negative when not yet due.</param>
public sealed record UnpaidInvoice(
    int Id,
    string? Number,
    int? PartnerId,
    string? Partner,
    string? DueDate,
    string Currency,
    string AmountDue,
    string PaymentState,
    int DaysOverdue);

/// <param name="TotalDue">Amount due per currency code.</param>
public sealed record UnpaidInvoicesResult(string AsOf, IReadOnlyList<UnpaidInvoice> Invoices, IReadOnlyDictionary<string, string> TotalDue, string? Message);

/// <summary>A partner's receivable balance in company currency, as the partner ledger shows it.</summary>
public sealed record PartnerBalance(int PartnerId, string Partner, string AsOf, string Currency, string Balance);

/// <summary>Open receivables by age of the due date. <c>PartnerId</c> is null on the totals row.</summary>
public sealed record AgedPartner(
    int? PartnerId,
    string Partner,
    string Current,
    string Days1To30,
    string Days31To60,
    string Days61To90,
    string Over90,
    string Total);

/// <summary>Open receivables or payables by age. Payables are shown as positive amounts owed.</summary>
public sealed record AgedReceivables(string AsOf, string Currency, IReadOnlyList<AgedPartner> Partners, AgedPartner Totals, string? Message = null);
