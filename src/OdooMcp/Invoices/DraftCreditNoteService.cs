using System.Globalization;
using ModelContextProtocol;
using OdooMcp.Configuration;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

/// <summary>Part of an invoice line to credit; null fields credit the line as invoiced.</summary>
public sealed record CreditNoteLine(int LineId, decimal? Quantity = null, decimal? UnitPrice = null);

/// <param name="Lines">Null or empty for a full credit note.</param>
public sealed record DraftCreditNoteRequest(string Invoice, string Reason, IReadOnlyList<CreditNoteLine>? Lines = null);

public sealed record DraftCreditNoteResult(InvoiceDetail CreditNote, string Link, string Message);

/// <summary>
/// Prepares draft credit notes against posted customer invoices, as an <c>out_refund</c> linked
/// to the invoice. The invoice itself is never written to. A full credit note mirrors the
/// invoice, timbre included; a partial one carries VAT only (rule confirmed 28/11/2026).
/// </summary>
public sealed class DraftCreditNoteService(OdooClient odoo, InvoiceService invoices, TaxResolver taxes, OdooSettings settings)
{
    private static readonly string[] _moveFields = ["name", "state", "move_type", "partner_id", "currency_id"];
    private static readonly string[] _lineFields = ["name", "quantity", "price_unit", "tax_ids"];
    private static readonly string[] _productKind = ["product"];
    private static readonly string[] _customerMoveTypes = ["out_invoice", "out_refund"];

    public async Task<DraftCreditNoteResult> CreateAsync(DraftCreditNoteRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new McpException("A reason is required; it becomes the credit note's reference");
        }

        var origin = await OriginAsync(request.Invoice, cancellationToken);
        var lines = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[] { new object[] { "move_id", "=", origin.Id }, new object[] { "display_type", "in", _productKind } },
            fields = _lineFields,
            order = "sequence, id",
        }, cancellationToken);
        var originLines = lines.EnumerateArray().Select(l => new OriginLine(
            OdooJson.Number(l, "id"),
            OdooJson.Text(l, "name") ?? string.Empty,
            OdooMoney.Read(l, "quantity"),
            OdooMoney.Read(l, "price_unit"),
            [.. l.GetProperty("tax_ids").EnumerateArray().Select(t => t.GetInt32())])).ToList();

        var creditLines = request.Lines is { Count: > 0 } chosen
            ? await PartialAsync(origin.Number, originLines, chosen, cancellationToken)
            : [.. originLines.Select(l => Line(l.Name, l.Quantity, l.UnitPrice, l.TaxIds))];

        var values = new Dictionary<string, object>
        {
            ["move_type"] = "out_refund",
            ["partner_id"] = origin.PartnerId,
            ["currency_id"] = origin.CurrencyId,
            ["reversed_entry_id"] = origin.Id,
            ["invoice_origin"] = origin.Number,
            ["ref"] = request.Reason.Trim(),
            ["invoice_line_ids"] = creditLines,
        };
        var id = await odoo.CreateAsync("account.move", values, cancellationToken);
        var detail = await invoices.GetAsync(MoveDirection.Customer, id.ToString(CultureInfo.InvariantCulture), cancellationToken);
        var link = new Uri(settings.LinkBase, $"odoo/action-account.action_move_out_refund_type/{id}").ToString();
        return new DraftCreditNoteResult(detail, link, $"Draft credit note against {origin.Number} created; review and post it in Odoo");
    }

    private async Task<List<object[]>> PartialAsync(string number, List<OriginLine> originLines, IReadOnlyList<CreditNoteLine> chosen, CancellationToken cancellationToken)
    {
        var byId = originLines.ToDictionary(l => l.Id);
        foreach (var line in chosen.Where(c => !byId.ContainsKey(c.LineId)))
        {
            throw new McpException($"Line {line.LineId} is not a line of {number} (lines: {string.Join(", ", byId.Keys.Order())})");
        }

        var timbreId = await taxes.TimbreAsync("sale", cancellationToken);
        return [.. chosen.Select(c =>
        {
            var origin = byId[c.LineId];
            var quantity = c.Quantity ?? origin.Quantity;
            var price = c.UnitPrice ?? origin.UnitPrice;
            if (quantity <= 0 || quantity > origin.Quantity)
            {
                throw new McpException($"Line {c.LineId}: cannot credit {quantity.ToString("0.###", CultureInfo.InvariantCulture)} of the {origin.Quantity.ToString("0.###", CultureInfo.InvariantCulture)} invoiced");
            }

            if (price < 0 || price > origin.UnitPrice)
            {
                throw new McpException($"Line {c.LineId}: cannot credit a unit price of {price.ToString("0.###", CultureInfo.InvariantCulture)} above the invoiced {origin.UnitPrice.ToString("0.###", CultureInfo.InvariantCulture)}");
            }

            return Line(origin.Name, quantity, price, [.. origin.TaxIds.Where(t => t != timbreId)]);
        })];
    }

    private async Task<Origin> OriginAsync(string reference, CancellationToken cancellationToken)
    {
        reference = reference.Trim();
        object[] match = int.TryParse(reference, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? ["id", "=", id]
            : ["name", "=", reference];
        var moves = await odoo.CallAsync("account.move", "search_read", null, new
        {
            domain = new object[] { new object[] { "move_type", "in", _customerMoveTypes }, match },
            fields = _moveFields,
            limit = 1,
        }, cancellationToken);
        if (moves.GetArrayLength() != 1)
        {
            throw new McpException($"No customer invoice '{reference}'");
        }

        var move = moves[0];
        var number = OdooJson.Text(move, "name") ?? reference;
        if (OdooJson.Text(move, "move_type") == "out_refund")
        {
            throw new McpException($"{number} is a credit note; only invoices can be credited");
        }

        if (OdooJson.Text(move, "state") != "posted")
        {
            throw new McpException($"Only posted invoices can be credited; {number} is {OdooJson.Text(move, "state")}");
        }

        return new Origin(
            OdooJson.Number(move, "id"),
            number,
            OdooJson.ManyToOneId(move, "partner_id") ?? throw new McpException($"{number} has no customer"),
            OdooJson.ManyToOneId(move, "currency_id") ?? throw new McpException($"{number} has no currency"));
    }

    private static object[] Line(string name, decimal quantity, decimal unitPrice, List<int> taxIds) =>
        [0, 0, new { name, quantity, price_unit = unitPrice, tax_ids = new object[] { new object[] { 6, 0, taxIds } } }];

    private sealed record Origin(int Id, string Number, int PartnerId, int CurrencyId);

    private sealed record OriginLine(int Id, string Name, decimal Quantity, decimal UnitPrice, List<int> TaxIds);
}
