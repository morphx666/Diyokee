using Newtonsoft.Json;
using System.Reflection;

namespace Diyokee {
    // What changed between the running build and a release, asked of GitHub.
    //
    // The release manifest lists the commits since the release before it, which is only the whole
    // story for a user who installed that one. Comparing against the build's own commit is right
    // however many releases were skipped - and the app does know its commit: the SDK stamps it into
    // the informational version ("1.0.0+<sha>") from the repository it was built in.
    //
    // Everything here fails soft, to null: no commit stamped, GitHub unreachable or rate limited
    // (60 requests an hour, per address, without a token), or a release built from a commit that was
    // never pushed. The caller then falls back to the manifest's own list.
    public static class ChangeLog {
        public const string Repository = "morphx666/Diyokee";

        // A page is at most 100 commits; five is far more history than any update will span, and
        // bounds the requests a single check can make.
        private const int PageSize = 100;
        private const int MaxPages = 5;

        // The commit this build was made from, or null for a build that carries none.
        public static string? RunningCommit { get; } = ReadRunningCommit();

        private static string? ReadRunningCommit() {
            string? version = typeof(ChangeLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            int plus = version?.IndexOf('+') ?? -1;
            if(plus < 0) return null;

            string sha = version![(plus + 1)..];
            return sha.Length >= 7 && sha.All(Uri.IsHexDigit) ? sha : null;
        }

        // The first phrase of every commit after `from` up to and including `to`, newest first,
        // without merges or commits that say nothing about the app (ReleaseManifest.IsAppChange); an
        // empty list when there is nothing else. Null when GitHub cannot say.
        public static async Task<List<string>?> BetweenAsync(HttpClient http, string from, string to, CancellationToken cancellationToken = default) {
            if(string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return null;

            List<string> changes = [];
            for(int page = 1; page <= MaxPages; page++) {
                string url = $"https://api.github.com/repos/{Repository}/compare/{from}...{to}?per_page={PageSize}&page={page}";
                using HttpRequestMessage request = new(HttpMethod.Get, url);
                // GitHub refuses requests without a User-Agent. A generic one: nothing about the user.
                request.Headers.UserAgent.ParseAdd("Diyokee-update-check");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");

                using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
                if(!response.IsSuccessStatusCode) return null;

                Comparison? comparison = JsonConvert.DeserializeObject<Comparison>(await response.Content.ReadAsStringAsync(cancellationToken));
                if(comparison?.Commits == null) return null;

                // A merge's own message is "Merge branch 'x'", which says nothing; the commits it
                // brought in are listed on their own.
                foreach(Commit commit in comparison.Commits) {
                    if(commit.Parents.Count > 1) continue;
                    string phrase = ReleaseManifest.FirstPhrase(commit.Details?.Message ?? "");
                    if(phrase.Length > 0 && ReleaseManifest.IsAppChange(phrase)) changes.Add(phrase);
                }

                if(comparison.Commits.Count < PageSize) break;
            }

            // GitHub lists oldest first; the manifest, and the panel, newest first.
            changes.Reverse();
            return changes;
        }

        private sealed class Comparison {
            [JsonProperty("commits")] public List<Commit>? Commits { get; set; }
        }

        private sealed class Commit {
            [JsonProperty("commit")] public CommitDetails? Details { get; set; }
            [JsonProperty("parents")] public List<object> Parents { get; set; } = [];
        }

        private sealed class CommitDetails {
            [JsonProperty("message")] public string? Message { get; set; }
        }
    }
}
