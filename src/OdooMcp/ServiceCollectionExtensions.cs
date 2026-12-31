using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using OdooMcp.Configuration;
using OdooMcp.Hosting;
using OdooMcp.Invoices;
using OdooMcp.Odoo;
using OdooMcp.Partners;
using OdooMcp.Payments;
using OdooMcp.Receivables;
using OdooMcp.Reports;
using OdooMcp.Session;

namespace OdooMcp;

public static class ServiceCollectionExtensions
{
    public const string ServerName = "odoo-accounting";

    /// <summary>
    /// Registers the Odoo client, the services and the MCP tools. The caller picks the
    /// transport (stdio for local use, HTTP for the hosted server).
    /// </summary>
    /// <param name="reconciliation">The company's reconciliation configuration; null runs with the defaults.</param>
    public static IMcpServerBuilder AddOdooMcpServer(this IServiceCollection services, OdooSettings settings, ReconciliationConfig? reconciliation = null)
    {
        services.AddSingleton(settings);
        services.AddSingleton(OdooAllowlist.Default);
        services.AddHttpClient<OdooClient>(http =>
            {
                http.BaseAddress = settings.Url;
                // OdooClient enforces settings.Timeout itself, so a timeout can be told apart
                // from the caller cancelling.
                http.Timeout = Timeout.InfiniteTimeSpan;
            })
            // The Authorization header carries the API key: never let request logging print it.
            .RedactLoggedHeaders(_ => true);
        services.AddTransient<SessionService>();
        services.AddTransient<PartnerService>();
        services.AddTransient<PartnerCreationService>();
        services.AddTransient<InvoiceService>();
        services.AddTransient<TaxResolver>();
        services.AddTransient<DraftInvoiceService>();
        services.AddTransient<DraftInvoiceEditService>();
        services.AddTransient<DraftCreditNoteService>();
        services.AddTransient<DraftBillService>();
        services.AddTransient<ReportService>();
        services.AddTransient<ReceivableService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<UploadStore>();
        services.AddTransient<DocumentService>();
        services.AddTransient<DraftPaymentService>();
        services.AddTransient<StatementImportService>();
        services.AddSingleton(reconciliation ?? ReconciliationConfig.Default);
        services.AddTransient<ReconciliationService>();
        services.AddTransient<BankReconcileService>();
        services.AddTransient<BankQueryService>();
        services.AddTransient<BankLinePartnerService>();

        return services
            .AddMcpServer(options => options.ServerInfo = new Implementation { Name = ServerName, Version = ServerVersion })
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                // Names the tool on this async flow, so OdooClient's audit log can say who wrote.
                var tool = context.Params?.Name;
                var logger = context.Services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(ToolCallContext));
                if (logger?.IsEnabled(LogLevel.Debug) == true)
                {
                    logger.LogDebug("Running tool {Tool}", tool);
                }

                using (ToolCallContext.Begin(tool))
                {
                    return await next(context, cancellationToken);
                }
            }))
            .WithTools<SessionTools>()
            .WithTools<PartnerTools>()
            .WithTools<InvoiceTools>()
            .WithTools<VendorBillTools>()
            .WithTools<ReceivableTools>()
            .WithTools<ReportTools>()
            .WithTools<PaymentTools>();
    }

    public static string ServerVersion { get; } =
        typeof(ServiceCollectionExtensions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";
}
