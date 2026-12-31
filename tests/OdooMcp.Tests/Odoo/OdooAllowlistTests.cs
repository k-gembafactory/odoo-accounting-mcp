using OdooMcp.Odoo;

namespace OdooMcp.Tests.Odoo;

/// <summary>OMCP-02: what the server may ever ask Odoo to do.</summary>
public sealed class OdooAllowlistTests
{
    // Methods that post, validate, pay, reconcile, cancel, archive or delete.
    private static readonly string[] _forbiddenMethods =
    [
        "unlink", "action_post", "_post", "button_cancel", "button_draft", "action_register_payment",
        "action_force_register_payment", "js_assign_outstanding_line", "reconcile", "remove_move_reconcile",
        "action_archive", "action_unarchive", "toggle_active", "action_send_and_print", "action_invoice_sent",
        "button_set_checked", "action_duplicate", "copy",
    ];

    private static readonly string[] _forbiddenModels =
    [
        "account.payment.register", "account.partial.reconcile", "account.full.reconcile",
        "account.account", "account.tax",
        "account.journal", "res.company", "res.users.apikeys", "ir.config_parameter",
    ];

    [Fact]
    public void Default_AllowsNoForbiddenMethod()
    {
        OdooAllowlist.Default.Operations.Select(o => o.Method).Should().NotIntersectWith(_forbiddenMethods);
    }

    [Fact]
    public void Default_WritesToNoPaymentReconciliationOrConfigurationModel()
    {
        OdooAllowlist.Default.Operations.Where(o => o.Kind == OdooOperationKind.Write).Select(o => o.Model)
            .Should().NotIntersectWith(_forbiddenModels);
    }

    [Fact]
    public void Default_PaymentsAreOnlyCreatedNeverChanged()
    {
        // OMCB-04 (28/11/2026): draft payments may be created; nothing may write, post or cancel them.
        OdooAllowlist.Default.Operations.Where(o => o.Model == "account.payment" && o.Kind == OdooOperationKind.Write).Select(o => o.Method)
            .Should().BeEquivalentTo(["create", "message_post"]);
    }

    [Fact]
    public void Default_StatementsAreOnlyCreated()
    {
        // OMCB-06 (28/11/2026): statements and their lines may be imported; nothing reconciles or deletes them.
        OdooAllowlist.Default.Operations.Where(o => o.Model == "account.bank.statement" && o.Kind == OdooOperationKind.Write).Select(o => o.Method)
            .Should().BeEquivalentTo(["create"]);
    }

    [Fact]
    public void Default_WritesOnlyThroughCreateWriteMessagePostOrOcaBankReconciliation()
    {
        // OMCB-09 (decided with the administrator, 30/11/2026): bank lines may be reconciled through
        // OCA's account_reconcile_oca, and only on account.bank.statement.line.
        string[] oca = ["add_multiple_lines", "clean_reconcile", "reconcile_bank_line"];
        var writes = OdooAllowlist.Default.Operations.Where(o => o.Kind == OdooOperationKind.Write).ToList();

        new
        {
            Others = writes.Where(o => !oca.Contains(o.Method)).Select(o => o.Method).Distinct().Order(),
            OcaModels = writes.Where(o => oca.Contains(o.Method)).Select(o => o.Model).Distinct(),
        }.Should().BeEquivalentTo(new { Others = new[] { "create", "message_post", "write" }, OcaModels = new[] { "account.bank.statement.line" } });
    }

    [Fact]
    public void Default_AllowsReadingTheSessionUser()
    {
        OdooAllowlist.Default.Find("res.users", "read").Should().Be(OdooOperationKind.Read);
    }

    [Fact]
    public void Find_UnknownOperation_ReturnsNull()
    {
        OdooAllowlist.Default.Find("account.move", "action_post").Should().BeNull();
    }

    [Fact]
    public void Find_IsCaseSensitive()
    {
        OdooAllowlist.Default.Find("RES.USERS", "READ").Should().BeNull();
    }
}
