using Microsoft.AspNetCore.Mvc;

namespace OdooMcp.Hosting;

/// <summary>
/// <c>POST /uploads</c>: one PDF (multipart field <c>file</c>, at most 10 MB) for a later tool call.
/// The bearer check in <see cref="HttpServer"/> covers it. Only the id and size are logged: file
/// names and content hold financial and personal data.
/// </summary>
public static class UploadEndpoint
{
    public const string Path = "/uploads";
    public const long MaxBytes = 10 * 1024 * 1024;

    private static readonly byte[] _pdfSignature = "%PDF-"u8.ToArray();
    private static readonly byte[] _byteOrderMark = [0xEF, 0xBB, 0xBF];

    public static void Map(WebApplication app) =>
        app.MapPost(Path, HandleAsync)
            // Kestrel stops reading beyond this; multipart overhead is far below 64 KB.
            .WithMetadata(new RequestSizeLimitAttribute(MaxBytes + (64 * 1024)));

    private static async Task<IResult> HandleAsync(HttpContext context, UploadStore store, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (!context.Request.HasFormContentType)
        {
            return Results.Problem("Send the file as multipart/form-data in a field named 'file'", statusCode: StatusCodes.Status400BadRequest);
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
        var file = form.Files.GetFile("file");
        if (file is null)
        {
            return Results.Problem("Send the file as multipart/form-data in a field named 'file'", statusCode: StatusCodes.Status400BadRequest);
        }

        if (file.Length > MaxBytes)
        {
            return Results.Problem("The file is larger than 10 MB", statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, cancellationToken);
        var content = buffer.ToArray();
        if (!IsPdf(content))
        {
            return Results.Problem("Only PDF files are accepted", statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        string id;
        try
        {
            id = store.Add(System.IO.Path.GetFileName(file.FileName), content);
        }
        catch (InvalidOperationException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var logger = loggers.CreateLogger(typeof(UploadEndpoint));
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Stored upload {UploadId} ({Size} bytes)", id, content.Length);
        }
        return Results.Json(new { uploadId = id, fileName = System.IO.Path.GetFileName(file.FileName), size = content.LongLength, expiresAt = store.ExpiresAt(id) },
            statusCode: StatusCodes.Status201Created);
    }

    /// <summary>A PDF signature, after an optional UTF-8 byte-order mark (some banks' statements carry one).</summary>
    internal static bool IsPdf(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(_byteOrderMark))
        {
            content = content[_byteOrderMark.Length..];
        }

        return content.StartsWith(_pdfSignature);
    }
}
