using System.Globalization;
using ModelContextProtocol;
using OdooMcp.Configuration;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

/// <summary>A change to one existing line; null fields stay as they are.</summary>
public sealed record DraftLineUpdate(int LineId, string? Description = null, decimal? Quantity = null, decimal? UnitPrice = null, decimal? VatRate = null);

/// <param name="Invoice">The draft's id, as returned by odoo_create_draft_invoice or odoo_get_customer_invoice.</param>
public sealed record DraftInvoiceEdit(
    string Invoice,
    IReadOnlyList<DraftLineUpdate>? Update = null,
    IReadOnlyList<DraftInvoiceLine>? Add = null,
    IReadOnlyList<int>? Remove = null,
    int? PartnerId = null,
    string? Reference = null,
    DateOnly? InvoiceDate = null);

/// <summary>
/// Edits a draft customer invoice in a single Odoo write. The timbre is placed again over the
/// final lines, so it stays exactly 1 TND (or none for an export customer) whatever changed.
/// </summary>
public sealed class DraftInvoiceEditService(OdooClient odoo, InvoiceService invoices, TaxResolver taxes, OdooSettings settings)
{
    public const string EditNote = "Brouillon modifié via Claude (MCP)";

    private static readonly string[] _lineFields = ["name", "quantity", "price_unit", "tax_ids"];
    private static readonly string[] _productKind = ["product"];

    public Task<DraftInvoiceResult> UpdateAsync(DraftInvoiceEdit edit, CancellationToken cancellationToken) =>
        UpdateAsync(MoveDirection.Customer, edit, cancellationToken);

    /// <summary>
    /// For a customer invoice the timbre follows the customer (domestic or not). A supplier bill
    /// keeps what it had: one that carried the timbre keeps it, one that did not stays without.
    /// </summary>
    public async Task<DraftInvoiceResult> UpdateAsync(MoveDirection direction, DraftInvoiceEdit edit, CancellationToken cancellationToken)
    {
        var (use, documents, action) = direction switch
        {
            MoveDirection.Customer => ("sale", "invoices", "action_move_out_invoice_type"),
            MoveDirection.Vendor => ("purchase", "bills", "action_move_in_invoice_type"),
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Unknown direction"),
        };
        var updates = edit.Update ?? [];
        var additions = edit.Add ?? [];
        var removals = edit.Remove ?? [];
        if (updates.Count + additions.Count + removals.Count == 0 && edit.PartnerId is null && edit.Reference is null && edit.InvoiceDate is null)
        {
            throw new McpException("Nothing to change: give lines to update, add or remove, or a new partner, reference or date");
        }

        Validate(updates, additions);
        var invoice = (await invoices.GetAsync(direction, edit.Invoice, cancellationToken)).Invoice;
        if (invoice.State != "draft")
        {
            throw new McpException($"{invoice.Number ?? edit.Invoice} is {invoice.State}; only draft {documents} can be edited");
        }

        var timbreId = await taxes.TimbreAsync(use, cancellationToken);
        var existing = await LinesAsync(invoice.Id, timbreId, cancellationToken);
        CheckLineIds(existing, updates.Select(u => u.LineId).Concat(removals));

        var partnerId = edit.PartnerId ?? invoice.PartnerId ?? throw new McpException("The document has no partner; give partnerId");
        var domestic = await new PartnerCountry(odoo).IsDomesticAsync(partnerId, cancellationToken);
        var wantsTimbre = domestic && (direction == MoveDirection.Customer || existing.Any(l => l.HasTimbre));
        var vatIds = await VatIdsAsync(updates.Select(u => u.VatRate).Concat(additions.Select(a => (decimal?)a.VatRate)), use, cancellationToken);

        var values = new Dictionary<string, object>();
        if (edit.PartnerId is { } newPartner)
        {
            values["partner_id"] = newPartner;
        }

        if (!string.IsNullOrWhiteSpace(edit.Reference))
        {
            values["ref"] = edit.Reference.Trim();
        }

        if (edit.InvoiceDate is { } date)
        {
            values["invoice_date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        values["invoice_line_ids"] = Commands(existing, updates, additions, removals, vatIds, wantsTimbre ? timbreId : null);

        // One write: Odoo applies it in one transaction, and refuses it if the invoice was
        // posted since it was read.
        await odoo.CallAsync("account.move", "write", [invoice.Id], new { vals = values }, cancellationToken);
        await odoo.NoteAsync("account.move", invoice.Id, EditNote, cancellationToken);

        var detail = await invoices.GetAsync(direction, invoice.Id.ToString(CultureInfo.InvariantCulture), cancellationToken);
        var link = new Uri(settings.LinkBase, $"odoo/action-account.{action}/{invoice.Id}").ToString();
        var document = direction == MoveDirection.Vendor ? "bill" : "invoice";
        return new DraftInvoiceResult(detail, wantsTimbre, link, $"Draft {document} updated; review and post it in Odoo");
    }

    private static List<object> Commands(
        List<ExistingLine> existing,
        IReadOnlyList<DraftLineUpdate> updates,
        IReadOnlyList<DraftInvoiceLine> additions,
        IReadOnlyList<int> removals,
        Dictionary<decimal, int> vatIds,
        int? timbreId)
    {
        var updatesById = updates.ToDictionary(u => u.LineId);
        var kept = existing.Where(l => !removals.Contains(l.Id) && !l.IsTimbreLine).Select(l =>
        {
            var update = updatesById.GetValueOrDefault(l.Id);
            return (Line: l, Update: update, Quantity: update?.Quantity ?? l.Quantity, VatId: update?.VatRate is { } rate ? vatIds[rate] : l.VatId);
        }).ToList();

        if (kept.Count + additions.Count == 0)
        {
            throw new McpException("An invoice needs at least one line");
        }

        // The timbre carrier: the first line of quantity 1 among the kept lines, then the added ones.
        var keptCarrier = timbreId is null ? -1 : kept.FindIndex(k => k.Quantity == 1m);
        var addedCarrier = timbreId is null || keptCarrier >= 0 ? -1 : additions.ToList().FindIndex(a => a.Quantity == 1m);
        var needsTimbreLine = timbreId is not null && keptCarrier < 0 && addedCarrier < 0;

        var commands = new List<object>();
        commands.AddRange(existing.Where(l => removals.Contains(l.Id) || (l.IsTimbreLine && !needsTimbreLine)).Select(l => new object[] { 2, l.Id }));
        commands.AddRange(kept.Select((k, index) =>
        {
            var changes = new Dictionary<string, object>();
            if (k.Update?.Description is { } description)
            {
                changes["name"] = description.Trim();
            }

            if (k.Update?.Quantity is { } quantity)
            {
                changes["quantity"] = quantity;
            }

            if (k.Update?.UnitPrice is { } price)
            {
                changes["price_unit"] = price;
            }

            changes["tax_ids"] = TaxCommand(index == keptCarrier ? [k.VatId, timbreId!.Value] : [k.VatId]);
            return new object[] { 1, k.Line.Id, changes };
        }));
        commands.AddRange(additions.Select((a, index) => new object[]
        {
            0, 0, new
            {
                name = a.Description.Trim(),
                quantity = a.Quantity,
                price_unit = a.UnitPrice,
                tax_ids = TaxCommand(index == addedCarrier ? [vatIds[a.VatRate], timbreId!.Value] : [vatIds[a.VatRate]]),
            },
        }));
        if (needsTimbreLine && !existing.Any(l => l.IsTimbreLine && !removals.Contains(l.Id)))
        {
            commands.Add(new object[] { 0, 0, new { name = DraftInvoiceService.TimbreLineName, quantity = 1, price_unit = 0, tax_ids = TaxCommand([timbreId!.Value]) } });
        }

        return commands;
    }

    private static object[] TaxCommand(List<int> taxIds) => [new object[] { 6, 0, taxIds }];

    private async Task<List<ExistingLine>> LinesAsync(int invoiceId, int timbreId, CancellationToken cancellationToken)
    {
        var lines = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[] { new object[] { "move_id", "=", invoiceId }, new object[] { "display_type", "in", _productKind } },
            fields = _lineFields,
            order = "sequence, id",
        }, cancellationToken);
        return [.. lines.EnumerateArray().Select(l =>
        {
            var taxIds = l.GetProperty("tax_ids").EnumerateArray().Select(t => t.GetInt32()).ToList();
            var price = OdooMoney.Read(l, "price_unit");
            return new ExistingLine(
                OdooJson.Number(l, "id"),
                OdooMoney.Read(l, "quantity"),
                taxIds.FirstOrDefault(t => t != timbreId),
                IsTimbreLine: price == 0m && taxIds.Count == 1 && taxIds[0] == timbreId,
                HasTimbre: taxIds.Contains(timbreId));
        })];
    }

