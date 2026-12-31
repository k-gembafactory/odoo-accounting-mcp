using Microsoft.Extensions.Configuration;
using OdooMcp.Configuration;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Configuration;

public sealed class OdooSettingsTests
{
    private static IConfiguration Config(string? url = "https://odoo.example.com", string? db = "example", string? key = TestSettings.ApiKey) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ODOO_URL"] = url,
                ["ODOO_DB"] = db,
                ["ODOO_API_KEY"] = key,
            })
            .Build();

    [Fact]
    public void FromConfiguration_AllVariablesSet_ReturnsSettings()
    {
        var result = OdooSettings.FromConfiguration(Config());

        result.Settings.Should().Be(new OdooSettings(new Uri("https://odoo.example.com"), "example", TestSettings.ApiKey, OdooSettings.DefaultTimeout));
    }

    [Fact]
    public void FromConfiguration_AllVariablesSet_ReportsNoErrors()
    {
        var result = OdooSettings.FromConfiguration(Config());

        result.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void FromConfiguration_ApiKeyMissing_ReportsTheVariable(string? key)
    {
        var result = OdooSettings.FromConfiguration(Config(key: key));

        result.Errors.Should().ContainSingle().Which.Should().StartWith("ODOO_API_KEY is required");
    }

    [Fact]
    public void FromConfiguration_ApiKeyMissing_ReturnsNoSettings()
    {
        var result = OdooSettings.FromConfiguration(Config(key: null));

        result.Settings.Should().BeNull();
    }

    [Fact]
    public void FromConfiguration_UrlMissing_ReportsTheVariable()
    {
        var result = OdooSettings.FromConfiguration(Config(url: null));

        result.Errors.Should().ContainSingle().Which.Should().StartWith("ODOO_URL is required");
    }

    [Theory]
    [InlineData("odoo.example.com")]
    [InlineData("ftp://odoo.example.com")]
    [InlineData("not a url")]
    public void FromConfiguration_UrlNotAbsoluteHttp_ReportsInvalidUrl(string url)
    {
        var result = OdooSettings.FromConfiguration(Config(url: url));

        result.Errors.Should().ContainSingle().Which.Should().StartWith("ODOO_URL must be an absolute http or https URL");
    }

    [Fact]
    public void FromConfiguration_UrlAndKeyMissing_ReportsBoth()
    {
        var result = OdooSettings.FromConfiguration(Config(url: null, key: null));

        result.Errors.Should().HaveCount(2);
    }

    [Fact]
    public void FromConfiguration_DatabaseMissing_IsOptional()
    {
        var result = OdooSettings.FromConfiguration(Config(db: null));

        result.Settings!.Database.Should().BeNull();
    }

    [Fact]
    public void FromConfiguration_ApiKeyWithSurroundingWhitespace_IsTrimmed()
    {
        var result = OdooSettings.FromConfiguration(Config(key: $"  {TestSettings.ApiKey}\n"));

        result.Settings!.ApiKey.Should().Be(TestSettings.ApiKey);
    }

    [Fact]
    public void ToString_NeverContainsTheApiKey()
    {
        var text = TestSettings.Create().ToString();

        text.Should().NotContain(TestSettings.ApiKey);
    }
}
