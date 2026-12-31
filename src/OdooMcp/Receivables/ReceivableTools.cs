using System.ComponentModel;
using ModelContextProtocol.Server;

namespace OdooMcp.Receivables;

[McpServerToolType]
public sealed class ReceivableTools(ReceivableService receivables)
{
    [McpServerTool(Name = "odoo_list_unpaid_invoices", Title = "Unpaid customer invoices", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Lists posted customer invoices with an amount still due, most overdue first, with days overdue " +
        "as of today in Tunis (negative = not yet due) and the total due per currency.")]
    public Task<UnpaidInvoicesResult> ListUnpaidInvoicesAsync(
        [Description("Odoo partner id to restrict to (includes its contacts). Optional.")] int? partnerId = null,
        CancellationToken cancellationToken = default) =>
        receivables.UnpaidAsync(partnerId, cancellationToken);

    [McpServerTool(Name = "odoo_partner_balance", Title = "Partner balance", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Returns a customer's receivable balance in company currency (TND) at a date, as Odoo's partner ledger computes it: " +
        "invoices minus credit notes and payments.")]
    public Task<PartnerBalance> PartnerBalanceAsync(
        [Description("Odoo partner id (from odoo_search_partners).")] int partnerId,
        [Description("Balance date, YYYY-MM-DD. Defaults to today.")] DateOnly? asOf = null,
        CancellationToken cancellationToken = default) =>
        receivables.BalanceAsync(partnerId, asOf, cancellationToken);

    [McpServerTool(Name = "odoo_aged_receivables", Title = "Aged receivables", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Splits each customer's open receivables (company currency) by days past due as of today: " +
        "Current, 1-30, 31-60, 61-90 and over 90 days, with totals. Largest balances first.")]
    public Task<AgedReceivables> AgedReceivablesAsync(CancellationToken cancellationToken = default) =>
        receivables.AgedAsync(cancellationToken);

    [McpServerTool(Name = "odoo_aged_payables", Title = "Aged payables", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Splits what the company owes each supplier (open payables, company currency, as positive amounts) by days past due " +
        "as of today: Current, 1-30, 31-60, 61-90 and over 90 days, with totals. Supplier refunds reduce their bucket. Largest first.")]
    public Task<AgedReceivables> AgedPayablesAsync(CancellationToken cancellationToken = default) =>
        receivables.AgedPayablesAsync(cancellationToken);
}
