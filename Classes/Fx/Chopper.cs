namespace Diyokee;

// A beat slicer. The track is cut into steps on the beat grid - a step is a beat by default, or a
// fraction or multiple of one - and the steps are grouped into windows of Steps. The pattern says,
// for each step of a window, which step of the window to play there instead:
//
//     pattern[k] == k     step k plays as it is (the diagonal, which is the default)
//     pattern[k] == r     step k plays slice r of the window
//     pattern[k] == Mute  step k is silent
//
// The audio for the slices is recorded as it passes, so a slice from EARLIER in the window is the
// one heard moments ago, and a slice from LATER in the window - which has not played yet - comes
// from the previous pass through it. On a loop, or anywhere a track repeats itself, those are the
// same audio; elsewhere it is what a live slicer can know. Recording runs whether the effect is on
// or not, so switching it on mid-window has the previous pass to work with straight away.
//
// Windows are counted from the track's first downbeat, so with the default 8 one-beat steps a
// window is two bars and starts on a bar.
//
// Every change of source - a step boundary, a pattern edit, a mute - is crossfaded over a few
// milliseconds, which is the difference between a slicer and a click generator. Crossfading OUT of
// a slice at its end needs audio from past its end, so each slice also keeps a fade's worth of
// whatever followed it in the pass it was recorded in (its tail). Without that the outgoing slice
// had nothing to fade with and dropped to silence in one sample - a click on every step boundary
// that left a recorded slice, which a phase-continuous test tone had been hiding (tools/fxtest).
//
// This class knows nothing about BASS or the grid: it is handed audio together with the beat
// position at each end of it (DeckEffects works those out from the scratch engine), so it can be
// driven offline by tools/fxtest.
public sealed class Chopper {
    public const int Steps = 8;
    public const int Mute = -1;

    public static readonly double[] StepChoices = [0.25, 0.5, 1, 2];

    // Source code for "the input, untouched". Never stored in a pattern: a pattern entry that
    // points at its own step means this, and is mapped to it so the diagonal is a bit-exact
    // pass-through rather than a replay of what was recorded a moment ago.
    private const int Live = -2;

    private const double FadeSeconds = 0.004;
    private const double SwitchSeconds = 0.01;

    // The slowest tempo a slice is sized for. A beat at 50 BPM is 1.2s; anything slower simply
    // records the first 1.2s of each step and falls back to the live input past that.
    private const double MinBpm = 50;

    // How long the slicer keeps running on its own when the beat position stops arriving - a loop
    // wrap or a seek lands inside a block and makes that block unreadable. Long enough to bridge
    // that without dropping out of the pattern, short enough that a scratch, which is also
    // unreadable, takes the slicer out of the way almost at once.
    private const double CoastSeconds = 0.05;

    private volatile bool enabled;
    private volatile int[] pattern = Straight();
    private double stepBeats = 1;
    private volatile int currentStep = -1;
    private int sampleRate;
    private int channels;

    public bool Enabled {
        get => enabled;
        set => enabled = value;
    }

    // The step of the window being played, for the deck to light up; -1 while it is not running.
    public int CurrentStep => currentStep;

    public int[] Pattern {
        get => (int[])pattern.Clone();
        set => pattern = Normalise(value);
    }

    public double StepBeats {
        get => Volatile.Read(ref stepBeats);
        set {
            double v = Math.Clamp(value, 1.0 / 16, 4);
            if(v == Volatile.Read(ref stepBeats)) return;
            Volatile.Write(ref stepBeats, v);
            Rebuild();        // slices are a different length now, and what is recorded is useless
        }
    }

    public static int[] Straight() => [.. Enumerable.Range(0, Steps)];

    public static int[] Normalise(int[]? values) {
        int[] result = Straight();
        if(values == null) return result;
        for(int k = 0; k < Steps && k < values.Length; k++) {
            if(values[k] >= Mute && values[k] < Steps) result[k] = values[k];
        }
        return result;
    }

