using System.Diagnostics;
using Diyokee;

// Correctness harness for the deck effects in Classes/Fx. Run by hand, not part of Diyokee.sln:
//
//     dotnet run --project tools/fxtest/fxtest.csproj
//
// It compiles the real effect sources, so it cannot drift from what ships. The effects carry no
// BASS - DeckEffects.cs is the only file that does, and it is left out - so this drives them with
// synthesised audio and needs no audio device.
//
// The chopper checks use a ramp as the input: every frame holds its own frame number (negated on
// the right channel). That turns "which slice is playing here, and from which pass" into an exact
// comparison instead of a judgement about how something sounds - if the wrong slice, the wrong
// pass or the wrong offset into it comes out, the number is wrong.

internal static class FxTest {
    const int SR = 48000;
    const int CH = 2;
    const double BPM = 120;
    const int Beat = SR * 60 / (int)BPM;            // 24000 frames
    const int Window = Beat * Chopper.Steps;        // one window at one-beat steps
    const int Block = 1024;                          // what BASS typically hands a DSP
    const int Segment = 256;                         // what DeckEffects slices a block into
    const int Settle = 200;                          // frames past a step boundary clear of its crossfade

    static int failures;
    static int checks;

    static void Main() {
        Console.WriteLine("Deck effects harness\n");

        ChopperPassThrough();
        ChopperSlices();
        ChopperMute();
        ChopperClicks();
        ChopperCoasting();
        ChopperMisc();
        DelayChecks();
        ReverbChecks();
        FlangerChecks();
        Allocation();
        Throughput();

        Console.WriteLine(failures == 0
            ? $"\nAll {checks} checks passed."
            : $"\n{failures} of {checks} CHECK(S) FAILED.");
        Environment.Exit(failures == 0 ? 0 : 1);
    }

    static void Check(bool ok, string what) {
        checks++;
        if(!ok) failures++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
    }

    // ------------------------------------------------------------------ signals

    static float[] Ramp(int frames) {
        float[] data = new float[frames * CH];
        for(int n = 0; n < frames; n++) {
            data[n * CH] = n + 1;
            data[n * CH + 1] = -(n + 1);
        }
        return data;
    }

    static float[] Sine(int frames, double hz, double amplitude = 0.8, int channels = CH) {
        float[] data = new float[frames * channels];
        for(int n = 0; n < frames; n++) {
            float v = (float)(amplitude * Math.Sin(2 * Math.PI * hz * n / SR));
            for(int c = 0; c < channels; c++) data[n * channels + c] = v;
        }
        return data;
    }

    static float[] Noise(int frames, double amplitude, int seed = 1, int channels = CH) {
        Random rng = new(seed);
        float[] data = new float[frames * channels];
        for(int i = 0; i < data.Length; i++) data[i] = (float)((rng.NextDouble() * 2 - 1) * amplitude);
        return data;
    }

    static float[] Impulse(int frames, int at, float value = 1f) {
        float[] data = new float[frames * CH];
        data[at * CH] = value;
        data[at * CH + 1] = value;
        return data;
    }

    // Value of the ramp input at a frame.
    static float At(int frame) => frame + 1;

    // ------------------------------------------------------------------ chopper driver

    // The beat at a frame. Offset by half a frame so no frame sits exactly on a step boundary -
    // which frame owns a boundary would otherwise come down to rounding, and the expected values
    // below assume step k starts on frame k * Beat.
    static double BeatOf(long frame) => (frame + 0.5) / Beat;

