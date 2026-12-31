using System.Text.Json;
using OdooMcp.Odoo;

namespace OdooMcp.Partners;

/// <summary>A customer, supplier or contact as Claude sees it.</summary>
public sealed record PartnerSummary(
    int Id,
    string Name,
    string? MatriculeFiscale,
    string? Email,
    string? Phone,
    string? City,
    string? Country,
    string? ParentCompany,
    bool IsCompany,
    bool IsCustomer,
    bool IsSupplier)
{
    public static readonly string[] OdooFields =
        ["name", "vat", "email", "phone", "city", "country_id", "parent_id", "is_company", "customer_rank", "supplier_rank"];

    public static PartnerSummary FromOdoo(JsonElement record) => new(
        OdooJson.Number(record, "id"),
        OdooJson.Text(record, "name") ?? string.Empty,
        OdooJson.Text(record, "vat"),
        OdooJson.Text(record, "email"),
        OdooJson.Text(record, "phone"),
        OdooJson.Text(record, "city"),
        OdooJson.ManyToOneName(record, "country_id"),
        OdooJson.ManyToOneName(record, "parent_id"),
        OdooJson.Flag(record, "is_company"),
        OdooJson.Number(record, "customer_rank") > 0,
        OdooJson.Number(record, "supplier_rank") > 0);
}

/// <summary>A page of partners, with the total and a note for Claude when it is empty or cut short.</summary>
public sealed record PartnerSearchResult(IReadOnlyList<PartnerSummary> Partners, int Total, bool Truncated, string? Message);
