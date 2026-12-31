using System.ComponentModel;
using ModelContextProtocol.Server;

namespace OdooMcp.Reports;

[McpServerToolType]
public sealed class ReportTools(ReportService reports)
{
    [McpServerTool(Name = "odoo_trial_balance", Title = "Trial balance", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Trial balance for a period from posted entries, in company currency (TND): per account its opening " +
        "balance, debit, credit and closing balance (debit minus credit), plus totals where total debit equals total credit. " +
        "Income and expense accounts open at the fiscal year start; earlier years' result sits in undistributed earnings.")]
    public Task<TrialBalance> TrialBalanceAsync(
        [Description("Period start, YYYY-MM-DD.")] DateOnly dateFrom,
        [Description("Period end, YYYY-MM-DD.")] DateOnly dateTo,
        [Description("Only accounts whose code starts with this, e.g. 6 for expenses. Optional.")] string? accountPrefix = null,
        CancellationToken cancellationToken = default) =>
        reports.TrialBalanceAsync(dateFrom, dateTo, accountPrefix, cancellationToken);

    [McpServerTool(Name = "odoo_general_ledger", Title = "General ledger", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("General ledger of an account (or every account whose code starts with it, e.g. 411) for a period: " +
        "opening balance, each posted journal item with date, journal, entry, partner, label, debit, credit and running " +
        "balance, and the closing balance. At most 2000 lines; the result says when it was cut short.")]
    public Task<GeneralLedger> GeneralLedgerAsync(
        [Description("Account code or its start, e.g. 411 or 411100.")] string account,
        [Description("Period start, YYYY-MM-DD.")] DateOnly dateFrom,
        [Description("Period end, YYYY-MM-DD.")] DateOnly dateTo,
        CancellationToken cancellationToken = default) =>
        reports.GeneralLedgerAsync(account, dateFrom, dateTo, cancellationToken);
}
