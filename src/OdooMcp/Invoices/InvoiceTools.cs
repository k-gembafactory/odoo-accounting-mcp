using System.ComponentModel;
using ModelContextProtocol.Server;

namespace OdooMcp.Invoices;

[McpServerToolType]
public sealed class InvoiceTools(InvoiceService invoices, DraftInvoiceService drafts, DraftInvoiceEditService edits, DraftCreditNoteService creditNotes)
{
    [McpServerTool(Name = "odoo_create_draft_credit_note", Title = "Draft credit note", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Prepares a DRAFT credit note (avoir) against a POSTED customer invoice, linked to it; never posted, and the invoice " +
        "is not changed. Without lines it credits the whole invoice, timbre fiscal included; with lines (ids from " +
        "odoo_get_customer_invoice) it credits only those, at most as invoiced, VAT only.")]
    public Task<DraftCreditNoteResult> CreateDraftCreditNoteAsync(
        [Description("The posted invoice's number, e.g. INV-2026-00012, or its id.")] string invoice,
        [Description("Why the invoice is credited; becomes the credit note's reference.")] string reason,
        [Description("For a partial credit note: the lines to credit, with an optional lower quantity or unit price.")] CreditNoteLine[]? lines = null,
        CancellationToken cancellationToken = default) =>
        creditNotes.CreateAsync(new DraftCreditNoteRequest(invoice, reason, lines), cancellationToken);

    [McpServerTool(Name = "odoo_update_draft_invoice", Title = "Edit draft customer invoice", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Edits a DRAFT customer invoice in one step: change, add or remove lines (line ids from odoo_get_customer_invoice), " +
        "or change the customer, reference or date. Posted invoices are refused. The 1 TND timbre fiscal is placed again " +
        "so it stays applied exactly once for a Tunisian customer, and removed for an export customer.")]
    public Task<DraftInvoiceResult> UpdateDraftInvoiceAsync(
        [Description("The draft's id (drafts have no number yet).")] string invoice,
        [Description("Changes to existing lines; omitted fields stay as they are.")] DraftLineUpdate[]? update = null,
        [Description("New lines to add.")] DraftInvoiceLine[]? add = null,
        [Description("Ids of lines to remove.")] int[]? remove = null,
        [Description("A different customer (Odoo partner id).")] int? partnerId = null,
        [Description("A new customer reference.")] string? reference = null,
        [Description("A new invoice date, YYYY-MM-DD.")] DateOnly? invoiceDate = null,
        CancellationToken cancellationToken = default) =>
        edits.UpdateAsync(new DraftInvoiceEdit(invoice, update, add, remove, partnerId, reference, invoiceDate), cancellationToken);

    [McpServerTool(Name = "odoo_create_draft_invoice", Title = "Draft customer invoice", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Prepares a DRAFT customer invoice in Odoo, in one step; it is never posted. VAT per line is 0, 7, 13 or 19 %. " +
        "For a Tunisian customer the 1 TND timbre fiscal is added once (on the first line of quantity 1, or as a separate " +
        "zero-priced line). Returns the draft with Odoo's totals and a link where a person reviews and posts it.")]
    public Task<DraftInvoiceResult> CreateDraftInvoiceAsync(
        [Description("Odoo partner id of the customer (from odoo_search_partners or odoo_create_partner).")] int partnerId,
        [Description("Invoice lines, at least one.")] DraftInvoiceLine[] lines,
        [Description("Currency code, e.g. TND or EUR. Defaults to the company currency (TND).")] string? currency = null,
        [Description("Invoice date, YYYY-MM-DD. Defaults to the date Odoo sets when the invoice is posted.")] DateOnly? invoiceDate = null,
        [Description("Customer reference, e.g. their purchase order number.")] string? reference = null,
        CancellationToken cancellationToken = default) =>
        drafts.CreateAsync(new DraftInvoiceRequest(partnerId, lines, currency, invoiceDate, reference), cancellationToken);

    [McpServerTool(Name = "odoo_search_customer_invoices", Title = "Search customer invoices", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Lists customer invoices and credit notes, newest first, at most 50 with the total count. " +
        "Amounts are strings in the invoice currency's decimals (TND 3, EUR 2). Drafts have no number yet.")]
    public Task<InvoiceSearchResult> SearchCustomerInvoicesAsync(
        [Description("Odoo partner id (from odoo_search_partners); includes the partner's contacts.")] int? partnerId = null,
        [Description("draft, posted or cancel.")] string? state = null,
        [Description("not_paid, partial, in_payment, paid or reversed.")] string? paymentState = null,
        [Description("Invoice date from, YYYY-MM-DD.")] DateOnly? dateFrom = null,
        [Description("Invoice date to, YYYY-MM-DD.")] DateOnly? dateTo = null,
        [Description("invoice, credit_note or all (default).")] string? type = null,
        CancellationToken cancellationToken = default) =>
        invoices.SearchAsync(MoveDirection.Customer, new InvoiceSearch(partnerId, state, paymentState, dateFrom, dateTo, type), cancellationToken);

    [McpServerTool(Name = "odoo_get_customer_invoice", Title = "Customer invoice detail", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Returns one customer invoice or credit note with its lines and tax amounts (VAT and timbre fiscal).")]
    public Task<InvoiceDetail> GetCustomerInvoiceAsync(
        [Description("The Odoo number, e.g. INV/2026/00001, or the record id.")] string invoice,
        CancellationToken cancellationToken = default) =>
        invoices.GetAsync(MoveDirection.Customer, invoice, cancellationToken);
}
