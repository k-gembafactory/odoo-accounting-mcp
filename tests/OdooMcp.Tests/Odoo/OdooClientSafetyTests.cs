using System.Net;
using OdooMcp.Odoo;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Odoo;

/// <summary>OMCP-02: the allowlist is enforced before Odoo is called, and every write is audited.</summary>
public sealed class OdooClientSafetyTests
{
    private static readonly OdooAllowlist _partnerWrites = new(
    [
        new("res.partner", "search_read", OdooOperationKind.Read),
        new("res.partner", "create", OdooOperationKind.Write),
        new("res.partner", "write", OdooOperationKind.Write),
        new("res.partner", "message_post", OdooOperationKind.Write),
    ]);

    private static StubHttpHandler OdooCreatingPartner42(HttpStatusCode chatterStatus = HttpStatusCode.OK) => new((request, _) =>
        Task.FromResult(request.Uri.AbsolutePath switch
        {
            "/json/2/res.partner/create" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "[42]"),
            "/json/2/res.partner/message_post" => StubHttpHandler.JsonResponse(chatterStatus,
                chatterStatus == HttpStatusCode.OK ? "101" : """{"name": "AccessError", "message": "no chatter"}"""),
            _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "true"),
        }));

    [Theory]
    [InlineData("account.move", "action_post")]
    [InlineData("res.partner", "unlink")]
    [InlineData("account.payment.register", "create")]
    public async Task CallAsync_OperationNotAllowlisted_IsRefusedWithItsName(string model, string method)
    {
        var client = TestOdoo.Client(StubHttpHandler.Json(HttpStatusCode.OK, "true"));

        var act = () => client.CallAsync(model, method, [1], null, CancellationToken.None);

        (await act.Should().ThrowAsync<OdooOperationNotPermittedException>()).Which.Message.Should()
            .Be($"Operation not permitted: {model}.{method}");
    }

    [Fact]
    public async Task CallAsync_OperationNotAllowlisted_NeverReachesOdoo()
    {
        var odoo = StubHttpHandler.Json(HttpStatusCode.OK, "true");
        var client = TestOdoo.Client(odoo);

        await FluentActions.Awaiting(() => client.CallAsync("account.move", "action_post", [1], null, CancellationToken.None))
            .Should().ThrowAsync<OdooOperationNotPermittedException>();

        odoo.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task CallAsync_WriteSucceeds_LogsToolModelMethodAndRecordIds()
    {
        var logs = new CapturingLoggerProvider();
        var client = TestOdoo.Client(OdooCreatingPartner42(), allowlist: _partnerWrites, logs: logs);

        using (ToolCallContext.Begin("odoo_update_partner"))
        {
            await client.CallAsync("res.partner", "write", [42], new { vals = new { name = "Beta SA" } }, CancellationToken.None);
        }

        logs.Lines.Should().ContainSingle(l => l.Contains("Odoo write", StringComparison.Ordinal)).Which.Should()
            .ContainAll("odoo_update_partner", "res.partner", "write", "42");
    }

    [Fact]
    public async Task CallAsync_WriteSucceeds_DoesNotLogFieldValues()
    {
        var logs = new CapturingLoggerProvider();
        var client = TestOdoo.Client(OdooCreatingPartner42(), allowlist: _partnerWrites, logs: logs);

        await client.CallAsync("res.partner", "write", [42], new { vals = new { name = "Société Confidentielle SARL" } }, CancellationToken.None);

        logs.Lines.Should().NotContain(l => l.Contains("Confidentielle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CallAsync_ReadSucceeds_WritesNoAuditEntry()
    {
        var logs = new CapturingLoggerProvider();
        var client = TestOdoo.Client(StubHttpHandler.Json(HttpStatusCode.OK, "[]"), allowlist: _partnerWrites, logs: logs);

        await client.CallAsync("res.partner", "search_read", null, new { domain = Array.Empty<object>() }, CancellationToken.None);

        logs.Lines.Should().NotContain(l => l.Contains("Odoo write", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CallAsync_WriteFails_WritesNoAuditEntry()
    {
        var logs = new CapturingLoggerProvider();
        var odoo = StubHttpHandler.Json(HttpStatusCode.UnprocessableEntity, """{"name": "ValidationError", "message": "bad"}""");
        var client = TestOdoo.Client(odoo, allowlist: _partnerWrites, logs: logs);

        await FluentActions.Awaiting(() => client.CallAsync("res.partner", "write", [42], new { vals = new { } }, CancellationToken.None))
            .Should().ThrowAsync<OdooRequestException>();

        logs.Lines.Should().NotContain(l => l.Contains("Odoo write", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateAsync_Success_ReturnsTheNewRecordId()
    {
        var client = TestOdoo.Client(OdooCreatingPartner42(), allowlist: _partnerWrites);

        var id = await client.CreateAsync("res.partner", new { name = "Beta SA" }, CancellationToken.None);

        id.Should().Be(42);
    }

    [Fact]
    public async Task CreateAsync_Success_SendsTheValuesAsOdooVals()
    {
        var odoo = OdooCreatingPartner42();
        var client = TestOdoo.Client(odoo, allowlist: _partnerWrites);

        await client.CreateAsync("res.partner", new { name = "Beta SA" }, CancellationToken.None);

        odoo.Requests[0].Body.Should().Be("""{"vals_list":[{"name":"Beta SA"}]}""");
    }

    [Fact]
    public async Task CreateAsync_Success_NotesTheCreationInTheRecordsChatter()
    {
        var odoo = OdooCreatingPartner42();
        var client = TestOdoo.Client(odoo, allowlist: _partnerWrites);

        await client.CreateAsync("res.partner", new { name = "Beta SA" }, CancellationToken.None);

        odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/res.partner/message_post").Body.Should()
            .Be("""{"ids":[42],"body":"Créé via Claude (MCP)","message_type":"comment","subtype_xmlid":"mail.mt_note"}""");
    }

    [Fact]
    public async Task CreateAsync_Success_AuditsTheCreatedId()
    {
        var logs = new CapturingLoggerProvider();
        var client = TestOdoo.Client(OdooCreatingPartner42(), allowlist: _partnerWrites, logs: logs);

        await client.CreateAsync("res.partner", new { name = "Beta SA" }, CancellationToken.None);

        logs.Lines.Should().Contain(l => l.Contains("Odoo write", StringComparison.Ordinal) && l.Contains("create", StringComparison.Ordinal) && l.Contains("42", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateAsync_ChatterFails_StillReturnsTheId()
    {
        var client = TestOdoo.Client(OdooCreatingPartner42(HttpStatusCode.Forbidden), allowlist: _partnerWrites);

        var id = await client.CreateAsync("res.partner", new { name = "Beta SA" }, CancellationToken.None);

        id.Should().Be(42);
    }

    [Fact]
    public async Task CreateAsync_ChatterFails_LogsAWarning()
    {
        var logs = new CapturingLoggerProvider();
        var client = TestOdoo.Client(OdooCreatingPartner42(HttpStatusCode.UnprocessableEntity), allowlist: _partnerWrites, logs: logs);

        await client.CreateAsync("res.partner", new { name = "Beta SA" }, CancellationToken.None);

        logs.Lines.Should().Contain(l => l.Contains("[Warning]", StringComparison.Ordinal) && l.Contains("chatter", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CreateAsync_ModelWithoutAllowlistedCreate_IsRefused()
    {
        var odoo = OdooCreatingPartner42();
        var client = TestOdoo.Client(odoo);

        var act = () => client.CreateAsync("account.journal", new { name = "Caisse" }, CancellationToken.None);

        await act.Should().ThrowAsync<OdooOperationNotPermittedException>();
    }
}
