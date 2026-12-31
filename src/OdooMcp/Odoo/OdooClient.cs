using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using OdooMcp.Configuration;

namespace OdooMcp.Odoo;

/// <summary>
/// Calls Odoo's External JSON-2 API (<c>POST /json/2/{model}/{method}</c>) with the service
/// user's API key. Each call is its own Odoo transaction. Calls are never retried: a retried
/// write could run twice.
/// </summary>
public sealed class OdooClient(HttpClient http, OdooSettings settings, OdooAllowlist allowlist, ILogger<OdooClient> logger)
{
    public const string CreationNote = "Créé via Claude (MCP)";

    private static readonly ProductInfoHeaderValue _userAgent = new("Odoo-Accounting-MCP", ServiceCollectionExtensions.ServerVersion);

    // Odoo's parameter names are snake_case and must go out exactly as written: no naming policy.
    // Relaxed escaping sends "é" as UTF-8, not é; the body is JSON for Odoo, never HTML.
    private static readonly JsonSerializerOptions _argumentOptions = new(JsonSerializerDefaults.General)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Runs <paramref name="method"/> on <paramref name="model"/>, if the allowlist permits it.</summary>
    /// <param name="ids">The records the method acts on, or null for <c>@api.model</c> methods.</param>
    /// <param name="arguments">The method's named parameters (and <c>context</c>), or null for none.</param>
    /// <returns>The method's return value. The element is detached from the response and can be kept.</returns>
    /// <exception cref="OdooOperationNotPermittedException">The operation is not allowlisted; nothing was sent.</exception>
    public async Task<JsonElement> CallAsync(
        string model, string method, IReadOnlyList<int>? ids, object? arguments, CancellationToken cancellationToken)
    {
        var kind = allowlist.Find(model, method) ?? throw new OdooOperationNotPermittedException(model, method);

        var route = $"json/2/{Uri.EscapeDataString(model)}/{Uri.EscapeDataString(method)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            // Buffered, so the request carries a Content-Length: Odoo (Werkzeug) reads a chunked
            // body as empty, which silently turns read(ids) into read() and returns [].
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(BuildBody(ids, arguments), _argumentOptions))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
            },
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        if (settings.Database is not null)
        {
            request.Headers.Add("X-Odoo-Database", settings.Database);
        }

        var result = await SendAsync(request, cancellationToken);
        if (kind == OdooOperationKind.Write && logger.IsEnabled(LogLevel.Information))
        {
            // Ids and names only: field values may hold personal or financial data.
            logger.LogInformation(
                "Odoo write by tool {Tool}: {Model}.{Method} on records {RecordIds}",
                ToolCallContext.Current ?? "(none)", model, method, ids ?? ReadIds(result));
        }

        return result;
    }

    /// <summary>
    /// Creates one record and notes in its chatter that Claude created it. The note is a second
    /// Odoo call: if it fails, the record still exists, so the id is returned and a warning logged.
    /// </summary>
    /// <returns>The new record's id.</returns>
    public async Task<int> CreateAsync(string model, object values, CancellationToken cancellationToken)
    {
        var result = await CallAsync(model, "create", null, new { vals_list = new[] { values } }, cancellationToken);
        var id = ReadIds(result) is [var single] ? single : throw new OdooRequestException($"Odoo's {model}.create returned no single id");

        await NoteAsync(model, id, CreationNote, cancellationToken);
        return id;
    }

    /// <summary>
    /// Adds an internal note to a record's chatter. Best effort: the change it records has
    /// already been made, so a failure is logged as a warning rather than failing the tool,
    /// which would invite Claude to make the change again.
    /// </summary>
    public async Task NoteAsync(string model, int id, string note, CancellationToken cancellationToken)
    {
        try
        {
            await CallAsync(model, "message_post", [id], new
            {
                body = note,
                message_type = "comment",
                subtype_xmlid = "mail.mt_note",
            }, cancellationToken);
        }
        catch (OdooException exception)
        {
            logger.LogWarning(exception, "Changed {Model} {RecordId} but could not add the chatter note", model, id);
        }
    }

    /// <summary>The server version from the public <c>/web/version</c> route, e.g. <c>19.0-20261102</c>.</summary>
    public async Task<string> GetVersionAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "web/version");
        var body = await SendAsync(request, cancellationToken);
        return body.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
            ? version.GetString()!
            : throw new OdooRequestException("Odoo's /web/version response has no version");
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.UserAgent.Add(_userAgent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Timeout);
        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            // Odoo 19: 401 is an invalid or expired key; 403 is an AccessError (a missing right).
            if (response.StatusCode is HttpStatusCode.Unauthorized)
            {
                throw new OdooAuthenticationException((int)response.StatusCode);
            }

            if (response.StatusCode is HttpStatusCode.Forbidden)
            {
                throw new OdooAccessDeniedException(ErrorMessage(body));
            }

            return response.IsSuccessStatusCode
                ? ParseSuccess(body, (int)response.StatusCode)
                : throw ParseError(body, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OdooTimeoutException(settings.Timeout);
        }
        catch (HttpRequestException exception)
        {
            throw new OdooUnreachableException(settings.Url, exception);
        }
    }

    private static JsonElement ParseSuccess(string body, int statusCode)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new OdooRequestException($"Odoo returned a response that is not JSON (HTTP {statusCode})");
        }
    }

    private static string? ErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return ReadString(document.RootElement, "message");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Keeps Odoo's error name and message; drops <c>debug</c>, which is a server traceback.</summary>
    private static OdooRequestException ParseError(string body, int statusCode)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return OdooRequestException.FromStatus(statusCode, ReadString(root, "name"), ReadString(root, "message"));
        }
        catch (JsonException)
        {
            return OdooRequestException.FromStatus(statusCode, null, null);
        }
    }

    /// <summary>JSON-2 takes the record ids as an <c>ids</c> property beside the named parameters.</summary>
    private static JsonObject BuildBody(IReadOnlyList<int>? ids, object? arguments)
    {
        var body = new JsonObject();
        if (ids is not null)
        {
            body["ids"] = JsonSerializer.SerializeToNode(ids, _argumentOptions);
        }

        if (arguments is not null && JsonSerializer.SerializeToNode(arguments, _argumentOptions) is JsonObject named)
        {
            foreach (var name in named.Select(p => p.Key).ToList())
            {
                var value = named[name];
                named.Remove(name);
                body[name] = value;
            }
        }

        return body;
    }

    /// <summary>Ids from a create result: a number, or an array of numbers.</summary>
    private static IReadOnlyList<int> ReadIds(JsonElement result) => result.ValueKind switch
    {
        JsonValueKind.Number when result.TryGetInt32(out var id) => [id],
        JsonValueKind.Array => [.. result.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number).Select(e => e.GetInt32())],
        _ => [],
    };

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
