using System.Globalization;
using ModelContextProtocol;
using OdooMcp.Configuration;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

/// <summary>
/// Prepares draft customer invoices. Never posts: a human reviews and posts in Odoo, which also
/// assigns the number.
/// </summary>
public sealed class DraftInvoiceService(OdooClient odoo, InvoiceService invoices, TaxResolver taxes, OdooSettings settings)
{
    public const string TimbreLineName = TimbrePlacement.TimbreLineName;

    public async Task<DraftInvoiceResult> CreateAsync(DraftInvoiceRequest request, CancellationToken cancellationToken)
    {
        ValidateLines(request.Lines, allowEmpty: false);
        var domestic = await new PartnerCountry(odoo).IsDomesticAsync(request.PartnerId, cancellationToken);
        var currencyId = request.Currency is null ? (int?)null : await new CurrencyLookup(odoo).IdAsync(request.Currency, cancellationToken);

        var vatIds = new Dictionary<decimal, int>();
        foreach (var rate in request.Lines.Select(l => l.VatRate).Distinct())
        {
            vatIds[rate] = await taxes.VatAsync(rate, "sale", cancellationToken);
        }

        var timbreId = domestic ? await taxes.TimbreAsync("sale", cancellationToken) : (int?)null;
        var values = new Dictionary<string, object>
        {
            ["move_type"] = "out_invoice",
            ["partner_id"] = request.PartnerId,
            ["invoice_line_ids"] = TimbrePlacement.CreateCommands(
                [.. request.Lines.Select(l => new PlannedLine(l.Description, l.Quantity, l.UnitPrice, vatIds[l.VatRate]))], timbreId),
        };
        if (currencyId is { } currency)
        {
            values["currency_id"] = currency;
        }

        if (request.InvoiceDate is { } date)
        {
            values["invoice_date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(request.Reference))
        {
            values["ref"] = request.Reference.Trim();
        }

        // One create call with every line: Odoo runs it in one transaction, so a rejected line
        // leaves no half-built invoice behind.
        var id = await odoo.CreateAsync("account.move", values, cancellationToken);
        var detail = await invoices.GetAsync(MoveDirection.Customer, id.ToString(CultureInfo.InvariantCulture), cancellationToken);
        var link = new Uri(settings.LinkBase, $"odoo/action-account.action_move_out_invoice_type/{id}").ToString();
        return new DraftInvoiceResult(detail, timbreId is not null, link, "Draft invoice created; review and post it in Odoo");
    }

    internal static void ValidateLines(IReadOnlyList<DraftInvoiceLine> lines, bool allowEmpty)
    {
        if (lines.Count == 0 && !allowEmpty)
        {
            throw new McpException("An invoice needs at least one line");
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var where = $"Line {i + 1}";
            if (string.IsNullOrWhiteSpace(line.Description))
            {
                throw new McpException($"{where}: a description is required");
            }

            if (line.Quantity <= 0)
            {
                throw new McpException($"{where}: quantity must be greater than 0");
            }

            if (line.UnitPrice < 0)
            {
                throw new McpException($"{where}: unit price cannot be negative; use a credit note for refunds");
            }

            TaxResolver.RequireVatRate(line.VatRate, where);
        }
    }
}
