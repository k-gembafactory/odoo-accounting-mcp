using System.Text.RegularExpressions;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests;

/// <summary>OMCP-02 AC2: the tools Claude is offered can never change the books irreversibly.</summary>
public sealed partial class ToolCatalogueTests
{
    // Whole words of the snake_case name, so "odoo_aged_payables" or "odoo_create_draft_payment" pass
    // while an action such as "odoo_post_invoice" or "odoo_reconcile_line" does not (revised OMCB, 28/11/2026).
    // The one exception, decided with the administrator on 30/11/2026 (OMCB-09), is odoo_reconcile_bank_lines:
    // a dry run unless told otherwise, and only for the lines it is given.
    private const string _reconcileTool = "odoo_reconcile_bank_lines";

    [GeneratedRegex("(^|_)(post|validate|pay|register|reconcile|cancel|archive|delete|unlink|remove)(_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenVerb();

    [Fact]
    public async Task ListTools_NoToolNameOffersAForbiddenAction()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        var tools = await server.Client.ListToolsAsync();

        tools.Select(t => t.Name).Where(name => name != _reconcileTool).Should().NotContain(name => ForbiddenVerb().IsMatch(name));
    }

    [Fact]
    public async Task ListTools_TheReconcileToolIsADryRunByDefault()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        var tool = (await server.Client.ListToolsAsync()).Single(t => t.Name == _reconcileTool);

        tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("dryRun").GetProperty("default").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ListTools_EveryToolDeclaresItselfNonDestructive()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        var tools = await server.Client.ListToolsAsync();

        tools.Should().OnlyContain(t => t.ProtocolTool.Annotations != null && t.ProtocolTool.Annotations.DestructiveHint == false);
    }

    [Fact]
    public async Task CallTool_SetsTheToolNameForTheAuditLog()
    {
        await using var server = await McpTestServer.StartAsync(FakeOdoo.HealthyServer());

        await server.CallAsync("odoo_whoami");

        server.Logs.Lines.Should().Contain(l => l.Contains("tool odoo_whoami", StringComparison.Ordinal));
    }
}
