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
// A third stream carries the tail once the deck stops. Pausing a deck pauses its splitters in the
// mixers, so nothing pulls the chain any more and the DSP above is never called again: a delay was
// cut dead in the middle of its repeats, and came back stale on the next play. The tail stream
// (TailStream) is a user stream the Player routes exactly like the deck; while it runs it feeds
// the flanger, delay and reverb silence, so the repeats ring out and die away as they would on a
// mixer's FX unit. The deck itself is still paused in the mixer, as before, so nothing about
// position, scratching or sync changes. StartTail and StopTail hand the effects between the two;
// the gate keeps them from ever running the same state at once.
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
    private static readonly STREAMPROC TailProc = TailStreamProc;
    private static readonly ConcurrentDictionary<int, WeakReference<DeckEffects>> attached = new();
    private static int failures;

    // Silence for a tail stream that has lost its deck, copied out in pieces so the audio thread
    // never allocates.
    private static readonly float[] zeros = new float[4096];

    private sealed class MainBinding(int stream, int channels) {
        public readonly int Stream = stream;
        public readonly int Channels = channels;
        public float[] Buffer = [];
    }

    private sealed class TailBinding(int stream, int channels) {
        public readonly int Stream = stream;
        public readonly int Channels = channels;
        public float[] Buffer = [];
    }

    private TailBinding? tail;

    // Taken by both audio-thread paths into the flanger, delay and reverb. They are only ever meant
    // to run one at a time - the deck's DSP while it plays, the tail stream while it is stopped -
    // but the two are pulled by different mixers' threads, and the switch between them is not one
    // atomic step.
    private readonly object gate = new();
    private volatile bool tailing;
    private volatile bool tailFinished;

    // The tail's stream, for the Player to split into its outputs; 0 when nothing is attached.
    public int TailStream => Volatile.Read(ref tail)?.Stream ?? 0;

    // Running a tail right now: the deck has stopped and something is still ringing.
    public bool IsTailing => tailing;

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

        // Same format as the tempo stream it stands in for, so the Player can give it the same
        // speaker matrix. A decode stream: it only produces anything while a mixer pulls it.
        if(tempoStream != 0) {
            int tailStream = Bass.BASS_StreamCreate(sampleRate, channels, BASSFlag.BASS_SAMPLE_FLOAT | BASSFlag.BASS_STREAM_DECODE,
                                                    TailProc, IntPtr.Zero);
            if(tailStream != 0) {
                Volatile.Write(ref tail, new TailBinding(tailStream, channels));
                attached[tailStream] = new WeakReference<DeckEffects>(this);
            } else {
                Program.Logger.LogError($"Could not create the effects' tail stream: {Bass.BASS_ErrorGetCode()}");
            }
        }
    }

    // Forgets the current streams. The DSPs go with the streams when those are freed; this only
    // stops the lookup from pointing at handles BASS may hand out again. The tail stream is this
    // class's own, so it is freed here - after the Player has unplugged the splitters reading it.
    public void Detach() {
        MainBinding? m = Volatile.Read(ref main);
        if(m != null) attached.TryRemove(m.Stream, out _);
        ChopperBinding? c = Volatile.Read(ref chopper);
        if(c != null) attached.TryRemove(c.Stream, out _);
        TailBinding? t = Volatile.Read(ref tail);
        if(t != null) attached.TryRemove(t.Stream, out _);

        foreach(var entry in attached) {
            if(!entry.Value.TryGetTarget(out _)) attached.TryRemove(entry.Key, out _);
        }

        Volatile.Write(ref main, null);
        Volatile.Write(ref chopper, null);
        Volatile.Write(ref tail, null);
        tailing = false;
        tailFinished = false;

        if(t != null) Bass.BASS_StreamFree(t.Stream);
    }

    // ---------------------------------------------------------------- tail

    // The deck has just been paused in the mixer. True if anything is still ringing, in which case
    // the effects now belong to the tail stream and the Player should start its splitters.
    //
    // Only the delay and reverb count. A flanger's line is a few milliseconds long, so there is
    // nothing to let ring - and with only the flanger on, a stopped deck should simply stop.
    public bool StartTail() {
        if(Volatile.Read(ref tail) == null) return false;

        lock(gate) {
            tailFinished = false;
            tailing = (Delay.IsActive && Delay.IsRinging) || (Reverb.IsActive && Reverb.IsRinging);
            return tailing;
        }
    }

    // The deck is about to play: the effects go back to its DSP, carrying on from wherever the
    // tail had got to, as a mixer's FX unit would.
    public void StopTail() {
        lock(gate) {
            tailing = false;
            tailFinished = false;
        }
    }

    // True once after a tail has died away by itself, so the Player can pause its splitters rather
    // than pull silence through the mixers for as long as the deck stays stopped. Reading clears it.
    public bool ConsumeTailFinished() {
        if(!tailFinished) return false;
        tailFinished = false;
        return true;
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

    // A user stream must fill what it is asked for, so this always hands back the full length:
    // silence, with whatever the tail adds to it.
    private static int TailStreamProc(int handle, IntPtr buffer, int length, IntPtr user) {
        try {
            if(attached.TryGetValue(handle, out var reference) && reference.TryGetTarget(out DeckEffects? fx)
               && fx.ProcessTail(handle, buffer, length)) {
                return length;
            }
        } catch(Exception ex) {
            Report(ex);
        }

        WriteSilence(buffer, length);
        return length;
    }

    private static void WriteSilence(IntPtr buffer, int length) {
        int samples = length / sizeof(float);
        for(int at = 0; at < samples; at += zeros.Length) {
            Marshal.Copy(zeros, 0, buffer + at * sizeof(float), Math.Min(zeros.Length, samples - at));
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

        lock(gate) {
            Flanger.Process(data, frames);
            Delay.Process(data, frames);
            Reverb.Process(data, frames);
        }

        Marshal.Copy(data, 0, buffer, samples);
    }

    // Fills a block of the tail stream. False if this is not the attached tail, for the caller to
    // fill with silence instead.
    private bool ProcessTail(int handle, IntPtr buffer, int length) {
        TailBinding? b = Volatile.Read(ref tail);
        if(b == null || b.Stream != handle) return false;

        int samples = length / sizeof(float);
        if(samples <= 0) return true;

        if(b.Buffer.Length < samples) b.Buffer = new float[samples];
        float[] data = b.Buffer;
        Array.Clear(data, 0, samples);

        if(tailing) {
            int frames = samples / b.Channels;
            lock(gate) {
                // Checked again under the gate: StopTail may have handed the effects back to the
                // deck between the test above and here.
                if(tailing && frames > 0) {
                    Flanger.Process(data, frames);
                    Delay.Process(data, frames);
                    Reverb.Process(data, frames);

                    if(!Delay.IsRinging && !Reverb.IsRinging) {
                        tailing = false;
                        tailFinished = true;
                    }
                }
            }
        }

        Marshal.Copy(data, 0, buffer, samples);
        return true;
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
