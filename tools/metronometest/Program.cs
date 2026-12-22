using Diyokee;
using Un4seen.Bass;
using Un4seen.Bass.AddOn.Fx;

// Correctness tests for Classes/Metronome.cs. Run from the repo root:
//
//     dotnet run --project tools/metronometest/metronometest.csproj
//
// The source is a generated WAV of pure silence, played through the real ScratchEngine with the
// metronome attached to its stream exactly as Player.CreateStreams attaches it. Anything in the
// output is therefore click and nothing else, so every click's first sample can be found exactly
// and compared with the beat it was meant to mark. No audio device and no listening.
//
// Group 7 swaps in a source that is not silent - a tone standing in for the track - to show the
// deck's fader fades the track and not the click, set up the way Player.CreateStreams sets it up.
//
// The grid bends from 120 to 126 BPM a few bars in, so a click that followed a fixed tempo rather
// than the grid would drift visibly after the bend. The downbeat sits on a fractional frame on
// purpose, so rounding has something to get wrong.
//
// Exits non-zero if any check fails.

internal static class MetronomeTest {
    const int RATE = 44100;
    const int CHANS = 2;
    const int SECONDS = 30;

    // A click starts at sin(0) = 0, so its first non-zero sample is one frame in. Onsets are
    // reported at the frame before, which is where the click actually begins.
    const int QuietFrames = 1000;   // silence needed between two onsets for both to count

    static int failures;
    static string wav = "";
    static string tone = "";
    static BeatGrid grid = null!;