    private sealed class State {
        public readonly int SampleRate;
        public readonly int Channels;
        public readonly double StepBeats;
        public readonly int Capacity;          // frames per slice
        public readonly float[][] Slices;
        public readonly int[] ValidStart = new int[Steps];
        public readonly int[] ValidEnd = new int[Steps];
        public readonly int FadeLength;

        public long Step = long.MinValue;      // absolute step id of the last frame
        public int Phase;                      // frames into that step
        public int LastSource = Live;
        public int LastPhase;
        public int FadeSource = Live;
        public int FadePhase;
        public int FadeLeft;
        public float Gain;                     // on/off, ramped

        // The slice whose tail is being recorded - the step just left, while the first FadeLength
        // frames of the next one play - and the phase that tail starts at. -1 when there is none.
        public int TailSlice = -1;
        public int TailBase;

        public double LastBeat = double.NaN;   // where the last frame was, for coasting
        public double LastBeatsPerFrame;
        public int CoastFrames;

        public State(int sampleRate, int channels, double stepBeats) {
            SampleRate = sampleRate;
            Channels = channels;
            StepBeats = stepBeats;
            FadeLength = Math.Max(1, (int)(FadeSeconds * sampleRate));
            Capacity = (int)Math.Ceiling(stepBeats * 60.0 / MinBpm * sampleRate) + FadeLength + 1;
            Slices = [.. Enumerable.Range(0, Steps).Select(_ => new float[Capacity * channels])];
        }
    }

    private State? state;

    public void Prepare(int sampleRate, int channels) {
        this.sampleRate = sampleRate <= 0 ? 44100 : sampleRate;
        this.channels = Math.Max(1, channels);
        Rebuild();
    }

    private void Rebuild() {
        if(sampleRate <= 0) return;
        Volatile.Write(ref state, new State(sampleRate, channels, Volatile.Read(ref stepBeats)));
    }

    // ---------------------------------------------------------------- audio thread

