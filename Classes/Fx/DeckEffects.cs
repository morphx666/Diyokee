using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Un4seen.Bass;

namespace Diyokee;

public enum FxUnits {
    Reverb,
    Delay,
    Flanger,
    Chopper
}

// The continuous controls, 0..1. Set through Player.SetFxKnob, from the panel and from MIDI alike.
public enum FxKnobs {
    ReverbSize,
    ReverbTone,
    ReverbMix,
    DelayFeedback,
    DelayMix,
    FlangerResonance,
    FlangerMix
}

// The lengths that are picked from a short list of beat values rather than turned. Set through
// Player.StepFx and Player.SetFxStepperAt.
public enum FxSteppers {
    DelayTime,
    FlangerRate,
    ChopperStep
}

// A deck's effects, and where they sit in its BASS chain. Two hooks, because the effects need two
// different things from the chain:
//
//   chopper                 a DSP on the scratch engine's stream - the one place that can say which
//                           source position, and so which beat, every frame came from (the same
//                           reason the metronome is there; see Metronome). Upstream of the tempo
//                           stream, so the slices are stretched with the music when the grid warps.
//
//   flanger, delay, reverb  one DSP on the tempo stream, after the EQ, the key shift and the filter,
//                           in that order: a flanged sound echoes, and the echoes reverberate. They
//                           are timed from the tempo as heard (BeatSeconds), which the Player
//                           refreshes on its playback tick.
//
// Both sit upstream of the mixer, so the deck's volume fader and the crossfader still apply after
// them - a tail is faded with the deck, as it would be on a DJ mixer's insert effects.
//
// The effects themselves (Reverb, Delay, Flanger, Chopper) are plain C# with no BASS in them; this
// class is the only part that talks to BASS.
public sealed class DeckEffects {
    public readonly Reverb Reverb = new();
    public readonly Delay Delay = new();
    public readonly Flanger Flanger = new();
    public readonly Chopper Chopper = new();

    // BASS runs a stream's DSPs and FX highest priority first. The EQ, pitch shift and resonant
    // filter on the tempo stream are all at 0, so the effects go in below them. On the engine's
    // stream nothing else is set on a normal deck except the gain at 0; the chopper runs first.
    public const int Priority = -100;
    public const int ChopperPriority = 500;

    // Frames per beat-position lookup in the chopper's hook. Matches the metronome's: a loop wrap
    // or a seek inside a block can then only make one ~6ms segment unreadable, and the chopper
    // coasts across that.
    private const int SegmentFrames = 256;

    // Engine speed outside which the chopper stands aside. A scratch, a brake or a spin-up moves
    // through beats at whatever speed the hand gives them, and slicing that is noise.
    private const double MinRate = 0.9;
    private const double MaxRate = 1.1;

    public bool IsOn(FxUnits unit) => unit switch {
        FxUnits.Reverb => Reverb.Enabled,
        FxUnits.Delay => Delay.Enabled,
        FxUnits.Flanger => Flanger.Enabled,
        FxUnits.Chopper => Chopper.Enabled,
        _ => false
    };

    public void SetOn(FxUnits unit, bool on) {
        switch(unit) {
            case FxUnits.Reverb: Reverb.Enabled = on; break;
            case FxUnits.Delay: Delay.Enabled = on; break;
            case FxUnits.Flanger: Flanger.Enabled = on; break;
            case FxUnits.Chopper: Chopper.Enabled = on; break;
        }
    }

    // Length of a beat as the deck is being heard, in seconds.
    public double BeatSeconds {
        set {
            Delay.BeatSeconds = value;
            Flanger.BeatSeconds = value;
        }
    }

    // One callback per hook for every deck, static so BASS can never be left holding a pointer to
    // a collected delegate, and finding its deck through the stream it is called for - as Metronome
    // does, and for the same reasons.
    private static readonly DSPPROC MainProc = MainDsp;
    private static readonly DSPPROC ChopperProc = ChopperDsp;
    private static readonly ConcurrentDictionary<int, WeakReference<DeckEffects>> attached = new();
    private static int failures;

    private sealed class MainBinding(int stream, int channels) {
        public readonly int Stream = stream;
        public readonly int Channels = channels;
        public float[] Buffer = [];
    }

    private sealed class ChopperBinding(int stream, ScratchEngine engine, Func<BeatGrid> grid, int sampleRate, int channels) {
        public readonly int Stream = stream;
        public readonly ScratchEngine Engine = engine;
        public readonly Func<BeatGrid> Grid = grid;
        public readonly int SampleRate = sampleRate;
        public readonly int Channels = channels;
        public float[] Buffer = [];
    }

    private MainBinding? main;
    private ChopperBinding? chopper;

    // Hooks the effects into a freshly built chain. Called every time the Player builds one,
    // because freeing a stream frees its DSPs with it.
    public void Attach(int tempoStream, int engineStream, ScratchEngine engine, Func<BeatGrid> grid, int sampleRate, int channels) {
        Detach();

        sampleRate = sampleRate <= 0 ? 44100 : sampleRate;
        channels = Math.Max(1, channels);

        // A new track starts clean: no tail from the last one, nothing recorded from it either.
        Reverb.Prepare(sampleRate, channels);
        Delay.Prepare(sampleRate, channels);
        Flanger.Prepare(sampleRate, channels);
        Chopper.Prepare(sampleRate, channels);

        if(tempoStream != 0) {
            Volatile.Write(ref main, new MainBinding(tempoStream, channels));
            attached[tempoStream] = new WeakReference<DeckEffects>(this);
            Bass.BASS_ChannelSetDSP(tempoStream, MainProc, IntPtr.Zero, Priority);
        }

        if(engineStream != 0) {
            Volatile.Write(ref chopper, new ChopperBinding(engineStream, engine, grid, sampleRate, channels));
            attached[engineStream] = new WeakReference<DeckEffects>(this);
            Bass.BASS_ChannelSetDSP(engineStream, ChopperProc, IntPtr.Zero, ChopperPriority);
        }
    }

