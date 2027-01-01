// Ignore Spelling: Eq

using Newtonsoft.Json;
using System.Text.Json;

namespace Diyokee {
    // What the VU meters show. Both is how they have always behaved: a bright bar at the level
    // actually being heard, with the track's own level continuing above it in the dimmed colours.
    // That upper band is useful for judging a track's headroom before you bring the fader up, and
    // is a distraction to anyone who only wants to see what is going out.
    //
    // Deliberately here rather than in ScratchModes.cs: PrepareReleases link-includes Settings.cs
    // and AudioDevice.cs only, so a settings type in its own file has to be added to that project
    // by hand - which is exactly the trap ScratchModes.cs fell into.
    public enum VuModes {
        Played,     // only the level being heard
        Both        // plus the track's own level, dimmed, above it
    }

    // What the decks blur of the loaded track, so someone watching the screen cannot read off the
    // name of something obscure. Decks only: the browser is the DJ's own view and has to stay
    // readable to pick the next track. Applied by Classes/TrackPrivacy.cs.
    public enum PrivacyModes {
        Off,
        Brackets,   // blur what is inside () and [] - the mix, remix, edit or label
        Full        // blur the title, artist and album whole
    }

    public class Settings {
        public class EqualizerProfile {
            public string Name { get; set; } = string.Empty;
            public float Low { get; set; } = 0.0f;
            public float Mid { get; set; } = 0.0f;
            public float Hi { get; set; } = 0.0f;
        }

