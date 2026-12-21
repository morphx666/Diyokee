using System.Collections.Concurrent;
using Dropbox.Api;
using Dropbox.Api.Files;

namespace Diyokee.MediaProviders;

// An authenticated Dropbox session for one Dropbox account. Connections are
// registered by account ID so the streaming layer can resolve one from a
// "dropbox://" filename without going through the UI.
//
// Keyed by account, not by provider, and holding no folder, because the filename
// is the track's key in the cache: it has to stay the same when a provider is
// renamed, pointed at another folder, or deleted and added again. A filename is
// therefore "dropbox://{account ID}/{path from the root of the account}", and the
// provider's folder only matters for listing (see MediaProviderDropbox).
public class DropboxConnection {
    public static readonly HttpClient Http = new();
    private static readonly ConcurrentDictionary<string, DropboxConnection> connections = new();

    public string AccountId { get; }
    public DropboxClient Client { get; }

    private readonly string refreshToken;
    private readonly Dictionary<string, (string Url, long Size, DateTime Timestamp)> linkCache = [];
    private readonly Lock linkLock = new();

    private DropboxConnection(string accountId, string refreshToken) {
        AccountId = accountId;
        this.refreshToken = refreshToken;
        Client = new DropboxClient(refreshToken, DropboxOAuth.AppKey);
    }

    // Several providers can share an account; they share its connection too. A new
    // refresh token (the account was re-authenticated) replaces the connection, so a
    // client holding a token Dropbox has since invalidated is not kept.
    public static DropboxConnection GetOrCreate(string accountId, string refreshToken) {
        return connections.AddOrUpdate(accountId,
            _ => new DropboxConnection(accountId, refreshToken),
            (_, existing) => existing.refreshToken == refreshToken
                                ? existing
                                : new DropboxConnection(accountId, refreshToken));
    }

    public static DropboxConnection? TryGet(string accountId) {
        return connections.TryGetValue(accountId, out DropboxConnection? c) ? c : null;
    }

    // Drops every connection whose account no configured provider uses any more.
    // Called when the providers are rebuilt from the settings, so disconnecting or
    // removing a provider takes effect on Save rather than the moment it is clicked.
    public static void Retain(IReadOnlySet<string> accountIds) {
        foreach(string accountId in connections.Keys) {
            if(!accountIds.Contains(accountId)) connections.TryRemove(accountId, out _);
        }
    }

    // Creates a standalone connection that is not added to the shared registry. Used
    // by the folder browser, which only lists folders.
    public static DropboxConnection CreateTransient(string refreshToken) {
        return new DropboxConnection("", refreshToken);
    }

    // Lists the names of the immediate sub-folders of the given Dropbox API path
    // (use "" for the account root). Folders are returned sorted by name.
    public async Task<List<string>> ListFolders(string dropboxPath) {
        List<string> folders = [];
        ListFolderResult result = await Client.Files.ListFolderAsync(dropboxPath);
        folders.AddRange(result.Entries.Where(e => e.IsFolder).Select(e => e.Name));
        while(result.HasMore) {
            result = await Client.Files.ListFolderContinueAsync(result.Cursor);
            folders.AddRange(result.Entries.Where(e => e.IsFolder).Select(e => e.Name));
        }
        return [.. folders.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];
    }

    // Joins path segments (which may use OS separators and stray slashes) into a
    // Dropbox API path. The account root is represented by an empty string.
    public static string ApiPath(params string[] segments) {
        string combined = string.Join('/', segments
                                .Select(s => (s ?? "").Replace('\\', '/').Trim('/'))
                                .Where(s => s != ""));
        return combined == "" ? "" : "/" + combined;
    }

    // The cache key and stream name of a file, given its Dropbox API path.
    public string FileName(string dropboxPath) {
        return $"{BassStreamFactory.DropboxScheme}{AccountId}{dropboxPath}";
    }

    public (string Url, long Size) GetTemporaryLink(string dropboxPath) {
        lock(linkLock) {
            if(linkCache.TryGetValue(dropboxPath, out var cached) && (DateTime.UtcNow - cached.Timestamp).TotalHours < 3) {
                return (cached.Url, cached.Size);
            }
        }

        // Run the async SDK call via Task.Run so blocking on the result does not
        // deadlock a captured Blazor synchronization context (see ListAll).
        GetTemporaryLinkResult result = Task.Run(() => Client.Files.GetTemporaryLinkAsync(dropboxPath)).GetAwaiter().GetResult();
        (string Url, long Size, DateTime Timestamp) entry = (result.Link, (long)result.Metadata.Size, DateTime.UtcNow);
        lock(linkLock) {
            linkCache[dropboxPath] = entry;
        }
        return (entry.Url, entry.Size);
    }

    // Parses a "dropbox://{account ID}/{path}" filename and returns the matching
    // connection together with the file's Dropbox API path.
    public static (DropboxConnection? Connection, string Path) ResolveFromFilename(string filename) {
        string rest = filename[BassStreamFactory.DropboxScheme.Length..];
        int idx = rest.IndexOfAny(['\\', '/']);
        string accountId = idx < 0 ? rest : rest[..idx];
        string path = idx < 0 ? "" : ApiPath(rest[(idx + 1)..]);
        return (TryGet(accountId), path);
    }

    public static TagLib.File? CreateTagLibFile(string filename) {
        (DropboxConnection? conn, string path) = ResolveFromFilename(filename);
        if(conn == null) return null;

        (string url, long size) = conn.GetTemporaryLink(path);
        DropboxRandomAccessStream stream = new(Http, url, size);
        return TagLib.File.Create(new DropboxFileAbstraction(System.IO.Path.GetFileName(path), stream));
    }
}