    // Feeds `data` through the chopper the way DeckEffects does: in blocks, each cut into
    // segments with the beat known at both ends. `unknown` marks frames whose beat position is
    // not readable (a loop wrap, a scratch); a segment touching one gets NaN.
    static void RunChopper(Chopper chopper, float[] data, long firstFrame = 0, (long From, long To)? unknown = null,
                           Action<long>? beforeBlock = null) {
        int frames = data.Length / CH;
        float[] block = new float[Block * CH];

        for(int start = 0; start < frames; start += Block) {
            int count = Math.Min(Block, frames - start);
            beforeBlock?.Invoke(firstFrame + start);
            Array.Copy(data, start * CH, block, 0, count * CH);

            for(int seg = 0; seg < count; seg += Segment) {
                int span = Math.Min(Segment, count - seg);
                long f0 = firstFrame + start + seg;
                long f1 = f0 + span;
                bool readable = unknown == null || f1 <= unknown.Value.From || f0 >= unknown.Value.To;
                chopper.Process(block, seg, span,
                                readable ? BeatOf(f0) : double.NaN,
                                readable ? BeatOf(f1) : double.NaN);
            }

            Array.Copy(block, 0, data, start * CH, count * CH);
        }
    }

    static Chopper NewChopper(int[] pattern, bool enabled = true, double stepBeats = 1) {
        Chopper c = new();
        c.Prepare(SR, CH);
        c.StepBeats = stepBeats;
        c.Pattern = pattern;
        c.Enabled = enabled;
        return c;
    }

    // What the chopper should output at `frame` for a pattern, on the ramp input, or null where a
    // crossfade makes the value a blend (the first Settle frames of a step).
    static float? Expected(int[] pattern, int frame) {
        int window = frame / Window;
        int k = frame % Window / Beat;
        int phase = frame % Beat;
        int r = pattern[k];

        // A step that plays live is exact from its first frame only if the step before it did too;
        // otherwise its start is the crossfade out of whatever that step was playing.
        int previous = (k + Chopper.Steps - 1) % Chopper.Steps;
        bool fromLive = pattern[previous] == previous;
        if(r == k && (fromLive || phase >= Settle)) return At(frame);
        if(phase < Settle) return null;
        if(r == Chopper.Mute) return 0f;

        // An earlier slice was recorded in this pass; a later one has not played yet in this pass,
        // so it comes from the one before.
        int sourceWindow = r < k ? window : window - 1;
        if(sourceWindow < 0) return At(frame);       // nothing recorded yet: falls back to the track
        return At(sourceWindow * Window + r * Beat + phase);
    }

    // Compares a chopper's ramp output with Expected over a range of frames.
    static (int Compared, int Wrong, string First) CompareRamp(float[] output, int[] pattern, int from, int to) {
        int compared = 0, wrong = 0;
        string first = "";
        for(int n = from; n < to; n++) {
            float? expected = Expected(pattern, n);
            if(expected == null) continue;
            compared++;
            float l = output[n * CH], r = output[n * CH + 1];
            if(l != expected.Value || r != -expected.Value) {
                if(wrong++ == 0) first = $"frame {n} (step {n % Window / Beat}, phase {n % Beat}): got {l}, expected {expected}";
            }
        }
        return (compared, wrong, first);
    }

    // ------------------------------------------------------------------ chopper

    static void ChopperPassThrough() {
        Console.WriteLine("Chopper: pass-through");

        float[] input = Ramp(Window * 3);
        float[] data = (float[])input.Clone();
        RunChopper(NewChopper(Chopper.Straight()), data);
        Check(data.AsSpan().SequenceEqual(input), "straight pattern, switched on: bit-exact pass-through over three windows");

        data = (float[])input.Clone();
        RunChopper(NewChopper([7, 6, 5, 4, 3, 2, 1, 0], enabled: false), data);
        Check(data.AsSpan().SequenceEqual(input), "reversed pattern, switched off: bit-exact pass-through (recording must not leak)");
    }

