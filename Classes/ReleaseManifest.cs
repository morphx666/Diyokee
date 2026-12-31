using Newtonsoft.Json;

namespace Diyokee {
    // What a release says about itself: diyokee-version.json, written by PrepareReleases --manifest
    // (run by publish.bat) and attached to the GitHub release with the zips. Settings > About reads
    // it to tell the user whether a newer version is out.
    //
    // Link-included by PrepareReleases, so the file that is written and the file that is read cannot
    // disagree about names or shape. Keep it free of anything else in the app.
    public sealed class ReleaseManifest {
        // GitHub redirects this to the newest published release - never a draft or a pre-release - so
        // it is the same for every version. The website's download links use it too.
        public const string BaseUrl = "https://github.com/morphx666/Diyokee/releases/latest/download/";
        public const string FileName = "diyokee-version.json";
        public static string Url => BaseUrl + FileName;

        // The RIDs publish.bat builds; a release zip is diyokee-{rid}.zip.
        public static readonly string[] RuntimeIds = ["win-x64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"];

        [JsonProperty("version")]
        public string Version { get; set; } = "";

        [JsonProperty("date")]
        public string Date { get; set; } = "";

        // The commit the release was built from. The app compares its own against it, on GitHub, to
        // list everything it is missing (ChangeLog); the next release lists the commits after it.
        [JsonProperty("commit")]
        public string Commit { get; set; } = "";

        // The first phrase of each commit since the release before, newest first. What the app shows
        // when GitHub cannot be asked - complete only for a user who is one release behind.
        [JsonProperty("changes")]
        public List<string> Changes { get; set; } = [];

        public static string ZipUrl(string runtimeId) => $"{BaseUrl}diyokee-{runtimeId}.zip";

        // A commit message cut down to its subject line, and that to the end of its first sentence.
        // Shared so the release tool and the app's own change log read commits the same way.
        public static string FirstPhrase(string message) {
            string subject = message.Split('\n', 2)[0].Trim();
            int end = subject.IndexOf(". ", StringComparison.Ordinal);
            string phrase = end < 0 ? subject : subject[..end];
            return phrase.TrimEnd('.', ' ');
        }

        // False for a commit that says nothing about the app - one whose first phrase is about the
        // README, the website, the license, the docs or repo housekeeping, a version or dependency
        // bump, or a merge - so the change lists, written into the manifest or shown by
        // Settings > About, leave it out. Whole words only: "site" must not catch "composite".
        public static bool IsAppChange(string phrase) => !NotAppChange.IsMatch(phrase);

        private static readonly System.Text.RegularExpressions.Regex NotAppChange = new(
            @"\b(readme|web\s*sites?|sites?|sitemap|bump(s|ed)?|merg(e|es|ed|ing)|license|claude\.md|gitignore|known[\s-]issues?|source\s*maps?|hero|screenshots?)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

        public static async Task<ReleaseManifest?> FetchAsync(HttpClient http, CancellationToken cancellationToken = default) {
            // The query string defeats any cache between here and the server: a stale answer is
            // exactly the wrong one for "is there something newer".
            using HttpRequestMessage request = new(HttpMethod.Get, $"{Url}?t={DateTime.UtcNow.Ticks}");
            request.Headers.CacheControl = new() { NoCache = true };

            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
            if(response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonConvert.DeserializeObject<ReleaseManifest>(json);
        }

        // True when this manifest names a later version than the one given. A version that does not
        // parse is never newer, so a malformed file cannot nag.
        public bool IsNewerThan(string version) {
            return System.Version.TryParse(Version, out System.Version? theirs)
                && System.Version.TryParse(version, out System.Version? ours)
                && theirs > ours;
        }
    }
}
