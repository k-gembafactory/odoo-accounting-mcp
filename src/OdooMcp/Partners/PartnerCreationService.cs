using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Partners;

/// <summary>What Claude asks for when creating a partner.</summary>
/// <param name="MatriculeFiscale">Tunisian matricule (validated and stored canonical), or a foreign VAT number (stored as given).</param>
/// <param name="CountryCode">ISO 3166 two-letter code.</param>
public sealed record PartnerCreation(
    string Name,
    string? MatriculeFiscale,
    bool IsCompany,
    string CountryCode,
    string? Email,
    string? Phone,
    string? Street,
    string? City,
    string? Zip);

/// <param name="Created">False when a partner with the same matricule already existed and was returned instead.</param>
public sealed record PartnerCreationResult(bool Created, PartnerSummary Partner, string Message);

/// <summary>Creates customers and suppliers, refusing invalid or already-used Tunisian matricules.</summary>
public sealed class PartnerCreationService(OdooClient odoo, PartnerService partners)
{
    public const string Tunisia = "TN";

    private static readonly string[] _countryFields = ["id"];

    public async Task<PartnerCreationResult> CreateAsync(PartnerCreation request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new McpException("A partner name is required");
        }

        var countryCode = request.CountryCode.Trim().ToUpperInvariant();
        var vat = NormalizeVat(request.MatriculeFiscale, countryCode);
        if (vat is not null && countryCode == Tunisia)
        {
            var existing = await partners.SearchAsync(vat, cancellationToken);
            if (existing.Partners.Count > 0)
            {
                return new PartnerCreationResult(false, existing.Partners[0], "Partner already exists");
            }
        }

        var countryId = await FindCountryAsync(countryCode, cancellationToken);
        var id = await odoo.CreateAsync("res.partner", Values(request, vat, countryId), cancellationToken);
        var created = await odoo.CallAsync("res.partner", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", id } }, fields = PartnerSummary.OdooFields }, cancellationToken);
        return new PartnerCreationResult(true, PartnerSummary.FromOdoo(created[0]), "Partner created");
    }

    /// <summary>A Tunisian matricule must be valid; a foreign VAT number is kept as given.</summary>
    private static string? NormalizeVat(string? value, string countryCode)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (countryCode != Tunisia)
        {
            return value.Trim();
        }

        return MatriculeFiscale.Normalize(value)
            ?? throw new McpException($"Invalid matricule fiscale '{value}': expected a shape like 1234567J, 1234567/A/M/000 or 1234567ABC000");
    }

    private async Task<int> FindCountryAsync(string code, CancellationToken cancellationToken)
    {
        var countries = await odoo.CallAsync("res.country", "search_read", null,
            new { domain = new object[] { new object[] { "code", "=", code } }, fields = _countryFields, limit = 1 }, cancellationToken);
        return countries.GetArrayLength() == 1
            ? OdooJson.Number(countries[0], "id")
            : throw new McpException($"Unknown country code '{code}': use the ISO 3166 two-letter code, e.g. TN or FR");
    }

    /// <summary>Only the fields given are sent, so Odoo's defaults apply to the rest.</summary>
    private static Dictionary<string, object> Values(PartnerCreation request, string? vat, int countryId)
    {
        var values = new Dictionary<string, object> { ["name"] = request.Name.Trim(), ["is_company"] = request.IsCompany };
        if (vat is not null)
        {
            values["vat"] = vat;
        }

        values["country_id"] = countryId;
        AddIfPresent(values, "email", request.Email);
        AddIfPresent(values, "phone", request.Phone);
        AddIfPresent(values, "street", request.Street);
        AddIfPresent(values, "city", request.City);
        AddIfPresent(values, "zip", request.Zip);
        return values;
    }

    private static void AddIfPresent(Dictionary<string, object> values, string field, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            values[field] = value.Trim();
        }
    }
}
