using System.Net;
using OdooMcp.Odoo;
using OdooMcp.Session;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Session;

public sealed class SessionServiceTests
{
    private static SessionService CreateService(StubHttpHandler handler, string? database = "example")
    {
        var settings = TestSettings.Create(database);
        return new SessionService(TestOdoo.Client(handler, settings), settings);
    }

    [Fact]
    public async Task GetCurrentAsync_ValidKey_ReturnsTheServiceUserAndServerVersion()
    {
        var service = CreateService(FakeOdoo.HealthyServer());

        var session = await service.GetCurrentAsync(CancellationToken.None);

        session.Should().Be(new SessionInfo(
            UserId: 7,
            UserName: "Claude (MCP)",
            Login: "claude@example.com",
            Company: "Example Company",
            Database: "example",
            ServerVersion: "19.0-20261102"));
    }

    [Fact]
    public async Task GetCurrentAsync_ReadsTheUserReturnedByContextGet()
    {
        var handler = FakeOdoo.HealthyServer();

        await CreateService(handler).GetCurrentAsync(CancellationToken.None);

        handler.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/res.users/read").Body.Should()
            .Be("""{"ids":[7],"fields":["name","login","company_id"]}""");
    }

    [Fact]
    public async Task GetCurrentAsync_DatabaseNotConfigured_ReportsNoDatabase()
    {
        var session = await CreateService(FakeOdoo.HealthyServer(), database: null).GetCurrentAsync(CancellationToken.None);

        session.Database.Should().BeNull();
    }

    [Fact]
    public async Task GetCurrentAsync_UserHasNoCompany_ReportsNoCompany()
    {
        var handler = new StubHttpHandler((request, _) => Task.FromResult(request.Uri.AbsolutePath switch
        {
            "/json/2/res.users/read" => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                """[{"id": 7, "name": "Claude (MCP)", "login": "claude", "company_id": false}]"""),
            "/json/2/res.users/context_get" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, FakeOdoo.ContextBody),
            _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK, FakeOdoo.VersionBody),
        }));

        var session = await CreateService(handler).GetCurrentAsync(CancellationToken.None);

        session.Company.Should().BeNull();
    }

    [Fact]
    public async Task GetCurrentAsync_UserNotReadable_ThrowsRequestError()
    {
        var handler = new StubHttpHandler((request, _) => Task.FromResult(request.Uri.AbsolutePath switch
        {
            "/json/2/res.users/read" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "[]"),
            "/json/2/res.users/context_get" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, FakeOdoo.ContextBody),
            _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK, FakeOdoo.VersionBody),
        }));

        var act = () => CreateService(handler).GetCurrentAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<OdooRequestException>()).Which.Message.Should()
            .Be("Odoo returned no record for the API key's user (id 7)");
    }

    [Fact]
    public async Task GetCurrentAsync_KeyRejected_ThrowsAuthenticationError()
    {
        var act = () => CreateService(FakeOdoo.RejectingKey()).GetCurrentAsync(CancellationToken.None);

        await act.Should().ThrowAsync<OdooAuthenticationException>();
    }
}