    private async Task<Dictionary<decimal, int>> VatIdsAsync(IEnumerable<decimal?> rates, string use, CancellationToken cancellationToken)
    {
        var ids = new Dictionary<decimal, int>();
        foreach (var rate in rates.OfType<decimal>().Distinct())
        {
            ids[rate] = await taxes.VatAsync(rate, use, cancellationToken);
        }

        return ids;
    }

    private static void CheckLineIds(List<ExistingLine> existing, IEnumerable<int> referenced)
    {
        var known = existing.Where(l => !l.IsTimbreLine).Select(l => l.Id).ToHashSet();
        foreach (var id in referenced.Where(id => !known.Contains(id)))
        {
            throw new McpException($"Line {id} is not a line of this invoice (lines: {string.Join(", ", known.Order())})");
        }
    }

    private static void Validate(IReadOnlyList<DraftLineUpdate> updates, IReadOnlyList<DraftInvoiceLine> additions)
    {
        foreach (var update in updates)
        {
            var where = $"Line {update.LineId}";
            if (update.Description is { } description && string.IsNullOrWhiteSpace(description))
            {
                throw new McpException($"{where}: a description cannot be empty");
            }

            if (update.Quantity is <= 0)
            {
                throw new McpException($"{where}: quantity must be greater than 0");
            }

            if (update.UnitPrice is < 0)
            {
                throw new McpException($"{where}: unit price cannot be negative");
            }

            if (update.VatRate is { } rate)
            {
                TaxResolver.RequireVatRate(rate, where);
            }
        }

        DraftInvoiceService.ValidateLines(additions, allowEmpty: true);
    }

    private sealed record ExistingLine(int Id, decimal Quantity, int VatId, bool IsTimbreLine, bool HasTimbre);
}
