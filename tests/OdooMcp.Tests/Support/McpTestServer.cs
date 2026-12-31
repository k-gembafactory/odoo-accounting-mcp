using System.IO.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OdooMcp.Configuration;
using OdooMcp.Odoo;

namespace OdooMcp.Tests.Support;

/// <summary>
/// The real server composition, wired to an MCP client over in-memory pipes and to a stubbed
/// Odoo. Logging is captured at every level.
/// </summary>
internal sealed class McpTestServer : IAsyncDisposable
{
    private readonly IHost _host;

    private McpTestServer(IHost host, McpClient client, CapturingLoggerProvider logs)
    {
        _host = host;
        Client = client;
        Logs = logs;
    }

    public McpClient Client { get; }

    public CapturingLoggerProvider Logs { get; }

    public static async Task<McpTestServer> StartAsync(StubHttpHandler odoo, OdooSettings? settings = null)
    {
        Pipe clientToServer = new(), serverToClient = new();
        var logs = new CapturingLoggerProvider();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(logs);
        builder.Services
            .AddOdooMcpServer(settings ?? TestSettings.Create())
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream());
        builder.Services.AddHttpClient<OdooClient>().ConfigurePrimaryHttpMessageHandler(() => odoo);

        var host = builder.Build();
        await host.StartAsync();

        var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()));
        return new McpTestServer(host, client, logs);
    }

    public Task<CallToolResult> CallAsync(string tool) =>
        Client.CallToolAsync(tool, new Dictionary<string, object?>()).AsTask();

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
    }
}
