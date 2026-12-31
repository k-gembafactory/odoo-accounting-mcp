using System.Net;

namespace OdooMcp.Tests.Support;

/// <summary>Canned Odoo 19 responses for the calls the session tool makes.</summary>
internal static class FakeOdoo
{
    public const string VersionBody = """{"version_info": [19, 0, 0, "final", 0, ""], "version": "19.0-20261102"}""";
    public const string ContextBody = """{"lang": "fr_FR", "tz": "Africa/Tunis", "uid": 7}""";
    public const string UserBody = """[{"id": 7, "name": "Claude (MCP)", "login": "claude@example.com", "company_id": [1, "Example Company"]}]""";

    public const string InvalidKeyBody = """
        {"name": "werkzeug.exceptions.Unauthorized", "message": "Invalid apikey", "arguments": ["Invalid apikey", 401],
         "context": {}, "debug": "Traceback (most recent call last):\n  File \"/usr/lib/python3/dist-packages/odoo/http.py\""}
        """;

    public static StubHttpHandler HealthyServer() => new((request, _) =>
        Task.FromResult(request.Uri.AbsolutePath switch
        {
            "/web/version" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, VersionBody),
            "/json/2/res.users/context_get" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, ContextBody),
            "/json/2/res.users/read" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, UserBody),
            _ => StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, """{"name": "NotFound", "message": "no route"}"""),
        }));

    public static StubHttpHandler RejectingKey(HttpStatusCode status = HttpStatusCode.Unauthorized) =>
        StubHttpHandler.Json(status, InvalidKeyBody);
}
