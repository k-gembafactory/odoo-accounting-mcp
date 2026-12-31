using System.Net;
using OdooMcp.Odoo;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Odoo;

public sealed class OdooClientTests
{
    private static OdooClient CreateClient(StubHttpHandler handler, string? database = "example", TimeSpan? timeout = null) =>
        TestOdoo.Client(handler, TestSettings.Create(database, timeout));

    [Fact]
    public async Task CallAsync_PostsToTheJson2RouteOfTheModelAndMethod()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, "[]");

        await CreateClient(handler).CallAsync("res.users", "read", [7], null, CancellationToken.None);

        handler.Requests.Single().Uri.Should().Be(new Uri("https://odoo.test.local/json/2/res.users/read"));
    }

    [Fact]
    public async Task CallAsync_SendsTheApiKeyAsBearerToken()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, "[]");

        await CreateClient(handler).CallAsync("res.users", "read", null, null, CancellationToken.None);

        handler.Requests.Single().Authorization.Should().Be($"Bearer {TestSettings.ApiKey}");
    }

    [Fact]
    public async Task CallAsync_DatabaseConfigured_SendsDatabaseHeader()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, "[]");

        await CreateClient(handler, database: "example").CallAsync("res.users", "read", null, null, CancellationToken.None);

        handler.Requests.Single().Database.Should().Be("example");
    }

    [Fact]
    public async Task CallAsync_DatabaseNotConfigured_OmitsDatabaseHeader()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, "[]");

        await CreateClient(handler, database: null).CallAsync("res.users", "read", null, null, CancellationToken.None);

        handler.Requests.Single().Database.Should().BeNull();
    }

    [Fact]
    public async Task CallAsync_IdentifiesItselfInTheUserAgent()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, "[]");

        await CreateClient(handler).CallAsync("res.users", "read", null, null, CancellationToken.None);

        handler.Requests.Single().UserAgent.Should().StartWith("Odoo-Accounting-MCP/");
    }

    [Fact]
    public async Task CallAsync_SendsArgumentsAsNamedJsonProperties()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, "[]");

        await CreateClient(handler).CallAsync("res.users", "read", [7], new { fields = new[] { "name" } }, CancellationToken.None);

        handler.Requests.Single().Body.Should().Be("""{"ids":[7],"fields":["name"]}""");
    }

    [Fact]
    public async Task CallAsync_SendsAContentLength()
    {
        // Odoo (Werkzeug) reads a chunked request body as empty: read() then got no ids and returned [].
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, "[]");

        await CreateClient(handler).CallAsync("res.users", "read", [7], new { fields = new[] { "name" } }, CancellationToken.None);

        handler.Requests.Single().ContentLength.Should().Be(29);
    }

    [Fact]
    public async Task CallAsync_NoArguments_SendsEmptyObject()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, "{}");

        await CreateClient(handler).CallAsync("res.users", "context_get", null, null, CancellationToken.None);

        handler.Requests.Single().Body.Should().Be("{}");
    }

    [Fact]
    public async Task CallAsync_Success_ReturnsTheResponseJson()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, FakeOdoo.ContextBody);

        var result = await CreateClient(handler).CallAsync("res.users", "context_get", null, null, CancellationToken.None);

        result.GetProperty("uid").GetInt32().Should().Be(7);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Odoo rejected the API key (HTTP 401): rotate ODOO_API_KEY")]
    public async Task CallAsync_KeyRejected_ThrowsAuthenticationErrorAskingToRotate(HttpStatusCode status, string expected)
    {
        var client = CreateClient(FakeOdoo.RejectingKey(status));

        var act = () => client.CallAsync("res.users", "context_get", null, null, CancellationToken.None);

        (await act.Should().ThrowAsync<OdooAuthenticationException>()).Which.Message.Should().Be(expected);
    }

    [Fact]
    public async Task CallAsync_Forbidden_IsAPermissionErrorWithOdoosMessage()
    {
        // Odoo 19 answers 401 for an invalid or expired key and 403 for an AccessError: the user
        // lacks a right, so "rotate the key" would send the administrator the wrong way.
        var handler = StubHttpHandler.Json(HttpStatusCode.Forbidden,
            """{"name": "odoo.exceptions.AccessError", "message": "You are not allowed to create 'Bank Statement' (account.bank.statement) records."}""");

        var act = () => CreateClient(handler).CallAsync("res.users", "read", null, null, CancellationToken.None);

        (await act.Should().ThrowAsync<OdooAccessDeniedException>()).Which.Message.Should().Be(
            "Odoo refused the operation for Claude's Odoo user (HTTP 403): You are not allowed to create 'Bank Statement' " +
            "(account.bank.statement) records. Grant that user the missing access right in Odoo.");
    }

    [Fact]
    public async Task CallAsync_KeyRejected_IsNotRetried()
    {
        var handler = FakeOdoo.RejectingKey();
        var client = CreateClient(handler);

        await FluentActions.Awaiting(() => client.CallAsync("res.users", "context_get", null, null, CancellationToken.None))
            .Should().ThrowAsync<OdooAuthenticationException>();

        handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task CallAsync_OdooError_ThrowsWithOdooMessage()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.UnprocessableEntity,
            """{"name": "odoo.exceptions.ValidationError", "message": "Le partenaire est obligatoire", "debug": "Traceback (most recent call last): secret path"}""");

        var act = () => CreateClient(handler).CallAsync("res.users", "read", null, null, CancellationToken.None);

        (await act.Should().ThrowAsync<OdooRequestException>()).Which.Message.Should()
            .Be("Odoo returned HTTP 422 (odoo.exceptions.ValidationError): Le partenaire est obligatoire");
    }

    [Fact]
    public async Task CallAsync_OdooError_DoesNotExposeTheTraceback()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.InternalServerError,
            """{"name": "builtins.KeyError", "message": "boom", "debug": "Traceback (most recent call last): secret path"}""");

        var act = () => CreateClient(handler).CallAsync("res.users", "read", null, null, CancellationToken.None);

        (await act.Should().ThrowAsync<OdooRequestException>()).Which.Message.Should().NotContain("Traceback");
    }

    [Fact]
    public async Task CallAsync_ErrorBodyIsNotJson_ThrowsWithStatusOnly()
    {
        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>502 Bad Gateway</html>"),
        }));

        var act = () => CreateClient(handler).CallAsync("res.users", "read", null, null, CancellationToken.None);

        (await act.Should().ThrowAsync<OdooRequestException>()).Which.Message.Should().Be("Odoo returned HTTP 502");
    }

    [Fact]
    public async Task CallAsync_NoResponseWithinTimeout_ThrowsTimeoutError()
    {
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var client = CreateClient(handler, timeout: TimeSpan.FromMilliseconds(100));

        var act = () => client.CallAsync("res.users", "read", null, null, CancellationToken.None);

        await act.Should().ThrowAsync<OdooTimeoutException>();
    }

    [Fact]
    public void OdooTimeoutException_DefaultTimeout_StatesFifteenSeconds()
    {
        var exception = new OdooTimeoutException(TimeSpan.FromSeconds(15));

        exception.Message.Should().Be("Odoo did not respond within 15 s");
    }

    [Fact]
    public async Task CallAsync_CallerCancels_ThrowsOperationCanceledNotTimeout()
    {
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var act = () => CreateClient(handler).CallAsync("res.users", "read", null, null, cts.Token);

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.Should().NotBeOfType<OdooTimeoutException>();
    }

    [Fact]
    public async Task CallAsync_ConnectionFails_ThrowsUnreachableError()
    {
        var handler = new StubHttpHandler((_, _) => throw new HttpRequestException("No such host is known."));

        var act = () => CreateClient(handler).CallAsync("res.users", "read", null, null, CancellationToken.None);

        (await act.Should().ThrowAsync<OdooUnreachableException>()).Which.Message.Should()
            .Be("Could not reach Odoo at https://odoo.test.local/: No such host is known.");
    }

    [Fact]
    public async Task GetVersionAsync_ReadsThePublicVersionRoute()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, FakeOdoo.VersionBody);

        await CreateClient(handler).GetVersionAsync(CancellationToken.None);

        handler.Requests.Single().Should().Match<RecordedRequest>(r =>
            r.Method == HttpMethod.Get && r.Uri.AbsolutePath == "/web/version");
    }

    [Fact]
    public async Task GetVersionAsync_ReturnsTheVersionString()
    {
        var handler = StubHttpHandler.Json(HttpStatusCode.OK, FakeOdoo.VersionBody);

        var version = await CreateClient(handler).GetVersionAsync(CancellationToken.None);

        version.Should().Be("19.0-20261102");
    }

    [Fact]
    public async Task CallAsync_SuccessBodyIsNotJson_ThrowsRequestError()
    {
        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>login</html>"),
        }));

        var act = () => CreateClient(handler).CallAsync("res.users", "read", null, null, CancellationToken.None);

        (await act.Should().ThrowAsync<OdooRequestException>()).Which.Message.Should().Be("Odoo returned a response that is not JSON (HTTP 200)");
    }
}