    static void ChopperSlices() {
        Console.WriteLine("Chopper: slices come from the right step of the right pass");

        int[][] patterns = [
            [0, 0, 0, 0, 0, 0, 0, 0],      // hold: every step replays the first
            [7, 6, 5, 4, 3, 2, 1, 0],      // reverse: the first half needs the previous pass
            [0, 0, 2, 2, 4, 4, 6, 6],      // stutter
            [1, 0, 3, 2, 5, 4, 7, 6],      // swap: a slice one step AHEAD, so from the last pass
        ];
        string[] names = ["hold", "reverse", "stutter", "swap"];

        for(int i = 0; i < patterns.Length; i++) {
            float[] data = Ramp(Window * 3);
            RunChopper(NewChopper(patterns[i]), data);
            var (compared, wrong, first) = CompareRamp(data, patterns[i], Window, Window * 3);
            Check(wrong == 0 && compared > Window, $"{names[i]}: {compared} frames in passes 2-3 match exactly{(wrong > 0 ? $" - {wrong} wrong, first {first}" : "")}");
        }

        // Switched on halfway through a window: what it plays must already come from the passes
        // recorded while it was off.
        {
            int[] pattern = [7, 6, 5, 4, 3, 2, 1, 0];
            Chopper chopper = NewChopper(pattern, enabled: false);
            float[] data = Ramp(Window * 3);
            RunChopper(chopper, data, beforeBlock: f => {
                if(f >= Window + Window / 2) chopper.Enabled = true;
            });
            int from = Window * 2;    // well clear of the switch-on ramp
            var (compared, wrong, first) = CompareRamp(data, pattern, from, Window * 3);
            Check(wrong == 0 && compared > 0, $"switched on mid-window: the next pass plays slices recorded while it was off{(wrong > 0 ? $" - first wrong {first}" : "")}");
        }

        // Half-beat steps: windows are 4 beats, slices half a beat.
        {
            Chopper chopper = NewChopper([0, 0, 0, 0, 0, 0, 0, 0], stepBeats: 0.5);
            float[] data = Ramp(Window * 2);
            RunChopper(chopper, data);
            int half = Beat / 2, window = half * 8, wrong = 0, compared = 0;
            for(int n = window; n < window * 3 && n < data.Length / CH; n++) {
                int phase = n % half;
                if(phase < Settle) continue;
                compared++;
                float expected = At(n / window * window + phase);
                if(data[n * CH] != expected) wrong++;
            }
            Check(wrong == 0 && compared > 0, $"half-beat steps: {compared} frames replay the window's first half-beat exactly");
        }
    }

    static void ChopperMute() {
        Console.WriteLine("Chopper: muted steps");

        int[] pattern = [0, -1, 2, -1, 4, -1, 6, -1];
        float[] data = Ramp(Window * 2);
        RunChopper(NewChopper(pattern), data);
        var (compared, wrong, first) = CompareRamp(data, pattern, 0, Window * 2);
        Check(wrong == 0 && compared > Window, $"gate: odd steps silent, even steps untouched{(wrong > 0 ? $" - first wrong {first}" : "")}");

        // Every step muted, sine in: nothing of the track gets through once the fades are done.
        float[] sine = Sine(Window, 440);
        RunChopper(NewChopper([-1, -1, -1, -1, -1, -1, -1, -1]), sine);
        float leak = 0;
        // From past the 10ms switch-on ramp, which starts from the track.
        for(int n = SR / 50; n < Window; n++) if(n % Beat >= Settle) leak = Math.Max(leak, Math.Abs(sine[n * CH]));
        Check(leak == 0, $"all muted: silence away from the fades (peak {leak})");
    }