        public class MediaProvider {
            // Fixed for the provider's lifetime, so nothing has to key on the name, which is
            // only a label. A provider read from a file that predates it gets one here, and
            // the autosave writes it back.
            [JsonProperty("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
            [JsonProperty("type")] public string Type { get; set; } = "local";
            [JsonProperty("name")] public string Name { get; set; } = "Local";
            [JsonProperty("root-directory")] public string RootDirectory { get; set; } = "";
            [JsonProperty("initial-path")] public string InitialPath { get; set; } = "";
            [JsonProperty("refresh-token")] public string RefreshToken { get; set; } = "";
            // Dropbox only: the account the refresh token belongs to. Dropbox filenames are
            // keyed on it (see DropboxConnection), so a provider without one has to be
            // connected again before it can be used.
            [JsonProperty("account-id")] public string AccountId { get; set; } = "";
        }

        public class EncoderOptions {
            [JsonProperty("enabled")] public bool Enabled { get; set; } = false;
            [JsonProperty("port")] public int Port { get; set; } = 2132;
            [JsonProperty("url")] public string Url { get; set; } = "stream";
            [JsonProperty("bitrate")] public int Bitrate { get; set; } = 320;
        }

        public class AudioSettings {
            [JsonProperty("main-output-device")] public List<AudioDevice> MainOutputDevice { get; set; } = [];
            [JsonProperty("monitor-device")] public List<AudioDevice> MonitorDevice { get; set; } = [];
        }

        public class PlaybackSettings {
            [JsonProperty("lock-onplay")] public bool LockOnPlay { get; set; } = true;
            [JsonProperty("eq-profile")] public string EqProfile { get; set; } = "";
            [JsonProperty("sync-players-bpm")] public bool SyncPlayersBpm { get; set; } = false;
            [JsonProperty("sync-playback")] public bool SyncPlayback { get; set; } = true;
            [JsonProperty("tempo-range")] public double TempoRange { get; set; } = 10;
            [JsonProperty("players")]
            public PlayerSettings[] Players { get; set; } = [
                new() { Name = "A", Color = "#977696" },
                new() { Name = "B", Color = "#279597", ReverseControls = true },
            ];
            [JsonProperty("waveform-zoom")] public int WaveformZoom { get; set; } = 5;
            [JsonProperty("beatmatching-display")] public bool BeatmatchingDisplay { get; set; } = false;
            [JsonProperty("fx-panel-expanded")] public bool FxPanelExpanded { get; set; } = false;
            [JsonProperty("enable-track-prescan")] public bool EnablePrescan { get; set; } = false;
            [JsonProperty("snap-to-downbeat-onload")] public bool SnapToDownBeatOnLoad { get; set; } = true;

            // Measure lines, per waveform. Two flags rather than one four-way choice because the
            // two views answer different questions - the synced waveform says "where is the next
            // measure", the overview says "what shape is this track" - so wanting one without the
            // other is an ordinary preference, not a corner case. Grid editing draws them either
            // way; you cannot grid a track without seeing the bars.
            [JsonProperty("bar-lines-waveform")] public bool BarLinesWaveform { get; set; } = true;
            [JsonProperty("bar-lines-overview")] public bool BarLinesOverview { get; set; } = true;

            // Each bar of the waveforms in the colour of what it is made of - lows, mids or highs -
            // rather than all of them in the deck's. The colours are WaveformBands', whatever the theme.
            [JsonProperty("color-by-frequency")] public bool ColorByFrequency { get; set; } = false;
            [JsonProperty("vu-mode")] public VuModes VuMode { get; set; } = VuModes.Both;
            [JsonProperty("privacy-mode")] public PrivacyModes PrivacyMode { get; set; } = PrivacyModes.Off;
            [JsonProperty("scratch")] public ScratchSettings Scratch { get; set; } = new();

            // The Track Properties metronome. Kept here, not in the dialog, so the click level a
            // user settled on is still there the next time - the dialog is rebuilt on every open.
            [JsonProperty("metronome-enabled")] public bool MetronomeEnabled { get; set; } = false;
            [JsonProperty("metronome-level")] public double MetronomeLevel { get; set; } = 0.6;
        }

        // TouchModes and ReleaseModes live in ScratchModes.cs, which has no dependencies, so the
        // engine and its test harness can share them without pulling in the settings model.
        public class ScratchSettings {
            [JsonProperty("enabled")] public bool Enabled { get; set; } = true;
            [JsonProperty("touch-mode")] public TouchModes TouchMode { get; set; } = TouchModes.Vinyl;
            [JsonProperty("release-mode")] public ReleaseModes ReleaseMode { get; set; } = ReleaseModes.Inertia;

            // Seconds for the platter to reach play speed after release, and to reach a standstill
            // when braking. Both are time constants, not hard durations.
            [JsonProperty("spin-up-time")] public double SpinUpTime { get; set; } = 0.25;
            [JsonProperty("brake-time")] public double BrakeTime { get; set; } = 0.12;

            // How far behind the hand the record is allowed to sit, in seconds. The engine follows
            // the hand's position rather than being told a speed, so this is the whole of the
            // smoothing: short is tight and rougher, long is smooth and further behind.
            [JsonProperty("follow-time")] public double FollowTime { get; set; } = 0.040;

            // How far the track moves per pixel of waveform drag, relative to 1:1.
            [JsonProperty("mouse-sensitivity")] public double MouseSensitivity { get; set; } = 1.0;
        }

        public class PlayerSettings {
            [JsonProperty("name")] public string Name { get; set; } = "";
            [JsonProperty("color")] public string Color { get; set; } = "";
            [JsonProperty("loopjump-lock")] public bool LoopJumpLock { get; set; } = true;
            [JsonProperty("loop-size")] public double LoopSize { get; set; } = 8;
            [JsonProperty("jump-size")] public double JumpSize { get; set; } = 8;
            [JsonProperty("reverse-controls")] public bool ReverseControls { get; set; } = false;

            // Which parts of the deck are drawn. Only that: a hidden control keeps its value, and a
            // MIDI controller still moves it.
            [JsonProperty("show-waveform")] public bool ShowWaveform { get; set; } = true;
            [JsonProperty("show-vu-meter")] public bool ShowVuMeter { get; set; } = true;
            [JsonProperty("show-volume")] public bool ShowVolume { get; set; } = true;
            [JsonProperty("show-tempo")] public bool ShowTempo { get; set; } = true;
            [JsonProperty("show-eq")] public bool ShowEq { get; set; } = true;
            [JsonProperty("show-filters")] public bool ShowFilters { get; set; } = true;

            // With all of them hidden their row goes too, leaving the overview waveform.
            [JsonIgnore] public bool IsCollapsed => !(ShowWaveform || ShowVuMeter || ShowVolume || ShowTempo || ShowEq || ShowFilters);

            [JsonProperty("fx")] public FxSettings Fx { get; set; } = new();
        }

        // A deck's effect settings, so the knobs come back where they were left. Whether each effect
        // is switched on is deliberately not kept: an effect that starts up engaged on the next run
        // is a surprise nobody wants mid-set. Defaults match the effects' own (Classes/Fx).
        public class FxSettings {
            [JsonProperty("reverb-size")] public double ReverbSize { get; set; } = 0.6;
            [JsonProperty("reverb-tone")] public double ReverbTone { get; set; } = 0.5;
            [JsonProperty("reverb-mix")] public double ReverbMix { get; set; } = 0.35;
            [JsonProperty("delay-beats")] public double DelayBeats { get; set; } = 0.5;
            [JsonProperty("delay-feedback")] public double DelayFeedback { get; set; } = 0.45;
            [JsonProperty("delay-mix")] public double DelayMix { get; set; } = 0.4;
            [JsonProperty("flanger-beats")] public double FlangerBeats { get; set; } = 8;
            [JsonProperty("flanger-resonance")] public double FlangerResonance { get; set; } = 0.5;
            [JsonProperty("flanger-mix")] public double FlangerMix { get; set; } = 0.7;
            [JsonProperty("chopper-step-beats")] public double ChopperStepBeats { get; set; } = 1;
            // One entry per step: the step of the window it plays, or -1 for silence. An array, not a
            // List: Newtonsoft appends to a pre-filled List on load, which would double it every run.
            [JsonProperty("chopper-pattern")] public int[] ChopperPattern { get; set; } = [0, 1, 2, 3, 4, 5, 6, 7];
        }

        // The console over https, beside the plain one at WebHostUrl. See SecureConsole.
        public class HttpsOptions {
            [JsonProperty("enabled")] public bool Enabled { get; set; } = false;
            [JsonProperty("port")] public int Port { get; set; } = 5002;
        }

        [JsonProperty("webhost-url")] public string WebHostUrl { get; set; } = "http://localhost:5001";
        [JsonProperty("https")] public HttpsOptions Https { get; set; } = new();
        [JsonProperty("bassnet-reg-email")] public string BassNetRegEmail { get; set; } = "";
        [JsonProperty("bassnet-reg-key")] public string BassNetRegKey { get; set; } = "";
        [JsonProperty("media-providers")] public List<MediaProvider> MediaProviders { get; set; } = [];
        // Where tracks dragged in from a computer are kept. Empty for ImportedTracks.DefaultFolder.
        [JsonProperty("import-folder")] public string ImportFolder { get; set; } = "";
        [JsonProperty("encoder")] public EncoderOptions Encoder { get; set; } = new();
        [JsonProperty("ui")]
        public Dictionary<string, string> UIElements { get; set; } = new() {
            ["main-resize-horizontal"] = "400",
            ["main-resize-vertical"] = "420",
            ["vu-color-off"] = "#444",
            ["vu-color-low"] = "#0c0",
            ["vu-color-mid"] = "#cc0",
            ["vu-color-hi"] = "#c00",
            ["vu-color-low-alt"] = "#0c08",
            ["vu-color-mid-alt"] = "#cc08",
            ["vu-color-hi-alt"] = "#c008",
            ["vu-beat1-color"] = "#f88",
            ["vu-beat2-color"] = "#08f",
            ["vu-beat-border-color"] = "#111"
        };
        // The theme last chosen in the Players panel, by name, and the interface colours it set.
        // The colours are stored rather than looked up from the theme file, so deleting or editing
        // a theme never changes the look of a setup that was saved with it. Palette keys are a
        // theme's "interface" keys (see Classes/Theme.cs); an empty palette is app.css as written.
        // Deck and VU colours stay where they always lived: Players[].Color and UIElements.
        [JsonProperty("theme")] public string Theme { get; set; } = "Diyokee";
        [JsonProperty("palette")] public Dictionary<string, string> Palette { get; set; } = [];
        [JsonProperty("audio-settings")] public AudioSettings Audio { get; set; } = new();
        [JsonProperty("playback-settings")] public PlaybackSettings Playback { get; set; } = new();
        [JsonProperty("auto-start-browser")] public bool AutoStartBrowser { get; set; } = false;
        [JsonProperty("midi-device-name")] public string MidiDeviceName { get; set; } = "";
        [JsonProperty("midi-profile-name")] public string MidiProfileName { get; set; } = "";
        [JsonProperty("key-notation")] public KeyTools.Notations KeyNotation { get; set; } = KeyTools.Notations.CamelotKey;

        public List<EqualizerProfile> EqualizerProfiles { get; } = [];

        public async static Task<Settings> Load() {
            Settings settings;
            string workingDirectory = AppDomain.CurrentDomain.RelativeSearchPath ?? AppDomain.CurrentDomain.BaseDirectory;

            if(File.Exists(Path.Combine(workingDirectory, "settings.json"))) {
                string json = await File.ReadAllTextAsync(Path.Combine(workingDirectory, "settings.json"));
                settings = JsonConvert.DeserializeObject<Settings>(json) ?? new();
                lastSaved = json;
            } else {
                settings = new();
            }

            // From when this address could be https, to be reached from outside. It is always the plain
            // one now, and the public name it had would not lead back here. Https has its own setting.
            if(Uri.TryCreate(settings.WebHostUrl, UriKind.Absolute, out Uri? url) && url.Scheme == Uri.UriSchemeHttps) {
                settings.WebHostUrl = $"http://localhost:{url.Port}";
            }

            if(settings.MediaProviders.Count == 0) {
                settings.MediaProviders.Add(new());
            }

            if(settings.EqualizerProfiles.Count == 0) {
                settings.EqualizerProfiles.AddRange([
                    new() {Name = "Pioneer DJM", Low = 70, Mid = 1000, Hi = 13000},
                        new() {Name = "EVO 4", Low = 200, Mid = 1200, Hi = 6500},
                        new() {Name = "Allen & Heath Xone 42", Low = 420, Mid = 1200, Hi = 2700},
                        new() {Name = "Allen & Heath Xone 4D", Low = 120, Mid = 1400, Hi = 10000},
                        new() {Name = "Rane", Low = 300, Mid = 1200, Hi = 4000},
                        new() {Name = "Behringer DDM", Low = 330, Mid = 1400, Hi = 4200}
                ]);
            }

            if(settings.Playback.EqProfile == "") {
                settings.Playback.EqProfile = settings.EqualizerProfiles[0].Name;
            }

            return settings;
        }

        // Static because the settings dialog replaces the running instance with its edited clone, and
        // both write the same file.
        private static readonly Lock lockObj = new();
        private static string? lastSaved;

        // Does nothing when the settings are what was last loaded or saved.
        public async Task Save() {
            lock(lockObj) {
                string workingDirectory = AppDomain.CurrentDomain.RelativeSearchPath ?? AppDomain.CurrentDomain.BaseDirectory;
                string fileName = Path.Combine(workingDirectory, "settings.json");
                string json = JsonConvert.SerializeObject(this, Formatting.Indented);
                if(json == lastSaved && File.Exists(fileName)) return;

                // Written beside the real file and then moved over it, so a crash part way through
                // leaves the previous settings rather than half of the new ones.
                string tempFileName = fileName + ".tmp";
                using(FileStream stream = new(tempFileName, FileMode.Create, FileAccess.Write))
                using(StreamWriter writer = new(stream)) {
                    // The file holds secrets, so whatever access it was limited to has to carry over.
                    if(!OperatingSystem.IsWindows() && File.Exists(fileName)) {
                        File.SetUnixFileMode(tempFileName, File.GetUnixFileMode(fileName));
                    }

                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(true);
                }
                File.Move(tempFileName, fileName, true);

                lastSaved = json;
            }
        }

        public object Clone() {
            var clone = JsonConvert.SerializeObject(this, Formatting.Indented);
            return JsonConvert.DeserializeObject(clone, GetType()) ?? new Settings();
        }
    }
}