    // Processes `count` frames of interleaved `data` starting at frame `offset`. beat0 and beat1
    // are the beat positions, counted from the first downbeat, at the first frame and just past
    // the last; the position is taken to move linearly between them. NaN means the position is not
    // known for this stretch.
    public void Process(float[] data, int offset, int count, double beat0, double beat1) {
        State? s = Volatile.Read(ref state);
        if(s == null || count <= 0) return;

        bool known = double.IsFinite(beat0) && double.IsFinite(beat1) && beat1 > beat0;
        bool record = known;

        if(known) {
            s.CoastFrames = 0;
        } else if(double.IsFinite(s.LastBeat) && s.LastBeatsPerFrame > 0 && s.CoastFrames < CoastSeconds * s.SampleRate) {
            // Carry on from where the last known frame was, at the speed it was moving. Not
            // recorded: whatever audio this is, it is not where the coasting says it is.
            beat0 = s.LastBeat + s.LastBeatsPerFrame;
            beat1 = beat0 + s.LastBeatsPerFrame * count;
            s.CoastFrames += count;
        } else {
            // Not playing forward on the grid - scratching, braking, off the end of the grid.
            // Stand aside; the next readable stretch starts the slicer up again with a fade.
            s.Step = long.MinValue;
            s.TailSlice = -1;
            s.LastBeat = double.NaN;
            s.LastSource = Live;
            s.FadeLeft = 0;
            s.Gain = 0;
            currentStep = -1;
            return;
        }

        bool on = enabled;
        int[] pat = pattern;
        int ch = s.Channels;
        double stepLen = s.StepBeats;
        double beatsPerFrame = (beat1 - beat0) / count;
        double framesPerBeat = 1.0 / beatsPerFrame;
        float gainStep = FxMath.RampStep(SwitchSeconds, s.SampleRate);
        int k = 0;

        for(int j = 0; j < count; j++) {
            double b = beat0 + beatsPerFrame * j;
            long stepId = (long)Math.Floor(b / stepLen);
            bool stepChanged = stepId != s.Step;

            if(!stepChanged) {
                s.Phase++;
            } else {
                // The next step in order begins at its start, counted rather than computed, so
                // consecutive frames always land on consecutive phases. Anything else is a jump.
                bool next = stepId == s.Step + 1;
                if(next && record) {
                    s.TailSlice = (int)(((s.Step % Steps) + Steps) % Steps);
                    s.TailBase = s.Phase + 1;
                } else {
                    s.TailSlice = -1;
                }

                s.Phase = next ? 0 : (int)((b - stepId * stepLen) * framesPerBeat);
                s.Step = stepId;
            }

            k = (int)(((stepId % Steps) + Steps) % Steps);
            int phase = s.Phase;
            int at = (offset + j) * ch;

            if(record) {
                Record(s, k, phase, data, at);
                if(s.TailSlice >= 0 && phase < s.FadeLength) Record(s, s.TailSlice, s.TailBase + phase, data, at);
            }

            // What is actually heard: a slice with nothing recorded at this point - a later slice on
            // the very first pass - plays the track instead, and that has to be known as live, or
            // the fade out of it at the next boundary fades out of a slice that never played.
            int r = pat[k];
            int source = r == k ? Live : r;
            if(source >= 0 && !Holds(s, source, phase)) source = Live;

            // A change of source, or the start of a new step while anything recorded is involved:
            // a recorded slice restarting at a step boundary is a discontinuity even when it is the
            // same slice again. Live to live is one continuous signal and needs nothing.
            if(source != s.LastSource || (stepChanged && !(source == Live && s.LastSource == Live))) {
                s.FadeSource = s.LastSource;
                s.FadePhase = s.LastPhase + 1;
                s.FadeLeft = s.FadeLength;
            }

            s.Gain = FxMath.Toward(s.Gain, on ? 1f : 0f, gainStep);

            if(s.Gain > 0) {
                float a = s.FadeLeft > 0 ? 1f - (float)s.FadeLeft / s.FadeLength : 1f;
                for(int c = 0; c < ch; c++) {
                    float x = data[at + c];
                    float v = Read(s, source, phase, c, x, true);
                    if(s.FadeLeft > 0) v = v * a + Read(s, s.FadeSource, s.FadePhase, c, x, false) * (1f - a);
                    data[at + c] = x + (v - x) * s.Gain;
                }
            }

            if(s.FadeLeft > 0) {
                s.FadeLeft--;
                s.FadePhase++;
            }

            s.LastSource = source;
            s.LastPhase = phase;
        }

        s.LastBeat = beat0 + beatsPerFrame * (count - 1);
        s.LastBeatsPerFrame = beatsPerFrame;
        currentStep = on ? k : -1;
    }

    private static void Record(State s, int slice, int phase, float[] data, int at) {
        if(phase < 0 || phase >= s.Capacity) return;

        int ch = s.Channels;
        Array.Copy(data, at, s.Slices[slice], phase * ch, ch);

        // What the slice holds, as one contiguous run. Extended while recording runs on from where
        // it left off; a write somewhere else starts a new run. A write inside the existing run is
        // the next pass overwriting the last, which leaves the run as valid as it was.
        int start = s.ValidStart[slice];
        int end = s.ValidEnd[slice];
        if(phase == end) {
            s.ValidEnd[slice] = end + 1;
        } else if(phase < start || phase > end) {
            s.ValidStart[slice] = phase;
            s.ValidEnd[slice] = phase + 1;
        }
    }

    private static bool Holds(State s, int slice, int phase) => phase >= s.ValidStart[slice] && phase < s.ValidEnd[slice];

    // A sample of `source` at `phase`. Where nothing was recorded the primary source falls back to
    // the live input - better the track than a hole - while a source being faded OUT falls back to
    // silence, which only happens if a slice runs out before its tail does.
    private static float Read(State s, int source, int phase, int c, float live, bool fallbackLive) {
        if(source == Live) return live;
        if(source < 0) return 0f;
        if(Holds(s, source, phase)) return s.Slices[source][phase * s.Channels + c];
        return fallbackLive ? live : 0f;
    }
}
