using Diyokee;
using Un4seen.Bass;
using Un4seen.Bass.AddOn.Fx;

// Correctness tests for Classes/Fx/DeckEffects.cs: the effects as Player.CreateStreams hooks them
// into a deck's chain, on the real ScratchEngine and BASS. Run from the repo root:
//
//     dotnet run --project tools/deckfxtest/deckfxtest.csproj
//
// tools/fxtest proves the effects themselves on synthesised beat positions. What it cannot prove is
// the binding: that the chopper's hook turns the engine's output clock and the grid into the right
// beat for every frame, and that the main hook sits on the tempo stream without disturbing it. This
// does, with a source whose every frame holds its own frame number (a 32-bit float WAV ramp), so a
// slice taken from the wrong place is a wrong number rather than a judgement call.
//
// The downbeat sits on a fractional frame on purpose, so rounding has something to get wrong.
//
// Exits non-zero if any check fails.

internal static class DeckFxTest {
    const int RATE = 44100;
    const int CHANS = 2;
    const int SECONDS = 20;
    const double Downbeat = 1.01373;
    const double BeatSeconds = 0.5;          // 120 BPM

    // Frames either side of a step boundary left out of exact comparisons: the crossfade, plus a
    // frame of slack for which side of a fractional boundary a frame falls on.
    const int Margin = 300;

    static int failures;
    static string ramp = "";
    static string tone = "";
    static BeatGrid grid = null!;

