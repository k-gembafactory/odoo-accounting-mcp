using System.Text.Json;

namespace OdooMcp.Odoo;

/// <summary>Reads Odoo record values, where an empty field comes back as <c>false</c>.</summary>
public static class OdooJson
{
    public static string? Text(JsonElement record, string field) =>
        record.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static bool Flag(JsonElement record, string field) =>
        record.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.True;

    public static int Number(JsonElement record, string field) =>
        record.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;

    /// <summary>A many2one reads as <c>[id, "display name"]</c>, or <c>false</c> when empty.</summary>
    public static string? ManyToOneName(JsonElement record, string field) =>
        record.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Array
            && value.GetArrayLength() == 2 && value[1].ValueKind == JsonValueKind.String
            ? value[1].GetString()
            : null;

    /// <summary>The id of a many2one, or null when empty.</summary>
    public static int? ManyToOneId(JsonElement record, string field) =>
        record.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Array
            && value.GetArrayLength() == 2 && value[0].ValueKind == JsonValueKind.Number
            ? value[0].GetInt32()
            : null;
}
