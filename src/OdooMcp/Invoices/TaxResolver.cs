using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

/// <summary>
/// Finds Odoo's tax records for the Tunisian VAT rates and the timbre fiscal, so drafts use the
/// company's own configuration instead of hard-coded ids.
/// </summary>
public sealed class TaxResolver(OdooClient odoo)
{
    public static readonly IReadOnlyList<decimal> VatRates = [0m, 7m, 13m, 19m];

    private static readonly string[] _nameField = ["name"];
    private static readonly string[] _companyFields = ["account_sale_tax_id", "account_purchase_tax_id"];

    private (int Id, string Name)? _defaultTax;
    private string? _defaultTaxUse;

    /// <summary>Ensures a rate is one Tunisia uses, before anything is looked up or created.</summary>
    public static void RequireVatRate(decimal rate, string where)
    {
        if (!VatRates.Contains(rate))
        {
            throw new McpException($"VAT rate must be one of 0, 7, 13, 19 ({where} has {rate})");
        }
    }

    /// <summary>
    /// The VAT tax for a rate. When several exist (production's purchase side has 19% Assets,
    /// LE, IE, OLP and OIP), a named one wins; otherwise the company's default tax for that use,
    /// then the variant with the default's suffix (7% OLP when the default is 19% OLP), then a
    /// plain "19%".
    /// </summary>
    /// <param name="use">sale or purchase.</param>
    /// <param name="taxName">The exact tax to use, e.g. "19% Assets"; null to choose as above.</param>
    public async Task<int> VatAsync(decimal rate, string use, CancellationToken cancellationToken, string? taxName = null)
    {
        var taxes = await odoo.CallAsync("account.tax", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "type_tax_use", "=", use },
                new object[] { "amount_type", "=", "percent" },
                new object[] { "amount", "=", rate },
            },
            fields = _nameField,
            order = "sequence, id",
        }, cancellationToken);
        var candidates = taxes.EnumerateArray().Select(t => (Id: OdooJson.Number(t, "id"), Name: OdooJson.Text(t, "name") ?? string.Empty)).ToList();
        var available = string.Join(", ", candidates.Select(c => c.Name));

        if (taxName is not null)
        {
            var named = candidates.FirstOrDefault(c => string.Equals(c.Name, taxName.Trim(), StringComparison.OrdinalIgnoreCase));
            return named.Id > 0 ? named.Id : throw new McpException($"No {use} tax '{taxName}' at {rate}% (available: {available})");
        }

        switch (candidates.Count)
        {
            case 0:
                throw new McpException($"No {use} tax of {rate}% is configured in Odoo");
            case 1:
                return candidates[0].Id;
        }

        var preferred = await DefaultTaxAsync(use, cancellationToken);
        if (preferred is { } byDefault && candidates.Any(c => c.Id == byDefault.Id))
        {
            return byDefault.Id;
        }

        var suffix = preferred is { } d && d.Name.IndexOf(' ', StringComparison.Ordinal) is var space and > 0 ? d.Name[space..] : null;
        var sameSuffix = suffix is null ? default : candidates.FirstOrDefault(c => c.Name.EndsWith(suffix, StringComparison.Ordinal));
        if (sameSuffix.Id > 0)
        {
            return sameSuffix.Id;
        }

        var plain = candidates.FirstOrDefault(c => c.Name == $"{rate}%");
        return plain.Id > 0
            ? plain.Id
            : throw new McpException($"Several {use} taxes of {rate}% exist ({available}); name the one to use");
    }

    /// <summary>The fixed 1 TND timbre fiscal tax for <paramref name="use"/> (sale or purchase).</summary>
    public async Task<int> TimbreAsync(string use, CancellationToken cancellationToken)
    {
        var taxes = await odoo.CallAsync("account.tax", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "type_tax_use", "=", use },
                new object[] { "amount_type", "=", "fixed" },
                new object[] { "amount", "=", 1 },
            },
            fields = _nameField,
            limit = 1,
        }, cancellationToken);
        return taxes.GetArrayLength() == 1
            ? OdooJson.Number(taxes[0], "id")
            : throw new McpException($"No fixed 1 TND {use} tax (timbre fiscal) is configured in Odoo");
    }

    private async Task<(int Id, string Name)?> DefaultTaxAsync(string use, CancellationToken cancellationToken)
    {
        if (_defaultTaxUse == use)
        {
            return _defaultTax;
        }

        var companies = await odoo.CallAsync("res.company", "search_read", null, new { domain = Array.Empty<object>(), fields = _companyFields, limit = 1 }, cancellationToken);
        var field = use == "purchase" ? "account_purchase_tax_id" : "account_sale_tax_id";
        _defaultTax = companies.GetArrayLength() == 1 && OdooJson.ManyToOneId(companies[0], field) is { } id
            ? (id, OdooJson.ManyToOneName(companies[0], field) ?? string.Empty)
            : null;
        _defaultTaxUse = use;
        return _defaultTax;
    }
}
