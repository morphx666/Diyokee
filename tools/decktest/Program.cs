using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using Diyokee;
using Diyokee.Data;
using Diyokee.MediaProviders;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Un4seen.Bass;
using Un4seen.Bass.AddOn.Fx;
using Un4seen.Bass.AddOn.Midi;
using Newtonsoft.Json;
using App = global::Program;
using AppSettings = Diyokee.Settings;
using PlayerSettings = Diyokee.Settings.PlayerSettings;

// Correctness tests for Classes/Deck.cs: a whole deck - engine, effects, tempo stream, splitters
// and mixer - loaded, played, looped, scratched and synced with no browser and no page anywhere.
// Run from the repo root:
//
//     dotnet run --project tools/decktest/decktest.csproj
//
// It plays into BASS's "no sound" device, which consumes audio in real time and makes none, so it
// is silent and takes about as long as the playing it checks. The groups that do not depend on each
// other therefore run at the same time, each part in a process of its own; to run one alone, name it:
// first, second, sync, start, jump, mixer, sharing, midi. sync, start and jump record what is heard;
// followed by "real" they do it on the real sound card, muted. Run them so after changing how decks are
// lined up.
//
// Positions are checked against the clock with a tolerance, because that is what a deck is played
// by; the frame-exact checks on the engine itself are in tools/enginetest.
//
// Exits non-zero if any check fails.

internal static class DeckTest {
    const int Rate = 44100;
    const double Bpm = 120;
    const double Beat = 60 / Bpm;
    const double Downbeat = 0.5;
    const string Silent = "No sound";

    static int failures;

