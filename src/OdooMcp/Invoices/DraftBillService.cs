using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol;
using OdooMcp.Configuration;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

/// <summary>One line of a supplier bill.</summary>
public sealed record DraftBillLine(
    [property: Description("What was bought, as on the supplier's bill.")] string Description,
    [property: Description("Quantity, greater than 0.")] decimal Quantity,
    [property: Description("Unit price before VAT, in the bill currency.")] decimal UnitPrice,
    [property: Description("VAT rate in percent: 0, 7, 13 or 19.")] decimal VatRate,
    [property: Description("Exact purchase tax when several exist for the rate, e.g. '19% Assets' for equipment. Defaults to the company's default variant (e.g. 19% OLP).")] string? TaxName = null);

/// <param name="Reference">The supplier's own bill number, used to refuse duplicates.</param>
/// <param name="IncludeTimbre">Whether the supplier's bill carries the 1 TND timbre (domestic suppliers only).</param>
/// <param name="MoveType">bill (in_invoice) or refund (in_refund: a supplier credit note).</param>
public sealed record DraftBillRequest(
    int SupplierId,
    string Reference,
    DateOnly? BillDate,
    IReadOnlyList<DraftBillLine> Lines,
    string? Currency = null,
    bool IncludeTimbre = true,
    string MoveType = "bill");

/// <summary>Prepares draft supplier bills. Never posts; a person checks and posts them in Odoo.</summary>
public sealed class DraftBillService(OdooClient odoo, InvoiceService invoices, TaxResolver taxes, OdooSettings settings)
{
    private static readonly string[] _nameField = ["name"];

    public async Task<DraftInvoiceResult> CreateAsync(DraftBillRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Reference))
        {
            throw new McpException("The supplier's bill number (reference) is required; it is how duplicates are caught");
        }

        var reference = request.Reference.Trim();
        var (moveType, action, noun) = request.MoveType.Trim().ToLowerInvariant() switch
        {
            "bill" => ("in_invoice", "action_move_in_invoice_type", "bill"),
            "refund" => ("in_refund", "action_move_in_refund_type", "refund"),
            _ => throw new McpException($"moveType must be bill or refund, not '{request.MoveType}'"),
        };
        DraftInvoiceService.ValidateLines([.. request.Lines.Select(l => new DraftInvoiceLine(l.Description, l.Quantity, l.UnitPrice, l.VatRate))], allowEmpty: false);
        var (supplier, domestic) = await new PartnerCountry(odoo).LookupAsync(request.SupplierId, cancellationToken);
        await RefuseDuplicateAsync(request.SupplierId, supplier, reference, moveType, noun, cancellationToken);

        var planned = new List<PlannedLine>();
        foreach (var line in request.Lines)
        {
            planned.Add(new PlannedLine(line.Description, line.Quantity, line.UnitPrice,
                await taxes.VatAsync(line.VatRate, "purchase", cancellationToken, line.TaxName)));
        }

        var timbreId = domestic && request.IncludeTimbre ? await taxes.TimbreAsync("purchase", cancellationToken) : (int?)null;
        var values = new Dictionary<string, object>
        {
            ["move_type"] = moveType,
            ["partner_id"] = request.SupplierId,
            ["ref"] = reference,
        };
        if (request.BillDate is { } date)
        {
            values["invoice_date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        values["invoice_line_ids"] = TimbrePlacement.CreateCommands(planned, timbreId);
        if (request.Currency is { } currency)
        {
            values["currency_id"] = await new CurrencyLookup(odoo).IdAsync(currency, cancellationToken);
        }

        var id = await odoo.CreateAsync("account.move", values, cancellationToken);
        var detail = await invoices.GetAsync(MoveDirection.Vendor, id.ToString(CultureInfo.InvariantCulture), cancellationToken);
        var link = new Uri(settings.LinkBase, $"odoo/action-account.{action}/{id}").ToString();
        return new DraftInvoiceResult(detail, timbreId is not null, link, $"Draft {noun} created; check it against the supplier's document and post it in Odoo");
    }

    private async Task RefuseDuplicateAsync(int supplierId, string supplier, string reference, string moveType, string noun, CancellationToken cancellationToken)
    {
        var existing = await odoo.CallAsync("account.move", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "move_type", "=", moveType },
                new object[] { "partner_id", "=", supplierId },
                new object[] { "ref", "=", reference },
                new object[] { "state", "!=", "cancel" },
            },
            fields = _nameField,
            limit = 1,
        }, cancellationToken);
        if (existing.GetArrayLength() > 0)
        {
            throw new McpException($"{char.ToUpperInvariant(noun[0])}{noun[1..]} {reference} already exists for {supplier} (id {OdooJson.Number(existing[0], "id")})");
        }
    }
}
