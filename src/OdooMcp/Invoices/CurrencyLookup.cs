using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

/// <summary>An active Odoo currency by ISO code.</summary>
public sealed class CurrencyLookup(OdooClient odoo)
{
    private static readonly string[] _fields = ["name"];

    public async Task<int> IdAsync(string code, CancellationToken cancellationToken)
    {
        code = code.Trim().ToUpperInvariant();
        var currencies = await odoo.CallAsync("res.currency", "search_read", null, new
        {
            domain = new object[] { new object[] { "name", "=", code }, new object[] { "active", "=", true } },
            fields = _fields,
            limit = 1,
        }, cancellationToken);
        return currencies.GetArrayLength() == 1
            ? OdooJson.Number(currencies[0], "id")
            : throw new McpException($"Unknown or inactive currency '{code}'");
    }
}
