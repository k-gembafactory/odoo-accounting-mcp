using System.Net;
using System.Text;

namespace OdooMcp.Tests.Support;

/// <summary>Answers HTTP requests from a delegate and records what was sent.</summary>
internal sealed class StubHttpHandler(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> respond)
    : HttpMessageHandler
{
    private readonly List<RecordedRequest> _requests = [];

    public IReadOnlyList<RecordedRequest> Requests => _requests;

    public static StubHttpHandler Json(HttpStatusCode status, string body) =>
        new((_, _) => Task.FromResult(JsonResponse(status, body)));

    /// <summary>Answers 200 with the body registered for the request path, 404 otherwise.</summary>
    public static StubHttpHandler Routes(IReadOnlyDictionary<string, string> bodiesByPath) => new((request, _) =>
        Task.FromResult(bodiesByPath.TryGetValue(request.Uri.AbsolutePath, out var body)
            ? JsonResponse(HttpStatusCode.OK, body)
            : JsonResponse(HttpStatusCode.NotFound, """{"name": "NotFound", "message": "no stub for this path"}""")));

    public static HttpResponseMessage JsonResponse(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Read before the body is buffered below: a streamed body has no length yet.
        var contentLength = request.Content?.Headers.ContentLength;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedRequest(
            request.Method,
            request.RequestUri!,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-Odoo-Database", out var db) ? db.Single() : null,
            request.Headers.UserAgent.ToString(),
            body,
            contentLength);
        _requests.Add(recorded);
        return await respond(recorded, cancellationToken);
    }
}

internal sealed record RecordedRequest(
    HttpMethod Method,
    Uri Uri,
    string? Authorization,
    string? Database,
    string UserAgent,
    string? Body,
    long? ContentLength);
