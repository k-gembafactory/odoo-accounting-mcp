using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Payments;

public sealed record BankLinePartnerResult(int LineId, string Journal, string Date, string Label, string Partner, string Message);

/// <summary>
/// Sets the partner of an unreconciled bank line, so Odoo's reconciliation screen suggests that
/// partner's open items. Writes only <c>partner_id</c>; reconciled lines are refused.
/// </summary>
public sealed class BankLinePartnerService(OdooClient odoo)
{
    private static readonly string[] _lineFields = ["journal_id", "date", "payment_ref", "amount", "partner_id", "is_reconciled"];
    private static readonly string[] _nameField = ["name"];

    public async Task<BankLinePartnerResult> SetPartnerAsync(int lineId, int partnerId, CancellationToken cancellationToken)
    {
        var lines = await odoo.CallAsync("account.bank.statement.line", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", lineId } }, fields = _lineFields }, cancellationToken);
        var line = lines.GetArrayLength() == 1 ? lines[0] : throw new McpException($"No bank statement line with id {lineId}");
        if (OdooJson.Flag(line, "is_reconciled"))
        {
            throw new McpException($"Bank line {lineId} is already reconciled; its partner cannot be changed here");
        }

        var partners = await odoo.CallAsync("res.partner", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", partnerId } }, fields = _nameField }, cancellationToken);
        var partner = partners.GetArrayLength() == 1 ? OdooJson.Text(partners[0], "name") ?? string.Empty : throw new McpException($"No partner with id {partnerId}");

        await odoo.CallAsync("account.bank.statement.line", "write", [lineId], new { vals = new { partner_id = partnerId } }, cancellationToken);
        return new BankLinePartnerResult(
            lineId,
            OdooJson.ManyToOneName(line, "journal_id") ?? string.Empty,
            OdooJson.Text(line, "date") ?? string.Empty,
            OdooJson.Text(line, "payment_ref") ?? string.Empty,
            partner,
            $"Partner set: Odoo's reconciliation screen now suggests {partner}'s open items for this line");
    }
}
