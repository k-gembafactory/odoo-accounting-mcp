using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using OdooMcp.Hosting;
using OdooMcp.Odoo;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Hosting;

/// <summary>OMCP-07: the hosted Streamable HTTP server behind a static bearer token.</summary>
public sealed class HttpTransportTests : IAsyncLifetime, IDisposable
{
    private const string _token = "test-bearer-token-0123456789abcdefghij";
    private readonly CapturingLoggerProvider _logs = new();
    private readonly StubHttpHandler _odoo = FakeOdoo.HealthyServer();
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        _app = HttpServer.Build([], TestSettings.Create(), new HttpHostSettings(_token), builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(_logs);
            builder.Services.AddHttpClient<OdooClient>().ConfigurePrimaryHttpMessageHandler(() => _odoo);
        });
        await _app.StartAsync();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    public void Dispose() => _logs.Dispose();

    private HttpClient Http() => _app.GetTestServer().CreateClient();

    private Task<McpClient> ConnectAsync(string? token)
    {
        var headers = token is null ? null : new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = headers },
            Http(),
            ownsHttpClient: true);
        return McpClient.CreateAsync(transport);
    }

    private static StringContent ToolCall() => new(
        """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"odoo_whoami","arguments":{}}}""",
        Encoding.UTF8, "application/json");

    private async Task<HttpResponseMessage> PostMcpAsync(string? authorization)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = ToolCall() };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (authorization is not null)
        {
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
        }

        return await Http().SendAsync(request);
    }

    [Fact]
    public async Task Connect_WithTheToken_ListsTheTools()
    {
        await using var client = await ConnectAsync(_token);

        var tools = await client.ListToolsAsync();

        tools.Select(t => t.Name).Should().Contain("odoo_whoami");
    }

    [Fact]
    public async Task CallTool_WithTheToken_ReachesOdoo()
    {
        await using var client = await ConnectAsync(_token);

        var result = await client.CallToolAsync("odoo_whoami", new Dictionary<string, object?>());

        result.IsError.Should().NotBe(true);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer wrong-token-0123456789abcdefghijklmn")]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer")]
    public async Task PostMcp_WithoutTheRightToken_Is401(string? authorization)
    {
        using var response = await PostMcpAsync(authorization);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostMcp_WithoutTheRightToken_AsksForABearerToken()
    {
        using var response = await PostMcpAsync("Bearer nope");

        response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer");
    }

    [Fact]
    public async Task PostMcp_WithTheWrongToken_RunsNoTool()
    {
        using var response = await PostMcpAsync("Bearer wrong-token-0123456789abcdefghijklmn");

        _odoo.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task GetHealth_WithoutToken_Is200AndSaysOnlyOk()
    {
        using var response = await Http().GetAsync("/health");

        new { response.StatusCode, Body = await response.Content.ReadAsStringAsync() }.Should()
            .BeEquivalentTo(new { StatusCode = HttpStatusCode.OK, Body = "ok" });
    }

    [Fact]
    public async Task AnyOtherPath_WithoutToken_Is401()
    {
        using var response = await Http().GetAsync("/");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Requests_RightOrWrongToken_NeverLogTheToken()
    {
        await using (var client = await ConnectAsync(_token))
        {
            await client.CallToolAsync("odoo_whoami", new Dictionary<string, object?>());
        }

        using var rejected = await PostMcpAsync($"Bearer {_token}x");

        _logs.Lines.Should().NotContain(l => l.Contains(_token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PostMcp_WithTheWrongToken_LogsAWarning()
    {
        using var response = await PostMcpAsync("Bearer nope");

        _logs.Lines.Should().Contain(l => l.Contains("[Warning]", StringComparison.Ordinal) && l.Contains("bearer", StringComparison.OrdinalIgnoreCase));
    }
}
