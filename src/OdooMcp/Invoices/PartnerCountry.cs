using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Invoices;

/// <summary>A partner's name and whether it is domestic, which decides the timbre fiscal.</summary>
public sealed class PartnerCountry(OdooClient odoo)
{
    private static readonly string[] _fields = ["name", "country_code"];

    /// <summary>Tunisian (or country-less) partners are domestic; foreign ones are not.</summary>
    /// <exception cref="McpException">No partner has that id.</exception>
    public async Task<(string Name, bool IsDomestic)> LookupAsync(int partnerId, CancellationToken cancellationToken)
    {
        var partners = await odoo.CallAsync("res.partner", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", partnerId } }, fields = _fields }, cancellationToken);
        if (partners.GetArrayLength() != 1)
        {
            throw new McpException($"No partner with id {partnerId}");
        }

        var country = OdooJson.Text(partners[0], "country_code");
        return (OdooJson.Text(partners[0], "name") ?? string.Empty, country is null || country == "TN");
    }

    public async Task<bool> IsDomesticAsync(int partnerId, CancellationToken cancellationToken) =>
        (await LookupAsync(partnerId, cancellationToken)).IsDomestic;
}
