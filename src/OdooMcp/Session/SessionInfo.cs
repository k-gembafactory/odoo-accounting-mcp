namespace OdooMcp.Session;

/// <summary>Who the server acts as in Odoo.</summary>
/// <param name="UserId">Odoo <c>res.users</c> id of the service user.</param>
/// <param name="UserName">Display name of the service user.</param>
/// <param name="Login">Login of the service user.</param>
/// <param name="Company">The user's current company, or null if Odoo returns none.</param>
/// <param name="Database">The configured database, or null when Odoo's dbfilter picks it.</param>
/// <param name="ServerVersion">Odoo server version, e.g. <c>19.0-20261102</c>.</param>
public sealed record SessionInfo(
    int UserId,
    string UserName,
    string Login,
    string? Company,
    string? Database,
    string ServerVersion);
