using System.ComponentModel;
using ModelContextProtocol.Server;

namespace OdooMcp.Invoices;

[McpServerToolType]
public sealed class VendorBillTools(InvoiceService invoices, DraftBillService drafts, DraftInvoiceEditService edits, DocumentService documents)
{
    [McpServerTool(Name = "odoo_attach_document", Title = "Attach PDF to vendor bill", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Attaches an uploaded PDF (the supplier's bill) to a vendor bill or refund, draft or posted, as its main document, " +
        "with a chatter note. Upload the file first: curl -s -H \"Authorization: Bearer $ODOO_MCP_TOKEN\" -F \"file=@<path>\" " +
        "<this server's base URL>/uploads, then pass the returned uploadId (valid one hour).")]
    public Task<AttachedDocument> AttachDocumentAsync(
        [Description("The vendor bill's number (e.g. BILL/2026/11/0001) or id; drafts have only an id.")] string bill,
        [Description("The uploadId returned by POST /uploads.")] string uploadId,
        CancellationToken cancellationToken = default) =>
        documents.AttachToBillAsync(bill, uploadId, cancellationToken);

    [McpServerTool(Name = "odoo_create_draft_bill", Title = "Draft vendor bill", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Records a supplier's bill, or with moveType refund a supplier credit note, as a DRAFT in Odoo, in one step; never " +
        "posted. Refused when this supplier already has a bill (or refund) with the same number. VAT per line is 0, 7, 13 or 19 %; when several purchase taxes exist for " +
        "a rate the company default variant is used unless taxName says otherwise. A domestic supplier's bill gets the " +
        "1 TND timbre once unless includeTimbre is false. Working from the supplier's PDF: read it, check the supplier " +
        "(odoo_search_partners), create the draft here, then upload the PDF and attach it with odoo_attach_document.")]
    public Task<DraftInvoiceResult> CreateDraftBillAsync(
        [Description("Odoo partner id of the supplier (from odoo_search_partners or odoo_create_partner).")] int supplierId,
        [Description("The supplier's own bill number, e.g. F-2026-118.")] string reference,
        [Description("Bill lines, at least one.")] DraftBillLine[] lines,
        [Description("Bill date, YYYY-MM-DD.")] DateOnly? billDate = null,
        [Description("Currency code, e.g. TND or EUR. Defaults to the company currency.")] string? currency = null,
        [Description("Whether the supplier's bill carries the 1 TND timbre fiscal. Defaults to true; ignored for foreign suppliers.")] bool includeTimbre = true,
        [Description("bill (default, in_invoice) or refund (in_refund: a supplier credit note, e.g. a Microsoft refund). Lines are positive in both cases.")] string moveType = "bill",
        CancellationToken cancellationToken = default) =>
        drafts.CreateAsync(new DraftBillRequest(supplierId, reference, billDate, lines, currency, includeTimbre, moveType), cancellationToken);

    [McpServerTool(Name = "odoo_update_draft_bill", Title = "Edit draft vendor bill", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Edits a DRAFT vendor bill in one step: change, add or remove lines (line ids from odoo_get_vendor_bill), " +
        "or change the supplier, reference or date. Posted bills are refused. A bill that carried the timbre keeps it exactly once.")]
    public Task<DraftInvoiceResult> UpdateDraftBillAsync(
        [Description("The draft bill's id.")] string bill,
        [Description("Changes to existing lines; omitted fields stay as they are.")] DraftLineUpdate[]? update = null,
        [Description("New lines to add.")] DraftInvoiceLine[]? add = null,
        [Description("Ids of lines to remove.")] int[]? remove = null,
        [Description("A different supplier (Odoo partner id).")] int? supplierId = null,
        [Description("A new supplier bill number.")] string? reference = null,
        [Description("A new bill date, YYYY-MM-DD.")] DateOnly? billDate = null,
        CancellationToken cancellationToken = default) =>
        edits.UpdateAsync(MoveDirection.Vendor, new DraftInvoiceEdit(bill, update, add, remove, supplierId, reference, billDate), cancellationToken);

    [McpServerTool(Name = "odoo_search_vendor_bills", Title = "Search vendor bills", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Lists supplier bills and supplier refunds, newest first, at most 50 with the total count. Each carries " +
        "Odoo's number and the supplier's own bill number (reference). Amounts are strings in the bill currency's decimals.")]
    public Task<InvoiceSearchResult> SearchVendorBillsAsync(
        [Description("Odoo partner id of the supplier (from odoo_search_partners).")] int? partnerId = null,
        [Description("draft, posted or cancel.")] string? state = null,
        [Description("not_paid, partial, in_payment, paid or reversed.")] string? paymentState = null,
        [Description("Bill date from, YYYY-MM-DD.")] DateOnly? dateFrom = null,
        [Description("Bill date to, YYYY-MM-DD.")] DateOnly? dateTo = null,
        [Description("bill, refund or all (default).")] string? type = null,
        CancellationToken cancellationToken = default) =>
        invoices.SearchAsync(MoveDirection.Vendor, new InvoiceSearch(partnerId, state, paymentState, dateFrom, dateTo, type), cancellationToken);

    [McpServerTool(Name = "odoo_get_vendor_bill", Title = "Vendor bill detail", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Returns one supplier bill or refund with its lines and tax amounts (VAT and timbre fiscal).")]
    public Task<InvoiceDetail> GetVendorBillAsync(
        [Description("Odoo's number, e.g. BILL/2026/11/0001, or the record id.")] string bill,
        CancellationToken cancellationToken = default) =>
        invoices.GetAsync(MoveDirection.Vendor, bill, cancellationToken);
}
