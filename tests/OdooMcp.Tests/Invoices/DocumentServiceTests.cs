using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Hosting;
using OdooMcp.Invoices;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Invoices;

/// <summary>OMCB-03: attach the supplier's PDF to a vendor bill.</summary>
public sealed class DocumentServiceTests
{
    private static readonly byte[] _pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n% bill F-2026-118\n%%EOF\n");

    private static string Bill(string state) => $$"""
        {"id": 18, "name": "BILL/2026/11/0001", "move_type": "in_invoice", "partner_id": [15, "Fournisseur Sigma SARL"], "ref": "F-2026-118",
         "invoice_date": "2026-11-08", "invoice_date_due": "2026-11-08", "currency_id": [131, "TND"], "amount_untaxed": 1363.0,
         "amount_tax": 259.97, "amount_total": 1622.97, "amount_residual": 1622.97, "state": "{{state}}", "payment_state": "not_paid"}
        """;

    private static StubHttpHandler Odoo(string bills) => StubHttpHandler.Routes(new Dictionary<string, string>
    {
        ["/json/2/account.move/search_read"] = bills,
        ["/json/2/account.move.line/search_read"] = "[]",
        ["/json/2/res.currency/search_read"] = InvoiceFixtures.Currencies,
        ["/json/2/ir.attachment/create"] = "[513]",
        ["/json/2/account.move/message_post"] = "[120]",
    });

    private static (DocumentService Service, UploadStore Uploads) Create(StubHttpHandler odoo)
    {
        var client = TestOdoo.Client(odoo);
        var uploads = new UploadStore(TimeProvider.System);
        return (new DocumentService(client, new InvoiceService(client), uploads), uploads);
    }

    private static JsonElement Body(StubHttpHandler odoo, string path) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == path).Body!).RootElement.Clone();

    [Fact]
    public async Task AttachToBillAsync_CreatesThePdfAttachmentOnTheBill()
    {
        var odoo = Odoo($"[{Bill("draft")}]");
        var (service, uploads) = Create(odoo);
        var upload = uploads.Add("F-2026-118.pdf", _pdf);

        await service.AttachToBillAsync("18", upload, CancellationToken.None);

        Body(odoo, "/json/2/ir.attachment/create").GetProperty("vals_list")[0].GetRawText().Should().Be(
            $$"""{"name":"F-2026-118.pdf","datas":"{{Convert.ToBase64String(_pdf)}}","res_model":"account.move","res_id":18,"mimetype":"application/pdf"}""");
    }

    [Fact]
    public async Task AttachToBillAsync_PostsItInTheChatterSoItBecomesTheMainDocument()
    {
        var odoo = Odoo($"[{Bill("draft")}]");
        var (service, uploads) = Create(odoo);

        await service.AttachToBillAsync("18", uploads.Add("F-2026-118.pdf", _pdf), CancellationToken.None);

        Body(odoo, "/json/2/account.move/message_post").GetRawText().Should().Be(
            """{"ids":[18],"body":"Document joint via Claude (MCP) : F-2026-118.pdf","message_type":"comment","subtype_xmlid":"mail.mt_note","attachment_ids":[513]}""");
    }

    [Fact]
    public async Task AttachToBillAsync_ReturnsTheBillAndAttachment()
    {
        var (service, uploads) = Create(Odoo($"[{Bill("draft")}]"));

        var result = await service.AttachToBillAsync("18", uploads.Add("F-2026-118.pdf", _pdf), CancellationToken.None);

        new { result.Bill.Number, result.AttachmentId, result.FileName }.Should().BeEquivalentTo(new { Number = "BILL/2026/11/0001", AttachmentId = 513, FileName = "F-2026-118.pdf" });
    }

    [Fact]
    public async Task AttachToBillAsync_PostedBill_IsAccepted()
    {
        var odoo = Odoo($"[{Bill("posted")}]");
        var (service, uploads) = Create(odoo);

        await service.AttachToBillAsync("18", uploads.Add("F-2026-118.pdf", _pdf), CancellationToken.None);

        odoo.Requests.Should().Contain(r => r.Uri.AbsolutePath == "/json/2/ir.attachment/create");
    }

    [Fact]
    public async Task AttachToBillAsync_NotAVendorBill_IsRefusedAndNothingAttached()
    {
        var odoo = Odoo("[]");
        var (service, uploads) = Create(odoo);

        await FluentActions.Awaiting(() => service.AttachToBillAsync("INV/2026/00001", uploads.Add("x.pdf", _pdf), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("No vendor bill or refund 'INV/2026/00001'");

        odoo.Requests.Should().NotContain(r => r.Uri.AbsolutePath == "/json/2/ir.attachment/create");
    }

    [Fact]
    public async Task AttachToBillAsync_UnknownUpload_IsRefusedBeforeOdooIsCalled()
    {
        var odoo = Odoo($"[{Bill("draft")}]");
        var (service, _) = Create(odoo);

        await FluentActions.Awaiting(() => service.AttachToBillAsync("18", "0123456789abcdef", CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Upload expired or unknown; upload the file again");

        odoo.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AttachToBillAsync_OdooRejectsTheAttachment_PostsNoNote()
    {
        var odoo = new StubHttpHandler((request, _) => Task.FromResult(request.Uri.AbsolutePath switch
        {
            "/json/2/ir.attachment/create" => StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, """{"name": "AccessError", "message": "no"}"""),
            "/json/2/account.move/search_read" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"[{Bill("draft")}]"),
            "/json/2/res.currency/search_read" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, InvoiceFixtures.Currencies),
            _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "[]"),
        }));
        var (service, uploads) = Create(odoo);

        await FluentActions.Awaiting(() => service.AttachToBillAsync("18", uploads.Add("x.pdf", _pdf), CancellationToken.None))
            .Should().ThrowAsync<OdooMcp.Odoo.OdooException>();

        odoo.Requests.Should().NotContain(r => r.Uri.AbsolutePath == "/json/2/account.move/message_post");
    }
}
