using System.Runtime.InteropServices;
using System.Threading;
using Un4seen.Bass;

namespace Diyokee;

// A click on every beat of the grid, mixed into a deck's own audio. Built for the Track Properties
// preview, where the question being asked is "is this grid on the beats?" - so it ticks on the
// GRID, not on a tempo: a warped or hand-bent grid gets a click wherever its lines actually are,
// and a click that lands off the kick is the grid being wrong, which is the point of hearing it.
//
// It is a DSP on the scratch engine's stream rather than a stream of its own, and that placement
// is what makes it sample-accurate. A DSP there is handed each block straight after the engine
// rendered it, and the engine can say which source position every one of those frames came from
// (OutputFrames, SourceSecondsAtOutputFrame) - so a click is written on the exact frame where the
// playhead crossed its beat. A separate stream would have to predict when the deck reaches a beat
// from a position read on another thread, which is a guess that is wrong by however much buffering
// sits between them.
//
// Being upstream of the tempo stream, the click is stretched along with the music when a grid
// warps the track. At the few percent a warp moves it that is not audible as a change to the
// click, and it means the click and the beat it marks travel the rest of the chain together, so
// nothing downstream can pull them apart.
//
// Being upstream of the mixer, it would also come out of the deck's volume fader - which is not
// wanted: the click has to stay audible with the track faded right down. So a Player carrying a
// metronome applies its fader here instead, as a volume FX on this same stream that runs before
// the click is added (Player.CreateStreams, FaderPriority), and leaves it out of the mixer matrix.
// The routing - main or monitor - is still the matrix's, so the click goes wherever the track does.
public sealed class Metronome {
    // The click only sounds while the deck is genuinely playing forward. Scratching, scrubbing, a
    // brake winding down or a spin-up all cross beats too, at whatever speed the hand gives them,
    // and a metronome firing on those is noise, not timing. Engine speed, before the tempo stream.
    private const double MinRate = 0.5;
    private const double MaxRate = 2.0;

    // Frames per position lookup. A block can contain a loop wrap or a seek, across which the
    // source position jumps; sampling the mapping at this spacing confines what such a jump can
    // swallow to one segment, ~6ms, rather than the whole block.
    private const int SegmentFrames = 256;

    // Click voice. A short sine with a fast exponential decay - a woodblock more than a beep, so
    // its onset is sharp enough to judge against a kick. It starts at phase zero, which is what
    // lets it start at full level without a step. The bar's first beat is the LOW one, a fifth
    // under the other three: the downbeat is the heavy beat, so it gets the heavier sound.
    private const double ClickSeconds = 0.040;
    private const double DecaySeconds = 0.006;
    private const double DownbeatHz = 1000.0;
    private const double BeatHz = 1500.0;

    // BASS runs a stream's DSPs and FX highest priority first. The deck's fader has to come before
    // the click, or it would fade the click with the track.
    public const int Priority = 1000;
    public const int FaderPriority = 2000;

    private volatile bool enabled;
    private double level = 0.6;

    // One callback for every metronome, static so BASS can never be left holding a pointer to a
    // collected delegate: the dialog that owns a Metronome is thrown away on close, while the
    // stream it was attached to may outlive it. The callback finds its metronome by the stream it
    // is called for, through a weak reference, so an orphaned stream just plays without a click.
    private static readonly DSPPROC Proc = Dsp;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, WeakReference<Metronome>> attached = new();

    // Everything the audio thread reads. Swapped as one object, so Attach can never be seen half
    // done.
    private sealed class Binding(int stream, ScratchEngine engine, Func<BeatGrid> grid, int sampleRate, int channels) {
        public readonly int Stream = stream;
        public readonly ScratchEngine Engine = engine;
        public readonly Func<BeatGrid> Grid = grid;
        public readonly int SampleRate = sampleRate;
        public readonly int Channels = channels;
        public readonly float[] Downbeat = Render(DownbeatHz, sampleRate);
        public readonly float[] Beat = Render(BeatHz, sampleRate);
        public float[] Buffer = [];

        // The click being played, carried across blocks: a beat near the end of one block rings on
        // into the next.
        public float[]? Voice;
        public int VoiceAt;
    }

    private Binding? binding;

    public bool Enabled {
        get => enabled;
        set => enabled = value;
    }

    // 0..1, as the control shows it. Squared on the way to a gain so the travel is spent where the
    // ear hears a difference rather than crammed into the top quarter.
    public double Level {
        get => Volatile.Read(ref level);
        set => Volatile.Write(ref level, Math.Clamp(value, 0, 1));
    }

