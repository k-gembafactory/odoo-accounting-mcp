using System.ComponentModel;

namespace OdooMcp.Invoices;

/// <summary>One line of a draft invoice or bill.</summary>
public sealed record DraftInvoiceLine(
    [property: Description("What is invoiced, as it should read on the invoice.")] string Description,
    [property: Description("Quantity, greater than 0.")] decimal Quantity,
    [property: Description("Unit price before VAT, in the invoice currency.")] decimal UnitPrice,
    [property: Description("VAT rate in percent: 0, 7, 13 or 19.")] decimal VatRate);

/// <param name="Currency">ISO code (TND, EUR); null for the company currency.</param>
public sealed record DraftInvoiceRequest(
    int PartnerId,
    IReadOnlyList<DraftInvoiceLine> Lines,
    string? Currency = null,
    DateOnly? InvoiceDate = null,
    string? Reference = null);

/// <param name="TimbreApplied">True when the 1 TND timbre fiscal was added (domestic customer).</param>
/// <param name="Link">Where to review and post the draft in Odoo.</param>
public sealed record DraftInvoiceResult(InvoiceDetail Invoice, bool TimbreApplied, string Link, string Message);
