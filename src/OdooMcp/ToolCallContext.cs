namespace OdooMcp;

/// <summary>
/// The MCP tool being run on the current async flow, so the audit log can say which tool
/// made a write. Set by a call-tool filter (see <see cref="ServiceCollectionExtensions"/>).
/// </summary>
public static class ToolCallContext
{
    private static readonly AsyncLocal<string?> _current = new();

    public static string? Current => _current.Value;

    public static IDisposable Begin(string? toolName)
    {
        var previous = _current.Value;
        _current.Value = toolName;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => _current.Value = previous;
    }
}
