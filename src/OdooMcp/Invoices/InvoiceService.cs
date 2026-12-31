using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

/// <summary>Finds and reads invoices and credit notes (<c>account.move</c>), customer or vendor side.</summary>
public sealed class InvoiceService(OdooClient odoo)
{
    public const int PageSize = 50;

    private static readonly string[] _moveFields =
    [
        "name", "move_type", "partner_id", "ref", "invoice_date", "invoice_date_due", "currency_id",
        "amount_untaxed", "amount_tax", "amount_total", "amount_residual", "state", "payment_state",
    ];

    private static readonly string[] _lineFields = ["name", "display_type", "quantity", "price_unit", "tax_ids", "price_subtotal", "amount_currency", "tax_line_id"];
    private static readonly string[] _currencyFields = ["name", "decimal_places"];
    private static readonly string[] _nameField = ["name"];
    private static readonly string[] _lineKinds = ["product", "tax"];
    private static readonly string[] _states = ["draft", "posted", "cancel"];
    private static readonly string[] _paymentStates = ["not_paid", "partial", "in_payment", "paid", "reversed"];
    private static readonly string[] _customerTypes = ["invoice", "credit_note", "all"];
    private static readonly string[] _vendorTypes = ["bill", "refund", "all"];

    public async Task<InvoiceSearchResult> SearchAsync(MoveDirection direction, InvoiceSearch filters, CancellationToken cancellationToken)
    {
        var domain = BuildDomain(direction, filters);
        var moves = await SearchMovesAsync(domain, PageSize, cancellationToken);
        var total = moves.Count < PageSize
            ? moves.Count
            : (await odoo.CallAsync("account.move", "search_count", null, new { domain }, cancellationToken)).GetInt32();
        var message = moves.Count == 0
            ? $"No {Describe(direction)} matches these filters"
            : total > moves.Count ? $"Showing {moves.Count} of {total}; narrow the filters to see the others" : null;
        return new InvoiceSearchResult(moves, total, total > moves.Count, message);
    }

    /// <param name="reference">The Odoo number (e.g. INV/2026/00001) or the record id.</param>
    public async Task<InvoiceDetail> GetAsync(MoveDirection direction, string reference, CancellationToken cancellationToken)
    {
        reference = reference.Trim();
        var domain = new List<object> { MoveTypes(direction, "all") };
        domain.Add(int.TryParse(reference, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? new object[] { "id", "=", id }
            : new object[] { "name", "=", reference });
        var moves = await SearchMovesAsync(domain, 1, cancellationToken);
        var invoice = moves.Count == 1 ? moves[0] : throw new McpException($"No {Describe(direction)} '{reference}'");

        var lines = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[] { new object[] { "move_id", "=", invoice.Id }, new object[] { "display_type", "in", _lineKinds } },
            fields = _lineFields,
            order = "sequence, id",
        }, cancellationToken);
        var decimals = await DecimalsAsync([invoice.Currency], cancellationToken);
        var places = decimals[invoice.Currency];
        var taxNames = await TaxNamesAsync(lines, cancellationToken);

