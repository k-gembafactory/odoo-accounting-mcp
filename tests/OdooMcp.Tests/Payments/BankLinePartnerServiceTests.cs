using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Odoo;
using OdooMcp.Payments;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Payments;

/// <summary>OMCB-08: set the partner of an unreconciled bank line.</summary>
public sealed class BankLinePartnerServiceTests
{
    private static string Line(bool reconciled) => $$"""
        [{"id": 14, "journal_id": [6, "Bank TND"], "date": "2026-10-20", "payment_ref": "VIREMENT TUNISIE AUTRE BANQUE MYBT000000000001",
          "amount": -1600.5, "partner_id": false, "is_reconciled": {{(reconciled ? "true" : "false")}}}]
        """;

    private static StubHttpHandler Odoo(string line, string partner = """[{"id": 15, "name": "Fournisseur Sigma SARL"}]""") => new((request, _) =>
    {
        var response = request.Uri.AbsolutePath switch
        {
            "/json/2/account.bank.statement.line/search_read" => line,
            "/json/2/res.partner/search_read" => partner,
            "/json/2/account.bank.statement.line/write" => "true",
            _ => "[]",
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, response));
    });

    private static BankLinePartnerService Service(StubHttpHandler odoo) => new(TestOdoo.Client(odoo));

    private static bool Wrote(StubHttpHandler odoo) => odoo.Requests.Any(r => r.Uri.AbsolutePath == "/json/2/account.bank.statement.line/write");

    [Fact]
    public async Task SetPartnerAsync_UnreconciledLine_WritesOnlyThePartner()
    {
        var odoo = Odoo(Line(reconciled: false));

        await Service(odoo).SetPartnerAsync(14, 15, CancellationToken.None);

        odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.bank.statement.line/write").Body
            .Should().Be("""{"ids":[14],"vals":{"partner_id":15}}""");
    }

    [Fact]
    public async Task SetPartnerAsync_UnreconciledLine_SaysWhatChanged()
    {
        var result = await Service(Odoo(Line(reconciled: false))).SetPartnerAsync(14, 15, CancellationToken.None);

        result.Should().BeEquivalentTo(new
        {
            LineId = 14,
            Journal = "Bank TND",
            Partner = "Fournisseur Sigma SARL",
            Message = "Partner set: Odoo's reconciliation screen now suggests Fournisseur Sigma SARL's open items for this line",
        }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public async Task SetPartnerAsync_ReconciledLine_IsRefusedAndNothingChanges()
    {
        var odoo = Odoo(Line(reconciled: true));

        await FluentActions.Awaiting(() => Service(odoo).SetPartnerAsync(14, 15, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Bank line 14 is already reconciled; its partner cannot be changed here");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task SetPartnerAsync_UnknownPartner_IsRefusedAndNothingChanges()
    {
        var odoo = Odoo(Line(reconciled: false), partner: "[]");

        await FluentActions.Awaiting(() => Service(odoo).SetPartnerAsync(14, 999, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("No partner with id 999");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task SetPartnerAsync_UnknownLine_IsRefused()
    {
        var odoo = Odoo("[]");

        await FluentActions.Awaiting(() => Service(odoo).SetPartnerAsync(999, 15, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("No bank statement line with id 999");

        Wrote(odoo).Should().BeFalse();
    }

    [Fact]
    public void Allowlist_StatementLinesAreNeverCreatedOrDeleted_OnlyWrittenOrReconciledThroughOca()
    {
        // OMCB-09 (30/11/2026): OCA's reconciliation methods are allowed; create and unlink still are not.
        OdooAllowlist.Default.Operations.Where(o => o.Model == "account.bank.statement.line" && o.Kind == OdooOperationKind.Write)
            .Select(o => o.Method).Should().BeEquivalentTo(["write", "add_multiple_lines", "clean_reconcile", "reconcile_bank_line"]);
    }
}
