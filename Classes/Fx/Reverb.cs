namespace Diyokee;

// A Schroeder-Moorer reverb in the Freeverb arrangement: eight damped comb filters in parallel per
// side, then four allpass diffusers in series. The two sides use slightly different delay lengths
// (StereoSpread), which is what turns a mono send into a wide stereo tail.
//
// The send is high-passed before it reaches the combs, at 12dB an octave. A DJ reverb that
// reverberates the kick drum turns the low end of the whole mix to mud, so the bass is left dry -
// it is what the effects on DJ mixers do too. A single one-pole was tried first and let a 40Hz kick
// through at over a third of the level of the mids, once the combs' damping had taken the top off
// those (tools/fxtest).
//
// Like the delay, switching it off closes the send and lets the tail decay naturally.
public sealed class Reverb {
    // Freeverb's tunings, in samples at 44.1kHz, scaled to the stream's rate in State.
    private static readonly int[] CombTuning = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    private static readonly int[] AllpassTuning = [556, 441, 341, 225];
    private const int StereoSpread = 23;

    private const float InputGain = 0.015f;
    private const float WetScale = 3f;
    private const float AllpassFeedback = 0.5f;
    private const double SendHighPassHz = 200;

    // How long the output has to stay below silence before the tail counts as finished. Longer
    // than the longest comb, so a tail is not judged by a single quiet pass through one of them.
    private const double QuietSeconds = 0.1;

    private volatile bool enabled;
    private double size = 0.6;
    private double tone = 0.5;
    private double mix = 0.35;

    public bool Enabled {
        get => enabled;
        set => enabled = value;
    }

    // 0..1: how long the tail is.
    public double Size {
        get => Volatile.Read(ref size);
        set => Volatile.Write(ref size, Math.Clamp(value, 0, 1));
    }

    // 0..1: dark to bright. Sets how much the combs damp the highs on every pass.
    public double Tone {
        get => Volatile.Read(ref tone);
        set => Volatile.Write(ref tone, Math.Clamp(value, 0, 1));
    }

    public double Mix {
        get => Volatile.Read(ref mix);
        set => Volatile.Write(ref mix, Math.Clamp(value, 0, 1));
    }

    public bool IsActive => enabled || (Volatile.Read(ref state)?.Tail ?? false);

    // Something is still audible in the tank, switched on or not. See Delay.IsRinging.
    public bool IsRinging {
        get {
            State? s = Volatile.Read(ref state);
            return s != null && s.QuietFrames < (long)(QuietSeconds * s.SampleRate);
        }
    }

    private sealed class State {
        public readonly int SampleRate;
        public readonly int Channels;
        public readonly int Sides;                 // 1 for a mono stream, otherwise 2
        public readonly float[][][] Combs;         // [side][comb][sample]
        public readonly int[][] CombAt;
        public readonly float[][] CombStore;       // each comb's damping filter
        public readonly float[][][] Allpasses;     // [side][allpass][sample]
        public readonly int[][] AllpassAt;
        public readonly float[] Out = new float[2];

        public float HighPass1;
        public float HighPass2;
        public float Send;
        public float DryGain = 1;
        public float WetGain;
        public long QuietFrames = long.MaxValue / 2;   // a new line has had nothing in it
        public bool Tail;

        public State(int sampleRate, int channels) {
            SampleRate = sampleRate;
            Channels = channels;
            Sides = channels == 1 ? 1 : 2;

            double scale = sampleRate / 44100.0;
            Combs = new float[Sides][][];
            CombAt = new int[Sides][];
            CombStore = new float[Sides][];
            Allpasses = new float[Sides][][];
            AllpassAt = new int[Sides][];

            for(int side = 0; side < Sides; side++) {
                int spread = side * StereoSpread;
                Combs[side] = [.. CombTuning.Select(t => new float[Math.Max(1, (int)((t + spread) * scale))])];
                CombAt[side] = new int[CombTuning.Length];
                CombStore[side] = new float[CombTuning.Length];
                Allpasses[side] = [.. AllpassTuning.Select(t => new float[Math.Max(1, (int)((t + spread) * scale))])];
                AllpassAt[side] = new int[AllpassTuning.Length];
            }
        }
    }

