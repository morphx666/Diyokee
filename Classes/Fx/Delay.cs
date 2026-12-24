namespace Diyokee;

// A tempo-synced echo. The delay time is set in beats and turned into seconds from the tempo the
// deck is actually being heard at (BeatSeconds, which the Player keeps current), so the echoes stay
// on the beat when the tempo fader moves or the grid warps the track.
//
// The feedback path is band-limited - a gentle low-pass and a high-pass - so each repeat comes back
// a little darker and thinner than the one before. That is what keeps a long feedback tail sitting
// behind the track instead of building into a wall of low end, and it is how a DJ echo is expected
// to sound.
//
// Switching it off stops feeding the delay rather than cutting it: the repeats already in the line
// ring out on their own. That is the "echo out" a DJ uses to leave a track.
public sealed class Delay {
    public const double MaxSeconds = 4.0;

    // Offered on the deck in this order. 3/8 and 3/4 are the dotted values, which give the
    // syncopated echo people reach for over a straight four.
    public static readonly double[] BeatChoices = [0.125, 0.25, 0.375, 0.5, 0.75, 1, 2];

    // The time constant the delay length glides with when the tempo or the beat value changes.
    // Jumping the read point would click; gliding it bends the pitch of what is in the line for a
    // moment instead, which is the tape-echo behaviour and sounds intended.
    private const double GlideSeconds = 0.08;

    private const double MaxFeedback = 0.92;
    private const double FeedbackLowPassHz = 6500;
    private const double FeedbackHighPassHz = 150;

    private volatile bool enabled;
    private double beats = 0.5;
    private double feedback = 0.45;
    private double mix = 0.4;
    private double beatSeconds = 0.5;

    public bool Enabled {
        get => enabled;
        set => enabled = value;
    }

    public double Beats {
        get => Volatile.Read(ref beats);
        set => Volatile.Write(ref beats, Math.Clamp(value, 1.0 / 64, 8));
    }

    // 0..1 as the knob shows it.
    public double Feedback {
        get => Volatile.Read(ref feedback);
        set => Volatile.Write(ref feedback, Math.Clamp(value, 0, 1));
    }

    public double Mix {
        get => Volatile.Read(ref mix);
        set => Volatile.Write(ref mix, Math.Clamp(value, 0, 1));
    }

    // Length of one beat as it is being heard, in seconds.
    public double BeatSeconds {
        get => Volatile.Read(ref beatSeconds);
        set {
            if(double.IsFinite(value) && value > 0) Volatile.Write(ref beatSeconds, Math.Clamp(value, 0.1, 3.0));
        }
    }

    // Still has something to do: switched on, or repeats still ringing after being switched off.
    public bool IsActive => enabled || (Volatile.Read(ref state)?.Tail ?? false);

    // Something is still audible in the line, switched on or not - judged on the same span as the
    // tail, for the same reason. A deck that stops feeds the effects silence (DeckEffects'
    // tail stream), and this is what says when there is no longer anything to hear.
    public bool IsRinging {
        get {
            State? s = Volatile.Read(ref state);
            return s != null && s.QuietFrames < s.Length + 64;
        }
    }

    private sealed class State {
        public readonly int SampleRate;
        public readonly int Channels;
        public readonly int Frames;
        public readonly float[] Ring;
        public readonly float[] LowPass;
        public readonly float[] HighPass;

        public int Write;
        public double Length = -1;   // current delay in frames; negative until first used
        public float Send;
        public float DryGain = 1;
        public float WetGain;
        public long QuietFrames = long.MaxValue / 2;   // a new line has had nothing in it
        public bool Tail;

        public State(int sampleRate, int channels) {
            SampleRate = sampleRate;
            Channels = channels;
            Frames = (int)(MaxSeconds * sampleRate) + 2;
            Ring = new float[Frames * channels];
            LowPass = new float[channels];
            HighPass = new float[channels];
        }
    }

    private State? state;

    // Builds the delay line for a stream's format. Called from the control side whenever a deck
    // builds a new chain; the audio thread picks the new line up at its next block, and a block
    // already running finishes on the old one, so neither side ever sees the other half done.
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
        int ringFrames = s.Frames;
        float[] ring = s.Ring;

        double target = Math.Clamp(Beats * BeatSeconds * sr, 1, ringFrames - 2);
        if(s.Length < 0) s.Length = target;          // the first echo lands where it should, no glide in
        double glide = 1.0 - Math.Exp(-1.0 / (GlideSeconds * sr));

        double m = Mix;
        float fb = (float)(Feedback * MaxFeedback);
        float wetTarget = FxMath.Wet(m);
        float dryTarget = on ? FxMath.Dry(m) : 1f;
        float sendTarget = on ? 1f : 0f;
        float step = FxMath.RampStep(0.01, sr);
        float lpA = FxMath.OnePole(FeedbackLowPassHz, sr);
        float hpA = FxMath.OnePole(FeedbackHighPassHz, sr);

        for(int f = 0; f < frames; f++) {
            s.Send = FxMath.Toward(s.Send, sendTarget, step);
            s.DryGain = FxMath.Toward(s.DryGain, dryTarget, step);
            s.WetGain = FxMath.Toward(s.WetGain, wetTarget, step);
            s.Length += (target - s.Length) * glide;

            double readPos = s.Write - s.Length;
            if(readPos < 0) readPos += ringFrames;
            int i0 = (int)readPos;
            if(i0 >= ringFrames) i0 -= ringFrames;
            int i1 = i0 + 1;
            if(i1 >= ringFrames) i1 = 0;
            float frac = (float)(readPos - Math.Floor(readPos));

            int at = f * ch;
            int w = s.Write * ch;
            int r0 = i0 * ch;
            int r1 = i1 * ch;
            float loudest = 0;

            for(int c = 0; c < ch; c++) {
                float x = data[at + c];
                float y = ring[r0 + c] + (ring[r1 + c] - ring[r0 + c]) * frac;

                s.LowPass[c] += lpA * (y - s.LowPass[c]);
                s.HighPass[c] += hpA * (s.LowPass[c] - s.HighPass[c]);
                float written = x * s.Send + (s.LowPass[c] - s.HighPass[c]) * fb;

                ring[w + c] = written;
                data[at + c] = x * s.DryGain + y * s.WetGain;

                loudest = Math.Max(loudest, Math.Max(Math.Abs(y), Math.Abs(written)));
            }

            if(++s.Write >= ringFrames) s.Write = 0;
            s.QuietFrames = loudest > FxMath.Silence ? 0 : s.QuietFrames + 1;
        }

        // Finished once nothing audible has gone into the line or come out of it for longer than
        // the line is long. Judging by the output alone would cut a slow echo off in the silent gap
        // between two of its repeats.
        s.Tail = on || s.Send > 0 || s.QuietFrames < s.Length + 64;
    }
}
