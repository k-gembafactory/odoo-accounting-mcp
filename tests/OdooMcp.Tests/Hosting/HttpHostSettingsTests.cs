using Microsoft.Extensions.Configuration;
using OdooMcp.Hosting;

namespace OdooMcp.Tests.Hosting;

/// <summary>OMCP-07 AC3: the hosted server needs a strong bearer token.</summary>
public sealed class HttpHostSettingsTests
{
    private static IConfiguration Config(string? token) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["MCP_BEARER_TOKEN"] = token })
        .Build();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void FromConfiguration_TokenMissing_NamesTheVariable(string? token)
    {
        HttpHostSettings.FromConfiguration(Config(token)).Errors.Should().ContainSingle()
            .Which.Should().StartWith("MCP_BEARER_TOKEN is required");
    }

    [Fact]
    public void FromConfiguration_TokenOf31Characters_IsTooShort()
    {
        HttpHostSettings.FromConfiguration(Config(new string('a', 31))).Errors.Should().ContainSingle()
            .Which.Should().StartWith("MCP_BEARER_TOKEN must be at least 32 characters (got 31)").And.Contain("RandomNumberGenerator");
    }

    [Fact]
    public void FromConfiguration_TokenOf32Characters_IsAccepted()
    {
        HttpHostSettings.FromConfiguration(Config(new string('a', 32))).Settings!.BearerToken.Should().HaveLength(32);
    }

    [Fact]
    public void ToString_NeverContainsTheToken()
    {
        var token = new string('z', 40);

        HttpHostSettings.FromConfiguration(Config(token)).Settings!.ToString().Should().NotContain(token);
    }

    [Theory]
    [InlineData("the-right-token-0123456789abcdef", true)]
    [InlineData("the-right-token-0123456789abcdeF", false)]
    [InlineData("short", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Accepts_ComparesTheWholeToken(string? candidate, bool expected)
    {
        var settings = new HttpHostSettings("the-right-token-0123456789abcdef");

        settings.Accepts(candidate).Should().Be(expected);
    }
}
