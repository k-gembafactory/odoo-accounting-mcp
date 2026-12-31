using System.ComponentModel;
using ModelContextProtocol.Server;

namespace OdooMcp.Session;

[McpServerToolType]
public sealed class SessionTools(SessionService sessions)
{
    [McpServerTool(Name = "odoo_whoami", Title = "Odoo session", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Returns the Odoo user, login, company, database and server version this server acts as. " +
        "Call it first to confirm the connection and which account later calls will use.")]
    public Task<SessionInfo> WhoAmIAsync(CancellationToken cancellationToken) =>
        sessions.GetCurrentAsync(cancellationToken);
}
