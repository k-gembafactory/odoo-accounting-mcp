using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Partners;

/// <summary>Finds customers, suppliers and contacts in Odoo.</summary>
public sealed class PartnerService(OdooClient odoo)
{
    public const int PageSize = 50;

    /// <summary>
    /// A query that is a matricule fiscale matches it in any stored shape; anything else is
    /// matched against name, email and internal reference.
    /// </summary>
    public async Task<PartnerSearchResult> SearchAsync(string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new McpException("Give a name, email, reference or matricule fiscale to search for");
        }

        query = query.Trim();
        var matricule = MatriculeFiscale.Normalize(query);
        return matricule is null
            ? await SearchByTextAsync(query, cancellationToken)
            : await SearchByMatriculeAsync(query, matricule, cancellationToken);
    }

    private async Task<PartnerSearchResult> SearchByTextAsync(string query, CancellationToken cancellationToken)
    {
        object[] domain = ["|", "|", new[] { "name", "ilike", query }, new[] { "email", "ilike", query }, new[] { "ref", "ilike", query }];
        var records = await odoo.CallAsync("res.partner", "search_read", null,
            new { domain, fields = PartnerSummary.OdooFields, limit = PageSize, order = "name" }, cancellationToken);
        var partners = records.EnumerateArray().Select(PartnerSummary.FromOdoo).ToList();

        var total = partners.Count < PageSize
            ? partners.Count
            : (await odoo.CallAsync("res.partner", "search_count", null, new { domain }, cancellationToken)).GetInt32();
        return Result(query, partners, total);
    }

    /// <summary>
    /// Odoo stores the matricule as typed (with or without slashes), so candidates are found by
    /// its seven digits and compared in canonical form.
    /// </summary>
    private async Task<PartnerSearchResult> SearchByMatriculeAsync(string query, string matricule, CancellationToken cancellationToken)
    {
        object[] domain = [new[] { "vat", "ilike", matricule[..7] }];
        var records = await odoo.CallAsync("res.partner", "search_read", null,
            new { domain, fields = PartnerSummary.OdooFields, limit = PageSize, order = "name" }, cancellationToken);
        var partners = records.EnumerateArray()
            .Where(r => MatriculeFiscale.Normalize(OdooJson.Text(r, "vat")) == matricule)
            .Select(PartnerSummary.FromOdoo)
            .ToList();
        return Result(query, partners, partners.Count);
    }

    private static PartnerSearchResult Result(string query, List<PartnerSummary> partners, int total)
    {
        var truncated = total > partners.Count;
        var message = partners.Count == 0
            ? $"No partner matches '{query}'"
            : truncated ? $"Showing {partners.Count} of {total} partners matching '{query}'; refine the search to see the others" : null;
        return new PartnerSearchResult(partners, total, truncated, message);
    }
}