    static void ChopperClicks() {
        Console.WriteLine("Chopper: no clicks at slice boundaries");

        // A 233.3Hz sine at 0.8 moves at most 0.025 a sample, and does not fit a whole number of cycles
        // into a beat - 220Hz does, at 120 BPM, which made every cut phase-continuous and this check
        // pass with no crossfade at all. Cutting between two unrelated points of
        // it can jump by 1.6; a crossfade over the fade length keeps a step to a few hundredths.
        const float Limit = 0.12f;

        (string Name, int[] Pattern)[] cases = [
            ("stutter", [0, 0, 2, 2, 4, 4, 6, 6]),
            ("reverse", [7, 6, 5, 4, 3, 2, 1, 0]),
            ("gate", [0, -1, 2, -1, 4, -1, 6, -1]),
            ("hold", [0, 0, 0, 0, 0, 0, 0, 0]),
        ];

        foreach(var (name, pattern) in cases) {
            float[] data = Sine(Window * 3, 233.3);
            RunChopper(NewChopper(pattern), data);
            var (worst, at) = MaxStepAt(data, 1, data.Length / CH);
            Check(worst < Limit, $"{name}: largest sample-to-sample step {worst:F4} < {Limit}{(worst >= Limit ? $" at {Where(at)}" : "")}");
        }

        // A pattern edited mid-step, the way a click on the grid lands.
        {
            Chopper chopper = NewChopper(Chopper.Straight());
            float[] data = Sine(Window * 2, 233.3);
            RunChopper(chopper, data, beforeBlock: f => {
                if(f >= Window + 3 * Beat + 7000) chopper.Pattern = [0, 0, 0, 0, 0, 0, 0, 0];
                if(f >= Window + 5 * Beat + 3000) chopper.Pattern = [0, -1, 0, -1, 0, -1, 0, -1];
            });
            float worst = MaxStep(data, 1, data.Length / CH);
            Check(worst < Limit, $"pattern edited mid-step: largest step {worst:F4} < {Limit}");
        }

        // Switched on and off mid-step.
        {
            Chopper chopper = NewChopper([0, 0, 0, 0, 0, 0, 0, 0], enabled: false);
            float[] data = Sine(Window * 2, 233.3);
            RunChopper(chopper, data, beforeBlock: f => {
                chopper.Enabled = f >= Window + 2 * Beat + 9000 && f < Window + 6 * Beat + 4000;
            });
            float worst = MaxStep(data, 1, data.Length / CH);
            Check(worst < Limit, $"switched on and off mid-step: largest step {worst:F4} < {Limit}");
        }
    }

    static float MaxStep(float[] data, int from, int to) => MaxStepAt(data, from, to).Step;

    static (float Step, int Frame) MaxStepAt(float[] data, int from, int to) {
        float worst = 0;
        int at = -1;
        for(int n = Math.Max(1, from); n < to; n++) {
            for(int c = 0; c < CH; c++) {
                float step = Math.Abs(data[n * CH + c] - data[(n - 1) * CH + c]);
                if(step > worst) {
                    worst = step;
                    at = n;
                }
            }
        }
        return (worst, at);
    }

    static string Where(int frame) => $"frame {frame}: pass {frame / Window + 1}, step {frame % Window / Beat}, phase {frame % Beat}";

    static void ChopperCoasting() {
        Console.WriteLine("Chopper: unreadable stretches");

        // A short unreadable stretch - what a loop wrap inside a block looks like - is bridged: the
        // pattern carries straight on through it, sample for sample.
        {
            int[] pattern = [0, 0, 0, 0, 0, 0, 0, 0];
            long from = Window + 3 * Beat + 5000;
            float[] data = Ramp(Window * 2);
            RunChopper(NewChopper(pattern), data, unknown: (from, from + 300));
            var (compared, wrong, first) = CompareRamp(data, pattern, Window + 3 * Beat, Window + 4 * Beat);
            Check(wrong == 0 && compared > 0, $"300 unreadable frames mid-step: the slice plays on through them exactly{(wrong > 0 ? $" - first wrong {first}" : "")}");
        }

        // A long one - a scratch - takes the chopper out of the way, and it comes back afterwards.
        {
            int[] pattern = [0, 0, 0, 0, 0, 0, 0, 0];
            long from = Window + 2 * Beat;
            long to = Window + 4 * Beat;
            float[] input = Ramp(Window * 3);
            float[] data = (float[])input.Clone();
            Chopper chopper = NewChopper(pattern);
            RunChopper(chopper, data, unknown: (from, to));

            int coast = (int)(0.05 * SR) + Block;
            bool bypassed = true;
            for(long n = from + coast; n < to; n++) if(data[n * CH] != input[n * CH]) bypassed = false;
            Check(bypassed, "a long unreadable stretch: the track passes untouched once the coast runs out");

            var (compared, wrong, _) = CompareRamp(data, pattern, Window * 2 + Beat, Window * 3);
            Check(wrong == 0 && compared > 0, "and the pattern is back on the next pass");
        }
    }

