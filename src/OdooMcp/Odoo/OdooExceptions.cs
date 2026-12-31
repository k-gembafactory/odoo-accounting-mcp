using System.Globalization;
using ModelContextProtocol;

namespace OdooMcp.Odoo;

/// <summary>
/// An Odoo call that failed in a way Claude should be told about. These derive from
/// <see cref="McpException"/> because the SDK returns that type's message to the client as the
/// tool error; any other exception is reported only as "An error occurred invoking the tool".
/// Messages must therefore never contain a secret or an Odoo traceback.
/// </summary>
public abstract class OdooException : McpException
{
    protected OdooException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>Odoo refused the API key: invalid, expired or revoked.</summary>
public sealed class OdooAuthenticationException(int statusCode)
    : OdooException($"Odoo rejected the API key (HTTP {statusCode}): rotate ODOO_API_KEY")
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Odoo refused the operation for the service user (HTTP 403, an AccessError): the key is fine,
/// a right is missing.
/// </summary>
public sealed class OdooAccessDeniedException(string? odooMessage)
    : OdooException($"Odoo refused the operation for Claude's Odoo user (HTTP 403): {odooMessage?.Trim() ?? "access denied"} " +
        "Grant that user the missing access right in Odoo.");

/// <summary>Odoo did not answer within the configured timeout.</summary>
public sealed class OdooTimeoutException(TimeSpan timeout)
    : OdooException($"Odoo did not respond within {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s");

/// <summary>The request never reached Odoo (DNS, connection refused, TLS).</summary>
public sealed class OdooUnreachableException(Uri url, HttpRequestException innerException)
    : OdooException($"Could not reach Odoo at {url}: {innerException.Message}", innerException);

/// <summary>The operation is not on the allowlist; nothing was sent to Odoo.</summary>
public sealed class OdooOperationNotPermittedException(string model, string method)
    : OdooException($"Operation not permitted: {model}.{method}");

/// <summary>Odoo answered with an error, or with something that is not the expected JSON.</summary>
public sealed class OdooRequestException(string message) : OdooException(message)
{
    public static OdooRequestException FromStatus(int statusCode, string? errorName, string? errorMessage) =>
        new(string.IsNullOrWhiteSpace(errorMessage)
            ? $"Odoo returned HTTP {statusCode}"
            : $"Odoo returned HTTP {statusCode} ({errorName}): {errorMessage}");
}
