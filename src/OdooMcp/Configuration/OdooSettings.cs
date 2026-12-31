using Microsoft.Extensions.Configuration;

namespace OdooMcp.Configuration;

/// <summary>How the server reaches Odoo. Read once from environment variables at startup.</summary>
/// <param name="Url">Base URL of the Odoo server.</param>
/// <param name="Database">Database name sent as <c>X-Odoo-Database</c>; null lets Odoo's dbfilter decide.</param>
/// <param name="ApiKey">API key of the Odoo service user. Never logged: see <see cref="ToString"/>.</param>
/// <param name="Timeout">How long one Odoo call may take before it is abandoned.</param>
public sealed record OdooSettings(Uri Url, string? Database, string ApiKey, TimeSpan Timeout)
{
    public const string UrlVariable = "ODOO_URL";
    public const string DatabaseVariable = "ODOO_DB";
    public const string PublicUrlVariable = "ODOO_PUBLIC_URL";
    public const string ApiKeyVariable = "ODOO_API_KEY";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    public static OdooSettingsResult FromConfiguration(IConfiguration configuration)
    {
        var errors = new List<string>();
        var url = ReadUrl(UrlVariable, configuration[UrlVariable], required: true, errors);
        var publicUrl = ReadUrl(PublicUrlVariable, configuration[PublicUrlVariable], required: false, errors);
        var apiKey = configuration[ApiKeyVariable]?.Trim();
        if (string.IsNullOrEmpty(apiKey))
        {
            errors.Add($"{ApiKeyVariable} is required: an API key of the Odoo user Claude acts as");
        }

        if (errors.Count > 0)
        {
            return new OdooSettingsResult(null, errors);
        }

        var database = configuration[DatabaseVariable]?.Trim();
        // Both are non-null here: each null case added an error above.
        var settings = new OdooSettings(url!, string.IsNullOrEmpty(database) ? null : database, apiKey!, DefaultTimeout)
        {
            PublicUrl = publicUrl,
        };
        return new OdooSettingsResult(settings, []);
    }

    /// <summary>
    /// Where people open Odoo, for links in tool results. The hosted server reaches Odoo at an
    /// internal address (http://odoo:8069) that a browser cannot open.
    /// </summary>
    public Uri? PublicUrl { get; init; }

    public Uri LinkBase => PublicUrl ?? Url;

    /// <summary>Records print every property by default; this one must never print the key.</summary>
    public override string ToString() =>
        $"OdooSettings {{ Url = {Url}, Database = {Database ?? "(dbfilter)"}, ApiKey = ***, Timeout = {Timeout} }}";

    private static Uri? ReadUrl(string variable, string? value, bool required, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
            {
                errors.Add($"{variable} is required (e.g. https://odoo.example.com)");
            }

            return null;
        }

        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp))
        {
            return url;
        }

        errors.Add($"{variable} must be an absolute http or https URL, got '{value}'");
        return null;
    }
}

/// <summary>Either valid settings, or the reasons they are invalid, one per variable.</summary>
public sealed record OdooSettingsResult(OdooSettings? Settings, IReadOnlyList<string> Errors);