    static void ChopperMisc() {
        Console.WriteLine("Chopper: housekeeping");

        int[] n = Chopper.Normalise([9, -5, 3, -1]);
        Check(n.SequenceEqual([0, 1, 3, -1, 4, 5, 6, 7]), $"Normalise keeps valid entries and straightens the rest ({string.Join(",", n)})");
        Check(Chopper.Normalise(null).SequenceEqual(Chopper.Straight()), "Normalise(null) is straight");

        Chopper chopper = NewChopper([0, 0, 0, 0, 0, 0, 0, 0]);
        int seen = -2;
        float[] data = Ramp(Window);
        RunChopper(chopper, data, beforeBlock: f => {
            if(f >= 5 * Beat + Beat / 2 && seen == -2) seen = chopper.CurrentStep;
        });
        Check(seen == 5, $"CurrentStep reports the step being played (got {seen} in step 5)");

        chopper.Enabled = false;
        RunChopper(chopper, Ramp(Block), Window);
        Check(chopper.CurrentStep == -1, "CurrentStep is -1 while switched off");

        // Changing the step length throws away what was recorded at the old one: the replayed
        // slice must not be a stretch of whole-beat audio cut at the new length.
        chopper = NewChopper([0, 0, 0, 0, 0, 0, 0, 0]);
        data = Ramp(Window * 2);
        RunChopper(chopper, data, beforeBlock: f => {
            if(f >= Window + Beat / 2 && chopper.StepBeats == 1) chopper.StepBeats = 0.5;
        });
        Check(data.All(float.IsFinite), "changing the step length mid-run is safe");
    }

    // ------------------------------------------------------------------ delay

    static void RunEffect(Action<float[], int> process, float[] data, int channels = CH, Action<int>? beforeBlock = null) {
        int frames = data.Length / channels;
        float[] block = new float[Block * channels];
        for(int start = 0; start < frames; start += Block) {
            int count = Math.Min(Block, frames - start);
            beforeBlock?.Invoke(start);
            Array.Copy(data, start * channels, block, 0, count * channels);
            process(block, count);
            Array.Copy(block, 0, data, start * channels, count * channels);
        }
    }

    static double Energy(float[] data, int from, int to, int channel = 0, int channels = CH) {
        double e = 0;
        for(int n = Math.Max(0, from); n < to && n < data.Length / channels; n++) e += data[n * channels + channel] * (double)data[n * channels + channel];
        return e;
    }

    static float Peak(float[] data) => data.Length == 0 ? 0 : data.Max(Math.Abs);

    static (int Frame, float Value) PeakIn(float[] data, int from, int to) {
        int best = from;
        for(int n = from; n < to; n++) if(Math.Abs(data[n * CH]) > Math.Abs(data[best * CH])) best = n;
        return (best, data[best * CH]);
    }

    static Delay NewDelay(double mix = 0.5, double feedback = 0) {
        Delay d = new();
        d.Prepare(SR, CH);
        d.Beats = 0.5;
        d.BeatSeconds = 0.5;
        d.Mix = mix;
        d.Feedback = feedback;
        d.Enabled = true;
        return d;
    }

