using OdooMcp.Configuration;

namespace OdooMcp.Tests.Support;

internal static class TestSettings
{
    public const string ApiKey = "test-api-key-not-a-real-secret-0000000000";

    public static OdooSettings Create(string? database = "example", TimeSpan? timeout = null) => new(
        new Uri("https://odoo.test.local"),
        database,
        ApiKey,
        timeout ?? OdooSettings.DefaultTimeout);
}
