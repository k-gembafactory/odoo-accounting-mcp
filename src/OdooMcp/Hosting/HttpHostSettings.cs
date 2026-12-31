using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace OdooMcp.Hosting;

/// <summary>The static bearer token that guards the hosted endpoint.</summary>
public sealed class HttpHostSettings
{
    public const string BearerTokenVariable = "MCP_BEARER_TOKEN";
    public const int MinimumTokenLength = 32;

    private readonly byte[] _tokenHash;

    public HttpHostSettings(string bearerToken)
    {
        BearerToken = bearerToken;
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(bearerToken));
    }

    public string BearerToken { get; }

    public static (HttpHostSettings? Settings, IReadOnlyList<string> Errors) FromConfiguration(IConfiguration configuration)
    {
        var token = configuration[BearerTokenVariable]?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            return (null, [$"{BearerTokenVariable} is required in http mode: the token clients send as 'Authorization: Bearer <token>'"]);
        }

        return token.Length < MinimumTokenLength
            ? (null, [$"{BearerTokenVariable} must be at least {MinimumTokenLength} characters (got {token.Length}); " +
              "generate one with 'openssl rand -base64 48' or, in PowerShell, " +
              "'$b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)'"])
            : (new HttpHostSettings(token), []);
    }

    /// <summary>
    /// Constant-time comparison. Both sides are hashed first, so neither the content nor the
    /// length of the expected token shows in how long a wrong guess takes.
    /// </summary>
    public bool Accepts(string? candidate) =>
        candidate is not null
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)), _tokenHash);

    public override string ToString() => "HttpHostSettings { BearerToken = *** }";
}
