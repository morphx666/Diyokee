using System.Text;
using Diyokee.MediaProviders;
using Microsoft.AspNetCore.Http.Features;

namespace Diyokee;

// Tracks dragged in from somebody's computer. The sound is made on this one, so a track has to be
// here to be played: the browser sends the file (Components/Files.razor.js), and it is kept, because
// a track's cues and grid are stored against its path.
//
// It arrives over a plain HTTP request and not the page's own connection, which also carries every
// fader and would stall behind a large file.
public static class ImportedTracks {
    public const string FolderName = "Imported";
    public const string Route = "/import";

    // A web site somebody has open could otherwise post files here behind their back. A browser
    // does not let one add a header of its own without asking this server first, which says no.
    public const string Header = "X-Diyokee";

    public const long MaxSize = 2L * 1024 * 1024 * 1024;

    private const string PartPrefix = ".diyokee-";
    private const string PartExtension = ".part";

    // In the music folder rather than beside the program, where an upgrade or a clean build could
    // take the tracks with it.
    public static string DefaultFolder {
        get {
            string music = MediaProviderLocal.DefaultDirectory;
            return Path.Combine(music == "" ? AppContext.BaseDirectory : music, "Diyokee", FolderName);
        }
    }

    // The setting can be typed by hand; half a path would end up beside the program.
    public static string Folder => Path.IsPathFullyQualified(Program.Settings.ImportFolder) ? Program.Settings.ImportFolder : DefaultFolder;

    // Gives that folder a tab like any other the user adds, unless it has one. True if it did not.
    private static readonly Lock adding = new();
    public static bool AddProvider() {
        lock(adding) {
            if(Program.Settings.MediaProviders.Any(p => p.Type == "local" && SameFolder(p.RootDirectory ?? "", Folder))) return false;
            Program.Settings.MediaProviders.Add(new() { Name = FolderName, RootDirectory = Folder });
            return true;
        }
    }

    // Where files dropped on a folder of a local media provider go; with no provider, Folder. Null if
    // it is not there, or not inside the provider's own: the names come from the browser.
    public static string? Destination(string provider, string relativePath) {
        if(provider == "") return Folder;

        if(Program.Settings.MediaProviders.FirstOrDefault(mp => mp.Id == provider && mp.Type == "local") is not { } settings) return null;
        string root = Path.GetFullPath(settings.RootDirectory == "" ? MediaProviderLocal.DefaultDirectory : settings.RootDirectory);
        string folder = Path.GetFullPath(Path.Combine(root, relativePath));
        string inside = Path.GetRelativePath(root, folder);
        if(inside == ".." || inside.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(inside)) return null;
        return Directory.Exists(folder) ? folder : null;
    }

    public static bool SameFolder(string a, string b) => a != "" && b != "" && string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    // What a file sent under this name is called here, or null if it is not one Diyokee plays. The
    // name comes from outside, so nothing in it may lead out of the folder or mean something to the
    // system. The rules are Windows's everywhere: the folder may be on a drive shared with it.
    public static string? CleanName(string name) {
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];

        // The local provider only lists endings in lower case.
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if(!MediaProviderBase.SupportedExtensions.Contains(extension)) return null;

        StringBuilder sb = new();
        foreach(Rune rune in name[..^extension.Length].EnumerateRunes()) {
            bool bad = Rune.IsControl(rune) || rune.IsAscii && "<>:\"|?*".Contains((char)rune.Value);
            string next = bad ? "_" : rune.ToString();
            // Most systems stop at 255 bytes; this leaves room for the ending and a number.
            if(Encoding.UTF8.GetByteCount(sb.ToString()) + Encoding.UTF8.GetByteCount(next) > 200) break;
            sb.Append(next);
        }

