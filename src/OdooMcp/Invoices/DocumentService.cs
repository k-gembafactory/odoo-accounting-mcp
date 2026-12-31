using System.Globalization;
using OdooMcp.Hosting;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

public sealed record AttachedDocument(InvoiceSummary Bill, int AttachmentId, string FileName, string Message);

/// <summary>
/// Attaches an uploaded PDF to a vendor bill: an <c>ir.attachment</c> on the bill, then a chatter
/// note carrying it, which makes it the bill's main document (what Odoo shows beside the bill).
/// Allowed on posted bills too: attaching changes no accounting.
/// </summary>
public sealed class DocumentService(OdooClient odoo, InvoiceService invoices, UploadStore uploads)
{
    public async Task<AttachedDocument> AttachToBillAsync(string bill, string uploadId, CancellationToken cancellationToken)
    {
        // The upload first: an expired one must fail before anything reaches Odoo.
        var upload = uploads.Get(uploadId);
        var target = (await invoices.GetAsync(MoveDirection.Vendor, bill, cancellationToken)).Invoice;

        var created = await odoo.CallAsync("ir.attachment", "create", null, new
        {
            vals_list = new[]
            {
                new
                {
                    name = upload.FileName,
                    datas = Convert.ToBase64String(upload.Content.Span),
                    res_model = "account.move",
                    res_id = target.Id,
                    mimetype = "application/pdf",
                },
            },
        }, cancellationToken);
        var attachmentId = created.ValueKind == System.Text.Json.JsonValueKind.Array && created.GetArrayLength() == 1
            ? created[0].GetInt32()
            : throw new OdooRequestException("Odoo's ir.attachment.create returned no single id");

        await odoo.CallAsync("account.move", "message_post", [target.Id], new
        {
            body = $"Document joint via Claude (MCP) : {upload.FileName}",
            message_type = "comment",
            subtype_xmlid = "mail.mt_note",
            attachment_ids = new[] { attachmentId },
        }, cancellationToken);

        return new AttachedDocument(target, attachmentId, upload.FileName,
            $"Attached {upload.FileName} to {target.Number ?? "draft bill " + target.Id.ToString(CultureInfo.InvariantCulture)}");
    }
}
