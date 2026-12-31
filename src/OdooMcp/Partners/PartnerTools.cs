using System.ComponentModel;
using ModelContextProtocol.Server;

namespace OdooMcp.Partners;

[McpServerToolType]
public sealed class PartnerTools(PartnerService partners, PartnerCreationService creation)
{
    [McpServerTool(Name = "odoo_create_partner", Title = "Create partner", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Creates a customer or supplier in Odoo. For a Tunisian partner the matricule fiscale is " +
        "validated and stored in canonical form; if a partner already has it, that partner is returned " +
        "instead and nothing is created. Search first with odoo_search_partners to avoid duplicates by name.")]
    public Task<PartnerCreationResult> CreatePartnerAsync(
        [Description("Company or person name.")] string name,
        [Description("Tunisian matricule fiscale (1234567J, 1234567/A/M/000 or 1234567ABC000), or a foreign VAT number. Optional.")] string? matriculeFiscale = null,
        [Description("ISO 3166 two-letter country code. Defaults to TN.")] string countryCode = PartnerCreationService.Tunisia,
        [Description("True for a company, false for an individual. Defaults to true.")] bool isCompany = true,
        string? email = null,
        string? phone = null,
        string? street = null,
        string? city = null,
        string? zip = null,
        CancellationToken cancellationToken = default) =>
        creation.CreateAsync(new PartnerCreation(name, matriculeFiscale, isCompany, countryCode, email, phone, street, city, zip), cancellationToken);

    [McpServerTool(Name = "odoo_search_partners", Title = "Search partners", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Finds customers, suppliers and contacts in Odoo by name, email, internal reference or " +
        "matricule fiscale (any shape: 1234567J, 1234567/A/M/000, 1234567ABC000). Returns at most 50, " +
        "with the total count; refine the query when the result says it was truncated.")]
    public Task<PartnerSearchResult> SearchPartnersAsync(
        [Description("Text to look for: part of a name, an email, a reference, or a matricule fiscale.")] string query,
        CancellationToken cancellationToken) =>
        partners.SearchAsync(query, cancellationToken);
}
