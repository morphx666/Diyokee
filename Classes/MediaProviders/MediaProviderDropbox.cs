using Dropbox.Api.Files;
using static Diyokee.MediaProviders.IMediaProvider;

namespace Diyokee.MediaProviders;

// Browses one folder of a Dropbox account. The folder is this provider's own, not the
// connection's: several providers can share an account's connection while each lists a
// different folder of it, and a file's name does not depend on which of them listed it.
public class MediaProviderDropbox : MediaProviderBase {
    private readonly DropboxConnection connection;
    private readonly string baseFolder;

    public MediaProviderDropbox(string id, string name, DropboxConnection connection, string baseFolder, string initialPath = "")
        : base(id, name, connection.FileName(DropboxConnection.ApiPath(baseFolder))) {
        this.connection = connection;
        this.baseFolder = baseFolder;
        InitialPath = initialPath;
    }

    // The provider's relative paths are relative to its folder; Dropbox wants them from
    // the root of the account.
    private string ApiPath(string relativePath) => DropboxConnection.ApiPath(baseFolder, relativePath);

    // From the root of the account, not from this provider's folder, so the name - and
    // with it the track's cue points, beat grid and analysis in the cache - survives the
    // provider being renamed, re-pointed, or removed and added again.
    public override string FileName(string relativePath, string file) {
        return connection.FileName(DropboxConnection.ApiPath(baseFolder, relativePath, file));
    }

    public override List<MediaFolder> Directories(string relativePath) {
        return [.. ListAll(ApiPath(relativePath), false)
                    .Where(e => e.IsFolder)
                    .Select(e => new MediaFolder(
                        e.Name,
                        relativePath == "" ? e.Name : Path.Combine(relativePath, e.Name),
                        true))
                    .OrderBy(f => f.Name)];
    }

    public override List<string> Files(string relativePath) {
        return [.. ListAll(ApiPath(relativePath), false)
                    .Where(e => e.IsFile && supportedExtensions.Contains(Path.GetExtension(e.Name).ToLower()))
                    .Select(e => e.Name)
                    .OrderBy(n => n)];
    }

    public override List<string> Search(string relativePath, string query, bool recursive) {
        string basePath = ApiPath(relativePath);
        return [.. ListAll(basePath, recursive)
                    .Where(e => e.IsFile
                                && supportedExtensions.Contains(Path.GetExtension(e.Name).ToLower())
                                && e.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Select(e => RelativeTo(basePath, e.PathDisplay))
                    .OrderBy(n => n)];
    }

    private static string RelativeTo(string basePath, string fullPath) {
        string b = basePath.Trim('/');
        string f = fullPath.Trim('/');
        string rel = b == "" ? f : (f.StartsWith(b + "/") ? f[(b.Length + 1)..] : f);
        return rel.Replace('/', Path.DirectorySeparatorChar);
    }

    // The Dropbox SDK calls are async, but IMediaProvider exposes synchronous
    // methods. Running the awaits via Task.Run moves them onto a thread-pool thread
    // with no captured synchronization context, so blocking on the result here does
    // not deadlock Blazor's renderer context (which it would otherwise capture).
    private List<Metadata> ListAll(string path, bool recursive) {
        return Task.Run(async () => {
            List<Metadata> entries = [];
            ListFolderResult result = await connection.Client.Files.ListFolderAsync(path, recursive);
            entries.AddRange(result.Entries);
            while(result.HasMore) {
                result = await connection.Client.Files.ListFolderContinueAsync(result.Cursor);
                entries.AddRange(result.Entries);
            }
            return entries;
        }).GetAwaiter().GetResult();
    }
}
