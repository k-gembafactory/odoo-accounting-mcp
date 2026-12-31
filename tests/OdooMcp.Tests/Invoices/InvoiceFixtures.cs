using System.Net;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>Responses captured from a local Odoo 19 with l10n_tn (ids and amounts as Odoo returned them).</summary>
internal static class InvoiceFixtures
{
    public const string Inv1 = """
        {"id": 1, "name": "INV/2026/00001", "move_type": "out_invoice", "partner_id": [13, "Client Alpha SARL"], "ref": false,
         "invoice_date": "2026-09-14", "invoice_date_due": "2026-10-14", "currency_id": [131, "TND"], "amount_untaxed": 1000.0,
         "amount_tax": 192.0, "amount_total": 1192.0, "amount_residual": 1192.0, "state": "posted", "payment_state": "not_paid"}
        """;

    public const string Refund = """
        {"id": 6, "name": "RINV/2026/00001", "move_type": "out_refund", "partner_id": [13, "Client Alpha SARL"], "ref": "Erreur de prix",
         "invoice_date": "2026-11-26", "invoice_date_due": "2026-12-26", "currency_id": [131, "TND"], "amount_untaxed": 200.0,
         "amount_tax": 39.0, "amount_total": 239.0, "amount_residual": 239.0, "state": "posted", "payment_state": "not_paid"}
        """;

    public const string EuroInvoice = """
        {"id": 5, "name": "INV/2026/00004", "move_type": "out_invoice", "partner_id": [14, "Omega GmbH"], "ref": false,
         "invoice_date": "2026-08-20", "invoice_date_due": "2026-09-19", "currency_id": [126, "EUR"], "amount_untaxed": 1200.0,
         "amount_tax": 0.0, "amount_total": 1200.0, "amount_residual": 1200.0, "state": "posted", "payment_state": "not_paid"}
        """;

    public const string Draft = """
        {"id": 7, "name": false, "move_type": "out_invoice", "partner_id": [13, "Client Alpha SARL"], "ref": false,
         "invoice_date": false, "invoice_date_due": "2026-11-28", "currency_id": [131, "TND"], "amount_untaxed": 100.0,
         "amount_tax": 20.0, "amount_total": 120.0, "amount_residual": 120.0, "state": "draft", "payment_state": "not_paid"}
        """;

    public const string Inv1Lines = """
        [{"id": 1, "name": "Consulting", "display_type": "product", "quantity": 2.0, "price_unit": 500.0, "tax_ids": [1, 8],
          "price_subtotal": 1000.0, "amount_currency": -1000.0, "tax_line_id": false},
         {"id": 2, "name": "19%", "display_type": "tax", "quantity": 0.0, "price_unit": 0.0, "tax_ids": [], "price_subtotal": 0.0,
          "amount_currency": -190.0, "tax_line_id": [1, "19%"]},
         {"id": 3, "name": "1DT TS", "display_type": "tax", "quantity": 0.0, "price_unit": 0.0, "tax_ids": [], "price_subtotal": 0.0,
          "amount_currency": -2.0, "tax_line_id": [8, "1DT TS"]}]
        """;

    public const string Currencies = """[{"id": 126, "name": "EUR", "decimal_places": 2}, {"id": 131, "name": "TND", "decimal_places": 3}]""";
    public const string Taxes = """[{"id": 1, "name": "19%"}, {"id": 8, "name": "1DT TS"}]""";

    public static StubHttpHandler Odoo(string moves, int count = -1, string lines = Inv1Lines) => StubHttpHandler.Routes(new Dictionary<string, string>
    {
        ["/json/2/account.move/search_read"] = moves,
        ["/json/2/account.move/search_count"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["/json/2/account.move.line/search_read"] = lines,
        ["/json/2/res.currency/search_read"] = Currencies,
        ["/json/2/account.tax/search_read"] = Taxes,
    });

    public static StubHttpHandler NotFound() => new((_, _) => Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, "[]")));
}
