namespace OdooMcp.Invoices;

/// <summary>Which side of the ledger: customer invoices and credit notes, or vendor bills and refunds.</summary>
public enum MoveDirection
{
    Customer,
    Vendor,
}

/// <summary>Filters for an invoice search. Every one is optional.</summary>
/// <param name="State">draft, posted or cancel.</param>
/// <param name="PaymentState">not_paid, partial, in_payment, paid or reversed.</param>
/// <param name="Type">Customer side: invoice, credit_note or all (default). Vendor side: bill, refund or all.</param>
public sealed record InvoiceSearch(
    int? PartnerId = null,
    string? State = null,
    string? PaymentState = null,
    DateOnly? DateFrom = null,
    DateOnly? DateTo = null,
    string? Type = null);

/// <summary>
/// One invoice or credit note. Amounts are strings with the currency's decimals (TND 3, EUR 2),
/// so <c>1234.560</c> is not reported as <c>1234.56</c>.
/// </summary>
public sealed record InvoiceSummary(
    int Id,
    string? Number,
    string Type,
    int? PartnerId,
    string? Partner,
    string? Reference,
    string? InvoiceDate,
    string? DueDate,
    string Currency,
    string Untaxed,
    string Tax,
    string Total,
    string AmountDue,
    string State,
    string PaymentState);

public sealed record InvoiceSearchResult(IReadOnlyList<InvoiceSummary> Invoices, int Total, bool Truncated, string? Message);

/// <param name="Id">Odoo line id, used to change or remove the line on a draft.</param>
public sealed record InvoiceLine(int Id, string Description, string Quantity, string UnitPrice, IReadOnlyList<string> Taxes, string Subtotal)
{
    // Records compare collections by reference; compare the tax names by value.
    public bool Equals(InvoiceLine? other) =>
        other is not null && Id == other.Id && Description == other.Description && Quantity == other.Quantity
        && UnitPrice == other.UnitPrice && Subtotal == other.Subtotal && Taxes.SequenceEqual(other.Taxes);

    public override int GetHashCode() => HashCode.Combine(Id, Description, Quantity, UnitPrice, Subtotal, Taxes.Count);
}

public sealed record InvoiceTax(string Name, string Amount);

public sealed record InvoiceDetail(InvoiceSummary Invoice, IReadOnlyList<InvoiceLine> Lines, IReadOnlyList<InvoiceTax> Taxes);