        // Leading dots hide a file, and Windows drops trailing dots and spaces.
        string stem = sb.ToString().TrimStart('.', ' ').TrimEnd('.', ' ');
        if(stem == "") stem = "Track";
        if(IsReserved(stem)) stem = "_" + stem;
        return stem + extension;
    }

    private static bool IsReserved(string stem) {
        string first = stem.Split('.')[0].TrimEnd().ToUpperInvariant();
        return first is "CON" or "PRN" or "AUX" or "NUL"
            || first.Length == 4 && (first.StartsWith("COM") || first.StartsWith("LPT")) && char.IsDigit(first[3]);
    }

    // The same track, if it is already here: one with this name and size among the known ones or in
    // the folder. A browser says nothing else about a file, not even that it is on this computer.
    public static string? Find(IEnumerable<string> known, string folder, string name, long size) {
        if(CleanName(name) is not string clean) return null;
        string plain = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];

        return known.Where(f => !BassStreamFactory.IsRemote(f))
                    .Where(f => Path.GetFileName(f) is string n
                             && (n.Equals(plain, StringComparison.OrdinalIgnoreCase) || n.Equals(clean, StringComparison.OrdinalIgnoreCase)))
                    .Append(Path.Combine(folder, clean))
                    .FirstOrDefault(f => HasSize(f, size));
    }

    private static bool HasSize(string fileName, long size) {
        try {
            FileInfo info = new(fileName);
            return info.Exists && info.Length == size;
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    // Writes what arrives under a name of its own and gives it the real one once it is all there, so
    // a copy that is interrupted never looks like a track. Returns where it ended up.
    public static async Task<string> Receive(string folder, string cleanName, Stream body, long length, CancellationToken cancel) {
        Directory.CreateDirectory(folder);
        RemoveAbandoned(folder);

        string part = Path.Combine(folder, $"{PartPrefix}{Guid.NewGuid():N}{PartExtension}");
        try {
            await using(FileStream file = new(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true)) {
                await body.CopyToAsync(file, 1 << 20, cancel);
                if(file.Length != length) throw new EndOfStreamException("The file did not arrive whole");
            }

            string stem = Path.GetFileNameWithoutExtension(cleanName), extension = Path.GetExtension(cleanName);
            for(int i = 1; ; i++) {
                string target = Path.Combine(folder, i == 1 ? cleanName : $"{stem} ({i}){extension}");
                if(HasSize(target, length)) return target;      // sent twice at once
                try {
                    File.Move(part, target, overwrite: false);
                    return target;
                } catch(IOException) when(File.Exists(target)) {      // another track by that name
                }
            }
        } finally {
            try {
                File.Delete(part);
            } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {      // next time, then
            }
        }
    }

    // Left behind if Diyokee was stopped in the middle of a copy.
    private static void RemoveAbandoned(string folder) {
        try {
            foreach(string part in Directory.EnumerateFiles(folder, $"{PartPrefix}*{PartExtension}")) {
                if(DateTime.UtcNow - File.GetLastWriteTimeUtc(part) > TimeSpan.FromDays(1)) File.Delete(part);
            }
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
        }
    }

    // The request that carries a file. ConsoleSessions.Guard has already decided that the computer
    // may talk to us. What it answers with is shown to whoever dropped the file.
    public static async Task Handle(HttpContext context) {
        HttpRequest request = context.Request;

        async Task Refuse(int status, string why) {
            context.Response.StatusCode = status;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(why);
        }

        if(!request.Headers.ContainsKey(Header)) {
            await Refuse(StatusCodes.Status403Forbidden, "Not allowed");
            return;
        }
        if(CleanName(request.Query["name"].ToString()) is not string name) {
            await Refuse(StatusCodes.Status415UnsupportedMediaType, "Diyokee cannot play this kind of file");
            return;
        }
        if(Destination(request.Query["provider"].ToString(), request.Query["folder"].ToString()) is not string folder) {
            await Refuse(StatusCodes.Status404NotFound, "That folder is no longer there");
            return;
        }
        if(request.ContentLength is not long length || length <= 0) {
            await Refuse(StatusCodes.Status411LengthRequired, "The file is empty");
            return;
        }
        if(length > MaxSize) {
            await Refuse(StatusCodes.Status413PayloadTooLarge, "The file is too large");
            return;
        }

        if(context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxSize;

        try {
            string path = await Receive(folder, name, request.Body, length, context.RequestAborted);
            await context.Response.WriteAsJsonAsync(new { path });
        } catch(Exception) when(context.RequestAborted.IsCancellationRequested) {      // the page has gone
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
            Program.Logger.LogError(ex, "Could not keep a file that was dropped");
            await Refuse(StatusCodes.Status500InternalServerError, "The file could not be saved on the Diyokee computer");
        }
    }
}
