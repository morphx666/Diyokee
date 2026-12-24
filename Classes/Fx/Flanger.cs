namespace Diyokee;

// A classic flanger: the track mixed with a copy of itself delayed by a fraction of a
// millisecond to a few milliseconds, the delay swept by a slow LFO. The sweep is timed in beats, so
// a 16-beat flange takes exactly four bars to go up and come back down at whatever tempo is playing.
//
// The right channel's sweep runs a quarter of a cycle behind the left's, which is what makes the
// effect move across the stereo field rather than sitting in the middle.
//
// The LFO restarts from its lowest point every time the effect is switched on, so the sweep always
// begins from the same place - a flanger dropped in on a downbeat rises from it.
public sealed class Flanger {
    public static readonly double[] BeatChoices = [1, 2, 4, 8, 16, 32];

    private const double MinDelayMs = 0.3;
    private const double MaxDelayMs = 4.5;
    private const double RingSeconds = 0.02;
    private const double MaxFeedback = 0.85;

    private volatile bool enabled;
    private double beats = 8;
    private double resonance = 0.5;
    private double mix = 0.7;
    private double beatSeconds = 0.5;

    public bool Enabled {
        get => enabled;
        set => enabled = value;
    }

    // Length of one full sweep, up and back, in beats.
    public double Beats {
        get => Volatile.Read(ref beats);
        set => Volatile.Write(ref beats, Math.Clamp(value, 0.25, 64));
    }

    // 0..1: how much of the delayed signal is fed back, which is what makes the sweep ring.
    public double Resonance {
        get => Volatile.Read(ref resonance);
        set => Volatile.Write(ref resonance, Math.Clamp(value, 0, 1));
    }

    public double Mix {
        get => Volatile.Read(ref mix);
        set => Volatile.Write(ref mix, Math.Clamp(value, 0, 1));
    }

    public double BeatSeconds {
        get => Volatile.Read(ref beatSeconds);
        set {
            if(double.IsFinite(value) && value > 0) Volatile.Write(ref beatSeconds, Math.Clamp(value, 0.1, 3.0));
        }
    }

    public bool IsActive => enabled || (Volatile.Read(ref state)?.Amount > 0);

    private sealed class State {
        public readonly int SampleRate;
        public readonly int Channels;
        public readonly int Frames;
        public readonly float[] Ring;
        public int Write;
        public double Phase;
        public float Amount;      // the mix actually applied, ramped
        public bool WasOn;

        public State(int sampleRate, int channels) {
            SampleRate = sampleRate;
            Channels = channels;
            Frames = (int)(RingSeconds * sampleRate) + 2;
            Ring = new float[Frames * channels];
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
        if(on && !s.WasOn) s.Phase = 0;
        s.WasOn = on;
        if(!on && s.Amount <= 0) return;

        int sr = s.SampleRate;
        int ch = s.Channels;
        int ringFrames = s.Frames;
        float[] ring = s.Ring;

        double phaseStep = 1.0 / Math.Max(1.0, Beats * BeatSeconds * sr);
        float fb = (float)(Resonance * MaxFeedback);
        float target = on ? (float)Mix : 0f;
        float step = FxMath.RampStep(0.03, sr);
        double minFrames = MinDelayMs * 0.001 * sr;
        double spanFrames = (MaxDelayMs - MinDelayMs) * 0.001 * sr;

        for(int f = 0; f < frames; f++) {
            s.Amount = FxMath.Toward(s.Amount, target, step);
            float dry = 1f - 0.5f * s.Amount;
            float wet = 0.5f * s.Amount;

            int at = f * ch;
            int w = s.Write * ch;

            for(int c = 0; c < ch; c++) {
                double phase = s.Phase + (c % 2 == 1 ? 0.25 : 0.0);
                double sweep = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * phase);
                double readPos = s.Write - (minFrames + spanFrames * sweep);
                if(readPos < 0) readPos += ringFrames;

                int i0 = (int)readPos;
                if(i0 >= ringFrames) i0 -= ringFrames;
                int i1 = i0 + 1;
                if(i1 >= ringFrames) i1 = 0;
                float frac = (float)(readPos - Math.Floor(readPos));

                float x = data[at + c];
                float y = ring[i0 * ch + c] + (ring[i1 * ch + c] - ring[i0 * ch + c]) * frac;

                // Clamped so a resonant sweep over a loud, bass-heavy track cannot run away.
                ring[w + c] = Math.Clamp(x + y * fb, -4f, 4f);
                data[at + c] = x * dry + y * wet;
            }

            if(++s.Write >= ringFrames) s.Write = 0;
            s.Phase += phaseStep;
            if(s.Phase >= 1.0) s.Phase -= 1.0;
        }

        // Faded right out: empty the line so switching back on does not replay a few milliseconds
        // of whatever was playing when it went off.
        if(!on && s.Amount <= 0) Array.Clear(ring);
    }
}
