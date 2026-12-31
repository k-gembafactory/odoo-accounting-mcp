using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OdooMcp.Configuration;
using OdooMcp.Odoo;

namespace OdooMcp.Tests.Support;

/// <summary>Builds an <see cref="OdooClient"/> over a stubbed Odoo, outside dependency injection.</summary>
internal static class TestOdoo
{
    public static OdooClient Client(
        StubHttpHandler handler,
        OdooSettings? settings = null,
        OdooAllowlist? allowlist = null,
        ILoggerProvider? logs = null)
    {
        settings ??= TestSettings.Create();
        var http = new HttpClient(handler) { BaseAddress = settings.Url, Timeout = Timeout.InfiniteTimeSpan };
        ILogger<OdooClient> logger = logs is null
            ? NullLogger<OdooClient>.Instance
            : LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)).CreateLogger<OdooClient>();
        return new OdooClient(http, settings, allowlist ?? OdooAllowlist.Default, logger);
    }
}
