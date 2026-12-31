using System.Globalization;
using System.Text.Json;

namespace OdooMcp.Odoo;

/// <summary>
/// Odoo amounts as Claude sees them: strings with the currency's decimals (TND 3, EUR 2), so
/// 1234.560 is not reported as 1234.56. Arithmetic stays in <see cref="decimal"/>.
/// </summary>
public static class OdooMoney
{
    /// <summary>
    /// The value with trailing zeros dropped: Odoo sends <c>600.0</c>, and a decimal keeps that
    /// scale, so sending it back would read <c>600.0</c> where <c>600</c> was meant.
    /// </summary>
    public static decimal Read(JsonElement record, string field) =>
        record.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal() / 1.000000000000000000000000000000000m
            : 0m;

    public static string Format(decimal amount, int decimals) =>
        Math.Round(amount, decimals, MidpointRounding.AwayFromZero)
            .ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