    static void Check(string what, bool ok, string detail = "") {
        if(!ok) failures++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}{(detail != "" ? $"  ({detail})" : "")}");
    }

    static void Near(string what, double actual, double expected, double tolerance) {
        Check(what, Math.Abs(actual - expected) <= tolerance, $"{actual:0.000}, expected {expected:0.000} ± {tolerance:0.000}");
    }

    static bool Until(Func<bool> condition, int ms = 3000) {
        long deadline = Environment.TickCount64 + ms;
        while(Environment.TickCount64 < deadline) {
            if(condition()) return true;
            Thread.Sleep(2);
        }
        return condition();
    }

    // How fast the heard position moves, measured over a stretch of real time.
    static double SpeedOf(Deck deck, int ms = 1500) {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double from = deck.PositionSeconds;
        Thread.Sleep(ms);
        return (deck.PositionSeconds - from) / clock.Elapsed.TotalSeconds;
    }

    static Deck NewDeck(int slot = 0) => new(App.Settings.Playback.Players[slot]);

    // A deck with a track on it, ready to play.
    static Deck Loaded(DFile file, int slot = 0) {
        Deck deck = NewDeck(slot);
        deck.Load(file);
        Until(() => deck.HasBeats);
        Thread.Sleep(80);              // for the jump to the downbeat, which follows the grid
        return deck;
    }

    static readonly string[] Parts = ["first", "second", "sync", "start", "jump", "mixer", "sharing", "midi"];
    static string part = "", filePrefix = "";

    static int Main(string[] args) {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        if(args.Length == 0) return RunAll();
        part = args[0];
        filePrefix = string.Join("-", args);
        if(!Parts.Contains(part)) {
            Console.WriteLine($"There is no part called {part}: {string.Join(", ", Parts)}");
            return 2;
        }
        App.Logger = NullLogger.Instance;
        App.Settings.EqualizerProfiles.Add(new() { Name = "Test", Low = 70, Mid = 1000, Hi = 13000 });
        App.Settings.Playback.EqProfile = "Test";
        App.Settings.Playback.Players = [new() { Name = "A", Color = "#111111" }, new() { Name = "B", Color = "#222222" }];
        App.Settings.Encoder.Enabled = false;
        App.Settings.Audio.MainOutputDevice = [new(Silent, AudioDevice.DeviceSpeakers.FrontStereo)];

        Bass.BASS_Init(0, Rate, BASSInit.BASS_DEVICE_DEFAULT, IntPtr.Zero);
        BassFx.BASS_FX_GetVersion();
        if(args.Contains("real")) {
            BASS_DEVICEINFO real = Bass.BASS_GetDeviceInfos().First(d => d.IsDefault && d.IsEnabled && d.name != "Default");
            App.Settings.Audio.MainOutputDevice = [new(real.name, AudioDevice.DeviceSpeakers.FrontStereo)];
        }
        App.ReconcileAudioDevices();
        if(args.Contains("real")) Bass.BASS_ChannelSetAttribute(App.BassMixHandles[0].Handle, BASSAttribute.BASS_ATTRIB_VOL, 0);
        if(App.BassMixHandles.Count != 1) {
            Console.WriteLine("The silent output could not be opened, so nothing here can run.");
            return 2;
        }

        DFile track = MakeTrack("track", 40);
        DFile other = MakeTrack("other", 40);
        DFile brief = MakeTrack("brief", 3);

        if(part == "first") FirstDeckChecks(track, other);
        if(part == "second") SecondDeckChecks(track, other, brief);
        if(part is "sync" or "start" or "jump") HeardChecks();
        if(part == "mixer") MixerChecks(track, other);
        if(part == "midi") MidiProfileChecks(track, other);
        if(part == "sharing") {
            SessionChecks();
            SharingChecks();
        }

        Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) FAILED.");
        return failures == 0 ? 0 : 1;
    }

    static int RunAll() {
        Task<(int Code, string Output)>[] runs = [.. Parts.Select(p => Task.Run(() => {
            using Process run = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, p) { RedirectStandardOutput = true })!;
            string output = run.StandardOutput.ReadToEnd();
            run.WaitForExit();
            return (run.ExitCode, output);
        }))];
        for(int i = 0; i < Parts.Length; i++) Console.WriteLine($"==== {Parts[i]}\n{runs[i].Result.Output}");

        // By exit code: a part that crashed never got as far as counting its failures.
        string[] bad = [.. Parts.Where((_, i) => runs[i].Result.Code != 0)];
        Console.WriteLine(bad.Length == 0 ? "All parts passed." : $"FAILED: {string.Join(", ", bad)}");
        return bad.Length == 0 ? 0 : 1;
    }

    static void FirstDeckChecks(DFile track, DFile other) {
        // ------------------------------------------------------------------ 1
        Console.WriteLine("[1] An empty deck");
        using(Deck deck = NewDeck()) {
            Check("is Empty", deck.State == DeckStates.Empty);
            deck.Play(false);
            deck.Stop(true);
            deck.ToggleLoop(true);
            deck.JumpForward();
            deck.SetTempo(0.3);
            deck.SyncBpmToOther();
            deck.BeginScratch(mouse);
            deck.ScratchBy(mouse, 50);
            deck.EndScratch(mouse);
            Check("stays Empty whatever is pressed", deck.State == DeckStates.Empty);
            deck.SetLoopSize(4, true);
            Check("still saves a loop size picked on it", App.Settings.Playback.Players[0].LoopSize == 4);
            deck.SetLoopSize(8, true);
        }

        // ------------------------------------------------------------------ 2
        Console.WriteLine("[2] Loading");
        using(Deck deck = NewDeck()) {
            List<DeckStates> seen = [];
            int changes = 0;
            deck.Changed += () => { changes++; if(seen.Count == 0 || seen[^1] != deck.State) seen.Add(deck.State); };
            deck.Load(track);
            Check("goes through Loading to Stopped", seen is [DeckStates.Loading, DeckStates.Stopped], string.Join(", ", seen));
            Check("holds the track", ReferenceEquals(deck.File, track));
            int before = changes;
            Check("says so again once the grid is known", Until(() => deck.HasBeats && changes > before));
            Near("parks on the downbeat", deck.PositionSeconds, Downbeat, 0.02);
            Near("reads the track's BPM", deck.AdjustedBPM, Bpm, 0.001);
        }

        // A filter that starts afresh with every block steps at each block's edge, worst in the bass.
        Console.WriteLine("[2b] The color filter");
        using(Deck deck = Loaded(track)) {
            deck.Play(false);
            Thread.Sleep(300);
            double plain = LargestStep();
            foreach(double color in new[] { 0.504, 0.6, 0.45 }) {
                deck.SetFilterColor(color);
                Thread.Sleep(200);
                double step = LargestStep();
                Check($"makes no steps in the sound at {color}", plain > 0 && step < plain * 3, $"{step:0.0000}, {plain:0.0000} without it");
            }
        }

        // ------------------------------------------------------------------ 3
        Console.WriteLine("[3] Playing, pausing, stopping");
        using(Deck deck = Loaded(track)) {
            int ticks = 0, levels = 0;
            double loudest = 0;
            deck.Ticked += () => ticks++;
            deck.LevelsChanged += (real, _, _) => { levels++; loudest = Math.Max(loudest, real); };

            deck.Play(false);
            Check("is Playing", deck.State == DeckStates.Playing && deck.IsPlaying);
            Thread.Sleep(500);
            Near("runs at the speed of the clock", SpeedOf(deck), 1, 0.05);
            Check("reports its playhead and its level as it goes", ticks > 20 && levels > 10 && loudest > 0.05, $"{ticks} and {levels}, peak {loudest:0.00}");
            Near("the playhead reading agrees with the position", deck.WaveformHeadToSeconds(deck.PlaybackHead), deck.PositionSeconds, 0.12);

            deck.Play(false);
            Check("a second press pauses it", deck.State == DeckStates.Stopped);
            Thread.Sleep(100);
            double paused = deck.PositionSeconds;
            Thread.Sleep(300);
            Near("and it holds its place", deck.PositionSeconds, paused, 0.001);

            deck.Play(false);
            Thread.Sleep(300);
            deck.Stop(false);
            Thread.Sleep(50);
            Check("stop is Stopped", deck.State == DeckStates.Stopped);
            Near("at the start", deck.PositionSeconds, 0, 0.01);

            deck.SeekSeconds(10.1);
            Thread.Sleep(50);
            deck.SnapToClosestBeatMarker(false);
            Thread.Sleep(50);
            Near("a cue with snapping off stays where it was put", deck.PositionSeconds, 10.1, 0.01);
            deck.SnapToClosestBeatMarker(true);
            Thread.Sleep(50);
            Near("with it on, it goes to the beat", deck.PositionSeconds, 10.0, 0.01);
            deck.Play(false);
            Thread.Sleep(400);
            deck.Stop(true);
            Thread.Sleep(50);
            Near("and stopping to the cue goes back there", deck.PositionSeconds, 10.0, 0.01);

            // The cue button: it sets the cue only when the playhead has been moved by hand.
            void Cue(bool snap) {
                deck.CueDown(snap, false);
                Thread.Sleep(200);
                deck.Stop(true);
                Thread.Sleep(50);
            }
            void Drag(double seconds) {
                object me = new();
                deck.BeginScratch(me);
                deck.ScratchBy(me, seconds * deck.WaveformBarWidth / DFile.TimeSlice / App.Settings.Playback.Scratch.MouseSensitivity);
                Thread.Sleep(400);
                deck.EndScratch(me);
                Thread.Sleep(600);
            }

            Drag(1.13);
            double put = deck.PositionSeconds;
            Check("dragging a stopped deck moves it", Math.Abs(put - 10) > 0.5, $"{put:0.000}");
            deck.CueDown(true, false);
            Check("the cue button plays while held", deck.IsPlaying);
            Thread.Sleep(200);
            deck.Stop(true);
            Thread.Sleep(50);
            double cue = Math.Round(put / Beat) * Beat;
            Near("and has set the cue to the nearest beat", deck.PositionSeconds, cue, 0.01);

            Cue(true);
            Near("pressing it again keeps it", deck.PositionSeconds, cue, 0.01);
            deck.Play(false); Thread.Sleep(700); deck.Play(false); Thread.Sleep(50);
            Cue(true);
            Near("playing on and pausing does not move it", deck.PositionSeconds, cue, 0.01);
            deck.Play(false); Thread.Sleep(700);
            deck.SetLoopSize(4, true); deck.SetLoopSize(8, true);
            Cue(true);
            Near("nor does picking a loop size", deck.PositionSeconds, cue, 0.01);

            deck.JogWheelForward();
            Thread.Sleep(50);
            put = deck.PositionSeconds;
            Cue(false);
            Check("without snapping it is set to the exact spot", Math.Abs(put - cue) > 0.01 && Math.Abs(deck.PositionSeconds - put) < 0.01, $"{put:0.000}, {deck.PositionSeconds:0.000}");

            deck.Play(false);
            Thread.Sleep(200);
            deck.DragOverview((long)(20.07 * deck.WaveformBarWidth / DFile.TimeSlice));
            Thread.Sleep(100);
            deck.ReleaseOverview();
            Thread.Sleep(1200);
            Cue(true);
            Near("seeking a playing deck sets it to where it was moved to", deck.PositionSeconds, 20.0, 0.01);

            deck.Play(false);
            Thread.Sleep(200);
            Drag(0.8);
            Cue(true);
            Near("scratching a playing deck leaves it alone", deck.PositionSeconds, 20.0, 0.01);

            deck.Stop(false);
            Cue(true);
            Near("so does going back to the start", deck.PositionSeconds, 20.0, 0.01);

            deck.DragOverview((long)(5.06 * deck.WaveformBarWidth / DFile.TimeSlice));
            Thread.Sleep(150);
            deck.ReleaseOverview();
            Thread.Sleep(100);
            Cue(true);
            Near("and seeking a stopped deck in the overview sets it", deck.PositionSeconds, 5.0, 0.01);
        }

        // ------------------------------------------------------------------ 4
        Console.WriteLine("[4] The controls");
        using(Deck deck = Loaded(track))
        using(Deck second = Loaded(other, 1)) {
            deck.Other = second;
            second.Other = deck;

            deck.SetTempo(-3);
            Check("the tempo fader stops at its end", deck.TempoFader == 0);
            Near("which is the fast one", deck.AdjustedBPM, Bpm * 1.1, 0.01);
            deck.Play(false);
            Thread.Sleep(600);
            Near("and is heard as that much faster", SpeedOf(deck, 2000), 1.1, 0.05);

            second.SyncBpmToOther();
            Near("the other deck can match its BPM", second.AdjustedBPM, deck.AdjustedBPM, 0.01);

            double was = deck.TempoFader;
            deck.SetTempo(0.4);
            deck.TempoNudge(+1, true);
            deck.TempoNudge(-1, true);
            Near("a held SYNC arrow pushes the tempo, once", deck.TempoFader, 0.3, 1e-9);
            deck.TempoNudge(-1, false);
            Near("the wrong arrow let go does nothing", deck.TempoFader, 0.3, 1e-9);
            deck.TempoNudge(+1, false);
            Near("the right one puts it back", deck.TempoFader, 0.4, 1e-9);

            deck.SetPitch(3);
            Check("a pitch moves the KEY knob", deck.KeyShift == 3 && Math.Abs(deck.FilterKey - 0.75) < 1e-9);
            deck.SetFilterKey(0.5);
            Check("and the knob moves the pitch", deck.KeyShift == 0 && deck.AdjustedKey == track.Key);

            deck.Stop(false);
            deck.SetTrackVolume(0.3);
            deck.SetEqHi(0.9);
            deck.SetFilterColor(0.7);
            deck.SetFilterKey(0.75);
            deck.Load(other);
            Until(() => deck.HasBeats);
            Check("a new track resets the tempo and the EQ", deck.TempoFader == 0.5 && deck.EqHi == 0.5 && deck.EqLow == 0.5);
            Check("and leaves the volume, the filter and the key", deck.TrackVolume == 0.3 && deck.FilterColor == 0.7 && deck.KeyShift == 3);
        }

        // ------------------------------------------------------------------ 5
        Console.WriteLine("[5] Jumps and loops");
        using(Deck deck = Loaded(track)) {
            if(deck.LoopJumpLock) deck.ToggleLoopJumpSync();
            deck.SetJumpSize(4, true);
            deck.JumpForward();
            Thread.Sleep(50);
            Near("a jump of 4 beats on a stopped deck", deck.PositionSeconds, Downbeat + 4 * Beat, 0.001);
            for(int i = 0; i < 4; i++) deck.JumpForward();
            Thread.Sleep(50);
            Near("and four more, with nothing added on the way", deck.PositionSeconds, Downbeat + 20 * Beat, 0.001);
            for(int i = 0; i < 4; i++) deck.JumpBackward();
            deck.JumpBackward();
            deck.JumpBackward();
            Thread.Sleep(50);
            Near("back twice stops at the start of the track", deck.PositionSeconds, 0, 0.02);

            deck.SeekSeconds(Downbeat + 8 * Beat);
            Thread.Sleep(50);
            deck.SetLoopSize(2, true);
            deck.Play(false);
            Thread.Sleep(100);
            deck.ToggleLoop(true);
            double start = deck.Loop.Start, end = deck.Loop.End;
            Near("a 2-beat loop is 2 beats long", end - start, 2 * Beat, 0.001);
            Near("and starts on a beat", (start - Downbeat) / Beat % 1, 0, 0.001);

            double low = double.MaxValue, high = 0, last = 0;
            int wraps = 0;
            Until(() => {
                double p = deck.PositionSeconds;
                (low, high) = (Math.Min(low, p), Math.Max(high, p));
                if(p < last - Beat) wraps++;
                last = p;
                return false;
            }, 3300);
            Check("playback stays inside it, round and round", low > start - 0.02 && high < end + 0.02 && wraps is >= 2 and <= 4, $"{low:0.000} to {high:0.000}, {wraps} wraps");
            deck.ToggleLoop(true);
            Check("and leaves when it is switched off", Until(() => deck.PositionSeconds > end + 0.2));
        }

    }

    static void SecondDeckChecks(DFile track, DFile other, DFile brief) {
        // ------------------------------------------------------------------ 6
        Console.WriteLine("[6] Scratching");
        using(Deck deck = Loaded(track)) {
            deck.SeekSeconds(15);
            Thread.Sleep(100);
            int changes = 0;
            deck.Changed += () => changes++;
            double secondsPerPixel = DFile.TimeSlice / deck.WaveformBarWidth * App.Settings.Playback.Scratch.MouseSensitivity;

            deck.BeginScratch(mouse);
            Check("a stopped deck can be grabbed", deck.IsScratching && deck.State == DeckStates.Stopped);
            for(int i = 0; i < 40; i++) { deck.ScratchBy(mouse, 2); Thread.Sleep(10); }
            Thread.Sleep(400);
            Near("the record follows the hand", deck.PositionSeconds, 15 + 80 * secondsPerPixel, 0.06);
            for(int i = 0; i < 40; i++) { deck.ScratchBy(mouse, -4); Thread.Sleep(10); }
            Thread.Sleep(400);
            Near("backwards too", deck.PositionSeconds, 15 - 80 * secondsPerPixel, 0.06);
            deck.EndScratch(mouse);
            Thread.Sleep(1500);
            double rest = deck.PositionSeconds;
            Thread.Sleep(200);
            Check("let go, it comes to rest", !deck.IsScratching && deck.State == DeckStates.Stopped && Math.Abs(deck.PositionSeconds - rest) < 0.001);
            Check("and nothing on screen was asked to render", changes == 0, $"{changes} times");

            deck.Play(false);
            Thread.Sleep(400);
            Near("a deck scratched while stopped still plays", SpeedOf(deck, 1000), 1, 0.06);
            deck.JogTouchChanged(true);
            for(int i = 0; i < 20; i++) { deck.ScratchByTicks(-4, 720); Thread.Sleep(10); }
            Check("a platter holds a playing deck", deck.IsScratching && deck.IsPlaying);
            deck.JogTouchChanged(false);
            Check("which is let go once the platter is still", Until(() => !deck.IsScratching, 1000));

            // Two people, or one and the controller, on one record.
            object someone = new();
            Check("the record belongs to whoever grabbed it first", deck.BeginScratch(mouse) && !deck.BeginScratch(someone));
            deck.EndScratch(someone);
            deck.JogTouchChanged(true);
            deck.ScratchByTicks(5, 720);
            deck.JogTouchChanged(false);
            Thread.Sleep(300);
            Check("which neither another person nor the platter can take, or let go of", deck.IsScratching);
            deck.EndScratch(mouse);
            Check("until it is let go", !deck.IsScratching && deck.BeginScratch(someone));
            deck.EndScratch(someone);
            deck.ScratchByTicks(5, 720);
            Check("then the platter can have it, and the mouse cannot", deck.IsScratching && !deck.BeginScratch(mouse));
            Check("until it is still", Until(() => !deck.IsScratching, 1000) && deck.BeginScratch(mouse));
            deck.EndScratch(mouse);
        }

        // ------------------------------------------------------------------ 7
        Console.WriteLine("[7] Starting in sync");
        using(Deck a = Loaded(track))
        using(Deck b = Loaded(other, 1)) {
            b.Other = a;
            b.Play(true);
            Check("with the other deck stopped it just plays", b.State == DeckStates.Playing);
            b.Stop(false);

            a.Play(false);
            Thread.Sleep(700);
            b.SeekSeconds(Downbeat);
            Thread.Sleep(50);
            b.Play(true);
            Check("otherwise it waits", b.State == DeckStates.WaitingForSync && !b.IsPlaying);
            Check("and starts within a bar", Until(() => b.IsPlaying, 2500));
            Thread.Sleep(600);
            double phase = (a.PositionSeconds - b.PositionSeconds) / (4 * Beat);
            double off = Math.Abs(phase - Math.Round(phase)) * 4 * Beat;
            Check("on the other deck's beat, and the same one of the bar", off < 0.012, $"{off * 1000:0} ms off");
            b.Stop(false);

            // Beat 1 of the other deck comes round every two seconds, so there is time to change one's mind.
            void Wait() {
                b.SeekSeconds(Downbeat);
                Until(() => (a.PositionSeconds - Downbeat) % (4 * Beat) is > 0.1 and < 0.3);
                b.Play(true);
            }
            Wait();
            b.Play(true);
            Thread.Sleep(2200);
            Check("a second press calls it off", b.State == DeckStates.Stopped);
            Wait();
            b.Stop(false);
            Thread.Sleep(2200);
            Check("so does stop", b.State == DeckStates.Stopped);
            Wait();
            b.Load(track);
            Thread.Sleep(2200);
            Check("and so does loading another track", b.State == DeckStates.Stopped);
            Until(() => b.HasBeats);

            // A loop of the third beat never comes to beat 1, and one of a quarter beat to no beat at all.
            foreach(double size in new[] { 1, 0.25 }) {
                a.SeekSeconds(Downbeat + 10 * Beat);
                Thread.Sleep(50);
                a.SetLoopSize(size, true);
                a.ToggleLoop(true);
                b.SeekSeconds(Downbeat);
                Thread.Sleep(50);
                b.Play(true);
                Check($"a loop of {size} beats does not keep it waiting", Until(() => b.IsPlaying, 1000));
                b.Stop(false);
                a.ToggleLoop(true);
            }
            a.SetLoopSize(8, true);

            Wait();
            a.Stop(false);
            Check("with nothing left to wait for it gives up", Until(() => b.State == DeckStates.Stopped, 500));
        }

        Console.WriteLine("[7b] The SYNC button");
        using(Deck a = Loaded(track))
        using(Deck b = Loaded(other, 1)) {
            b.Other = a;
            double BarsApart() {
                double apart = (a.PositionSeconds - b.PositionSeconds) / (4 * Beat);
                return (apart - Math.Round(apart)) * 4 * Beat;
            }

            b.SeekSeconds(Downbeat + 6.3 * Beat);
            Thread.Sleep(50);
            b.SyncToOther(true);
            Thread.Sleep(50);
            Near("a stopped deck goes to the start of its bar", b.PositionSeconds, Downbeat + 4 * Beat, 0.001);
            b.SyncToOther(true);
            Thread.Sleep(50);
            Near("and stays there when it is pressed again", b.PositionSeconds, Downbeat + 4 * Beat, 0.001);

            a.SetTempo(0.3);
            a.Play(false);
            b.Play(false);
            foreach(double beats in new[] { 1.7, 2.9, 0.4 }) {
                b.SeekSeconds(a.PositionSeconds + beats * Beat);
                Thread.Sleep(400);
                double before = b.PositionSeconds;
                b.SyncToOther(true);
                double jump = Math.Abs(b.PositionSeconds - before);
                Thread.Sleep(500);
                double off = BarsApart();
                Check($"{beats} beats out, the downbeats line up", Math.Abs(off) < 0.012, $"{off * 1000:0.0} ms off");
                Check("by a jump of two beats at most", jump <= 2 * Beat + 0.1, $"{jump:0.000}");
            }
            Near("and the tempo is the other deck's", b.AdjustedBPM, a.AdjustedBPM, 0.01);

            b.SetTempo(0.6);
            b.SyncToOther(false);
            Check("which it leaves alone when told to", b.TempoFader == 0.6);

            b.SlowDown();
            b.SyncToOther(true);
            b.ResetTempo();
            Near("letting go of a nudge keeps the tempo it was given", b.AdjustedBPM, a.AdjustedBPM, 0.01);

            b.SetLoopSize(2, true);
            b.ToggleLoop(true);
            Thread.Sleep(100);
            bool inside = true;
            for(int i = 0; i < 8; i++) {
                b.SyncToOther(true);
                Thread.Sleep(170);
                inside &= b.PositionSeconds > b.Loop.Start - 0.02 && b.PositionSeconds < b.Loop.End + 0.02;
            }
            Check("a playing loop is not left", inside);
        }

        // ------------------------------------------------------------------ 8
        Console.WriteLine("[8] When things go wrong");
        using(Deck deck = NewDeck()) {
            DFile missing = (DFile)track.Clone();
            missing.Filename = Path.Combine(AppContext.BaseDirectory, "not-there.wav");
            deck.Load(missing);
            Check("a file that is not there is Failed", deck.State == DeckStates.Failed);
            Check("and says so", deck.FailureReason.Contains("not there"), deck.FailureReason);
            deck.Play(false);
            Check("and does not play", deck.State == DeckStates.Failed);
            deck.Load(track);
            Check("the next one loads all the same", deck.State == DeckStates.Stopped);
            Check("and nothing is said any more", deck.FailureReason == "", deck.FailureReason);

            DFile junk = (DFile)track.Clone();
            junk.Filename = Path.Combine(AppContext.BaseDirectory, "junk.mp3");
            File.WriteAllText(junk.Filename, "this is not music");
            deck.Load(junk);
            Check("a file that is not music is Failed, for another reason", deck.State == DeckStates.Failed && deck.FailureReason.Contains("cannot play"), deck.FailureReason);

            deck.Load(track);
            DFile remote = (DFile)track.Clone();
            remote.Filename = "dropbox://nobody/track.mp3";
            deck.Load(remote);
            Check("nor does a Dropbox account that is not connected pass for a loaded track", deck.State == DeckStates.Failed && deck.FailureReason.Contains("Dropbox"), deck.FailureReason);
            deck.Load(track);

            int heard = 0;
            deck.Ticked += () => throw new InvalidOperationException("a page that has gone");
            deck.Ticked += () => heard++;
            Thread.Sleep(300);
            Check("a view that throws takes neither the deck nor the next view with it", heard > 3, $"{heard} ticks");
        }
        using(Deck deck = Loaded(brief)) {
            deck.Play(false);
            Check("a track that runs out is Stopped", Until(() => deck.State == DeckStates.Stopped, 5000));
            Thread.Sleep(100);
            Near("at its end", deck.PositionSeconds, 3, 0.1);
        }

        // Running out opens the track again, which over dropbox:// can fail. This name has no path, which
        // Dropbox's own library throws at without going near the network.
        DropboxConnection.GetOrCreate("decktest", "no token");
        using(Deck deck = NewDeck()) {
            DFile leaving = (DFile)brief.Clone();
            deck.Load(leaving);
            leaving.Filename = "dropbox://decktest";
            deck.Play(false);
            Check("a track that runs out and cannot be opened again is Failed", Until(() => deck.State == DeckStates.Failed, 6000) && deck.FailureReason.Contains("Dropbox"), $"{deck.State} {deck.FailureReason}");

            int ticks = 0;
            deck.Ticked += () => ticks++;
            deck.Load(brief);
            Thread.Sleep(300);
            Check("the deck goes on being watched", ticks > 3, $"{ticks} ticks");
            deck.Play(false);
            Check("and the next track plays to its end", deck.IsPlaying && Until(() => deck.State == DeckStates.Stopped, 6000), $"{deck.State}");
        }

        // Running out rebuilds the chain, which must come back sounding the way it was set.
        using(Deck deck = Loaded(brief)) {
            double loudest = 0;
            deck.LevelsChanged += (real, _, _) => loudest = Math.Max(loudest, real);
            double Loudness() {
                deck.SeekSeconds(0);
                deck.Play(false);
                Thread.Sleep(300);
                loudest = 0;
                Thread.Sleep(1100);
                return loudest;
            }

            double plain = Loudness();
            deck.Stop(false);
            deck.SetTempo(0);
            deck.SetGain(0.7f);
            deck.SetEqLow(0);
            deck.SetPitch(3);
            double set = Loudness();
            Check("the gain and the EQ are heard", set < plain * 0.75, $"{plain:0.00} down to {set:0.00}");
            Until(() => deck.State == DeckStates.Stopped, 5000);
            Thread.Sleep(150);
            Check("after running out, the key is still shifted", deck.KeyShift == 3, $"{deck.KeyShift}");
            double again = Loudness();
            Near("the gain and the EQ still sound the same", again, set, 0.06);
            deck.SeekSeconds(0);
            Thread.Sleep(200);
            Near("and so does the tempo", SpeedOf(deck, 1200), 1.1, 0.05);
        }

        // ------------------------------------------------------------------ 9
        Console.WriteLine("[9] Outputs coming and going");
        using(Deck deck = Loaded(track)) {
            deck.SeekSeconds(10);
            deck.Play(false);
            Thread.Sleep(500);
            double before = deck.PositionSeconds;
            App.Settings.Audio.MainOutputDevice.Clear();
            Deck.ApplyAudioDeviceChanges();
            Check("with every output unticked it is still loaded and playing", deck.State == DeckStates.Playing && deck.File != null);
            using(Deck late = NewDeck(1)) {
                late.Load(other);
                Check("a track loaded meanwhile is not Failed", late.State == DeckStates.Stopped);
                App.Settings.Audio.MainOutputDevice.Add(new(Silent, AudioDevice.DeviceSpeakers.FrontStereo));
                Deck.ApplyAudioDeviceChanges();
                late.Play(false);
                Thread.Sleep(400);
                Near("and plays once there is an output again", SpeedOf(late, 1000), 1, 0.06);
            }
            Near("the first one carries on where it was", deck.PositionSeconds, before + 1.4, 0.4);
        }

        // ------------------------------------------------------------------ 10
        Console.WriteLine("[10] Being thrown away");
        Deck gone = Loaded(track);
        gone.Play(false);
        Thread.Sleep(200);
        int after = 0;
        gone.Dispose();
        Thread.Sleep(100);
        gone.Ticked += () => after++;
        gone.Play(false);
        Thread.Sleep(200);
        Check("it does not play and its loops have ended", after == 0 && !gone.IsPlaying);
    }

    static readonly object mouse = new();

    // Two decks clicking on the beat, one on the left and one on the right, recorded as they leave the
    // mixer. Where a deck says it is does not settle this: it leaves out both the sound card's delay and
    // what the tempo stream does. "real" uses the sound card, muted, which the silent device cannot
    // stand in for: it has no delay.
    static void HeardChecks() {
        Console.WriteLine($"[{part}] What is heard after a {part}");
        int mix = App.BassMixHandles[0].Handle;
        BASS_CHANNELINFO info = Bass.BASS_ChannelGetInfo(mix);
        bool isFloat = info.flags.HasFlag(BASSFlag.BASS_SAMPLE_FLOAT) || Bass.BASS_GetConfig(BASSConfig.BASS_CONFIG_FLOATDSP) != 0;
        List<float> left = [], right = [];
        DSPPROC tap = (_, _, buffer, length, _) => {
            int n = length / (isFloat ? 4 : 2);
            float[] x = new float[n];
            if(isFloat) System.Runtime.InteropServices.Marshal.Copy(buffer, x, 0, n);
            else {
                short[] s = new short[n];
                System.Runtime.InteropServices.Marshal.Copy(buffer, s, 0, n);
                for(int i = 0; i < n; i++) x[i] = s[i] / 32768f;
            }
            lock(left) for(int i = 0; i + 1 < n; i += info.chans) { left.Add(x[i]); right.Add(x[i + 1]); }
        };
        Bass.BASS_ChannelSetDSP(mix, tap, IntPtr.Zero, -1000);

        // Where the clicks begin, in seconds.
        static List<double> Clicks(float[] x) {
            List<double> at = [];
            float peak = x.Max(Math.Abs);
            for(int i = 0; i < x.Length; i++) {
                if(Math.Abs(x[i]) < peak * 0.35) continue;
                at.Add((double)i / Rate);
                i += Rate / 5;
            }
            return at;
        }

        foreach(var (aBpm, bBpm, fader) in new[] { (120.0, 120.0, 0.5), (120.0, 120.0, 0.3), (126.0, 122.0, 0.5), (122.0, 126.0, 0.5), (122.0, 126.0, 0.7) }) {
            using Deck a = Loaded(MakeClicks("left", 40, aBpm, 0)), b = Loaded(MakeClicks("right", 40, bBpm, 1), 1);
            b.Other = a;
            a.SetTempo(fader);
            a.Play(false);
            Thread.Sleep(300);
            b.Play(false);
            Thread.Sleep(400);
            b.SyncToOther(true);

            // How late B is heard, in ms.
            double Late() {
                Thread.Sleep(200);
                lock(left) { left.Clear(); right.Clear(); }
                Thread.Sleep(1300);
                float[] l, r;
                lock(left) { l = [.. left]; r = [.. right]; }
                List<double> theirs = Clicks(l);
                double[] each = [.. Clicks(r).Select(t => (t - theirs.MinBy(u => Math.Abs(u - t))) * 1000).Order()];
                return each[each.Length / 2];
            }

            List<double> late = [];
            for(int round = 0; round < 3; round++) {
                switch(part) {
                    case "sync":
                        b.SyncToOther(true);
                        break;
                    case "start":
                        b.Stop(false);
                        b.SeekSeconds(Downbeat + 240 / bBpm);
                        Thread.Sleep(100);
                        b.Play(true);
                        Until(() => b.IsPlaying);
                        break;
                    case "jump":
                        b.SetJumpSize(4, true);
                        if(round == 1) b.JumpBackward(); else b.JumpForward();
                        Thread.Sleep(600);
                        break;
                }
                late.Add(Late());
            }
            Check($"{bBpm} BPM on {aBpm}, its fader at {fader}: heard together", late.All(ms => Math.Abs(ms) < 6), $"{string.Join(", ", late.Select(ms => ms.ToString("0.0")))} ms late");

            if(part == "jump" && fader == 0.5 && aBpm == bBpm) {
                double before = Late();
                b.JogWheelForward();
                Near("a jog button moves a playing deck a twentieth of a beat, in ms", before - Late(), 50 * Beat, 3);
            }
        }
        GC.KeepAlive(tap);
    }

    // A click on every beat, on one channel only.
    static DFile MakeClicks(string name, int seconds, double bpm, int channel) {
        DFile file = MakeTrack(name, seconds, (t, c) => {
            double since = (t - Downbeat + 60 / bpm) % (60 / bpm);
            return c == channel ? 0.8 * Math.Cos(2 * Math.PI * 1000 * since) * Math.Exp(-since * 200) : 0;
        });
        file.BPM = (float)bpm;
        return file;
    }

    // A page as the mixer sees one.
    sealed class FakePage(string computer = "192.168.250.7", long turn = 1) : IConsolePage {
        public bool IsThere { get; set; } = true;
        public string Computer => computer;
        public long Turn => turn;
        public long LastUsed { get; set; }
        public bool Snap => true;
        public Deck? PreviewDeck => null;
        public int Browsed;
        public Deck? Asked;
        public void ToggleFoldersFiles() { }
        public void ExpandFolder() { }
        public void Browse(int direction) => Browsed += direction;
        public void LoadSelectedFile(Deck deck) => Asked = deck;
    }

    static void MixerChecks(DFile track, DFile other) {
        // ------------------------------------------------------------------ 11
        Console.WriteLine("[11] The mixer, with no page");
        Mixer mixer = new();
        Deck a = mixer.DeckA, b = mixer.DeckB;
        Check("each deck knows the other", a.Other == b && b.Other == a);

        // Three asked for at once: the first is already opening, the second is overtaken.
        Task[] loads = [mixer.Load(a, track), mixer.Load(a, other), mixer.Load(a, track)];
        Task.WaitAll(loads);
        Check("the last of several loads wins", a.File == track && a.State == DeckStates.Stopped, $"{a.File?.Title}, {a.State}");
        mixer.Load(b, other).Wait();
        Until(() => a.HasBeats && b.HasBeats);
        Thread.Sleep(80);

        a.SeekSeconds(5);
        a.SetTempo(0.3);
        a.Play(false);
        Thread.Sleep(300);
        mixer.Load(a, other).Wait();
        Check("a playing deck keeps its track while Lock on Play is on", a.File == track && a.IsPlaying);

        DFile edited = (DFile)track.Clone();
        edited.BPM = 126;
        double before = a.PositionSeconds;
        mixer.Refresh(edited).Wait();
        Check("an edited copy is taken on without stopping", a.File == edited && a.IsPlaying && a.PositionSeconds >= before && a.PositionSeconds < before + 1);
        Check("and leaves the controls alone", a.TempoFader == 0.3);
        mixer.Refresh(track).Wait();

        int told = 0;
        void Count() => told++;
        mixer.Changed += Count;
        mixer.SetCrossfader(0.25);
        mixer.SetCrossfader(0.25);
        mixer.SetGain(0.4);
        Check("a control tells the views once per change", told == 2, $"{told}");
        mixer.AutoCrossfade(-1);
        Check("the automatic crossfade goes all the way", Until(() => mixer.Crossfader == 1, 4000), $"{mixer.Crossfader}");
        mixer.AutoCrossfade(+1);
        Thread.Sleep(100);
        mixer.AutoCrossfade(-1);
        Check("a second one takes over from the first", Until(() => mixer.Crossfader == 1, 1500), $"{mixer.Crossfader}");
        mixer.Changed -= Count;

        // Two hands on one control and a third on its neighbours: nothing throws or sticks.
        Task[] hands = [.. Enumerable.Range(0, 3).Select(n => Task.Run(() => {
            for(int i = 0; i <= 300; i++) {
                a.SetTrackVolume((i * 7 + n) % 100 / 100.0);
                a.SetEqLow((i * 3 + n) % 100 / 100.0);
                a.SetTempo((i + n) % 100 / 100.0);
                mixer.SetCrossfader((i * 5 + n) % 100 / 100.0);
            }
        }))];
        Check("three hands on the controls at once do no harm", Task.WaitAll(hands, 20_000) && a.IsPlaying);
        a.SetTempo(0.5);
        Near("and it still plays at speed", SpeedOf(a, 800), 1, 0.08);

        // ------------------------------------------------------------------ 12
        Console.WriteLine("[12] The controller, with no page and with one");
        static BASS_MIDI_EVENT Cc(int value) => new() { eventtype = BASSMIDIEvent.MIDI_EVENT_CONTROL, param = value << 8 | 20 };
        void Midi(string what, string section, int value) => mixer.HandleMidiEvent(what, section, new() { Parameter = Cc(value).param }, Cc(value), 0);

        Midi("Stop", "player0", 127);
        Check("stops a deck", !a.IsPlaying);
        Midi("PlayPause", "player0", 127);
        Midi("PlayPause", "player0", 0);
        Check("starts it, once per press", a.IsPlaying);
        Midi("Volume", "player1", 0);
        Midi("Crossfader", "general", 0);
        Check("moves the faders", b.TrackVolume == 0 && mixer.Crossfader == 1);
        Midi("LoadSelectedFile", "player1", 127);
        Midi("BrowseDown", "general", 127);
        Check("does nothing for what needs a page", b.File == other);

        FakePage first = new(), second = new();
        mixer.Attach(first);
        Midi("BrowseDown", "general", 127);
        Midi("LoadSelectedFile", "player1", 127);
        Check("asks the page for it when there is one", first.Browsed == 1 && first.Asked == b);
        second.LastUsed = 5;
        mixer.Attach(second);
        Check("of two on one computer, the one used last", mixer.MainPage == second);
        first.LastUsed = 6;
        FakePage guest = new("192.168.250.8", 2) { LastUsed = 9 };
        mixer.Attach(guest);
        Check("not one on a computer that came later", mixer.MainPage == first);
        FakePage here = new(ConsoleSessions.ThisComputer, 3);
        mixer.Attach(here);
        Check("but one on the computer running Diyokee before any", mixer.MainPage == here);
        here.IsThere = false;
        Check("unless its browser has gone", mixer.MainPage == first);
        foreach(FakePage page in new[] { first, second, guest, here }) mixer.Detach(page);
        Check("and none once all are closed", mixer.MainPage == null);

        IDisposable learning = mixer.PauseMidi(), alsoLearning = mixer.PauseMidi();
        learning.Dispose();
        learning.Dispose();
        Thread.Sleep(700);
        Midi("Stop", "player0", 127);
        Check("a control being learned keeps the controller off the decks", a.IsPlaying);
        alsoLearning.Dispose();
        Midi("Stop", "player0", 127);
        Check("and so does letting go of it", a.IsPlaying);
        Check("until a moment later", Until(() => { Midi("Stop", "player0", 127); return !a.IsPlaying; }));

        a.Dispose();
        b.Dispose();
    }

    sealed class Clock : TimeProvider {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static void SessionChecks() {
        // ------------------------------------------------------------------ 13
        Console.WriteLine("[13] Who may open the console");
        Clock clock = new();
        ConsoleSessions sessions = new(clock);
        IPAddress server = IPAddress.Parse("192.168.250.1");

        (ConsoleSessions.Verdicts Verdict, string Who) Id(string address) => sessions.Identify(IPAddress.Parse(address), server);
        ConsoleSessions.Verdicts Enter(string address) => sessions.Enter(IPAddress.Parse(address), server, out _);

        Check("this computer is one user by any of its addresses",
              new[] { "127.0.0.1", "::1", "::ffff:127.0.0.1", "192.168.250.1", "::ffff:192.168.250.1" }.All(x => Id(x).Who == ConsoleSessions.ThisComputer));
        IPAddress? own = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(x => x.Address).FirstOrDefault(x => !IPAddress.IsLoopback(x));
        if(own != null) Check("including one read from its network cards", sessions.Identify(own, server).Who == ConsoleSessions.ThisComputer);
        Check("another computer is known by its address, however it is written", Id("::ffff:192.168.250.7").Who == "192.168.250.7");
        Check("an address from outside is refused", Id("203.0.113.9").Verdict == ConsoleSessions.Verdicts.Outside
                                                    && Id("2001:db8::9").Verdict == ConsoleSessions.Verdicts.Outside
                                                    && Id("172.32.0.1").Verdict == ConsoleSessions.Verdicts.Outside);
        Check("a neighbour is asked to use IPv4", Id("fe80::1234:5678:9abc:def0").Verdict == ConsoleSessions.Verdicts.NeedsIPv4);

        const ConsoleSessions.Verdicts Welcome = ConsoleSessions.Verdicts.Welcome, Waiting = ConsoleSessions.Verdicts.Waiting,
                                       Full = ConsoleSessions.Verdicts.Full, Refused = ConsoleSessions.Verdicts.Refused;
        const string first = "192.168.250.7", second = "192.168.250.8", third = "192.168.250.9";

        Check("the first computer gets in", Enter(first) == Welcome);
        IDisposable tab = sessions.Connect(first)!;
        IDisposable tab2 = sessions.Connect(first)!;
        clock.Now += TimeSpan.FromHours(1);
        Check("the next one has to be let in", Enter(second) == Waiting && sessions.Connect(second) == null);
        Check("but not the one running Diyokee", Enter("127.0.0.1") == Welcome);
        Check("and then there is no room for another", Enter(second) == Full);
        clock.Now += ConsoleSessions.Grace;
        sessions.Answer(second, false);
        Check("one that is refused stays out", Enter(second) == Refused && sessions.Connect(second) == null);
        sessions.Answer(third, true);
        Check("one that is allowed is in", Enter(third) == Welcome && sessions.Now().Here.SequenceEqual([first, third]));
        sessions.Answer(third, false);
        Check("and cannot be refused once it is", Enter(third) == Welcome);
        IDisposable guest = sessions.Connect(third)!;
        Check("the one here longest comes first", sessions.TurnOf(first) < sessions.TurnOf(third) && sessions.TurnOf(second) == long.MaxValue);

        tab.Dispose();
        tab.Dispose();
        clock.Now += TimeSpan.FromMinutes(1);
        Check("a second tab is not a second user, and keeps the place too", Enter("127.0.0.1") == Full);
        tab2.Dispose();
        clock.Now += TimeSpan.FromSeconds(1);
        Check("a reload does not lose it", Enter("127.0.0.1") == Full && Enter(first) == Welcome);
        clock.Now += ConsoleSessions.Grace;
        Check("it is free soon after the last tab closes", sessions.Now().Here.SequenceEqual([third]));
        Check("and whoever has been in may come back without asking", Enter(first) == Welcome);
        clock.Now += ConsoleSessions.Grace;
        Check("a refusal holds even with nobody there", sessions.Now().Here.Length == 1 && Enter(second) == Refused);

        // The middleware, with a request that has come from each.
        (int Status, bool Reached, string Body) Ask(string from, string path) {
            DefaultHttpContext http = new();
            http.Request.Method = "GET";
            http.Request.Path = path;
            http.Connection.RemoteIpAddress = IPAddress.Parse(from);
            http.Connection.LocalIpAddress = server;
            http.Response.Body = new MemoryStream();
            bool reached = false;
            sessions.Guard(http, _ => { reached = true; return Task.CompletedTask; }).Wait();
            http.Response.Body.Position = 0;
            return (http.Response.StatusCode, reached, new StreamReader(http.Response.Body).ReadToEnd());
        }
        Check("whoever is in reaches the page", Ask(third, "/").Reached && Ask(third, "/_blazor").Reached);
        var waiting = Ask("192.168.250.10", "/");
        Check("a newcomer gets a page that waits", !waiting.Reached && waiting.Status == 403 && waiting.Body.Contains("Waiting to be let in") && waiting.Body.Contains("fetch(\"/join\""));
        Check("one that was refused is told", Ask(second, "/") is { Reached: false, Status: 403 } no && no.Body.Contains("not let in"));
        Ask(first, "/");
        var refused = Ask("192.168.250.10", "/");
        Check("with two in, a third is told there is no room", !refused.Reached && refused.Status == 403 && refused.Body.Contains("already in use") && refused.Body.Contains("Try again"));
        Check("and there is no way round it", new[] { "192.168.250.10", second, "203.0.113.9" }.All(x => !Ask(x, "/_blazor/negotiate").Reached && !Ask(x, ImportedTracks.Route).Reached)
              && Ask(third, ImportedTracks.Route).Reached);
        guest.Dispose();

        RealConnections(server);

        // ------------------------------------------------------------------ 14
        Console.WriteLine("[14] Tracks dragged in from a computer");
        Imports();
    }

    // The same through a real server and a real connection, wired as Program.cs has it: the door stands in
    // front of whatever sets WebSockets up, so it cannot ask about them. It did once, was always told
    // no, and let a second computer take the decks from the first five seconds after it had connected.
    static void RealConnections(IPAddress server) {
        Clock clock = new();
        ConsoleSessions sessions = new(clock);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var app = builder.Build();
        app.Use((http, next) => {
            http.Connection.RemoteIpAddress = IPAddress.Parse(http.Request.Query["from"].ToString());
            http.Connection.LocalIpAddress = server;
            return next(http);
        });
        app.Use(sessions.Guard);
        app.UseWebSockets();
        TaskCompletionSource polled = new(), endPoll = new();
        app.Run(async http => {
            if(http.WebSockets.IsWebSocketRequest) {
                using WebSocket socket = await http.WebSockets.AcceptWebSocketAsync();
                try { await socket.ReceiveAsync(new byte[16], CancellationToken.None); } catch(WebSocketException) { }
            } else if(http.Request.Query.ContainsKey("poll")) {
                polled.SetResult();
                await endPoll.Task;
            }
        });
        app.StartAsync().Wait();
        int port = new Uri(app.Urls.First()).Port;
        using HttpClient web = new();
        int Get(string from) => (int)web.GetAsync($"http://127.0.0.1:{port}/?from={from}").Result.StatusCode;
        const string first = "192.168.250.7", second = "192.168.250.8", third = "192.168.250.9";

        Task<HttpResponseMessage> Join(string from, CancellationToken cancel = default) => web.GetAsync($"http://127.0.0.1:{port}/join?from={from}", cancel);

        try {
            int opened = Get(first);
            ClientWebSocket page = new();
            page.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/_blazor?from={first}"), CancellationToken.None).Wait();
            clock.Now += TimeSpan.FromHours(1);
            Check("an open page keeps its computer's place for as long as it is connected", opened == 200 && Get(second) == 403 && Get(first) == 200);
            clock.Now += TimeSpan.FromHours(1);
            Check("and goes on keeping it", Get(second) == 403);

            CancellationTokenSource left = new();
            Task<HttpResponseMessage> join = Join(second, left.Token);
            Check("a waiting page is announced", Until(() => sessions.Now().Asking.SequenceEqual([second])));
            left.Cancel();
            Check("until it is closed", Until(() => sessions.Now().Asking.Length == 0));
            join = Join(second);
            Until(() => sessions.Now().Asking.Length == 1);
            bool early = join.IsCompleted;
            sessions.Answer(second, true);
            Check("it hears as soon as it is allowed, and is in", !early && join.Wait(3000) && join.Result.StatusCode == HttpStatusCode.OK && Get(second) == 200);
            Check("and is no longer waiting", sessions.Now() is { Asking.Length: 0, Here.Length: 2 });
            join = Join(third);
            Check("one that finds no room is not kept waiting", join.Wait(3000) && Get(third) == 403);

            clock.Now += ConsoleSessions.Grace;
            join = Join(third);
            Until(() => sessions.Now().Asking.Length == 1);
            page.Abort();
            Check("if everybody leaves, whoever was waiting is let in", Until(() => { clock.Now += TimeSpan.FromSeconds(1); return join.IsCompleted; }, 8000) && Get(third) == 200);

            clock.Now += ConsoleSessions.Grace;
            Task poll = web.GetAsync($"http://127.0.0.1:{port}/_blazor?poll&from={first}");
            polled.Task.Wait(5000);
            clock.Now += TimeSpan.FromHours(1);
            Check("a browser that cannot use WebSockets keeps its place too", sessions.Now().Here.SequenceEqual([first]));
            endPoll.SetResult();
            poll.Wait(5000);
        } finally {
            endPoll.TrySetResult();
            app.StopAsync(new CancellationTokenSource(2000).Token).Wait();
        }
    }

    sealed class Caches : IDbContextFactory<CacheDbContext> {
        public CacheDbContext CreateDbContext() => new(new ConfigurationBuilder().Build());
    }

    // What two pages share besides the decks: the dialogs, the settings and the tracks.
    static void SharingChecks() {
        // ------------------------------------------------------------------ 15
        Console.WriteLine("[15] Two pages at once");

        SharedDialog dialog = new();
        bool firstThere = true;
        int taken = 0;
        IDisposable? first = dialog.TryOpen(() => firstThere, () => taken++);
        Check("a dialog open on one page does not open on another", first != null && dialog.TryOpen(() => true, () => { }) == null);
        first!.Dispose();
        first = dialog.TryOpen(() => firstThere, () => taken++);
        Check("until it is closed", first != null);
        firstThere = false;
        IDisposable? second = dialog.TryOpen(() => true, () => { });
        Check("or the browser that has it is gone, which is told", second != null && taken == 1);
        first!.Dispose();
        Check("and closing it late does not let go of the other's", dialog.TryOpen(() => true, () => { }) == null);

        // The live settings go on changing while a copy of them is edited.
        AppSettings live = new();
        live.MediaProviders.AddRange([new() { Id = "a", Name = "A" }, new() { Id = "b", Name = "B" }, new() { Id = "c", Name = "C" }]);
        AppSettings edited = (AppSettings)live.Clone();
        string opened = JsonConvert.SerializeObject(edited);

        live.Playback.Players[0].LoopSize = 2;
        live.Playback.Players[1].Fx.ChopperPattern = [7, 6, 5, 4, 3, 2, 1, 0];
        live.Playback.WaveformZoom = 9;
        live.UIElements["main-resize-vertical"] = "500";
        live.MediaProviders[0].InitialPath = "House";
        live.MediaProviders.Add(new() { Id = "new", Name = "Imported" });

        edited.Playback.Players[0].Name = "Left";
        edited.Playback.LockOnPlay = !live.Playback.LockOnPlay;
        edited.UIElements["vu-color-hi"] = "#123456";
        edited.MediaProviders[0].Name = "Renamed";
        edited.MediaProviders.RemoveAt(1);

        AppSettings merged = SettingsMerge.Merge(opened, edited, live);
        Check("saving the settings keeps what was edited", merged.Playback.Players[0].Name == "Left" && merged.Playback.LockOnPlay == edited.Playback.LockOnPlay
              && merged.UIElements["vu-color-hi"] == "#123456");
        Check("and what changed meanwhile", merged.Playback.Players[0].LoopSize == 2 && merged.Playback.Players[1].Fx.ChopperPattern[0] == 7
              && merged.Playback.WaveformZoom == 9 && merged.UIElements["main-resize-vertical"] == "500");
        Check("down to one provider's name and folder", string.Join(",", merged.MediaProviders.Select(p => $"{p.Id}:{p.Name}:{p.InitialPath}")) == "a:Renamed:House,c:C:,new:Imported:",
              string.Join(",", merged.MediaProviders.Select(p => $"{p.Id}:{p.Name}:{p.InitialPath}")));
        Check("and nothing is lost when neither changed", JsonConvert.SerializeObject(SettingsMerge.Merge(opened, (AppSettings)edited.Clone(), (AppSettings)edited.Clone())) == JsonConvert.SerializeObject(edited));

        // The library, on a cache of its own beside this program.
        string data = Path.Combine(AppContext.BaseDirectory, "Data");
        Directory.CreateDirectory(data);
        foreach(string old in Directory.GetFiles(data, "cache.db*")) File.Delete(old);
        Caches caches = new();
        using(CacheDbContext cache = caches.CreateDbContext()) cache.Database.Migrate();

        TrackLibrary library = new(caches);
        DFile? told = null, toldCues = null;
        library.Edited += f => told = f;
        library.CuesEdited += f => toldCues = f;

        string path = MakeTrack("library", 12).Filename;
        DFile mine = new() { Filename = path, IsPlaceholder = true }, theirs = new() { Filename = path, IsPlaceholder = true };
        Task.WaitAll(library.Analyze(mine, default), library.Analyze(theirs, default));
        int Rows() { using CacheDbContext cache = caches.CreateDbContext(); return cache.Files.Count(); }
        Check("two pages listing a new track analyse it once", Rows() == 1 && mine.Id != 0 && mine.Id == theirs.Id && !mine.IsPlaceholder);
        // Not which tempo: a clip this short is too little for the detector to be held to it.
        Check("and both know as much about it", mine.BPM > 0 && theirs.BPM == mine.BPM && mine.Waveform != "" && theirs.Waveform == mine.Waveform && theirs.Key == mine.Key);

        // A second each of bass, midrange and treble, the treble much the quietest, as it is in music.
        WaveformBands tones = new(Rate);
        for(int bar = 0, n = 0; bar < 60; bar++) {
            (double hz, double level) = bar < 20 ? (60, 0.5) : bar < 40 ? (800, 0.2) : (8000, 0.05);
            short[] samples = new short[Rate / 20];
            for(int i = 0; i < samples.Length; i++, n++) samples[i] = (short)(32000 * level * Math.Sin(2 * Math.PI * hz * n / Rate));
            tones.AddBar(samples);
        }
        WaveformBands.Colors colors = new(tones.Levels);
        WaveformBands.Rgb bass = colors.Between(10, 11), middle = colors.Between(30, 31), treble = colors.Between(50, 51);
        Check("bass is red, midrange green and treble blue", bass.R > 2 * Math.Max(bass.G, bass.B) && middle.G > 2 * Math.Max(middle.R, middle.B)
              && treble.B > 1.5 * Math.Max(treble.R, treble.G), $"{bass} {middle} {treble}");

        Check("a new track's bands are measured with its waveform", mine.Bands?.Length == mine.WaveformUnZipped.Split('|').Length * WaveformBands.Count
              && theirs.Bands!.SequenceEqual(mine.Bands));
        using(CacheDbContext cache = caches.CreateDbContext()) cache.Files.ExecuteUpdate(set => set.SetProperty(f => f.Bands, (byte[]?)null));
        DFile older = new() { Filename = path };
        library.Analyze(older, default).Wait();
        bool missing = older.Bands == null;
        library.MeasureBands(older).Wait();
        DFile reread = new() { Filename = path };
        library.Analyze(reread, default).Wait();
        Check("an older track's are measured when asked for, and kept", missing && older.Bands!.SequenceEqual(mine.Bands!) && reread.Bands!.SequenceEqual(mine.Bands!));

        string bad = Path.Combine(AppContext.BaseDirectory, "bad.mp3");
        File.WriteAllText(bad, "not music");
        DFile broken = new() { Filename = bad, IsPlaceholder = true };
        library.Analyze(broken, default).Wait();
        Check("a broken one says so, and has a name to show", !broken.IsValid && broken.Title == "bad.mp3" && Rows() == 1);

        mine.Title = "Edited";
        mine.BeatGridMarkers = [new() { Position = 0.5, BPM = 120 }];
        library.SaveEdits(mine).Wait();
        DFile again = new() { Filename = path };
        library.Analyze(again, default).Wait();
        Check("an edit is kept, and everybody is told", told == mine && again.Title == "Edited" && again.BeatGridMarkers.Count == 1 && again.BeatGridMarkers[0].Id == mine.BeatGridMarkers[0].Id);

        mine.CuePoints = [new() { Name = "One", Position = 1 }, new() { Name = "Two", Position = 2 }];
        library.SaveCuePoints(mine).Wait();
        int[] ids = [.. mine.CuePoints.Select(c => c.Id)];
        mine.CuePoints[1].Name = "Second";
        mine.CuePoints = [.. mine.CuePoints, new() { Name = "Three", Position = 3 }];
        library.SaveCuePoints(mine).Wait();
        again = new() { Filename = path };
        library.Analyze(again, default).Wait();
        Check("so are its cues, which stay the same rows", toldCues == mine && ids.All(i => i != 0) && string.Join(",", again.CuePoints.OrderBy(c => c.Position).Select(c => c.Name)) == "One,Second,Three"
              && again.CuePoints.OrderBy(c => c.Position).Take(2).Select(c => c.Id).SequenceEqual(ids));
        mine.CuePoints = [.. mine.CuePoints.Skip(1)];
        library.SaveCuePoints(mine).Wait();
        Check("and saving them leaves the rest alone", mine.CuePoints[0].Id == ids[1] && again.Title == "Edited");

        Deck deck = new(new PlayerSettings());
        DFile copy = new() { Filename = path };
        library.Analyze(copy, default).Wait();
        deck.Load(copy);
        int changes = 0;
        deck.Changed += () => changes++;
        deck.TakeCues(mine);
        Check("a deck with its own copy of the track takes them on", changes == 1 && deck.File == copy && copy.CuePoints.Count == 2);
        deck.Dispose();
    }

    // Tracks dragged in from a computer: what they are called here, and that a copy is whole or absent.
    static void Imports() {
        Check("keeps an ordinary name", ImportedTracks.CleanName("Dero - Café (Mix) #2.mp3") == "Dero - Café (Mix) #2.mp3");
        Check("the ending is in lower case, as the browser lists them", ImportedTracks.CleanName("A.MP3") == "A.mp3");
        Check("nothing leads out of the folder", ImportedTracks.CleanName("..\\..\\x/../evil.mp3") == "evil.mp3" && ImportedTracks.CleanName("../.mp3") == "Track.mp3");
        Check("nor to a stream or a device", ImportedTracks.CleanName("a.mp3:b.mp3") == "a.mp3_b.mp3" && ImportedTracks.CleanName("con.mp3") == "_con.mp3" && ImportedTracks.CleanName("LPT1.x.wav") == "_LPT1.x.wav");
        Check("other kinds are refused", new[] { "a.exe", "a.mp3.exe", "mp3", "", "a", "a.png" }.All(n => ImportedTracks.CleanName(n) == null));
        string longName = ImportedTracks.CleanName(new string('\u00e9', 400) + ".flac")!;
        Check("a very long name is cut and keeps its ending", System.Text.Encoding.UTF8.GetByteCount(longName) <= 210 && longName.EndsWith("\u00e9.flac"));

        string folder = Path.Combine(AppContext.BaseDirectory, "imports-" + Guid.NewGuid().ToString("N"));
        string Send(string name, byte[] data, long? length = null, Stream? body = null) =>
            ImportedTracks.Receive(folder, name, body ?? new MemoryStream(data), length ?? data.Length, CancellationToken.None).GetAwaiter().GetResult();
        try {
            byte[] one = [1, 2, 3], two = [4, 5, 6, 7];
            string first = Send("t.mp3", one);
            Check("a copy arrives whole", File.ReadAllBytes(first).SequenceEqual(one) && Path.GetFileName(first) == "t.mp3");
            string second = Send("t.mp3", two);
            Check("another track by the same name is numbered", Path.GetFileName(second) == "t (2).mp3" && File.ReadAllBytes(first).SequenceEqual(one));
            Check("the same one again is not kept twice", Send("t.mp3", one) == first && Directory.GetFiles(folder).Length == 2);

            bool failed = false;
            try { Send("short.mp3", one, 10); } catch(IOException) { failed = true; }
            Check("half a copy leaves nothing behind", failed && Directory.GetFiles(folder).Length == 2);

            string[] known = ["dropbox://1/t.mp3", Path.Combine(folder, "gone.mp3"), second];
            Check("finds a track in the folder by name and size", ImportedTracks.Find([], folder, "T.MP3", 3) is string f1 && ImportedTracks.SameFolder(f1, first));
            Check("and one the library knows from elsewhere", ImportedTracks.Find(known, "/nowhere", "t (2).mp3", 4) == second);
            Check("not one of another size, or no longer there", ImportedTracks.Find(known, folder, "t.mp3", 99) == null && ImportedTracks.Find(known, folder, "gone.mp3", 3) == null);

            string root = Path.Combine(folder, "root"), house = Path.Combine(root, "House");
            Directory.CreateDirectory(house);
            App.Settings.MediaProviders.Add(new() { Id = "here", RootDirectory = root });
            App.Settings.MediaProviders.Add(new() { Id = "cloud", Type = "dropbox" });
            Check("a folder of a provider can be chosen", ImportedTracks.Destination("here", "House") == house && ImportedTracks.SameFolder(ImportedTracks.Destination("here", "")!, root));
            Check("but none outside it, on Dropbox, or missing", new[] { "..", "../x", "House/../..", folder, Path.GetPathRoot(folder)! }.All(d => ImportedTracks.Destination("here", d) == null)
                  && ImportedTracks.Destination("cloud", "") == null && ImportedTracks.Destination("here", "Gone") == null && ImportedTracks.Destination("nobody", "") == null);
            App.Settings.MediaProviders.RemoveAll(p => p.Id is "here" or "cloud");

            int Post(string name, bool header, byte[] data) {
                DefaultHttpContext http = new();
                http.Request.Method = "POST";
                http.Request.QueryString = QueryString.Create("name", name);
                if(header) http.Request.Headers[ImportedTracks.Header] = "1";
                http.Request.Body = new MemoryStream(data);
                http.Request.ContentLength = data.Length;
                http.Response.Body = new MemoryStream();
                ImportedTracks.Handle(http).Wait();
                return http.Response.StatusCode;
            }
            App.Settings.ImportFolder = folder;
            Check("the request does the same", Post("posted.mp3", true, two) == 200 && File.ReadAllBytes(Path.Combine(folder, "posted.mp3")).SequenceEqual(two));
            Check("and is refused from another site, for another kind, and empty", Post("x.mp3", false, one) == 403 && Post("x.exe", true, one) == 415 && Post("x.mp3", true, []) == 411 && !File.Exists(Path.Combine(folder, "x.mp3")));
        } finally {
            App.Settings.ImportFolder = "";
            Directory.Delete(folder, true);
        }
    }

    // The profiles in controllers/, with the bytes a controller sends taken through BASS, the
    // dispatcher and the mixer. A learn that caught the wrong control looks fine in the settings, so
    // every profile is also searched for one control doing two unrelated things.
    static void MidiProfileChecks(DFile track, DFile other) {
        Console.WriteLine("[midi] The controller profiles");

        // What each CC becomes: BASS gives some an event type of their own.
        HashSet<(BASSMIDIEvent, int)> arrives = [];
        for(int cc = 0; cc < 128; cc++) {
            foreach(BASS_MIDI_EVENT e in Convert(0xB0, cc, 64)) {
                arrives.Add((e.eventtype, e.eventtype == BASSMIDIEvent.MIDI_EVENT_CONTROL ? e.param & 0xFF : -1));
            }
        }

        string folder = Path.Combine(AppContext.BaseDirectory, "controllers");
        Dictionary<string, MidiControllerProfile> profiles = [];
        foreach(string path in Directory.GetFiles(folder, "*.json").Order()) {
            MidiControllerProfile profile = JsonConvert.DeserializeObject<MidiControllerProfile>(File.ReadAllText(path))!;
            string name = Path.GetFileNameWithoutExtension(path);
            profiles[name] = profile;

            List<string> wrong = [];
            if(profile.Name != name) wrong.Add($"is called {profile.Name}");       // Save would write a second file

            List<(string Section, string Name, MidiControllerProfile.MidiMapping Map)> all = [
                .. MappingsOf(profile.General, "general"),
                .. profile.Players.SelectMany(p => MappingsOf(p, $"player{p.Index}")),
            ];
            foreach(var (section, action, map) in all) {
                if(map.EventType is BASSMIDIEvent.MIDI_EVENT_NOTE or BASSMIDIEvent.MIDI_EVENT_PITCH) continue;
                int selector = map.EventType == BASSMIDIEvent.MIDI_EVENT_CONTROL ? map.Controller : -1;
                if(!arrives.Contains((map.EventType, selector))) wrong.Add($"{section} {action} can never arrive");
            }
            for(int i = 0; i < all.Count; i++) {
                for(int j = i + 1; j < all.Count; j++) {
                    if(all[i].Map.SameControlAs(all[j].Map) && !MayShare(all[i], all[j])) {
                        wrong.Add($"{all[i].Section} {all[i].Name} and {all[j].Section} {all[j].Name} are one control");
                    }
                }
            }
            Check(name, wrong.Count == 0, string.Join("; ", wrong));
        }

        Mixer mixer = new();
        Deck a = mixer.DeckA, b = mixer.DeckB;
        mixer.Load(a, track).Wait();
        mixer.Load(b, other).Wait();
        Until(() => a.HasBeats && b.HasBeats);
        Thread.Sleep(80);
        FakePage page = new();
        mixer.Attach(page);

        MidiTools tools = new();
        tools.OnMidiEvent += mixer.HandleMidiEvent;
        void Use(string name) => tools.BuildDispatchTable(profiles[name]);
        void Send(int status, int data1, int data2) {
            foreach(BASS_MIDI_EVENT e in Convert(status, data1, data2)) tools.DispatchEvent(e, 0);
        }

        Use("DDJ-SB3");
        Send(0xB6, 23, 127);
        double right = a.FilterColor;
        Send(0xB6, 23, 0);
        double leftmost = a.FilterColor;
        Send(0xB6, 23, 64);
        Check("DDJ-SB3: the filter knob goes from end to end", leftmost == 0 && right == 1, $"{leftmost} to {right}");
        Check("DDJ-SB3: and is off at its centre", a.FilterColor == 0.5, $"{a.FilterColor}");

        Use("Traktor Kontrol S2 MK3");
        Send(0xB7, 1, 0);
        double left = mixer.Crossfader;
        Send(0xB7, 1, 127);
        Check("S2 MK3: the crossfader goes from end to end", left == 1 && mixer.Crossfader == 0, $"{left} to {mixer.Crossfader}");
        Send(0xB5, 1, 127); Send(0xB6, 1, 0);
        Check("S2 MK3: each volume fader has its deck", a.TrackVolume == 1 && b.TrackVolume == 0);
        Send(0xB1, 42, 0);
        double top = a.TempoFader;
        Send(0xB1, 42, 127);
        Check("S2 MK3: the tempo fader is reversed", top == 0 && a.TempoFader == 1, $"{top}, {a.TempoFader}");
        Send(0xB1, 42, 64);

        page.Browsed = 0;
        Send(0xB1, 25, 65); Send(0xB1, 25, 67);
        int down = page.Browsed;
        Send(0xB1, 25, 62);
        Check("S2 MK3: the browser moves as many rows as clicks", down == 4 && page.Browsed == 2, $"{down}, {page.Browsed}");

        double size = a.LoopSize;
        Send(0xB1, 29, 65);
        double longer = a.LoopSize;
        Send(0xB1, 29, 63);
        Check("S2 MK3: the loop encoder steps both ways", longer == size * 2 && a.LoopSize == size, $"{size}, {longer}, {a.LoopSize}");

        // One message for both uses of the platter, so the touch sensor decides.
        a.SeekSeconds(5);
        Send(0x91, 1, 127); Send(0x91, 1, 0);
        Check("S2 MK3: play plays", Until(() => a.IsPlaying));
        double tempo = a.TempoFader;
        bool bent = false, scratched = false;
        for(int i = 0; i < 40; i++) {
            Send(0xB1, 30, 68);
            Thread.Sleep(10);
            bent |= a.TempoFader != tempo;
            scratched |= a.IsScratching;
        }
        Check("S2 MK3: the platter bends when it is not touched", bent && !scratched);
        Check("and the tempo comes back", Until(() => Math.Abs(a.TempoFader - tempo) < 1e-6), $"{a.TempoFader}, {tempo}");
        Send(0x91, 20, 127);
        Send(0xB1, 30, 68);
        Check("S2 MK3: and scratches when it is", a.IsScratching && Math.Abs(a.TempoFader - tempo) < 1e-6);
        Send(0x91, 20, 0);
        Check("until it is let go", Until(() => !a.IsScratching));
        Send(0x92, 2, 127);

        Use("Pioneer DJ DDJ-FLX4");
        page.Browsed = 0;
        Send(0xB6, 64, 1); Send(0xB6, 64, 1); Send(0xB6, 64, 127);
        Check("FLX4: the browse encoder is heard", page.Browsed == 1, $"{page.Browsed}");
        Send(0xB0, 0, 0);
        top = a.TempoFader;
        Send(0xB0, 0, 127);
        Check("FLX4: the tempo fader is not reversed", top == 1 && a.TempoFader == 0, $"{top}, {a.TempoFader}");

        // No profile has it yet, so it is put on a free note of deck B.
        MidiControllerProfile.MidiMapping sync = profiles["DDJ-SB3"].Players.First(p => p.Index == 1).Sync;
        (sync.EventType, sync.Channel, sync.Note) = (BASSMIDIEvent.MIDI_EVENT_NOTE, 1, 100);
        Use("DDJ-SB3");
        b.SeekSeconds(Downbeat + 5 * Beat);
        Thread.Sleep(50);
        Send(0x91, 100, 127);
        Thread.Sleep(50);
        Near("SB3: a button mapped to Sync works", b.PositionSeconds, Downbeat + 4 * Beat, 0.001);
        Send(0x91, 100, 0);

        Send(0xB0, 0, 90);         // once: a second would stop what the first had started
        Thread.Sleep(50);
        Check("SB3: deck A's tempo fader leaves deck B alone", b.State == DeckStates.Stopped, $"{b.State}");
        Send(0x91, 12, 127);
        Check("SB3: deck B's cue plays while held", Until(() => b.IsPlaying));
        Send(0x91, 12, 0);
        Check("and stops when let go", Until(() => !b.IsPlaying));

        // ---------------------------------------------------------------- on another computer
        FakePage theirs = new("192.168.250.8", 2);
        mixer.Attach(theirs);
        ClientController client = new(mixer, "192.168.250.8");
        client.Use("DDJ-SB3", "DDJ-SB3", profiles["DDJ-SB3"]);
        int heard = 0;
        client.Heard += (_, _, _, _, _) => heard++;

        client.Receive([0xB6, 23, 0]);
        Check("a client's controller works the same decks", a.FilterColor == 0 && heard == 1, $"{a.FilterColor}, {heard}");
        client.Receive([0xB6, 23, 64]);
        page.Asked = theirs.Asked = null;
        client.Receive([0x96, 70, 127]);
        Check("and loads what is selected on its own page", theirs.Asked == a && page.Asked == null);
        theirs.Asked = null;
        Send(0x96, 70, 127);
        Check("while the server's goes on with its page", page.Asked == a && theirs.Asked == null);

        heard = 0;
        client.Receive([]); client.Receive([0xF8]); client.Receive([0xF0, 1, 0xF7]); client.Receive([23, 64, 1]);
        client.Receive([0xB6, 200, 1]); client.Receive([0xB6, 23, 64, 0xB6]);
        Check("what is not from a control is dropped", heard == 0, $"{heard}");

        client.Receive([0x91, 12, 127]);
        Check("a cue held when the connection goes", Until(() => b.IsPlaying));
        client.LetGo();
        Check("is let go", Until(() => !b.IsPlaying));

        client.Receive([0x90, 54, 127]);
        bool grabbed = a.IsScratching;
        client.LetGo();
        Check("and so is the platter", grabbed && Until(() => !a.IsScratching), $"grabbed {grabbed}");

        client.Receive([0x91, 12, 127]); client.Receive([0x91, 12, 0]);
        Until(() => !b.IsPlaying);
        b.Play(false);
        Until(() => b.IsPlaying);
        client.LetGo();
        Thread.Sleep(100);
        Check("what was already released is left alone", b.IsPlaying);
        b.Stop(false);

        client.Use("DDJ-SB3", "gone", null);
        client.Receive([0xB6, 23, 0]);
        Check("with no profile nothing moves", a.FilterColor == 0.5 && !client.HasProfile);

        string[] names = [.. profiles.Values.Select(p => p.Name)];
        Check("a profile is suggested by the controller's name",
              ClientMidi.Suggest("DDJ-SB3", names) == "DDJ-SB3" && ClientMidi.Suggest("DDJ-400", names) == "Pioneer DJ DDJ-400"
              && ClientMidi.Suggest("Unheard of", names) == null && ClientMidi.Suggest("", names) == null,
              $"{ClientMidi.Suggest("DDJ-SB3", names)}, {ClientMidi.Suggest("DDJ-400", names)}");
    }

    static BASS_MIDI_EVENT[] Convert(int status, int data1, int data2) {
        return BassMidi.BASS_MIDI_ConvertEvents([(byte)status, (byte)data1, (byte)data2], BASSMIDIEventMode.BASS_MIDI_EVENTS_STRUCT) ?? [];
    }

    static IEnumerable<(string, string, MidiControllerProfile.MidiMapping)> MappingsOf(object owner, string section) {
        return owner.GetType().GetProperties()
            .Where(p => p.PropertyType == typeof(MidiControllerProfile.MidiMapping))
            .Select(p => (section, p.Name, (MidiControllerProfile.MidiMapping)p.GetValue(owner)!))
            .Where(m => m.Item3.EventType != BASSMIDIEvent.MIDI_EVENT_NONE);
    }

    static readonly (string, string)[] Pairs = [
        ("BrowseUp", "BrowseDown"), ("LoopSizeIncrease", "LoopSizeDecrease"), ("JumpSizeIncrease", "JumpSizeDecrease"),
        ("JumpForward", "JumpBackward"), ("JogWheelForward", "JogWheelBackward"), ("JogWheel", "JogBend"),
    ];

    // The two directions of an encoder, a platter's two uses, or one effect knob for both decks.
    static bool MayShare((string Section, string Name, MidiControllerProfile.MidiMapping Map) x, (string Section, string Name, MidiControllerProfile.MidiMapping Map) y) {
        if(x.Section != y.Section) return x.Name == y.Name && x.Name.StartsWith("Fx");
        if(!Pairs.Contains((x.Name, y.Name))) return false;
        bool relative = x.Map.Mode == MidiControllerProfile.MappingModes.Relative && y.Map.Mode == x.Map.Mode;
        return relative || x.Map.Parameter != y.Map.Parameter;
    }

    // A click on every beat over a quiet tone, with the analysis the file browser would have done.
    // The biggest jump between neighbouring samples in the next second of the output's left channel.
    static double LargestStep() {
        const int Channels = 8;
        float last = float.NaN;
        double largest = 0;
        DSPPROC listen = (_, _, buffer, length, _) => {
            short[] data = new short[length / sizeof(short)];      // the mixers are 16-bit
            System.Runtime.InteropServices.Marshal.Copy(buffer, data, 0, data.Length);
            for(int i = 0; i < data.Length; i += Channels) {
                if(!float.IsNaN(last)) largest = Math.Max(largest, Math.Abs(data[i] / 32768f - last));
                last = data[i] / 32768f;
            }
        };
        int mixer = App.BassMixHandles[0].Handle;
        int dsp = Bass.BASS_ChannelSetDSP(mixer, listen, IntPtr.Zero, 0);
        Thread.Sleep(1000);
        Bass.BASS_ChannelRemoveDSP(mixer, dsp);
        GC.KeepAlive(listen);
        return largest;
    }

    static DFile MakeTrack(string name, int seconds, Func<double, int, double>? sound = null) {
        string path = Path.Combine(AppContext.BaseDirectory, $"{filePrefix}-{name}.wav");
        int frames = Rate * seconds;
        short[] pcm = new short[frames * 2];
        for(int i = 0; i < frames; i++) {
            double t = (double)i / Rate;
            if(sound != null) {
                for(int c = 0; c < 2; c++) pcm[i * 2 + c] = (short)(sound(t, c) * 32000);
                continue;
            }
            double sinceBeat = (t - Downbeat + Beat) % Beat;
            double v = 0.15 * Math.Sin(2 * Math.PI * 220 * t) + 0.6 * Math.Sin(2 * Math.PI * 60 * sinceBeat) * Math.Exp(-sinceBeat * 20);
            pcm[i * 2] = pcm[i * 2 + 1] = (short)(v * 32000);
        }

        using(BinaryWriter w = new(File.Create(path))) {
            int bytes = pcm.Length * 2;
            w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(Rate); w.Write(Rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write("data"u8); w.Write(bytes);
            foreach(short s in pcm) w.Write(s);
        }

        return new DFile {
            Filename = path,
            Title = name,
            BPM = (float)Bpm,
            DownbeatAt = Downbeat,
            Duration = seconds,
            Key = "8A",
            Waveform = string.Join('|', Enumerable.Range(0, (int)(seconds / DFile.TimeSlice)).Select(i => i % 10 == 0 ? "1" : "0.3")).Zip()
        };
    }
}