    private State? state;

    public void Prepare(int sampleRate, int channels) {
        Volatile.Write(ref state, new State(sampleRate <= 0 ? 44100 : sampleRate, Math.Max(1, channels)));
    }

    // ---------------------------------------------------------------- audio thread

    public void Process(float[] data, int frames) {
        State? s = Volatile.Read(ref state);
        if(s == null || frames <= 0) return;

        bool on = enabled;
        if(!on && !s.Tail) return;

        int sr = s.SampleRate;
        int ch = s.Channels;
        int sides = s.Sides;

        // Freeverb's ranges: feedback 0.7..0.98, damping up to 0.4 - opened out to 0.6 here so the
        // dark end of TONE is noticeably darker.
        float roomFeedback = (float)(0.7 + 0.28 * Size);
        float damp1 = (float)(0.05 + 0.55 * (1.0 - Tone));
        float damp2 = 1f - damp1;

        double m = Mix;
        float wetTarget = FxMath.Wet(m) * WetScale;
        float dryTarget = on ? FxMath.Dry(m) : 1f;
        float sendTarget = on ? 1f : 0f;
        float step = FxMath.RampStep(0.01, sr);
        float hpA = FxMath.OnePole(SendHighPassHz, sr);
        long quietLimit = (long)(QuietSeconds * sr);

        for(int f = 0; f < frames; f++) {
            s.Send = FxMath.Toward(s.Send, sendTarget, step);
            s.DryGain = FxMath.Toward(s.DryGain, dryTarget, step);
            s.WetGain = FxMath.Toward(s.WetGain, wetTarget, step / WetScale);

            int at = f * ch;
            float left = data[at];
            float right = ch > 1 ? data[at + 1] : left;

            float input = (left + right) * InputGain * s.Send;
            s.HighPass1 += hpA * (input - s.HighPass1);
            input -= s.HighPass1;
            s.HighPass2 += hpA * (input - s.HighPass2);
            input -= s.HighPass2;

            float loudest = 0;
            for(int side = 0; side < sides; side++) {
                float[][] combs = s.Combs[side];
                int[] combAt = s.CombAt[side];
                float[] store = s.CombStore[side];
                float o = 0;

                for(int k = 0; k < combs.Length; k++) {
                    float[] buf = combs[k];
                    int i = combAt[k];
                    float y = buf[i];
                    store[k] = y * damp2 + store[k] * damp1;
                    buf[i] = input + store[k] * roomFeedback;
                    combAt[k] = ++i >= buf.Length ? 0 : i;
                    o += y;
                }

                float[][] allpasses = s.Allpasses[side];
                int[] allpassAt = s.AllpassAt[side];
                for(int k = 0; k < allpasses.Length; k++) {
                    float[] buf = allpasses[k];
                    int i = allpassAt[k];
                    float b = buf[i];
                    buf[i] = o + b * AllpassFeedback;
                    o = b - o;
                    allpassAt[k] = ++i >= buf.Length ? 0 : i;
                }

                s.Out[side] = o;
                loudest = Math.Max(loudest, Math.Abs(o));
            }

            // Only the front pair is reverberated on a surround stream; any further channels are
            // passed through as they are.
            data[at] = left * s.DryGain + s.Out[0] * s.WetGain;
            if(ch > 1) data[at + 1] = right * s.DryGain + s.Out[sides - 1] * s.WetGain;

            if(Math.Abs(input) > FxMath.Silence) loudest = Math.Max(loudest, Math.Abs(input));
            s.QuietFrames = loudest > FxMath.Silence ? 0 : s.QuietFrames + 1;
        }

        s.Tail = on || s.Send > 0 || s.QuietFrames < quietLimit;
    }
}
