namespace OdooMcp.Odoo;

public enum OdooOperationKind
{
    Read,
    Write,
}

/// <summary>One model method the server may call.</summary>
public sealed record OdooOperation(string Model, string Method, OdooOperationKind Kind);

/// <summary>
/// Every model method the server may call. Anything else is refused before a request is sent,
/// so posting, paying or deleting cannot happen even through a bug. Writes are limited to
/// <c>create</c>, <c>write</c> and <c>message_post</c> on draftable records, plus the three
/// methods that reconcile a bank line through OCA <c>account_reconcile_oca</c>; each story adds
/// the operations it needs here, and <c>OdooAllowlistTests</c> guards the rules.
/// </summary>
public sealed class OdooAllowlist
{
    private readonly Dictionary<(string Model, string Method), OdooOperationKind> _operations;

    public OdooAllowlist(IEnumerable<OdooOperation> operations)
    {
        Operations = [.. operations];
        _operations = Operations.ToDictionary(o => (o.Model, o.Method), o => o.Kind);
    }

    public static OdooAllowlist Default { get; } = new(
    [
        // OMCP-01: identify the session.
        new("res.users", "context_get", OdooOperationKind.Read),
        new("res.users", "read", OdooOperationKind.Read),

        // OMCP-03: find and read partners.
        new("res.partner", "search_read", OdooOperationKind.Read),
        new("res.partner", "search_count", OdooOperationKind.Read),

        // OMCP-04: create a partner (and note it in its chatter).
        new("res.partner", "create", OdooOperationKind.Write),
        new("res.partner", "message_post", OdooOperationKind.Write),
        new("res.country", "search_read", OdooOperationKind.Read),

        // OMCP-05: find and read invoices.
        new("account.move", "search_read", OdooOperationKind.Read),
        new("account.move", "search_count", OdooOperationKind.Read),
        new("account.move.line", "search_read", OdooOperationKind.Read),
        new("account.tax", "search_read", OdooOperationKind.Read),
        new("res.currency", "search_read", OdooOperationKind.Read),

        // OMCP-09: prepare a draft customer invoice (and note it in its chatter).
        new("account.move", "create", OdooOperationKind.Write),
        new("account.move", "message_post", OdooOperationKind.Write),

        // OMCP-10: edit a draft customer invoice.
        new("account.move", "write", OdooOperationKind.Write),

        // OMCP-13: the company's default purchase tax, to pick among 19% Assets, LE, OLP, ...
        new("res.company", "search_read", OdooOperationKind.Read),

        // OMCP-14: trial balance and general ledger.
        new("account.move.line", "formatted_read_group", OdooOperationKind.Read),
        new("account.move.line", "search_count", OdooOperationKind.Read),
        new("account.account", "search_read", OdooOperationKind.Read),

        // OMCB-03: attach the supplier's PDF to a vendor bill (DocumentService checks it is one).
        new("ir.attachment", "create", OdooOperationKind.Write),

        // OMCB-04: draft payments. Created only: action_post is never allowed, so they stay drafts.
        new("account.payment", "create", OdooOperationKind.Write),
        new("account.payment", "message_post", OdooOperationKind.Write),
        new("account.payment", "search_read", OdooOperationKind.Read),
        new("account.journal", "search_read", OdooOperationKind.Read),

        // OMCB-06: import bank statements (created only; never reconciled here).
        new("account.bank.statement", "create", OdooOperationKind.Write),
        new("account.bank.statement.line", "search_read", OdooOperationKind.Read),

        // OMCB-08: set the partner of an unreconciled bank line (BankLinePartnerService writes partner_id only).
        // OMCB-09: also the line's OCA reconciliation data (BankReconcileService, before reconcile_bank_line).
        new("account.bank.statement.line", "write", OdooOperationKind.Write),

        // OMCB-09 (decided with the administrator, 30/11/2026): reconcile bank lines through OCA's
        // account_reconcile_oca, only from odoo_reconcile_bank_lines with dryRun false and only for
        // the lines given. account.move.line.reconcile stays forbidden: OCA does the matching.
        new("account.bank.statement.line", "add_multiple_lines", OdooOperationKind.Write),
        new("account.bank.statement.line", "clean_reconcile", OdooOperationKind.Write),
        new("account.bank.statement.line", "reconcile_bank_line", OdooOperationKind.Write),

        // OMCB-09: read-only lookups for reconciliation and statement status.
        new("account.bank.statement.line", "search_count", OdooOperationKind.Read),
        new("account.bank.statement.line", "formatted_read_group", OdooOperationKind.Read),
        new("account.bank.statement", "search_read", OdooOperationKind.Read),
        new("account.payment", "search_count", OdooOperationKind.Read),
        new("res.currency.rate", "search_read", OdooOperationKind.Read),
        new("ir.module.module", "search_read", OdooOperationKind.Read),
    ]);

    public IReadOnlyList<OdooOperation> Operations { get; }

    /// <summary>The kind of an allowed operation, or null when it is not allowed. Case-sensitive, as Odoo is.</summary>
    public OdooOperationKind? Find(string model, string method) =>
        _operations.TryGetValue((model, method), out var kind) ? kind : null;
}
