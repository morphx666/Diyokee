using Diyokee;
using Microsoft.Extensions.Logging.Abstractions;
using Un4seen.Bass;
using Un4seen.Bass.AddOn.Fx;
using App = global::Program;

// Correctness tests for Classes/Deck.cs: a whole deck - engine, effects, tempo stream, splitters
// and mixer - loaded, played, looped, scratched and synced with no browser and no page anywhere.
// Run from the repo root:
//
//     dotnet run --project tools/decktest/decktest.csproj
//
// It plays into BASS's "no sound" device, which consumes audio in real time and makes none, so it
// is silent and takes about as long as the playing it checks: under a minute.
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

    static int Main() {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        App.Logger = NullLogger.Instance;
        App.Settings.EqualizerProfiles.Add(new() { Name = "Test", Low = 70, Mid = 1000, Hi = 13000 });
        App.Settings.Playback.EqProfile = "Test";
        App.Settings.Playback.Players = [new() { Name = "A", Color = "#111111" }, new() { Name = "B", Color = "#222222" }];
        App.Settings.Encoder.Enabled = false;
        App.Settings.Audio.MainOutputDevice = [new(Silent, AudioDevice.DeviceSpeakers.FrontStereo)];

        Bass.BASS_Init(0, Rate, BASSInit.BASS_DEVICE_DEFAULT, IntPtr.Zero);
        BassFx.BASS_FX_GetVersion();
        App.ReconcileAudioDevices();
        if(App.BassMixHandles.Count != 1) {
            Console.WriteLine("The silent output could not be opened, so nothing here can run.");
            return 2;
        }

        DFile track = MakeTrack("track", 40);
        DFile other = MakeTrack("other", 40);
        DFile brief = MakeTrack("brief", 3);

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
            deck.BeginScratch();
            deck.ScratchBy(50);
            deck.EndScratch();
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
            double nudge = Beat / 10;
            deck.JumpForward();
            Thread.Sleep(50);
            Near("a jump of 4 beats on a stopped deck", deck.PositionSeconds, Downbeat + 4 * Beat + nudge, 0.02);
            deck.JumpBackward();
            deck.JumpBackward();
            Thread.Sleep(50);
            Near("back twice stops at the start of the track", deck.PositionSeconds, 0, nudge + 0.02);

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

        // ------------------------------------------------------------------ 6
        Console.WriteLine("[6] Scratching");
        using(Deck deck = Loaded(track)) {
            deck.SeekSeconds(15);
            Thread.Sleep(100);
            int changes = 0;
            deck.Changed += () => changes++;
            double secondsPerPixel = DFile.TimeSlice / deck.WaveformBarWidth * App.Settings.Playback.Scratch.MouseSensitivity;

            deck.BeginScratch();
            Check("a stopped deck can be grabbed", deck.IsScratching && deck.State == DeckStates.Stopped);
            for(int i = 0; i < 40; i++) { deck.ScratchBy(2); Thread.Sleep(10); }
            Thread.Sleep(400);
            Near("the record follows the hand", deck.PositionSeconds, 15 + 80 * secondsPerPixel, 0.06);
            for(int i = 0; i < 40; i++) { deck.ScratchBy(-4); Thread.Sleep(10); }
            Thread.Sleep(400);
            Near("backwards too", deck.PositionSeconds, 15 - 80 * secondsPerPixel, 0.06);
            deck.EndScratch();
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
            double phase = (a.PositionSeconds - b.PositionSeconds) / Beat;
            double off = Math.Abs(phase - Math.Round(phase)) * Beat;
            Check("close to the other deck's beat", off < 0.12, $"{off * 1000:0} ms off");
            b.Stop(false);

            // Beat 1 of the other deck comes round once a second, so there is time to change one's mind.
            void Wait() {
                b.SeekSeconds(Downbeat);
                Until(() => a.InBeat && a.InBeatIndex == b.InBeatIndex);
                Until(() => !a.InBeat);
                Thread.Sleep(20);
                b.Play(true);
            }
            Wait();
            b.Play(true);
            Thread.Sleep(1300);
            Check("a second press calls it off", b.State == DeckStates.Stopped);
            Wait();
            b.Stop(false);
            Thread.Sleep(1300);
            Check("so does stop", b.State == DeckStates.Stopped);
            Wait();
            b.Load(track);
            Thread.Sleep(1300);
            Check("and so does loading another track", b.State == DeckStates.Stopped);
            Until(() => b.HasBeats);
            Wait();
            a.Stop(false);
            Check("with nothing left to wait for it gives up", Until(() => b.State == DeckStates.Stopped, 500));
        }

        // ------------------------------------------------------------------ 8
        Console.WriteLine("[8] When things go wrong");
        using(Deck deck = NewDeck()) {
            DFile missing = (DFile)track.Clone();
            missing.Filename = Path.Combine(AppContext.BaseDirectory, "not-there.wav");
            deck.Load(missing);
            Check("a file that is not there is Failed", deck.State == DeckStates.Failed);
            deck.Play(false);
            Check("and does not play", deck.State == DeckStates.Failed);
            deck.Load(track);
            Check("the next one loads all the same", deck.State == DeckStates.Stopped);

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

        Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) FAILED.");
        return failures == 0 ? 0 : 1;
    }

    // A click on every beat over a quiet tone, with the analysis the file browser would have done.
    static DFile MakeTrack(string name, int seconds) {
        string path = Path.Combine(AppContext.BaseDirectory, name + ".wav");
        int frames = Rate * seconds;
        short[] pcm = new short[frames * 2];
        for(int i = 0; i < frames; i++) {
            double t = (double)i / Rate;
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
