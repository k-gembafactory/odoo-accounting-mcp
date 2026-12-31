using Microsoft.AspNetCore.HttpOverrides;
using ModelContextProtocol.AspNetCore;
using OdooMcp.Configuration;
using OdooMcp.Payments;

namespace OdooMcp.Hosting;

/// <summary>
/// The hosted server: Streamable HTTP at <c>/mcp</c> behind a static bearer token, and an
/// anonymous <c>/health</c> that says only "ok". Runs behind Caddy, which terminates TLS.
/// </summary>
public static class HttpServer
{
    public const string McpPath = "/mcp";
    public const string HealthPath = "/health";

    /// <param name="configure">Lets tests swap in a test server, loggers or a stubbed Odoo.</param>
    public static WebApplication Build(string[] args, OdooSettings odoo, HttpHostSettings host, Action<WebApplicationBuilder>? configure = null, ReconciliationConfig? reconciliation = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        // Stateless: no session to lose on a redeploy, and no tool here calls back to the client.
        builder.Services.AddOdooMcpServer(odoo, reconciliation).WithHttpTransport(options => options.Stateless = true);
        builder.Services.AddSingleton(host);
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            // The container publishes no port: Caddy, on the Docker network, is the only caller.
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
        });
        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseForwardedHeaders();
        app.MapGet(HealthPath, () => Results.Text("ok"));
        app.UseWhen(context => !context.Request.Path.Equals(HealthPath, StringComparison.OrdinalIgnoreCase), branch => branch.Use(RequireBearerToken));
        app.MapMcp(McpPath);
        UploadEndpoint.Map(app);
        return app;
    }

    private static async Task RequireBearerToken(HttpContext context, RequestDelegate next)
    {
        var host = context.RequestServices.GetRequiredService<HttpHostSettings>();
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
        if (host.Accepts(token))
        {
            await next(context);
            return;
        }

        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(HttpServer));
        // Never the header itself: a near-miss would put most of the real token in the log.
        logger.LogWarning("Rejected {Method} {Path} from {RemoteIp}: missing or wrong bearer token",
            context.Request.Method, context.Request.Path.Value, context.Connection.RemoteIpAddress);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
    }
}
