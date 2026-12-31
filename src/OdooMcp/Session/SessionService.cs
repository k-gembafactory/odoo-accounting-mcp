using System.Text.Json;
using OdooMcp.Configuration;
using OdooMcp.Odoo;

namespace OdooMcp.Session;

/// <summary>Identifies the Odoo user, company and server behind the configured API key.</summary>
public sealed class SessionService(OdooClient odoo, OdooSettings settings)
{
    private static readonly string[] _userFields = ["name", "login", "company_id"];

    public async Task<SessionInfo> GetCurrentAsync(CancellationToken cancellationToken)
    {
        // JSON-2 has no "who am I" call: Odoo's migration guide reads the uid from context_get.
        var context = await odoo.CallAsync("res.users", "context_get", null, null, cancellationToken);
        var userId = context.TryGetProperty("uid", out var uid) && uid.TryGetInt32(out var id)
            ? id
            : throw new OdooRequestException("Odoo's context_get response has no uid");

        var users = await odoo.CallAsync("res.users", "read", [userId], new { fields = _userFields }, cancellationToken);
        if (users.ValueKind != JsonValueKind.Array || users.GetArrayLength() == 0)
        {
            throw new OdooRequestException($"Odoo returned no record for the API key's user (id {userId})");
        }

        var user = users[0];
        var version = await odoo.GetVersionAsync(cancellationToken);
        return new SessionInfo(
            userId,
            user.GetProperty("name").GetString() ?? string.Empty,
            user.GetProperty("login").GetString() ?? string.Empty,
            OdooJson.ManyToOneName(user, "company_id"),
            settings.Database,
            version);
    }
}
