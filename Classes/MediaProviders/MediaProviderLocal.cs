using static Diyokee.MediaProviders.IMediaProvider;

namespace Diyokee.MediaProviders;

public class MediaProviderLocal : MediaProviderBase {
    public MediaProviderLocal(string id, string name, string rootPath, string initialPath = "") : base(id, name, rootPath) {
        InitialPath = initialPath;
    }

    // The full path on disk: where the file is, whatever the provider is called or rooted at.
    public override string FileName(string relativePath, string file) {
        return Path.Combine(RootPath, relativePath, file);
    }

    public override List<MediaFolder> Directories(string relativePath) {
        string path = Path.Combine(RootPath, relativePath);
        return [.. Directory
                    .GetDirectories(path).Append(relativePath == "" ? "." : "").ToList()
                    .OrderBy(d => d)
                    .Where(d => d != "")
                    .Select(d => new MediaFolder(
                        Path.GetFileName(d),
                        d != "." ? Path.GetRelativePath(RootPath, d) : "",
                        d != "." && HasSubfolders(d)))];
    }

    // The root of a macOS volume holds folders nobody may read (.Trashes, .Spotlight-V100). Left
    // to throw, one of those takes the whole listing with it, and the drive looks empty.
    private static bool HasSubfolders(string path) {
        try {
            return Directory.EnumerateDirectories(path).Any();
        } catch(Exception ex) when(ex is UnauthorizedAccessException or IOException) {
            return false;
        }
    }

    public override List<string> Files(string relativePath) {
        string path = Path.Combine(RootPath, relativePath);
        if(!Directory.Exists(path)) return [];

        return [.. new DirectoryInfo(path)
                        .EnumerateFiles()
                        .Where(f => !f.Name.StartsWith("._"))
                        .Where(f => supportedExtensions.Contains(f.Extension))
                        .OrderBy(f => f.Name)
                        .Select(f => f.Name)];
    }

    public override List<string> Search(string relativePath, string query, bool recursive) {
        string path = Path.Combine(RootPath, relativePath);
        if(!Directory.Exists(path)) return [];

        if(relativePath == "") relativePath = RootPath;

        return [.. new DirectoryInfo(path)
                        .EnumerateFiles("*" + query + "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                        .Where(f => supportedExtensions.Contains(f.Extension))
                        .OrderBy(f => f.Name)
                        .Select(f => Path.GetRelativePath(relativePath, f.FullName))];
    }

    public static string DefaultDirectory {
        get {
            string path = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if(path == "" || !Directory.Exists(path)) {
                path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            return path;
        }
    }
}