    static void DelayChecks() {
        Console.WriteLine("Delay");

        {
            Delay d = NewDelay();
            d.Enabled = false;
            float[] input = Noise(SR, 0.5);
            float[] data = (float[])input.Clone();
            RunEffect(d.Process, data);
            Check(data.AsSpan().SequenceEqual(input) && !d.IsActive, "switched off from the start: bit-exact pass-through, idle");
        }

        // Half a beat at 120 BPM is 0.25s.
        int echo = SR / 4;
        {
            Delay d = NewDelay();
            float[] data = Impulse(SR, 2000);
            RunEffect(d.Process, data);
            var (frame, value) = PeakIn(data, 2000 + echo / 2, 2000 + echo * 3 / 2);
            Check(data[2000 * CH] == 1f, "the dry hit is untouched at MIX 0.5");
            Check(frame == 2000 + echo && Math.Abs(value - 1) < 0.01, $"the echo lands half a beat later (frame {frame - 2000}, expected {echo}) at full level ({value:F3})");
            var (_, second) = PeakIn(data, 2000 + echo * 3 / 2, data.Length / CH);
            Check(Math.Abs(second) < 1e-6, $"no feedback, no second repeat ({second:E1})");
        }

        {
            Delay d = NewDelay(feedback: 1);
            float[] data = Impulse(SR * 2, 2000);
            RunEffect(d.Process, data);
            double e1 = Energy(data, 2000 + echo - 200, 2000 + echo + 200);
            double e2 = Energy(data, 2000 + 2 * echo - 200, 2000 + 2 * echo + 200);
            double e3 = Energy(data, 2000 + 3 * echo - 200, 2000 + 3 * echo + 200);
            Check(e2 > 0 && e2 < e1 && e3 < e2, $"with feedback the repeats come back, each quieter (energy {e1:F3} > {e2:F3} > {e3:F3})");
        }

        {
            Delay d = NewDelay(mix: 1, feedback: 1);
            float[] data = Noise(SR * 30, 1.0);
            RunEffect(d.Process, data);
            float peak = Peak(data);
            Check(data.All(float.IsFinite) && peak < 12, $"full feedback over 30s of full-scale noise stays bounded (peak {peak:F2})");
        }

        // Echo out: the repeat already in the line is heard after the delay is switched off.
        {
            Delay d = NewDelay(feedback: 0.6);
            float[] data = Impulse(SR * 12, 2000);
            RunEffect(d.Process, data, beforeBlock: f => {
                if(f > 4000) d.Enabled = false;
            });
            var (frame, value) = PeakIn(data, 2000 + echo / 2, 2000 + echo * 3 / 2);
            Check(frame == 2000 + echo && value > 0.9, $"switched off before the echo: the echo still rings out ({value:F3})");
            Check(!d.IsActive, "and once the repeats have died away the delay goes idle");

            float[] input = Noise(Block * 4, 0.5, seed: 3);
            float[] after = (float[])input.Clone();
            RunEffect(d.Process, after);
            Check(after.AsSpan().SequenceEqual(input), "idle: bit-exact pass-through again");
        }

        // Tempo change while echoing: the read point glides rather than jumps.
        {
            Delay d = NewDelay(mix: 0.7, feedback: 0.5);
            float[] data = Sine(SR * 3, 220, 0.5);
            RunEffect(d.Process, data, beforeBlock: f => {
                if(f > SR) d.BeatSeconds = 0.45;
                if(f > 2 * SR) d.Beats = 0.75;
            });
            float worst = MaxStep(data, SR / 2, data.Length / CH);
            Check(worst < 0.1f, $"tempo and beat value changed mid-echo: no click (largest step {worst:F4})");
        }
    }

    // ------------------------------------------------------------------ reverb

    static Reverb NewReverb(double size = 0.6, double tone = 0.5, double mix = 0.5, int channels = CH) {
        Reverb r = new();
        r.Prepare(SR, channels);
        r.Size = size;
        r.Tone = tone;
        r.Mix = mix;
        r.Enabled = true;
        return r;
    }

