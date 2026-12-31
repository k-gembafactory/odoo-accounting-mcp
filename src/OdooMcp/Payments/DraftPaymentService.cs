using System.Globalization;
using ModelContextProtocol;
using OdooMcp.Configuration;
using OdooMcp.Odoo;
using OdooMcp.Receivables;

namespace OdooMcp.Payments;

/// <param name="Document">The invoice, bill or refund's number, or its id.</param>
/// <param name="Journal">Bank or cash journal: name, code, IBAN or card number.</param>
public sealed record DraftPaymentRequest(string Document, decimal Amount, string Journal, DateOnly? Date = null, string? Memo = null);

/// <param name="Direction">inbound (money received) or outbound (money paid).</param>
public sealed record PaymentSummary(int Id, string State, string Direction, string Amount, string Currency, string? Journal, string? Date, string? Memo, string? Partner);

public sealed record DraftPaymentResult(PaymentSummary Payment, string Document, string Link, string Message);

/// <summary>
/// Prepares draft payments against posted invoices, bills and refunds. Never posts: confirming in
/// Odoo posts the payment, and it is then matched to the document by a person or through bank
/// reconciliation (confirming alone does not settle the document; seen on Odoo 19, 28/11/2026).
/// </summary>
public sealed class DraftPaymentService(OdooClient odoo, TimeProvider clock, OdooSettings settings)
{
    private static readonly string[] _moveFields = ["name", "move_type", "state", "payment_state", "amount_residual", "currency_id", "commercial_partner_id"];
    private static readonly string[] _moveTypes = ["out_invoice", "out_refund", "in_invoice", "in_refund"];
    private static readonly string[] _paymentFields = ["name", "state", "amount", "currency_id", "journal_id", "date", "memo", "partner_id", "payment_type"];
    private static readonly string[] _currencyFields = ["name", "decimal_places"];

    public async Task<DraftPaymentResult> CreateAsync(DraftPaymentRequest request, CancellationToken cancellationToken)
    {
        if (request.Amount <= 0)
        {
            throw new McpException("The amount must be greater than 0");
        }

        var document = await DocumentAsync(request.Document, cancellationToken);
        var decimals = await DecimalsAsync(document.Currency, cancellationToken);
        if (request.Amount > document.Due)
        {
            throw new McpException($"{request.Amount.ToString(CultureInfo.InvariantCulture)} is more than the " +
                $"{OdooMoney.Format(document.Due, decimals)} {document.Currency} still due on {document.Number}");
        }

        var journal = await new BankJournals(odoo).FindAsync(request.Journal, cancellationToken);
        if (journal.Currency != document.Currency)
        {
            throw new McpException($"Journal {journal.Name} is in {journal.Currency} but {document.Number} is in {document.Currency}; use a {document.Currency} journal");
        }

        var (paymentType, partnerType) = document.MoveType switch
        {
            "out_invoice" => ("inbound", "customer"),
            "out_refund" => ("outbound", "customer"),
            "in_invoice" => ("outbound", "supplier"),
            "in_refund" => ("inbound", "supplier"),
            _ => throw new McpException($"{document.Number} is not an invoice, bill or refund"),
        };
        var date = request.Date ?? DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(ReceivableService.TunisOffset).DateTime);

        var id = await odoo.CreateAsync("account.payment", new
        {
            payment_type = paymentType,
            partner_type = partnerType,
            partner_id = document.PartnerId,
            amount = request.Amount,
            journal_id = journal.Id,
            date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            memo = string.IsNullOrWhiteSpace(request.Memo) ? document.Number : request.Memo.Trim(),
            invoice_ids = new object[] { new object[] { 6, 0, new[] { document.Id } } },
        }, cancellationToken);

        var payment = await ReadAsync(id, decimals, cancellationToken);
        var action = partnerType == "customer" ? "action_account_payments" : "action_account_payments_payable";
        var link = new Uri(settings.LinkBase, $"odoo/action-account.{action}/{id}").ToString();
        return new DraftPaymentResult(payment, document.Number, link,
            $"Draft payment created. Confirming it in Odoo posts it; it then still needs matching on {document.Number} " +
            "(Outstanding payments → Add) or through bank reconciliation before the invoice shows as paid.");
    }

    private async Task<Document> DocumentAsync(string reference, CancellationToken cancellationToken)
    {
        reference = reference.Trim();
        object[] match = int.TryParse(reference, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? ["id", "=", id] : ["name", "=", reference];
        var moves = await odoo.CallAsync("account.move", "search_read", null, new
        {
            domain = new object[] { new object[] { "move_type", "in", _moveTypes }, match },
            fields = _moveFields,
            limit = 1,
        }, cancellationToken);
        if (moves.GetArrayLength() != 1)
        {
            throw new McpException($"No invoice, bill or refund '{reference}'");
        }

        var move = moves[0];
        var number = OdooJson.Text(move, "name") ?? reference;
        var state = OdooJson.Text(move, "state");
        if (state != "posted")
        {
            throw new McpException($"Only posted invoices and bills can be paid; {number} is {state}");
        }

        var due = OdooMoney.Read(move, "amount_residual");
        if (OdooJson.Text(move, "payment_state") is "paid" or "in_payment" or "reversed" || due <= 0)
        {
            throw new McpException($"{number} is already paid");
        }

        return new Document(
            OdooJson.Number(move, "id"),
            number,
            OdooJson.Text(move, "move_type") ?? string.Empty,
            OdooJson.ManyToOneId(move, "commercial_partner_id") ?? throw new McpException($"{number} has no partner"),
            OdooJson.ManyToOneName(move, "currency_id") ?? "TND",
            due);
    }

    private async Task<PaymentSummary> ReadAsync(int id, int decimals, CancellationToken cancellationToken)
    {
        var payments = await odoo.CallAsync("account.payment", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", id } }, fields = _paymentFields }, cancellationToken);
        var p = payments.GetArrayLength() == 1 ? payments[0] : throw new OdooRequestException($"Odoo returned no payment {id}");
        return new PaymentSummary(
            id,
            OdooJson.Text(p, "state") ?? string.Empty,
            OdooJson.Text(p, "payment_type") ?? string.Empty,
            OdooMoney.Format(OdooMoney.Read(p, "amount"), decimals),
            OdooJson.ManyToOneName(p, "currency_id") ?? string.Empty,
            OdooJson.ManyToOneName(p, "journal_id"),
            OdooJson.Text(p, "date"),
            OdooJson.Text(p, "memo"),
            OdooJson.ManyToOneName(p, "partner_id"));
    }

    private async Task<int> DecimalsAsync(string currency, CancellationToken cancellationToken)
    {
        var currencies = await odoo.CallAsync("res.currency", "search_read", null,
            new { domain = new object[] { new object[] { "name", "=", currency } }, fields = _currencyFields, limit = 1 }, cancellationToken);
        return currencies.EnumerateArray().Where(c => OdooJson.Text(c, "name") == currency)
            .Select(c => OdooJson.Number(c, "decimal_places")).FirstOrDefault(2);
    }

    private sealed record Document(int Id, string Number, string MoveType, int PartnerId, string Currency, decimal Due);
}
