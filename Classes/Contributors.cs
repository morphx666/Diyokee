namespace Diyokee {
    // Who built Diyokee, shown in Settings > About. Credit is read from the commit history: commits
    // authored by a person are theirs, commits carrying a "Co-Authored-By: Claude" trailer are
    // Claude's. Keep each list to the headline work - features, rewrites, fixes a user would notice -
    // not every commit.
    //
    // A new contributor is one more entry here; the About panel lays out whatever this holds.
    public static class Contributors {
        public sealed record Contributor(string Name, string Role, string? Url, string[] Contributions);

        public static readonly Contributor[] All = [
            new("Xavier Flix", "Creator & maintainer", "https://github.com/morphx666", [
                "Created Diyokee: a two-deck mixer on a Blazor Server front end and BASS audio",
                "Track analysis: BPM, musical key and downbeat detection, waveforms, the SQLite cache",
                "Loops, jumps, cue points, synced playback and auto-crossfade",
                "Audio matrix routing with main and monitor outputs",
                "EQ profiles, the resonant filter, pitch and key shifting",
                "MIDI controller mapping, including playing tracks from a MIDI keyboard",
                "Media providers for local folders and Dropbox",
                "Builds for Windows, Linux and macOS (Intel and Apple Silicon)",
            ]),
            new("Claude", "AI pair programmer, by Anthropic", "https://www.anthropic.com/claude", [
                "Scratch engine: variable-rate playback, a band-limited resampler, platter-style scratching",
                "Multi-tempo beat grids that can be edited by dragging, plus automatic gridding from detected beats",
                "Live audio matrix: routing changes apply without a restart",
                "MIDI rework: DDJ-SB3 platters, faster event dispatch, changes applied on Save",
                "Settings dialog reworked into categories, with a live Players preview",
                "Smooth scrolling waveforms drawn by the browser",
                "Moved to .NET 11; Dropbox tracks keep their cache entries when a provider is renamed",
            ]),
            new("marinogutierrez", "Contributor", "https://github.com/marinogutierrez", [
                "Tested Diyokee on Apple Silicon with a Traktor Kontrol S8",
                "macOS fixes: external drives show up in the folder picker and can be browsed from their root",
                "MIDI fixes: buttons sent on CC 10 now work, and Jump and Tempo Up/Down mappings do something",
            ]),
            new("Marcelo Flix Diaz", "Professional DJ consultant", "https://github.com/marceloflix", [
                "Corrected how the CUE button behaves",
                "Suggested coloring the waveforms by frequency",
                "One-click loops and jumps: clicking the selected size toggles the loop or makes the jump",
            ]),
        ];
    }
}