    static void ReverbChecks() {
        Console.WriteLine("Reverb");

        {
            Reverb r = NewReverb();
            r.Enabled = false;
            float[] input = Noise(SR, 0.5);
            float[] data = (float[])input.Clone();
            RunEffect(r.Process, data);
            Check(data.AsSpan().SequenceEqual(input) && !r.IsActive, "switched off from the start: bit-exact pass-through, idle");
        }

        {
            Reverb r = NewReverb();
            float[] data = Impulse(SR * 3, 2000);
            RunEffect(r.Process, data);
            double early = Energy(data, 2000 + SR / 20, 2000 + SR / 2);
            double late = Energy(data, 2000 + SR, 2000 + SR * 3 / 2);
            Check(data.All(float.IsFinite) && early > 1e-4 && late < early, $"an impulse leaves a tail that decays (energy {early:E2} then {late:E2})");

            double left = Energy(data, 2000 + SR / 20, 2000 + SR / 2, 0);
            double right = Energy(data, 2000 + SR / 20, 2000 + SR / 2, 1);
            double sum = 0;
            for(int n = 2000 + SR / 20; n < 2000 + SR / 2; n++) sum += (data[n * CH] - data[n * CH + 1]) * (double)(data[n * CH] - data[n * CH + 1]);
            Check(sum > 0.1 * (left + right) / 2, "the tail is stereo: the two sides differ");
        }

        // The send is high-passed: the kick should not reverberate.
        {
            Reverb low = NewReverb(mix: 1);
            float[] l = Sine(SR, 40, 0.5);
            RunEffect(low.Process, l);
            Reverb high = NewReverb(mix: 1);
            float[] h = Sine(SR, 2000, 0.5);
            RunEffect(high.Process, h);
            double el = Energy(l, SR / 2, SR), eh = Energy(h, SR / 2, SR);
            Check(el < 0.25 * eh, $"40Hz is reverberated far less than 2kHz (energy ratio {el / eh:F3})");
        }

        {
            Reverb r = NewReverb(size: 1, tone: 1, mix: 1);
            float[] data = Noise(SR * 30, 1.0);
            RunEffect(r.Process, data);
            float peak = Peak(data);
            Check(data.All(float.IsFinite) && peak < 20, $"largest size, brightest tone, 30s of full-scale noise stays bounded (peak {peak:F2})");
        }

        {
            Reverb r = NewReverb();
            float[] data = Noise(SR * 12, 0.5);
            for(int i = SR * CH; i < data.Length; i++) data[i] = 0;    // one second of noise, then silence
            RunEffect(r.Process, data, beforeBlock: f => {
                if(f >= SR) r.Enabled = false;
            });
            double tail = Energy(data, SR, SR + SR / 4);
            Check(tail > 1e-3, $"switched off: the tail rings on into the silence (energy {tail:E2})");
            Check(!r.IsActive, "and goes idle once it has died away");
        }

        {
            Reverb r = NewReverb(channels: 1);
            float[] data = Impulse(SR, 0);
            float[] mono = new float[SR];
            mono[1000] = 1;
            RunEffect(r.Process, mono, channels: 1);
            Check(mono.All(float.IsFinite) && Energy(mono, 2000, SR, 0, 1) > 1e-4, "a mono stream gets a tail too");
        }
    }

    // ------------------------------------------------------------------ flanger

    static Flanger NewFlanger(double mix = 1, double resonance = 0) {
        Flanger f = new();
        f.Prepare(SR, CH);
        f.Beats = 2;
        f.BeatSeconds = 0.5;
        f.Mix = mix;
        f.Resonance = resonance;
        f.Enabled = true;
        return f;
    }

