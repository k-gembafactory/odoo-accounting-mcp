using System.Collections.Concurrent;
using System.Security.Cryptography;
using ModelContextProtocol;

namespace OdooMcp.Hosting;

/// <summary>A file sent to the hosted server, waiting to be attached in Odoo.</summary>
public sealed record StoredUpload(string FileName, ReadOnlyMemory<byte> Content);

/// <summary>
/// Uploaded files, in memory for one hour. Claude Code uploads a file over HTTP and passes the
/// returned id to a tool, so file content never travels through a tool argument. A restart
/// loses pending uploads; they are used within minutes.
/// </summary>
public sealed class UploadStore(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    public const int MaxPending = 50;

    private readonly ConcurrentDictionary<string, (StoredUpload Upload, DateTimeOffset ExpiresAt)> _uploads = new(StringComparer.Ordinal);

    public int Count => _uploads.Count;

    /// <returns>A random, unguessable id.</returns>
    /// <exception cref="InvalidOperationException">Too many uploads are pending.</exception>
    public string Add(string fileName, ReadOnlyMemory<byte> content)
    {
        RemoveExpired();
        if (_uploads.Count >= MaxPending)
        {
            throw new InvalidOperationException($"Too many pending uploads ({MaxPending}); try again later");
        }

        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _uploads[id] = (new StoredUpload(fileName, content), clock.GetUtcNow() + Lifetime);
        return id;
    }

    public DateTimeOffset ExpiresAt(string id) => _uploads.TryGetValue(id, out var entry) ? entry.ExpiresAt : clock.GetUtcNow();

    /// <exception cref="McpException">The id is unknown or the upload is older than an hour.</exception>
    public StoredUpload Get(string id)
    {
        if (_uploads.TryGetValue(id, out var entry) && entry.ExpiresAt > clock.GetUtcNow())
        {
            return entry.Upload;
        }

        _uploads.TryRemove(id, out _);
        throw new McpException("Upload expired or unknown; upload the file again");
    }

    private void RemoveExpired()
    {
        var now = clock.GetUtcNow();
        foreach (var (id, entry) in _uploads)
        {
            if (entry.ExpiresAt <= now)
            {
                _uploads.TryRemove(id, out _);
            }
        }
    }
}