    // Hooks the click into a freshly built chain. Called by the Player every time it builds one,
    // because freeing a stream frees its DSPs: loading a track or rebuilding the chain drops the
    // old hook with the old stream.
    public void Attach(int stream, ScratchEngine engine, Func<BeatGrid> grid, int sampleRate, int channels) {
        if(stream == 0) return;

        // The previous stream has been freed, and its DSP with it. Also sweeps entries whose
        // metronome has gone, so the map stays at one entry per live one.
        Binding? previous = Volatile.Read(ref binding);
        if(previous != null) attached.TryRemove(previous.Stream, out _);
        foreach(var entry in attached) {
            if(!entry.Value.TryGetTarget(out _)) attached.TryRemove(entry.Key, out _);
        }

        Volatile.Write(ref binding, new Binding(stream, engine, grid, sampleRate <= 0 ? 44100 : sampleRate, Math.Max(1, channels)));
        attached[stream] = new WeakReference<Metronome>(this);

        // Below FaderPriority, so the track's fader has already been applied to the music by the
        // time the click is added to it.
        Bass.BASS_ChannelSetDSP(stream, Proc, IntPtr.Zero, Priority);
    }

    private static float[] Render(double hz, int sampleRate) {
        int length = (int)(ClickSeconds * sampleRate);
        int fade = Math.Max(1, (int)(0.003 * sampleRate));   // the last 3ms, so the tail ends at zero
        float[] click = new float[length];

        for(int i = 0; i < length; i++) {
            double t = (double)i / sampleRate;
            double v = Math.Sin(2 * Math.PI * hz * t) * Math.Exp(-t / DecaySeconds);
            if(i >= length - fade) v *= (double)(length - i) / fade;
            click[i] = (float)v;
        }

        return click;
    }

    // ---------------------------------------------------------------- audio thread

    private static void Dsp(int handle, int channel, IntPtr buffer, int length, IntPtr user) {
        if(!attached.TryGetValue(channel, out var reference) || !reference.TryGetTarget(out Metronome? metronome)) return;
        metronome.Process(channel, buffer, length);
    }

    private void Process(int channel, IntPtr buffer, int length) {
        Binding? b = Volatile.Read(ref binding);
        if(b == null || b.Stream != channel || length <= 0) return;

        if(!enabled) {
            b.Voice = null;   // switching off cuts a ringing click rather than letting it finish
            return;
        }

        int channels = b.Channels;
        int frames = length / (channels * sizeof(float));
        if(frames <= 0) return;

        // This block is the frames just before the engine's output clock. Negative means the clock
        // was reset by a seek part-way through what this buffer holds; there is no saying which
        // frame went where, so skip it - a seek is a discontinuity anyway.
        long endOut = b.Engine.OutputFrames;
        long startOut = endOut - frames;
        if(startOut < 0) {
            b.Voice = null;
            return;
        }

        bool playing = !b.Engine.IsTouched;
        BeatGrid grid = b.Grid();
        double gain = 0.9 * Level * Level;

        // Nothing to write and nothing that could start: leave the buffer alone, without copying it.
        if(b.Voice == null && (!playing || grid.IsEmpty || gain <= 0)) return;

        int samples = frames * channels;
        if(b.Buffer.Length < samples) b.Buffer = new float[samples];
        float[] data = b.Buffer;
        Marshal.Copy(buffer, data, 0, samples);

        int frame = 0;
        double s0 = b.Engine.SourceSecondsAtOutputFrame(startOut);

        while(frame < frames) {
            int end = Math.Min(frames, frame + SegmentFrames);
            double s1 = b.Engine.SourceSecondsAtOutputFrame(startOut + end);
            int span = end - frame;

            // Beats crossed going forward at something like play speed start a click on the frame
            // the crossing happened. A new click replaces one still ringing; at any real tempo the
            // previous one has long since decayed.
            //
            // A segment holding a loop wrap reads as a backwards jump and is skipped, which loses
            // the click on a loop that starts on a beat. The preview has no loop control, so that
            // is left alone rather than modelled - it needs handling before this goes on a deck.
            double rate = (s1 - s0) * b.SampleRate / span;
            if(playing && rate >= MinRate && rate <= MaxRate) {
                int i = grid.IndexAtOrBefore(s0);
                if(i < 0 || grid.Beats[i].Seconds < s0) i++;   // the first beat at or after s0

                for(; i < grid.Beats.Count && grid.Beats[i].Seconds < s1; i++) {
                    int at = frame + (int)((grid.Beats[i].Seconds - s0) / (s1 - s0) * span);
                    Mix(b, data, frame, at, gain);
                    b.Voice = grid.Beats[i].IsDownbeat ? b.Downbeat : b.Beat;
                    b.VoiceAt = 0;
                    frame = at;
                }
            }

            Mix(b, data, frame, end, gain);
            frame = end;
            s0 = s1;
        }

        Marshal.Copy(data, 0, buffer, samples);
    }

    // Plays the current voice into frames [from, to).
    private static void Mix(Binding b, float[] data, int from, int to, double gain) {
        float[]? voice = b.Voice;
        if(voice == null) return;

        int channels = b.Channels;
        float g = (float)gain;
        for(int f = from; f < to; f++) {
            if(b.VoiceAt >= voice.Length) {
                b.Voice = null;
                return;
            }

            float v = voice[b.VoiceAt++] * g;
            int at = f * channels;
            for(int c = 0; c < channels; c++) data[at + c] += v;
        }
    }
}
