namespace OdooMcp.Reports;

/// <summary>One account of the trial balance, in company currency. Balances are debit minus credit.</summary>
public sealed record TrialBalanceAccount(string Code, string Name, string Opening, string Debit, string Credit, string Closing);

public sealed record TrialBalance(string DateFrom, string DateTo, string Currency, IReadOnlyList<TrialBalanceAccount> Accounts, TrialBalanceAccount Totals);

/// <summary>One journal item, with the running balance after it.</summary>
public sealed record LedgerLine(string Date, string? Journal, string? Entry, string? Partner, string? Label, string Debit, string Credit, string Balance);

/// <param name="Accounts">The accounts matched by the code, as "code name".</param>
/// <param name="TotalLines">Lines in the period; more than <c>Lines</c> when truncated.</param>
public sealed record GeneralLedger(
    IReadOnlyList<string> Accounts,
    string DateFrom,
    string DateTo,
    string Currency,
    string Opening,
    string Closing,
    IReadOnlyList<LedgerLine> Lines,
    int TotalLines,
    bool Truncated,
    string? Message);