    static void Check(string what, bool ok, string detail = "") {
        if(!ok) failures++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}{(detail != "" ? $"  ({detail})" : "")}");
    }

    static int Main() {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        ramp = Path.Combine(AppContext.BaseDirectory, "ramp.wav");
        WriteRamp(ramp);
        tone = Path.Combine(AppContext.BaseDirectory, "tone.wav");
        WriteTone(tone);

        Bass.BASS_Init(0, RATE, BASSInit.BASS_DEVICE_DEFAULT, IntPtr.Zero);
        BassFx.BASS_FX_GetVersion();

        grid = new([new(Downbeat, 120, true)], SECONDS, 1, 120);
        int[] irregular = [441, 4096, 1000, 8192, 37, 2048, 5000];

        // ------------------------------------------------------------------ 1
        Console.WriteLine("[1] The engine hands the ramp through untouched (the premise of the rest)");
        float[] plain = Run(null, irregular, 12);
        int bad = 0;
        for(int n = 0; n < plain.Length / CHANS; n++) if(plain[n * CHANS] != Ramp(n)) bad++;
        Check("every frame of the engine's output is the source frame it came from", bad == 0, $"{bad} differ");

        // ------------------------------------------------------------------ 2
        Console.WriteLine("\n[2] The chopper slices on the grid's beats, read off the engine");
        int[] hold = [0, 0, 0, 0, 0, 0, 0, 0];
        float[] chopped = Run(fx => {
            fx.Chopper.Pattern = hold;
            fx.Chopper.Enabled = true;
        }, irregular, 12);

        var (compared, wrong, first) = CompareHold(chopped);
        Check("steps 1-7 of every window replay step 0 of the same window, exactly", wrong == 0 && compared > RATE * 4,
              wrong == 0 ? $"{compared} frames compared" : $"{wrong} of {compared} wrong; first {first}");

        // ------------------------------------------------------------------ 3
        Console.WriteLine("\n[3] It stands aside while the platter is held");
        const int TouchAt = RATE * 7;
        void Scratch(ScratchEngine e, long got) {
            if(got >= TouchAt && !e.IsTouched && got < TouchAt + RATE) e.Touch();
            if(e.IsTouched) e.SetGestureTarget(Math.Sin((got - TouchAt) / (double)RATE * 6) * 0.2);
        }
        float[] scratchedDry = Run(null, irregular, 9, Scratch);
        float[] scratchedChop = Run(fx => {
            fx.Chopper.Pattern = hold;
            fx.Chopper.Enabled = true;
        }, irregular, 9, Scratch);
        int from = TouchAt + (int)(0.05 * RATE) + 8192 * 2;    // past the coast, and a block either way
        int differ = 0;
        for(int i = from * CHANS; i < Math.Min(scratchedDry.Length, scratchedChop.Length); i++) if(scratchedDry[i] != scratchedChop[i]) differ++;
        Check("during a scratch the output is the scratch, sample for sample", differ == 0, $"{differ} samples differ");

        // ------------------------------------------------------------------ 4
        Console.WriteLine("\n[4] The main hook, on a tempo stream at 0%");
        float[] tempoDry = Run(null, [4096], 4, tempo: true);
        float[] tempoIdle = Run(fx => { }, [4096], 4, tempo: true);
        Check("all effects off: the tempo stream's output is untouched", tempoDry.AsSpan().SequenceEqual(tempoIdle));

        float[] echoed = Run(fx => {
            fx.Delay.Beats = 0.5;
            fx.Delay.Mix = 0.5;              // dry and wet both at full
            fx.Delay.Feedback = 0;
            fx.BeatSeconds = BeatSeconds;
            fx.Delay.Enabled = true;
        }, [4096], 4, tempo: true);
        int delay = (int)(0.5 * BeatSeconds * RATE);
        double worst = 0;
        int n0 = delay + RATE / 10;
        for(int n = n0; n < Math.Min(echoed.Length, tempoDry.Length) / CHANS; n++) {
            worst = Math.Max(worst, Math.Abs(echoed[n * CHANS] - (tempoDry[n * CHANS] + tempoDry[(n - delay) * CHANS])));
        }
        Check("delay on: the output is the track plus itself half a beat earlier", worst < 1e-5, $"worst {worst:E1}");

        // ------------------------------------------------------------------ 5
        Console.WriteLine("\n[5] The tail stream: a stopped deck's delay rings out instead of being cut");
        TailChecks(tempoDry, delay);

        Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : $"\n{failures} CHECK(S) FAILED");
        return failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- expectations

    static float Ramp(long frame) => (frame + 1) / (float)(1 << 20);

    // First frame at or after a beat, counted from the downbeat.
    static long FirstFrame(long beat) => (long)Math.Ceiling((Downbeat + beat * BeatSeconds) * RATE);

    static (int Compared, int Wrong, string First) CompareHold(float[] output) {
        int compared = 0, wrong = 0;
        string first = "";
        int frames = output.Length / CHANS;

        for(int n = 0; n < frames; n++) {
            double beat = (n / (double)RATE - Downbeat) / BeatSeconds;
            long step = (long)Math.Floor(beat);
            long window = (long)Math.Floor(step / 8.0);
            int k = (int)(step - window * 8);
            long start = FirstFrame(step);
            long phase = n - start;
            long length = FirstFrame(step + 1) - start;

            // The window must have begun after playback did, so its step 0 was recorded whole.
            if(FirstFrame(window * 8) < 0 || phase < Margin || phase > length - Margin) continue;

            float expected = k == 0 ? Ramp(n) : Ramp(FirstFrame(window * 8) + phase);
            compared++;
            if(output[n * CHANS] != expected || output[n * CHANS + 1] != -expected) {
                if(wrong++ == 0) first = $"frame {n} (step {k}, phase {phase}): {output[n * CHANS] * (1 << 20) - 1:F0} not {expected * (1 << 20) - 1:F0}";
            }
        }

        return (compared, wrong, first);
    }

    // ---------------------------------------------------------------- tail

    // Plays the deck through a delay for two seconds, "pauses" it as the Player does - stops pulling
    // the tempo stream and calls StartTail - and then pulls the tail stream instead, as the tail
    // splitters would. With no feedback the tail is exactly the last half beat the deck played,
    // once, and then nothing.
    static void TailChecks(float[] tempoDry, int delay) {
        const int Played = RATE * 2;

        // Nothing has gone through the delay yet, so there is nothing to ring.
        {
            var (_, _, fx, cleanup) = Deck();
            fx.Delay.Enabled = true;
            Check("a deck stopped before it played starts no tail", !fx.StartTail());
            cleanup();
        }

        // A flanger's line is milliseconds long: stopping with only the flanger on just stops.
        {
            var (_, tempo, fx, cleanup) = Deck();
            fx.Flanger.Enabled = true;
            Pull(tempo, RATE);
            Check("with only the flanger on, stopping starts no tail", !fx.StartTail());
            cleanup();
        }

        {
            var (_, tempo, fx, cleanup) = Deck();
            fx.Delay.Beats = 0.5;
            fx.Delay.Mix = 0.5;
            fx.Delay.Feedback = 0;
            fx.BeatSeconds = BeatSeconds;
            fx.Delay.Enabled = true;

            float[] before = Pull(fx.TailStream, 4096);
            Check("while the deck plays, the tail stream is silent", before.All(s => s == 0));

            Pull(tempo, Played);
            Check("stopping with the delay ringing starts a tail", fx.StartTail() && fx.IsTailing);

            float[] tail = Pull(fx.TailStream, delay * 3);
            double worst = 0;
            for(int n = 0; n < delay - 64; n++) {
                worst = Math.Max(worst, Math.Abs(tail[n * CHANS] - tempoDry[(Played + n - delay) * CHANS]));
            }
            Check("the tail is the echo of the last half beat played, sample for sample", worst < 1e-5, $"worst {worst:E1}");

            int loud = 0;
            for(int n = delay + 64; n < tail.Length / CHANS; n++) if(tail[n * CHANS] != 0) loud++;
            Check("and after it, with no feedback, silence", loud == 0, $"{loud} frames not silent");

            Check("the tail reports itself finished once it has died away", !fx.IsTailing && fx.ConsumeTailFinished() && !fx.ConsumeTailFinished());
            cleanup();
        }

        // The tone from here on: the ramp is nearly DC, which the delay's feedback high-pass removes,
        // and its channels cancel in the reverb's mono send.
        {
            var (_, tempo, fx, cleanup) = Deck(tone);
            fx.Delay.Beats = 0.5;
            fx.Delay.Mix = 0.5;
            fx.Delay.Feedback = 0.7;
            fx.BeatSeconds = BeatSeconds;
            fx.Delay.Enabled = true;

            Pull(tempo, Played);
            fx.StartTail();

            // Repeats one, two and three are each the last one again, darker and quieter.
            float[] tail = Pull(fx.TailStream, delay * 4);
            double[] peaks = [.. Enumerable.Range(0, 4).Select(k => Peak(tail, k * delay + 64, (k + 1) * delay - 64))];
            Check("with feedback, the repeats keep coming and fade", peaks[1] > 0 && peaks[1] < peaks[0] && peaks[2] < peaks[1] && peaks[3] < peaks[2],
                  string.Join(" > ", peaks.Select(p => p.ToString("F3"))));

            // Pressing play mid-tail hands the effects back: the tail goes quiet at once and the
            // deck carries on from the same delay line.
            fx.StopTail();
            float[] after = Pull(fx.TailStream, 4096);
            Check("pressing play mid-tail silences the tail stream at once", after.All(s => s == 0) && !fx.IsTailing);
            Check("nothing is reported finished for a tail that was handed back", !fx.ConsumeTailFinished());

            float[] resumed = Pull(tempo, delay);
            double echo = Peak(resumed, 0, delay);
            Check("and the deck picks the repeats up where the tail left them", echo > 0, $"peak {echo:F3}");
            cleanup();
        }

        {
            var (_, tempo, fx, cleanup) = Deck(tone);
            fx.Reverb.Size = 0.8;
            fx.Reverb.Mix = 0.5;
            fx.Reverb.Enabled = true;

            Pull(tempo, Played);
            Check("stopping with the reverb on starts a tail", fx.StartTail());

            float[] tail = Pull(fx.TailStream, RATE / 2);
            Check("the reverb tail is audible after the stop", Peak(tail, 0, RATE / 10) > 1e-3, $"peak {Peak(tail, 0, RATE / 10):E1}");

            // It has to end by itself; a reverb on silence decays to nothing.
            int pulled = 0;
            while(fx.IsTailing && pulled < RATE * 60) {
                Pull(fx.TailStream, 4096);
                pulled += 4096;
            }
            Check("and dies away by itself", !fx.IsTailing && fx.ConsumeTailFinished(), $"after {pulled / (double)RATE:F1}s");
            cleanup();
        }
    }

    static double Peak(float[] data, int fromFrame, int toFrame) {
        double peak = 0;
        for(int n = Math.Max(0, fromFrame); n < Math.Min(toFrame, data.Length / CHANS); n++) peak = Math.Max(peak, Math.Abs(data[n * CHANS]));
        return peak;
    }

    static float[] Pull(int handle, int frames) {
        float[] buf = new float[frames * CHANS];
        int got = 0;
        while(got < buf.Length) {
            float[] block = new float[Math.Min(4096 * CHANS, buf.Length - got)];
            int n = Bass.BASS_ChannelGetData(handle, block, block.Length * sizeof(float));
            if(n <= 0) break;
            Array.Copy(block, 0, buf, got, n / sizeof(float));
            got += n / sizeof(float);
        }
        return buf;
    }

    // A deck's chain as Player.CreateStreams builds it, effects attached, nothing pulled yet.
    static (ScratchEngine Engine, int Tempo, DeckEffects Fx, Action Cleanup) Deck(string? file = null) {
        int source = Bass.BASS_StreamCreateFile(file ?? ramp, 0, 0, BASSFlag.BASS_STREAM_DECODE
                                                    | BASSFlag.BASS_SAMPLE_FLOAT
                                                    | BASSFlag.BASS_STREAM_PRESCAN);
        ScratchEngine engine = new(source, RATE, CHANS, new Loop());
        int tempo = BassFx.BASS_FX_TempoCreate(engine.StreamHandle, BASSFlag.BASS_STREAM_DECODE | BASSFlag.BASS_FX_TEMPO_ALGO_SHANNON);
        Bass.BASS_ChannelSetAttribute(tempo, BASSAttribute.BASS_ATTRIB_TEMPO, 0f);

        DeckEffects fx = new();
        fx.Attach(tempo, engine.StreamHandle, engine, () => grid, RATE, CHANS);

        return (engine, tempo, fx, () => {
            fx.Detach();
            Bass.BASS_StreamFree(tempo);
            engine.Dispose();
            Bass.BASS_StreamFree(source);
        });
    }

    // ---------------------------------------------------------------- rendering

    // Plays `seconds` of the ramp through a fresh engine, with a deck's effects attached as
    // Player.CreateStreams attaches them when `setup` is given, pulled from the engine's own stream
    // or from a tempo stream on top of it.
    static float[] Run(Action<DeckEffects>? setup, int[] blocks, double seconds,
                       Action<ScratchEngine, long>? during = null, bool tempo = false) {
        int source = Bass.BASS_StreamCreateFile(ramp, 0, 0, BASSFlag.BASS_STREAM_DECODE
                                                    | BASSFlag.BASS_SAMPLE_FLOAT
                                                    | BASSFlag.BASS_STREAM_PRESCAN);
        ScratchEngine engine = new(source, RATE, CHANS, new Loop());
        int handle = engine.StreamHandle;
        if(tempo) {
            handle = BassFx.BASS_FX_TempoCreate(engine.StreamHandle, BASSFlag.BASS_STREAM_DECODE | BASSFlag.BASS_FX_TEMPO_ALGO_SHANNON);
            Bass.BASS_ChannelSetAttribute(handle, BASSAttribute.BASS_ATTRIB_TEMPO, 0f);
        }

        DeckEffects fx = new();
        if(setup != null) {
            fx.Attach(tempo ? handle : 0, engine.StreamHandle, engine, () => grid, RATE, CHANS);
            setup(fx);
        }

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

        fx.Detach();
        if(handle != engine.StreamHandle) Bass.BASS_StreamFree(handle);
        engine.Dispose();
        Bass.BASS_StreamFree(source);
        GC.KeepAlive(fx);

        return all[..(int)(got * CHANS)];
    }

    // 32-bit float stereo, 440Hz at half scale, the same on both channels.
    static void WriteTone(string path) {
        int frames = RATE * SECONDS;
        int data = frames * CHANS * 4;
        using BinaryWriter w = new(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + data);
        w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)3); w.Write((short)CHANS);
        w.Write(RATE); w.Write(RATE * CHANS * 4); w.Write((short)(CHANS * 4)); w.Write((short)32);
        w.Write("data"u8); w.Write(data);
        for(int f = 0; f < frames; f++) {
            float v = (float)(0.5 * Math.Sin(2 * Math.PI * 440 * f / RATE));
            w.Write(v);
            w.Write(v);
        }
    }

    // 32-bit float stereo; each frame holds its own number, right channel negated.
    static void WriteRamp(string path) {
        int frames = RATE * SECONDS;
        int data = frames * CHANS * 4;
        using BinaryWriter w = new(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + data);
        w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)3); w.Write((short)CHANS);
        w.Write(RATE); w.Write(RATE * CHANS * 4); w.Write((short)(CHANS * 4)); w.Write((short)32);
        w.Write("data"u8); w.Write(data);
        for(int f = 0; f < frames; f++) {
            w.Write(Ramp(f));
            w.Write(-Ramp(f));
        }
    }
}

// DeckEffects reports a failing effect through the app's logger; this stands in for it.
internal static class Program {
    public static readonly ConsoleLogger Logger = new();

    internal sealed class ConsoleLogger {
        public void LogError(string message) => Console.Error.WriteLine(message);
    }
}
