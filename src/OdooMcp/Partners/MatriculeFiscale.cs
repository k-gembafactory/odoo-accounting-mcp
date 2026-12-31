using System.Text.RegularExpressions;

namespace OdooMcp.Partners;

/// <summary>
/// The Tunisian tax identifier. Accepts the short (<c>1234567J</c>), slash-separated
/// (<c>1234567/A/M/000</c>) and full (<c>1234567ABC000</c>) shapes.
/// </summary>
public static partial class MatriculeFiscale
{
    [GeneratedRegex(@"^\d{7}[A-Z](?:[A-Z]{1,2}\d{3})?$", RegexOptions.CultureInvariant)]
    private static partial Regex Canonical();

    /// <summary>Uppercase, spaces and slashes removed; null when the result is not a matricule.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var compact = string.Concat(value.Where(c => c != ' ' && c != '/')).ToUpperInvariant();
        return Canonical().IsMatch(compact) ? compact : null;
    }
}
