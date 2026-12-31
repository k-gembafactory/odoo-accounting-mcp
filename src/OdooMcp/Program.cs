using Microsoft.Extensions.Configuration;
using OdooMcp;
using OdooMcp.Configuration;
using OdooMcp.Hosting;
using OdooMcp.Payments;

// Read before any host exists: the transport decides which host to build.
var configuration = new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args).Build();
var transport = (configuration["MCP_TRANSPORT"] ?? "stdio").Trim().ToLowerInvariant();
var odoo = OdooSettings.FromConfiguration(configuration);
var errors = new List<string>(odoo.Errors);
var (reconciliation, reconciliationErrors) = ReconciliationConfig.Load(configuration[ReconciliationConfig.Variable]);
errors.AddRange(reconciliationErrors);
HttpHostSettings? http = null;

if (transport == "http")
{
    var (settings, httpErrors) = HttpHostSettings.FromConfiguration(configuration);
    http = settings;
    errors.AddRange(httpErrors);
}
else if (transport != "stdio")
{
    errors.Add($"MCP_TRANSPORT must be stdio or http, got '{transport}'");
}

if (errors.Count > 0)
{
    // No host exists yet to log through, and an MCP client shows the server's stderr when it
    // fails to start, so this is where a missing or invalid variable is reported.
    foreach (var error in errors)
    {
        await Console.Error.WriteLineAsync($"error: {error}");
    }

    return 1;
}

if (http is not null)
{
    await HttpServer.Build(args, odoo.Settings!, http, reconciliation: reconciliation).RunAsync();
    return 0;
}

await StdioServer.Build(args, odoo.Settings!, reconciliation).RunAsync();
return 0;
