using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Diyokee {
    // What the stream's page (Classes/StreamServer.cs) tells its listeners is playing: the decks
    // that can be heard on the master right now, which is none, one, or both during a mix. A deck
    // running with its fader down is not listed - that is the DJ lining up the next track, and the
    // page must not announce it before the room hears it.
    public static class NowPlaying {
        // Below this share of full volume a deck counts as faded out. Not zero: a hardware fader
        // rarely comes to rest exactly there.
        public const double AudibleLevel = 0.02;

        // Rate is track seconds per second. Level is the deck's volume and crossfader together, 0 to 1.
        public sealed record Deck(string Id, string Title, string Artist, string Album, string Year,
                                  double Bpm, string Key, double Position, double Duration, double Rate,
                                  double Level, string Color, [property: JsonIgnore] double[] Peaks) {
            public bool HasWave => Peaks.Length > 1;
        }

        private static readonly Lock snapshotLock = new();
        private static IReadOnlyList<Deck> snapshot = [];
        private static long snapshotAt = long.MinValue;

        // Shared between listeners for a moment, so a full room asks BASS no more often than one
        // listener does.
        public static IReadOnlyList<Deck> Decks() {
            lock(snapshotLock) {
                long now = Environment.TickCount64;
                if(snapshotAt == long.MinValue || now - snapshotAt > 200) {
                    snapshot = Components.Player.DecksOnAir();
                    snapshotAt = now;
                }
                return snapshot;
            }
        }

        // The track's outline as `bars` heights from 0 to 100, or null once it has left the air.
        public static int[]? Wave(string id, int bars = 600) {
            double[]? peaks = Decks().FirstOrDefault(d => d.Id == id)?.Peaks;
            if(peaks is null || peaks.Length < 2) return null;

            double max = peaks.Max();
            if(!(max > 0)) return null;

            bars = Math.Min(bars, peaks.Length);
            int[] wave = new int[bars];
            for(int i = 0; i < bars; i++) {
                int from = (int)((long)i * peaks.Length / bars), to = (int)((long)(i + 1) * peaks.Length / bars);
                wave[i] = (int)Math.Round(Math.Clamp(peaks.AsSpan(from, to - from).ToArray().Max() / max, 0, 1) * 100);
            }
            return wave;
        }

        // Names a loaded track without giving away its file name: keyed, with a key that lasts as
        // long as the process.
        private static readonly byte[] idKey = RandomNumberGenerator.GetBytes(32);
        public static string IdOf(int slot, string filename) {
            return $"{slot}-{Convert.ToHexStringLower(HMACSHA256.HashData(idKey, Encoding.UTF8.GetBytes(filename)).AsSpan(0, 8))}";
        }

        // Settings.Playback.PrivacyMode for people who are not in the room. The decks blur the text,
        // which leaves it in the page; this must not, so whatever the mode covers is replaced with
        // "ID" - what a tracklist writes for a track the DJ is not naming - before it is sent.
        public static string Redact(string? text, PrivacyModes mode) {
            return string.Concat(TrackPrivacy.Split(text, mode).Select(s => s.Obscured ? "ID" : s.Text));
        }
    }
}
