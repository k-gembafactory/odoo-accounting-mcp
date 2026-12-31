using System.Diagnostics;
using OdooMcp.Configuration;

namespace OdooMcp.Tests;

/// <summary>OMCP-01 AC3, against the real executable.</summary>
public sealed class StartupTests
{
    private static async Task<(int ExitCode, string StdErr)> RunServerAsync(IDictionary<string, string?> environment)
    {
        var serverDll = typeof(OdooSettings).Assembly.Location;
        var start = new ProcessStartInfo("dotnet", [serverDll])
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var name in new[] { "ODOO_URL", "ODOO_DB", "ODOO_API_KEY" })
        {
            start.Environment.Remove(name);
        }

        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stderr);
    }

    [Fact]
    public async Task Start_ApiKeyUnset_ExitsWithNonZeroCode()
    {
        var (exitCode, _) = await RunServerAsync(new Dictionary<string, string?> { ["ODOO_URL"] = "https://odoo.test.local" });

        exitCode.Should().NotBe(0);
    }

    [Fact]
    public async Task Start_HttpModeWithoutBearerToken_RefusesNamingTheVariable()
    {
        var (exitCode, stderr) = await RunServerAsync(new Dictionary<string, string?>
        {
            ["ODOO_URL"] = "https://odoo.test.local",
            ["ODOO_API_KEY"] = "key",
            ["MCP_TRANSPORT"] = "http",
            ["MCP_BEARER_TOKEN"] = null,
        });

        new { NonZero = exitCode != 0, NamesIt = stderr.Contains("MCP_BEARER_TOKEN is required", StringComparison.Ordinal) }
            .Should().BeEquivalentTo(new { NonZero = true, NamesIt = true });
    }

    [Fact]
    public async Task Start_UnknownTransport_RefusesListingTheChoices()
    {
        var (exitCode, stderr) = await RunServerAsync(new Dictionary<string, string?>
        {
            ["ODOO_URL"] = "https://odoo.test.local",
            ["ODOO_API_KEY"] = "key",
            ["MCP_TRANSPORT"] = "sse",
        });

        new { NonZero = exitCode != 0, Lists = stderr.Contains("MCP_TRANSPORT must be stdio or http", StringComparison.Ordinal) }
            .Should().BeEquivalentTo(new { NonZero = true, Lists = true });
    }

    [Fact]
    public async Task Start_ApiKeyUnset_NamesTheMissingVariable()
    {
        var (_, stderr) = await RunServerAsync(new Dictionary<string, string?> { ["ODOO_URL"] = "https://odoo.test.local" });

        stderr.Should().Contain("ODOO_API_KEY is required");
    }
}