    static void FlangerChecks() {
        Console.WriteLine("Flanger");

        {
            Flanger f = NewFlanger();
            f.Enabled = false;
            float[] input = Noise(SR, 0.5);
            float[] data = (float[])input.Clone();
            RunEffect(f.Process, data);
            Check(data.AsSpan().SequenceEqual(input) && !f.IsActive, "switched off from the start: bit-exact pass-through, idle");
        }

        // A constant level is unchanged whatever the delay is - the mix gains add up to one.
        {
            Flanger f = NewFlanger();
            float[] data = new float[SR / 2 * CH];
            Array.Fill(data, 0.5f);
            RunEffect(f.Process, data);
            float worst = 0;
            for(int n = SR / 10; n < SR / 2; n++) worst = Math.Max(worst, Math.Abs(data[n * CH] - 0.5f));
            Check(worst < 1e-4, $"a steady level comes through at the same level (off by {worst:E1})");
        }

        // The notches move: a 2kHz tone is cut and let through in turn as the sweep passes. One
        // sweep is 2 beats, a second.
        {
            Flanger f = NewFlanger();
            float[] data = Sine(SR, 2000, 0.5);
            RunEffect(f.Process, data);
            double quietest = double.MaxValue, loudest = 0;
            for(int w = SR / 10; w + 480 < SR; w += 480) {
                double e = Energy(data, w, w + 480);
                quietest = Math.Min(quietest, e);
                loudest = Math.Max(loudest, e);
            }
            Check(loudest > 4 * quietest, $"the sweep moves a notch across a 2kHz tone (loudest/quietest {loudest / quietest:F1})");
        }

        {
            Flanger f = NewFlanger(resonance: 1);
            float[] data = Noise(SR * 30, 1.0);
            RunEffect(f.Process, data);
            float peak = Peak(data);
            Check(data.All(float.IsFinite) && peak < 10, $"full resonance over 30s of full-scale noise stays bounded (peak {peak:F2})");
        }

        {
            Flanger f = NewFlanger(resonance: 0.5);
            float[] data = Sine(SR, 300, 0.5);
            RunEffect(f.Process, data, beforeBlock: n => {
                if(n >= SR / 4) f.Enabled = false;
            });
            float worst = MaxStep(data, 1, SR);
            Check(!f.IsActive, "switched off: idle once faded out");
            Check(worst < 0.1f, $"and the fade out does not click (largest step {worst:F4})");
        }
    }

    // ------------------------------------------------------------------ audio-thread hygiene

    // The effects run on BASS's mixing thread. Allocating there invites a GC pause in the middle of
    // a buffer, which is a dropout - so steady-state processing must allocate nothing at all.
    static void Allocation() {
        Console.WriteLine("Audio thread");

        float[] block = Noise(Block, 0.5);
        Reverb reverb = NewReverb();
        Delay delay = NewDelay(feedback: 0.5);
        Flanger flanger = NewFlanger(resonance: 0.5);
        Chopper chopper = NewChopper([0, 0, 2, 2, 4, 4, 6, 6]);

        void Pass(long frame) {
            flanger.Process(block, Block);
            delay.Process(block, Block);
            reverb.Process(block, Block);
            for(int seg = 0; seg < Block; seg += Segment) chopper.Process(block, seg, Segment, BeatOf(frame + seg), BeatOf(frame + seg + Segment));
        }

        long frame = 0;
        for(int i = 0; i < 50; i++, frame += Block) Pass(frame);         // warm up: JIT, first-use paths

        long before = GC.GetAllocatedBytesForCurrentThread();
        for(int i = 0; i < 2000; i++, frame += Block) Pass(frame);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated == 0, $"steady-state processing allocates nothing ({allocated} bytes over 2000 blocks)");
    }

    static void Throughput() {
        Console.WriteLine("Throughput");

        Reverb reverb = NewReverb();
        Delay delay = NewDelay(feedback: 0.5);
        Flanger flanger = NewFlanger(resonance: 0.5);
        Chopper chopper = NewChopper([0, 0, 2, 2, 4, 4, 6, 6]);

        int seconds = 60;
        float[] block = Noise(Block, 0.5);
        long frames = (long)seconds * SR;
        Stopwatch sw = Stopwatch.StartNew();
        for(long f = 0; f < frames; f += Block) {
            flanger.Process(block, Block);
            delay.Process(block, Block);
            reverb.Process(block, Block);
            for(int seg = 0; seg < Block; seg += Segment) chopper.Process(block, seg, Segment, BeatOf(f + seg), BeatOf(f + seg + Segment));
        }
        sw.Stop();

        double realtime = seconds / sw.Elapsed.TotalSeconds;
        Check(realtime > 20, $"all four on, stereo 48kHz: {realtime:F0}x real time (one deck; needs to be comfortably above 1)");
    }
}
