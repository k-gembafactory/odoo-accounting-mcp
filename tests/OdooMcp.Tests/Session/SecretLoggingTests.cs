using System.Net;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Session;

/// <summary>OMCP-01 AC5: the API key appears in no log line, on success or failure.</summary>
public sealed class SecretLoggingTests
{
    public static TheoryData<string> Scenarios => ["success", "rejected", "server-error", "timeout", "unreachable"];

    private static StubHttpHandler Odoo(string scenario) => scenario switch
    {
        "success" => FakeOdoo.HealthyServer(),
        "rejected" => FakeOdoo.RejectingKey(),
        "server-error" => StubHttpHandler.Json(HttpStatusCode.InternalServerError, """{"name": "KeyError", "message": "boom"}"""),
        "timeout" => new StubHttpHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }),
        "unreachable" => new StubHttpHandler((_, _) => throw new HttpRequestException("Connection refused")),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown scenario"),
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task CallTool_AnyOutcome_NeverLogsTheApiKey(string scenario)
    {
        await using var server = await McpTestServer.StartAsync(Odoo(scenario), TestSettings.Create(timeout: TimeSpan.FromMilliseconds(200)));

        await server.CallAsync("odoo_whoami");

        server.Logs.Lines.Should().NotContain(line => line.Contains(TestSettings.ApiKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CallTool_Success_WritesLogLinesTheGuardCanSee()
    {
        // Guards the test above: if nothing were captured, "no line contains the key" would pass vacuously.
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        await server.CallAsync("odoo_whoami");

        server.Logs.Lines.Should().Contain(line => line.Contains("/json/2/res.users/read", StringComparison.Ordinal));
    }
}
