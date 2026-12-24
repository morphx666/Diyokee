using Newtonsoft.Json;

namespace Diyokee {
    // What a release says about itself: diyokee-version.json, written by PrepareReleases --manifest
    // (run at the end of publish.bat) and hosted beside the release zips. Settings > About reads it
    // to tell the user whether a newer version is out.
    //
    // Link-included by PrepareReleases, so the file that is written and the file that is read cannot
    // disagree about names or shape. Keep it free of anything else in the app.
    public sealed class ReleaseManifest {
        public const string BaseUrl = "https://xfx.net/ftp/diyokee-releases/";
        public const string FileName = "diyokee-version.json";
        public static string Url => BaseUrl + FileName;

        // The RIDs publish.bat builds; a release zip is diyokee-{rid}.zip.
        public static readonly string[] RuntimeIds = ["win-x64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"];

        [JsonProperty("version")]
        public string Version { get; set; } = "";

        [JsonProperty("date")]
        public string Date { get; set; } = "";

        // The commit the release was built from. The next release lists the commits after it.
        [JsonProperty("commit")]
        public string Commit { get; set; } = "";

        // The first phrase of each commit in the release, newest first.
        [JsonProperty("changes")]
        public List<string> Changes { get; set; } = [];

        public static string ZipUrl(string runtimeId) => $"{BaseUrl}diyokee-{runtimeId}.zip";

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