        var products = lines.EnumerateArray().Where(l => OdooJson.Text(l, "display_type") == "product").Select(l => new InvoiceLine(
            OdooJson.Number(l, "id"),
            OdooJson.Text(l, "name") ?? string.Empty,
            OdooMoney.Read(l, "quantity").ToString("0.###", CultureInfo.InvariantCulture),
            OdooMoney.Format(OdooMoney.Read(l, "price_unit"), places),
            [.. l.GetProperty("tax_ids").EnumerateArray().Select(t => taxNames.GetValueOrDefault(t.GetInt32(), $"tax {t.GetInt32()}"))],
            OdooMoney.Format(OdooMoney.Read(l, "price_subtotal"), places))).ToList();
        var taxes = lines.EnumerateArray().Where(l => OdooJson.Text(l, "display_type") == "tax").Select(l => new InvoiceTax(
            OdooJson.ManyToOneName(l, "tax_line_id") ?? OdooJson.Text(l, "name") ?? string.Empty,
            OdooMoney.Format(Math.Abs(OdooMoney.Read(l, "amount_currency")), places))).ToList();
        return new InvoiceDetail(invoice, products, taxes);
    }

    private static List<object> BuildDomain(MoveDirection direction, InvoiceSearch filters)
    {
        Require("state", filters.State, _states);
        Require("paymentState", filters.PaymentState, _paymentStates);
        Require("type", filters.Type, direction == MoveDirection.Vendor ? _vendorTypes : _customerTypes);
        if (filters.DateFrom > filters.DateTo)
        {
            throw new McpException($"dateFrom {Iso(filters.DateFrom!.Value)} is after dateTo {Iso(filters.DateTo!.Value)}");
        }

        var domain = new List<object> { MoveTypes(direction, filters.Type ?? "all") };
        if (filters.PartnerId is { } partnerId)
        {
            // child_of: a company's invoices include those addressed to its contacts.
            domain.Add(new object[] { "partner_id", "child_of", partnerId });
        }

        AddIf(domain, filters.State, "state", "=");
        AddIf(domain, filters.PaymentState, "payment_state", "=");
        AddIf(domain, filters.DateFrom is { } from ? Iso(from) : null, "invoice_date", ">=");
        AddIf(domain, filters.DateTo is { } to ? Iso(to) : null, "invoice_date", "<=");
        return domain;
    }

    private async Task<List<InvoiceSummary>> SearchMovesAsync(List<object> domain, int limit, CancellationToken cancellationToken)
    {
        var records = await odoo.CallAsync("account.move", "search_read", null,
            new { domain, fields = _moveFields, limit, order = "invoice_date desc, id desc" }, cancellationToken);
        var currencies = records.EnumerateArray().Select(r => OdooJson.ManyToOneName(r, "currency_id") ?? string.Empty).Distinct().ToList();
        var decimals = currencies.Count == 0 ? [] : await DecimalsAsync(currencies, cancellationToken);
        return [.. records.EnumerateArray().Select(r => ToSummary(r, decimals))];
    }

    private static InvoiceSummary ToSummary(JsonElement move, IReadOnlyDictionary<string, int> decimals)
    {
        var currency = OdooJson.ManyToOneName(move, "currency_id") ?? string.Empty;
        var places = decimals.GetValueOrDefault(currency, 2);
        var moveType = OdooJson.Text(move, "move_type");
        return new InvoiceSummary(
            OdooJson.Number(move, "id"),
            OdooJson.Text(move, "name"),
            moveType switch
            {
                "out_refund" => "credit_note",
                "in_invoice" => "bill",
                "in_refund" => "refund",
                _ => "invoice",
            },
            OdooJson.ManyToOneId(move, "partner_id"),
            OdooJson.ManyToOneName(move, "partner_id"),
            OdooJson.Text(move, "ref"),
            OdooJson.Text(move, "invoice_date"),
            OdooJson.Text(move, "invoice_date_due"),
            currency,
            OdooMoney.Format(OdooMoney.Read(move, "amount_untaxed"), places),
            OdooMoney.Format(OdooMoney.Read(move, "amount_tax"), places),
            OdooMoney.Format(OdooMoney.Read(move, "amount_total"), places),
            OdooMoney.Format(OdooMoney.Read(move, "amount_residual"), places),
            OdooJson.Text(move, "state") ?? string.Empty,
            OdooJson.Text(move, "payment_state") ?? string.Empty);
    }

    private async Task<Dictionary<string, int>> DecimalsAsync(IReadOnlyList<string> currencies, CancellationToken cancellationToken)
    {
        var records = await odoo.CallAsync("res.currency", "search_read", null,
            new { domain = new object[] { new object[] { "name", "in", currencies } }, fields = _currencyFields }, cancellationToken);
        return records.EnumerateArray().ToDictionary(r => OdooJson.Text(r, "name") ?? string.Empty, r => OdooJson.Number(r, "decimal_places"));
    }

    private async Task<Dictionary<int, string>> TaxNamesAsync(JsonElement lines, CancellationToken cancellationToken)
    {
        var ids = lines.EnumerateArray().SelectMany(l => l.GetProperty("tax_ids").EnumerateArray().Select(t => t.GetInt32())).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var taxes = await odoo.CallAsync("account.tax", "search_read", null,
            new { domain = new object[] { new object[] { "id", "in", ids } }, fields = _nameField }, cancellationToken);
        return taxes.EnumerateArray().ToDictionary(t => OdooJson.Number(t, "id"), t => OdooJson.Text(t, "name") ?? string.Empty);
    }

    private static object[] MoveTypes(MoveDirection direction, string type)
    {
        var (invoice, refund) = direction switch
        {
            MoveDirection.Customer => ("out_invoice", "out_refund"),
            MoveDirection.Vendor => ("in_invoice", "in_refund"),
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Unknown direction"),
        };
        string[] types = type switch
        {
            "invoice" or "bill" => [invoice],
            "credit_note" or "refund" => [refund],
            _ => [invoice, refund],
        };
        return ["move_type", "in", types];
    }

    private static string Describe(MoveDirection direction) => direction switch
    {
        MoveDirection.Customer => "customer invoice or credit note",
        MoveDirection.Vendor => "vendor bill or refund",
        _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Unknown direction"),
    };

    private static void Require(string name, string? value, string[] allowed)
    {
        if (value is not null && !allowed.Contains(value, StringComparer.Ordinal))
        {
            throw new McpException($"{name} must be one of {string.Join(", ", allowed)}; got '{value}'");
        }
    }

    private static void AddIf(List<object> domain, string? value, string field, string op)
    {
        if (value is not null)
        {
            domain.Add(new object[] { field, op, value });
        }
    }

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