    static void Check(string what, bool ok, string detail = "") {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}{(detail == "" ? "" : "   " + detail)}");
        if(!ok) failures++;
    }

    static int Main() {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        wav = Path.Combine(AppContext.BaseDirectory, "silence.wav");
        WriteWav(wav, 0);
        tone = Path.Combine(AppContext.BaseDirectory, "tone.wav");
        WriteWav(tone, 200);

        Bass.BASS_Init(0, RATE, BASSInit.BASS_DEVICE_DEFAULT, IntPtr.Zero);
        BassFx.BASS_FX_GetVersion();   // loads bass_fx before the first tempo stream needs it

        // The bend anchor sits on a beat of the first segment, which is where a pin or a drag in
        // the app puts it: both take their position from the grid's own beats.
        double downbeat = 1.01373;
        BeatGrid plain = new([new(downbeat, 120, true)], SECONDS, 1, 120);
        double bendAt = plain.Beats[plain.IndexAtOrBefore(downbeat + 16 * 0.5 + 1e-6)].Seconds;
        grid = new([new(downbeat, 120, true), new(bendAt, 126, false)], SECONDS, 1, 120);

        List<BeatGrid.Beat> beats = [.. grid.Beats.Where(b => b.Seconds >= 0 && b.Seconds < 20)];
        List<int> expected = [.. beats.Select(b => (int)Math.Floor(b.Seconds * RATE))];

        // Block sizes the mixer would never ask for, so a click has to be carried across every
        // kind of block boundary, including tiny ones.
        int[] irregular = [441, 4096, 1000, 8192, 37, 2048, 5000];

        // ------------------------------------------------------------------ 1
        Console.WriteLine("[1] Clicks land on the grid's beats, read straight off the engine");
        Render r = Run(new Metronome { Enabled = true, Level = 1 }, e => e.StreamHandle, irregular, 20);
        int worst = r.Onsets.Count == expected.Count ? r.Onsets.Zip(expected, (a, b) => Math.Abs(a - b)).Max() : -1;
        Check("one click per beat", r.Onsets.Count == expected.Count, $"{r.Onsets.Count} clicks, {expected.Count} beats");
        Check("every click within one frame of its beat, across the tempo bend", worst is >= 0 and <= 1, $"worst {worst} frame(s)");

        // The downbeat is the LOWER click, so its first sample - sin(2*pi*f/rate) - is smaller.
        bool downbeatsRight = r.FirstSample.Count == beats.Count
                              && r.FirstSample.Select((v, i) => (v < 0.15) == beats[i].IsDownbeat).All(x => x);
        Check("the first beat of every bar is the low click, the other three high", downbeatsRight, $"{beats.Count(b => b.IsDownbeat)} bars");

        // ------------------------------------------------------------------ 2
        Console.WriteLine("\n[2] Pulled through a tempo stream at 0%, as the preview is on an unwarped grid");
        Render r2 = Run(new Metronome { Enabled = true, Level = 1 }, Tempo(0), [4096], 20);
        int offset = r2.Onsets.Count > 0 ? r2.Onsets[0] - expected[0] : 0;
        int spread = r2.Onsets.Count == expected.Count ? r2.Onsets.Zip(expected, (a, b) => a - b - offset).Select(Math.Abs).Max() : -1;
        Check("one click per beat", r2.Onsets.Count == expected.Count, $"{r2.Onsets.Count} clicks; constant latency {offset} frame(s)");
        Check("clicks stay locked to the beats (no drift after the constant latency)", spread is >= 0 and <= 1, $"worst {spread} frame(s)");

        // ------------------------------------------------------------------ 3
        Console.WriteLine("\n[3] Off, and silent");
        Render off = Run(new Metronome { Enabled = false, Level = 1 }, e => e.StreamHandle, irregular, 6);
        Check("disabled writes nothing", off.All.All(v => v == 0));
        Render zero = Run(new Metronome { Enabled = true, Level = 0 }, e => e.StreamHandle, irregular, 6);
        Check("level 0 writes nothing", zero.All.All(v => v == 0));

        // ------------------------------------------------------------------ 4
        // The first beat falls at frame ~605, before the touch, so it SHOULD click; that proves the
        // check is not passing just because nothing ever clicks.
        Console.WriteLine("\n[4] Silent while the platter is held");
        const int TouchAt = 1024;
        Render held = Run(new Metronome { Enabled = true, Level = 1 }, e => e.StreamHandle, [TouchAt], 6, (e, got) => {
            if(got == TouchAt) e.Touch();
            if(got > TouchAt) e.SetGestureTarget((got - TouchAt) / (double)RATE);   // a hand dragging at play speed
        });
        int afterTouch = held.Onsets.Count(o => o > TouchAt);
        Check("no clicks during a scratch, even one at play speed", afterTouch == 0 && held.Onsets.Count > 0,
              $"{afterTouch} click(s) after the touch, {held.Onsets.Count - afterTouch} before it");

        // ------------------------------------------------------------------ 5
        Console.WriteLine("\n[5] Level is a mix");
        float lo = Run(new Metronome { Enabled = true, Level = 0.5 }, e => e.StreamHandle, [4096], 3).All.Max(Math.Abs);
        float hi = Run(new Metronome { Enabled = true, Level = 1.0 }, e => e.StreamHandle, [4096], 3).All.Max(Math.Abs);
        Check("half the control is a quarter of the amplitude (-12dB)", Math.Abs(lo / hi - 0.25) < 0.01, $"{lo / hi:F3}");
        Check("full level peaks below clipping on its own", hi < 0.95, $"{hi:F3}");

        // ------------------------------------------------------------------ 6
        // A warped grid sends the click through SoundTouch along with the music. The worry is the
        // stretch repeating or cutting a segment that holds a click, which would be heard as a flam.
        Console.WriteLine("\n[6] Through a warp (tempo stream at +/-3%)");
        foreach(float pct in new[] { 3f, -3f }) {
            Render w = Run(new Metronome { Enabled = true, Level = 1 }, Tempo(pct), [4096], 18);
            int limit = w.All.Length / CHANS - QuietFrames;   // the window the expected beats are taken over
            double scale = 1 / (1 + pct / 100.0);
            List<double> exp = [.. grid.Beats.Where(b => b.Seconds >= 0)
                                             .Select(b => Math.Floor(b.Seconds * RATE) * scale)
                                             .Where(f => f < limit)];
            List<int> got = [.. w.Onsets.Where(o => o < limit)];

            Check($"{pct:+0;-0}%: one click per beat, none doubled or lost", got.Count == exp.Count, $"{got.Count} clicks, {exp.Count} beats");
            if(got.Count != exp.Count || got.Count < 3) continue;

            // Measured from the second click on: the first meets the time-stretch as it starts up.
            List<double> diffs = [.. got.Skip(1).Zip(exp.Skip(1), (a, b) => a - b).Order()];
            double off2 = diffs[diffs.Count / 2];
            double worstW = diffs.Max(d => Math.Abs(d - off2));
            Check($"{pct:+0;-0}%: clicks follow the stretched beat to within 1.5ms", worstW <= 0.0015 * RATE,
                  $"worst {worstW / RATE * 1000:F2}ms, constant offset {off2 / RATE * 1000:F1}ms");

            List<float> peaks = [.. got.Select(o => PeakAfter(w.All, o, 2000))];
            Check($"{pct:+0;-0}%: every click comes out whole (no doubled or clipped click)", peaks.All(p => p is > 0.7f and < 0.9f),
                  $"peaks {peaks.Min():F2}..{peaks.Max():F2}");
        }

        // ------------------------------------------------------------------ 7
        // Each render below pulls the same blocks, so they line up sample for sample and can be
        // compared directly: what comes out must be exactly the faded track plus the unfaded click.
        Console.WriteLine("\n[7] The track's fader leaves the click alone");
        float[] clicks = Run(new Metronome { Enabled = true, Level = 1 }, e => e.StreamHandle, irregular, 6).All;
        float[] music = Run(new Metronome { Enabled = false, Level = 1 }, e => e.StreamHandle, irregular, 6, source: tone).All;

        float[] mutedTrack = Run(new Metronome { Enabled = true, Level = 1 }, e => e.StreamHandle, irregular, 6, source: tone, fader: 0).All;
        Check("fader at 0: the click alone, at full level", MaxDiff(mutedTrack, clicks, music, 0) < 1e-5,
              $"residual {MaxDiff(mutedTrack, clicks, music, 0):E1}, click peak {mutedTrack.Max(Math.Abs):F2}");

        float[] halfTrack = Run(new Metronome { Enabled = true, Level = 1 }, e => e.StreamHandle, irregular, 6, source: tone, fader: 0.5f).All;
        Check("fader at 0.5: half the track, plus the click at full level", MaxDiff(halfTrack, clicks, music, 0.5f) < 1e-5,
              $"residual {MaxDiff(halfTrack, clicks, music, 0.5f):E1}");

        Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : $"\n{failures} CHECK(S) FAILED");
        return failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- rendering

    record Render(List<int> Onsets, List<float> FirstSample, float[] All);

    static Func<ScratchEngine, int> Tempo(float percent) => e => {
        int t = BassFx.BASS_FX_TempoCreate(e.StreamHandle, BASSFlag.BASS_STREAM_DECODE | BASSFlag.BASS_FX_TEMPO_ALGO_SHANNON);
        Bass.BASS_ChannelSetAttribute(t, BASSAttribute.BASS_ATTRIB_TEMPO, percent);
        return t;
    };

    // Plays `seconds` of the track through a fresh engine with the metronome attached, pulling it
    // from whatever `pull` returns - the engine's own stream, or a tempo stream on top of it.
    //
    // `fader`, when given, is set up as Player.CreateStreams sets it up for a deck carrying a
    // metronome: a volume FX on the engine's stream at Metronome.FaderPriority.
    static Render Run(Metronome metronome, Func<ScratchEngine, int> pull, int[] blocks, double seconds,
                      Action<ScratchEngine, long>? during = null, string? source = null, float? fader = null) {
        int sourceHandle = Bass.BASS_StreamCreateFile(source ?? wav, 0, 0, BASSFlag.BASS_STREAM_DECODE
                                                         | BASSFlag.BASS_SAMPLE_FLOAT
                                                         | BASSFlag.BASS_STREAM_PRESCAN);
        ScratchEngine engine = new(sourceHandle, RATE, CHANS, new Loop());
        metronome.Attach(engine.StreamHandle, engine, () => grid, RATE, CHANS);
        if(fader != null) {
            int fx = Bass.BASS_ChannelSetFX(engine.StreamHandle, BASSFXType.BASS_FX_BFX_VOLUME, Metronome.FaderPriority);
            Bass.BASS_FXSetParameters(fx, new BASS_BFX_VOLUME { fVolume = fader.Value });
        }
        int handle = pull(engine);

        long total = (long)(seconds * RATE);
        float[] all = new float[total * CHANS];
        long got = 0;
        int block = 0;
        while(got < total) {
            int want = (int)Math.Min(blocks[block++ % blocks.Length], total - got);
            float[] buf = new float[want * CHANS];
            int n = Bass.BASS_ChannelGetData(handle, buf, want * CHANS * sizeof(float));
            if(n <= 0) break;

            Array.Copy(buf, 0, all, got * CHANS, n / sizeof(float));
            got += n / sizeof(float) / CHANS;
            during?.Invoke(engine, got);
        }

        List<int> onsets = [];
        List<float> first = [];
        int quiet = QuietFrames;
        for(int f = 0; f < got; f++) {
            float v = all[f * CHANS];
            if(Math.Abs(v) > 1e-7) {
                if(quiet >= QuietFrames) {
                    onsets.Add(f - 1);
                    first.Add(Math.Abs(v));
                }
                quiet = 0;
            } else {
                quiet++;
            }
        }

        if(handle != engine.StreamHandle) Bass.BASS_StreamFree(handle);
        engine.Dispose();
        Bass.BASS_StreamFree(sourceHandle);

        return new Render(onsets, first, all);
    }

    static float PeakAfter(float[] all, int frame, int frames) {
        float peak = 0;
        int end = Math.Min(frame + frames, all.Length / CHANS);
        for(int f = Math.Max(0, frame); f < end; f++) peak = Math.Max(peak, Math.Abs(all[f * CHANS]));
        return peak;
    }

    // Largest gap between `actual` and what it should be: the music at `fader`, plus the clicks.
    static double MaxDiff(float[] actual, float[] clicks, float[] music, float fader) {
        int n = Math.Min(actual.Length, Math.Min(clicks.Length, music.Length));
        double worst = 0;
        for(int i = 0; i < n; i++) worst = Math.Max(worst, Math.Abs(actual[i] - (fader * music[i] + clicks[i])));
        return worst;
    }

    // 16-bit stereo; silence at 0Hz, otherwise a half-scale sine standing in for a track.
    static void WriteWav(string path, double hz) {
        int frames = RATE * SECONDS;
        int data = frames * CHANS * 2;
        using BinaryWriter w = new(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + data);
        w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)CHANS);
        w.Write(RATE); w.Write(RATE * CHANS * 2); w.Write((short)(CHANS * 2)); w.Write((short)16);
        w.Write("data"u8); w.Write(data);
        for(int f = 0; f < frames; f++) {
            short v = hz <= 0 ? (short)0 : (short)(0.5 * short.MaxValue * Math.Sin(2 * Math.PI * hz * f / RATE));
            for(int c = 0; c < CHANS; c++) w.Write(v);
        }
    }
}