    // Forgets the current streams. The DSPs go with the streams when those are freed; this only
    // stops the lookup from pointing at handles BASS may hand out again.
    public void Detach() {
        MainBinding? m = Volatile.Read(ref main);
        if(m != null) attached.TryRemove(m.Stream, out _);
        ChopperBinding? c = Volatile.Read(ref chopper);
        if(c != null) attached.TryRemove(c.Stream, out _);

        foreach(var entry in attached) {
            if(!entry.Value.TryGetTarget(out _)) attached.TryRemove(entry.Key, out _);
        }

        Volatile.Write(ref main, null);
        Volatile.Write(ref chopper, null);
    }

    // ---------------------------------------------------------------- audio thread

    private static void MainDsp(int handle, int channel, IntPtr buffer, int length, IntPtr user) {
        if(!attached.TryGetValue(channel, out var reference) || !reference.TryGetTarget(out DeckEffects? fx)) return;
        try {
            fx.ProcessMain(channel, buffer, length);
        } catch(Exception ex) {
            Report(ex);
        }
    }

    private static void ChopperDsp(int handle, int channel, IntPtr buffer, int length, IntPtr user) {
        if(!attached.TryGetValue(channel, out var reference) || !reference.TryGetTarget(out DeckEffects? fx)) return;
        try {
            fx.ProcessChopper(channel, buffer, length);
        } catch(Exception ex) {
            Report(ex);
        }
    }

    // An exception escaping into BASS's mixing thread would take the whole process down, and with
    // it both decks. A bug in an effect must not do that: the block plays dry, and the first few
    // are logged.
    private static void Report(Exception ex) {
        if(Interlocked.Increment(ref failures) <= 5) Program.Logger.LogError($"Deck effect failed: {ex}");
    }

    private void ProcessMain(int channel, IntPtr buffer, int length) {
        MainBinding? b = Volatile.Read(ref main);
        if(b == null || b.Stream != channel || length <= 0) return;

        // Nothing switched on and nothing ringing: leave the buffer alone, without copying it.
        if(!Flanger.IsActive && !Delay.IsActive && !Reverb.IsActive) return;

        int samples = length / sizeof(float);
        int frames = samples / b.Channels;
        if(frames <= 0) return;

        if(b.Buffer.Length < samples) b.Buffer = new float[samples];
        float[] data = b.Buffer;
        Marshal.Copy(buffer, data, 0, samples);

        Flanger.Process(data, frames);
        Delay.Process(data, frames);
        Reverb.Process(data, frames);

        Marshal.Copy(data, 0, buffer, samples);
    }

    private void ProcessChopper(int channel, IntPtr buffer, int length) {
        ChopperBinding? b = Volatile.Read(ref chopper);
        if(b == null || b.Stream != channel || length <= 0) return;

        int channels = b.Channels;
        int frames = length / (channels * sizeof(float));
        if(frames <= 0) return;

        int samples = frames * channels;
        if(b.Buffer.Length < samples) b.Buffer = new float[samples];
        float[] data = b.Buffer;
        Marshal.Copy(buffer, data, 0, samples);

        // This block is the frames just before the engine's output clock (see Metronome). Negative
        // means a seek reset the clock part-way through it, so there is no saying where any of it
        // came from.
        long endOut = b.Engine.OutputFrames;
        long startOut = endOut - frames;
        bool playing = !b.Engine.IsTouched;
        BeatGrid grid = b.Grid();

        if(startOut < 0 || !playing || grid.Beats.Count < 2) {
            Chopper.Process(data, 0, frames, double.NaN, double.NaN);
        } else {
            int frame = 0;
            double s0 = b.Engine.SourceSecondsAtOutputFrame(startOut);

            while(frame < frames) {
                int end = Math.Min(frames, frame + SegmentFrames);
                int span = end - frame;
                double s1 = b.Engine.SourceSecondsAtOutputFrame(startOut + end);

                double rate = (s1 - s0) * b.SampleRate / span;
                double beat0 = double.NaN, beat1 = double.NaN;
                if(rate >= MinRate && rate <= MaxRate) {
                    beat0 = BeatAt(grid, s0);
                    beat1 = BeatAt(grid, s1);
                }

                Chopper.Process(data, frame, span, beat0, beat1);
                frame = end;
                s0 = s1;
            }
        }

        Marshal.Copy(data, 0, buffer, samples);
    }

    // Beats since the first downbeat at a source position, fractional, read off the grid's own
    // beat list so a warped or hand-bent grid slices where its lines actually are. NaN outside
    // the grid.
    private static double BeatAt(BeatGrid grid, double seconds) {
        var beats = grid.Beats;
        int at = grid.IndexAtOrBefore(seconds);
        if(at < 0 || at + 1 >= beats.Count) return double.NaN;

        double a = beats[at].Seconds;
        double span = beats[at + 1].Seconds - a;
        if(!(span > 0)) return double.NaN;

        return at - grid.DownbeatIndex + (seconds - a) / span;
    }
}
