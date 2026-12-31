using System.Net;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Session;

/// <summary>OMCP-01 through the MCP protocol, as Claude sees it.</summary>
public sealed class WhoAmIToolTests
{
    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

    [Fact]
    public async Task ListTools_OffersOdooWhoami()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        var tools = await server.Client.ListToolsAsync();

        tools.Select(t => t.Name).Should().Contain("odoo_whoami");
    }

    [Fact]
    public async Task ListTools_OdooWhoamiIsMarkedReadOnly()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        var tools = await server.Client.ListToolsAsync();

        tools.Single(t => t.Name == "odoo_whoami").ProtocolTool.Annotations!.ReadOnlyHint.Should().BeTrue();
    }

    [Fact]
    public async Task CallTool_ValidKey_ReturnsUserLoginCompanyAndVersion19()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        var result = await server.CallAsync("odoo_whoami");

        using var json = JsonDocument.Parse(Text(result));
        var root = json.RootElement;
        new
        {
            UserName = root.GetProperty("userName").GetString(),
            Login = root.GetProperty("login").GetString(),
            Company = root.GetProperty("company").GetString(),
            Database = root.GetProperty("database").GetString(),
            ServerVersion = root.GetProperty("serverVersion").GetString(),
        }.Should().BeEquivalentTo(new
        {
            UserName = "Claude (MCP)",
            Login = "claude@example.com",
            Company = "Example Company",
            Database = "example",
            ServerVersion = "19.0-20261102",
        });
    }

    [Fact]
    public async Task CallTool_InvalidKey_ReturnsToolErrorAskingToRotate()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.RejectingKey());

        var result = await server.CallAsync("odoo_whoami");

        // The SDK prefixes every tool error with "An error occurred invoking '<tool>': ".
        new { result.IsError, Text = Text(result) }.Should().BeEquivalentTo(new
        {
            IsError = (bool?)true,
            Text = "An error occurred invoking 'odoo_whoami': Odoo rejected the API key (HTTP 401): rotate ODOO_API_KEY",
        });
    }

    [Fact]
    public async Task CallTool_InvalidKey_CallsOdooOnce()
    {
        var odoo = FakeOdoo.RejectingKey();
        await using var server = await McpTestServer.StartAsync(odoo);

        await server.CallAsync("odoo_whoami");

        odoo.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task CallTool_OdooTooSlow_ReturnsTimeoutError()
    {
        var odoo = new StubHttpHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await using var server = await McpTestServer.StartAsync(odoo, TestSettings.Create(timeout: TimeSpan.FromMilliseconds(100)));

        var result = await server.CallAsync("odoo_whoami");

        Text(result).Should().EndWith(": Odoo did not respond within 0.1 s");
    }
}
