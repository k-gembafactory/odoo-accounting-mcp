using OdooMcp.Configuration;
using OdooMcp.Payments;

namespace OdooMcp.Hosting;

/// <summary>The local server Claude Code starts as a child process, speaking MCP over stdin/stdout.</summary>
public static class StdioServer
{
    public static IHost Build(string[] args, OdooSettings odoo, ReconciliationConfig? reconciliation = null)
    {
        var builder = Host.CreateApplicationBuilder(args);
        // stdout carries the MCP protocol: every log line goes to stderr.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddOdooMcpServer(odoo, reconciliation).WithStdioServerTransport();
        return builder.Build();
    }
}
