using System.Runtime.InteropServices;
using Diyokee.MediaProviders;
using Un4seen.Bass;
using Un4seen.Bass.AddOn.Fx;
using Un4seen.Bass.AddOn.Mix;
using static Diyokee.DFile;
using static Diyokee.Settings;

namespace Diyokee;

// What a deck is doing. One value rather than a set of flags, so a combination that makes no sense
// - playing with nothing loaded, waiting and playing at once - cannot be written down.
//
//   Empty          no track has been asked for yet
//   Loading        a track was asked for and its streams are being built
//   Failed         they could not be built; FailureReason says why
//   Stopped        loaded and not running (paused is the same thing)
//   WaitingForSync play was pressed, and it starts on the other deck's next matching beat
//   Playing
//
// A deck with every output unticked in the audio matrix is not Failed: its track is loaded and it
// comes back the moment an output is ticked again.
public enum DeckStates { Empty, Loading, Failed, Stopped, WaitingForSync, Playing }

// Where the playhead was, in head units (pixels of waveform at the current zoom), how fast it was
// moving in head units a second, and when that was read on Deck.ClockMs. One immutable object, so
// whoever draws it never gets the three from different ticks.
public sealed record HeadSample(double Position, double Rate, double StampMs);

// One deck: its track, its audio chain, and everything that can be set on it - volume, tempo, EQ,
// filter and key, loop, jump, sync, effects. It knows nothing about Blazor or the browser.
// Classes/Mixer.cs owns the two that play and hands them the MIDI, Components/Player.razor draws one
// and hands it the clicks, and tools/decktest runs them with no page at all.
//
// A view keeps no copy of any of this. It reads the properties when it renders, and the events say
// when to: Changed for anything a control shows, Ticked and LevelsChanged for what moves by itself.
// All of them are raised on whatever thread caused them, so a component has to go through its own
// InvokeAsync.
public sealed class Deck : IDisposable {
    private int masterHandle = 0;
    private int streamHandle = 0;
    private int tempoHandle = 0;
    private int eqHandle = 0;
    private List<int> splitterStreams = [];
    private int masterSplitterHandle = 0;
    private int gainHandle = 0;
    private int pitchHandle = 0;

    // The effects' tail stream split into the same outputs, parallel to splitterStreams and given
    // the same matrices. Playing only while the deck is stopped and a delay or reverb is still
    // ringing; see DeckEffects. Empty in MinimalMode, which has no effects.
    private List<int> tailSplitters = [];

    // The volume fader, applied on the engine's stream instead of in the mixer matrix. Only built
    // for a deck carrying a metronome, so the click can be added after the fader and keep a level
    // of its own; 0 everywhere else, and then the matrix applies the fader as it always has.
    private int faderHandle = 0;

    private BASS_BFX_PEAKEQ eqParams = new();
    private BASS_BFX_VOLUME gain = new();
    private BASS_BFX_PITCHSHIFT pitch = new();

    // Owns the playhead. streamHandle is this engine's stream, sitting where the BASS_FX reverse
    // stream used to be, so everything downstream of it is unchanged.
    private ScratchEngine? engine;

    // Reverb, delay, flanger and chopper. Outlives the streams - the knobs keep their settings
    // across track loads - and is re-hooked into every chain CreateStreams builds. See DeckEffects.
    public DeckEffects Effects { get; } = new();

    // An effect was switched or adjusted, from the panel or from a controller.
    public event Action? FxChanged;

    private double trackGain = 1.0;
    private double trackVolume = DefaultTrackVolume;
    private double monitorMix = 1.0;
    private double monitorVolume = 0.0;
    private double crossFaderVolume = 1.0;
    private bool isMono = false;
    private bool sendToMonitor = false;

    internal int WaveformWidth { get; private set; } = 0;
    private double playbackPosition = 0;
    internal double[] Peaks { get; private set; } = [];
    internal double MaxPeak { get; private set; } = 1.0;
    internal double SecondsToPosX { get; private set; } = 0.0;
    private double currentTempoValue;
    private double tempoRange;
    private double tempoMin = +0.10;
    private double tempoMax = -0.10;

    internal Loop Loop { get; } = new();
    public static readonly (string Label, double Beats)[] LoopSizes = [
        ("¼", 0.25),
        ("½", 0.50),
        ("1", 1.00),
        ("2", 2.00),
        ("4", 4.00),
        ("8", 8.00),
        ("16", 16.00),
        ("32", 32.00)
    ];
    private double loopSize = 8.0;
    private double jumpSize = 8.0;
    private bool loopJumpLock = true;

    // The beat model. BeatMarkers is the flat view of it that the waveform draws; the
    // grid is what every piece of beat ARITHMETIC asks, because a single beatsPerSecond cannot answer anything once a track has more than one tempo.
    private BeatGrid grid = new([], 0, 1);
    internal List<(double X, double Seconds)> BeatMarkers = new();
    private double cuePoint = 0;

    // Where the playhead was last put by hand, or NaN once the cue has been set there or gone back to.
    // It is what tells CueDown whether to set the cue or only play from it.
    private double movedTo = double.NaN;

    private KeyTools keyTools = new();
    // ---------------------------------------------------------------- what it is and what it holds

    // The slot in the settings this deck belongs to: its name and colour, and where the loop, jump
    // and effect settings are kept. Set again by the mixer when the settings dialog is saved,
    // because that replaces the whole settings object.
    public PlayerSettings Settings { get; set; }

    // The deck to sync to. None for the Track Properties preview.
    public Deck? Other { get; set; }

    // A preview rather than a deck: no tempo fader, EQ, filters, effects or loop.
    public bool MinimalMode { get; }

    // A click on every grid beat, mixed into this deck's audio. Only the Track Properties preview
    // passes one; it is owned by whoever passes it, so its state outlives a track change here.
    private Metronome? Metronome { get; }

    // The track that is loaded, or being loaded. Never one that was only asked for and refused.
    public DFile? File { get; private set; }

    // ---------------------------------------------------------------- the controls

    // Where each control stands, 0 to 1. The knobs and faders on screen show these and call the
    // setters below, and so does MIDI, so there is one answer to where a control is.
    public double TrackVolume => trackVolume;
    public double TempoFader { get; private set; } = 0.5;       // runs backwards: larger is slower
    public double EqHi { get; private set; } = 0.5;
    public double EqMid { get; private set; } = 0.5;
    public double EqLow { get; private set; } = 0.5;
    public double FilterColor { get; private set; } = 0.5;
    public double FilterKey { get; private set; } = 0.5;
    public bool SendToMonitor => sendToMonitor;
    public double LoopSize => loopSize;
    public double JumpSize => jumpSize;
    public bool LoopJumpLock => loopJumpLock;

    // Where a double-click puts the two faders back to.
    public const double DefaultTrackVolume = 0.8;
    public const double DefaultTempoFader = 0.5;

    // The centre frequencies the three EQ knobs work at, chosen in the settings dialog.
    private EqualizerProfile eqProfile;
    public EqualizerProfile EqProfile {
        get => eqProfile;
        set {
            eqProfile = value;
            ApplyEqValues();
        }
    }

    // ---------------------------------------------------------------- events

    // Something a control or a readout shows has changed. Never raised by the platter.
    public event Action? Changed;

    // A new playhead reading is in Head, about 30 times a second whether or not it has moved.
    public event Action? Ticked;

    // For the VU meter: the track's own level, the level after the faders, and which half of the
    // bar the playhead is in. About as often.
    public event Action<double, double, int>? LevelsChanged;

    // The grid was edited: whatever draws it has to be drawn again.
    public event Action? GridChanged;

    // One view failing - a page that is closing, say - must not stop the deck or the other views.
    internal static void Raise<T>(Action<T>? handlers, T what) {
        foreach(Action<T> handler in Delegate.EnumerateInvocationList(handlers)) Raise(() => handler(what));
    }

    internal static void Raise(Action? handlers) {
        foreach(Action handler in Delegate.EnumerateInvocationList(handlers)) {
            try {
                handler();
            } catch(Exception ex) {
                Program.Logger.LogError($"A view failed to follow its deck: {ex.Message}");
            }
        }
    }

    private void RaiseLevels(double real, double heard) {
        foreach(var handler in Delegate.EnumerateInvocationList(LevelsChanged)) {
            try {
                handler(real, heard, InBeatIndex);
            } catch(Exception ex) {
                Program.Logger.LogError($"A view failed to follow its deck: {ex.Message}");
            }
        }
    }

    // ---------------------------------------------------------------- state

    private volatile DeckStates state = DeckStates.Empty;
    public DeckStates State => state;
    public bool IsPlaying => state == DeckStates.Playing;

    // Playing, with the setting on that keeps a playing deck from being given another track.
    public bool IsLocked => IsPlaying && Program.Settings.Playback.LockOnPlay;

    // Held while a control is put onto the audio chain, because a page, the controller and the mixer
    // can all move controls at once: without it two moves could interleave and leave the audio on
    // the older one. Only ever around BASS calls - never while a track opens or a view is told, and
    // no audio callback or platter event takes it.
    private readonly Lock controls = new();

    // Why the deck is Failed, in words for whoever is looking at it. Empty in every other state.
    public string FailureReason { get; private set; } = "";

    private void SetState(DeckStates value) {
        if(value != DeckStates.Failed) FailureReason = "";
        if(state == value) return;
        state = value;
        Raise(Changed);
    }

    public Deck(PlayerSettings settings, bool minimalMode = false, Metronome? metronome = null) {
        Settings = settings;
        MinimalMode = minimalMode;
        Metronome = metronome;

        PlaybackSettings playback = Program.Settings.Playback;
        WaveformBarWidth = playback.WaveformZoom;
        eqProfile = Program.Settings.EqualizerProfiles.FirstOrDefault(p => p.Name == playback.EqProfile) ?? Program.Settings.EqualizerProfiles[0];

        SetTempoRange(playback.TempoRange);
        if(!MinimalMode) {
            ApplyFxSettings();
            loopJumpLock = Settings.LoopJumpLock;
            loopSize = Settings.LoopSize;
            jumpSize = Settings.JumpSize;
        }

        lock(liveDecks) liveDecks.Add(this);

        Task.Run(MonitorPlayback);
        Task.Run(MonitorBeats);
    }

    // ---------------------------------------------------------------- the playhead

    // Track position being heard, as of the last MonitorBeats tick.
    public double PlaybackPosition => playbackPosition;

    public long PlaybackHead => (long)head.Position;

    // The waveform is drawn one bar per DFile.TimeSlice of audio, so its horizontal position
    // converts to and from seconds without going anywhere near byte offsets. Public because
    // callers that place things at the playhead (cue points, the downbeat) need the same
    // conversion - they used to hardcode "/ 100.0", which is only correct at a zoom of 5.
    public double WaveformHeadToSeconds(long head) {
        if(WaveformBarWidth <= 0) return 0;
        return head * DFile.TimeSlice / WaveformBarWidth;
    }

    // The playhead as the synced waveforms draw it, read once per MonitorPlayback tick: position in
    // head units, speed in head units a second, and when it was read on ClockMs. The browser
    // extrapolates between readings (Waveform.razor.js), which is what makes the waveform scroll
    // on the display's frame clock instead of jumping once per tick - so the speed matters as
    // much as the position, and the timestamp is what keeps the circuit's jitter out of it.
    private volatile HeadSample head = new(0, 0, 0);
    public HeadSample Head => head;

    private static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    public static double ClockMs => clock.Elapsed.TotalMilliseconds;

    // How fast the heard position is moving, in track seconds per second. The engine's velocity is
    // in source time; the tempo stream after it runs that faster or slower again.
    //
    // Asks the MIXER whether the deck is running. A deck is paused with BASS_Mixer_ChannelPause,
    // and BASS_ChannelIsActive - what MonitorPlayback tests - still says PLAYING for a decoding
    // channel paused that way. Nor is the engine's velocity enough on its own: a freshly loaded
    // engine reports play speed until a seek or a scratch first tells it otherwise. Taking either
    // at its word told the browser a parked deck was moving, so it ran the waveform ahead and the
    // next reading pulled it back, every tick - the lines flickered by a pixel or two.
    private double TrackSpeed() {
        if(engine == null || masterSplitterHandle == 0) return 0;
        if(BassMix.BASS_Mixer_ChannelIsActive(masterSplitterHandle) != BASSActive.BASS_ACTIVE_PLAYING) return 0;
        double tempo = (1.0 + ReScaleTempoFader()) * (double.IsFinite(warpFactor) ? warpFactor : 1.0);
        double speed = engine.Velocity * tempo;
        return double.IsFinite(speed) ? speed : 0;
    }

    private void SampleHead(double position, double rate) {
        head = new HeadSample(position, rate, ClockMs);
        Raise(Ticked);
    }

    // The overview waveform is absolute: dragging it means "go here", not "scratch". While it is
    // held this is where the hand is, and MonitorPlayback keeps seeking to it.
    private const long NotDragging = long.MinValue;
    private long overviewDrag = NotDragging;

    public void DragOverview(long position) => Interlocked.Exchange(ref overviewDrag, position);

    public void ReleaseOverview() => Interlocked.Exchange(ref overviewDrag, NotDragging);

    // Track position currently being heard. The engine maps the mixer's report of how far into
    // its output stream playback has reached back onto a position in the source file.
    public double PositionSeconds {
        get {
            if(engine == null || masterSplitterHandle == 0) return 0;
            long outBytes = BassMix.BASS_Mixer_ChannelGetPosition(masterSplitterHandle, BASSMode.BASS_POS_BYTE);
            if(outBytes < 0) return engine.DecodeSeconds;
            return engine.SourceSecondsAtOutputFrame(outBytes / engine.BytesPerFrame);
        }
    }

    // The engine reports the decoded length, which is exact. Some sources cannot report a length
    // at all, in which case fall back to the duration measured during analysis - returning 0 here
    // would disable every loop and block the jog nudges.
    public double LengthSeconds {
        get {
            double fromEngine = engine?.LengthSeconds ?? 0;
            return fromEngine > 0 ? fromEngine : (File?.Duration ?? 0);
        }
    }

    // ---------------------------------------------------------------- scratching

    // True while the gesture that started on a paused deck is still running. Such a deck has to
    // end up paused again, so the release always brakes rather than spinning up to play speed.
    private bool scratchFromPaused;

    private void ApplyScratchSettings() {
        if(engine == null) return;
        ScratchSettings s = Program.Settings.Playback.Scratch;
        engine.TouchMode = s.TouchMode;
        engine.ReleaseMode = s.ReleaseMode;
        engine.SpinUpTime = s.SpinUpTime;
        engine.BrakeTime = s.BrakeTime;
        engine.FollowTime = s.FollowTime;
    }

    // Whose hand is on the record: a waveform on somebody's page, or the platter. Whoever grabbed it
    // first has it until they let go, because the engine follows one position and two hands would
    // each drag it back to theirs. A holder counts only while the engine is touched - loading another
    // track makes a new engine, which nobody is holding.
    private object? hand;
    private static readonly object Platter = new();

    private bool Holds(object who) => ReferenceEquals(Volatile.Read(ref hand), who);

    // The record has been grabbed. From here until EndScratch the hand sets playback speed. False if it
    // could not be: somebody else has it, or there is nothing to grab.
    public bool BeginScratch(object who) {
        if(engine == null || !Program.Settings.Playback.Scratch.Enabled) return false;

        object? holder = Volatile.Read(ref hand);
        if(holder != null && holder != who && engine.IsTouched) return false;
        if(Interlocked.CompareExchange(ref hand, who, holder) != holder) return false;

        ApplyScratchSettings();

        scratchFromPaused = !IsPlaying;
        if(scratchFromPaused) {
            // Let audio flow so a cued deck can be scratched, and make sure it comes to rest
            // again afterwards rather than running away at play speed.
            engine.ReleaseMode = ReleaseModes.Stop;

            // These channels are added with BASS_MIXER_CHAN_NORAMPIN, so resuming them steps
            // straight from silence to whatever the deck was left sitting on. Ask the engine to
            // fade in, since nothing downstream will.
            engine.FadeInFromSilence();
            PlayOutputs();
        }

        gestureOffsetSeconds = 0;
        engine.Resume();
        engine.Touch();
        return true;
    }

    // How far the hand has dragged the record since it was grabbed, in source seconds. The engine
    // follows this position; nothing here turns it into a speed.
    //
    // Differentiating it is what used to make scratching sound wrong. One waveform pixel is
    // DFile.TimeSlice / WaveformBarWidth of audio - 12.5ms at the default zoom - and the browser
    // reports whole pixels, so a speed derived from one event was always a multiple of ~0.78x.
    // Events also arrive in bursts over the circuit, which no amount of fitting can undo: a speed
    // estimated across a burst is wrong for the whole burst. A position has neither problem, and
    // it self-corrects, because the record ends up wherever the hand actually put it.
    //
    // There is deliberately no time argument: how long the hand took to get here is exactly the
    // quantity that used to be divided by, and the engine does not need it.
    public void ScratchBy(object who, double deltaPixels) {
        if(engine == null || !engine.IsTouched || !Holds(who) || WaveformBarWidth <= 0) return;
        if(deltaPixels != 0) NoteScratchMove();

        gestureOffsetSeconds += deltaPixels * DFile.TimeSlice / WaveformBarWidth
                                * Program.Settings.Playback.Scratch.MouseSensitivity;
        engine.SetGestureTarget(gestureOffsetSeconds);
    }

    private double gestureOffsetSeconds;

    // Dragging a stopped record is how it is put somewhere. Scratching a playing one is performing, and
    // must not cost the cue. The value hardly matters: CueDown reads a stopped deck's own position.
    private void NoteScratchMove() {
        if(scratchFromPaused) movedTo = PositionSeconds;
    }

    // One revolution of a 33 1/3 rpm record.
    private const double VinylSecondsPerRevolution = 60.0 / (100.0 / 3.0);

    // The platter's own entry point, alongside ScratchBy for the mouse. A jog wheel has no
    // position to report - only how far it has turned since the last message - so the ticks are
    // integrated here into the same displacement the mouse builds and handed to the same servo.
    // Nothing differentiates, for exactly the reason written above ScratchBy.
    //
    // Ticks become seconds through the platter, not through the waveform: a revolution is 1.8
    // seconds of audio whatever the zoom happens to be. An uncalibrated mapping does nothing at
    // all rather than picking a scale, because a wrong scale here does not feel slightly off - it
    // moves the record the wrong distance.
    // The platter's touch sensor is the intended way to engage a scratch, and on hardware that
    // holds that signal steady while the platter is gripped it still is. The DDJ-SB3 does not: it
    // pulses the note on and then straight off, so every rotation arrived with the gesture
    // disengaged and was silently discarded - the platter mapped perfectly and did nothing.
    //
    // Turning a platter is itself unambiguous evidence that a hand is on it, so rotation engages
    // the gesture when touch has not already done so, and stillness ends it. Touch still does the
    // job it was meant to, and on a controller that reports it properly nothing here changes.
    private bool jogAutoEngaged;
    private DateTime lastJogTickAt = DateTime.MinValue;

    // How long the platter must sit still before an auto-engaged gesture is released. Long enough
    // to ride out the gap between ticks when the platter is crawling, short enough that letting go
    // feels immediate. At a few hundred ticks per revolution even a very slow turn ticks far
    // faster.
    private static readonly TimeSpan JogIdleRelease = TimeSpan.FromMilliseconds(180);

    // The two platter CCs are not as exclusive as they look. The rim's CC keeps reporting while
    // the top plate is held, so one physical turn arrives twice, and each half is read as a
    // different gesture: the scratch moved the record and the bend pushed the tempo fader at the
    // same time. That is not a scratch - a scratch changes position, never tempo - and on a
    // stopped deck it was worse still, because the rim's copy scrubbed too and the record moved
    // twice as far as the hand did.
    //
    // So the top plate wins. While it is the one being used, the rim's CC is dropped outright
    // rather than merged: the hand is on the record, and what the record does is the hand's to
    // say. `lastTopPlateAt` is set only once a gesture is actually engaged, so with scratching
    // switched off the rim still bends as it always did.
    private DateTime lastTopPlateAt = DateTime.MinValue;
    private bool jogTouchHeld;

    // Also asked by the mixer, for a platter that reports the plate and the rim on one control. It
    // outlasts the touch while the platter is still turning, so a spin that was let go plays out.
    public bool TopPlateActive => jogTouchHeld || DateTime.UtcNow - lastTopPlateAt < JogIdleRelease;

    public void ScratchByTicks(int ticks, int ticksPerRevolution) {
        ScratchByTicks(ticks, ticksPerRevolution, true);
    }

    private void ScratchByTicks(int ticks, int ticksPerRevolution, bool fromTopPlate) {
        if(engine == null || ticksPerRevolution <= 0) return;

        if(!engine.IsTouched || !Holds(Platter)) {
            // Refused means scratching is switched off, the deck has no track, or somebody has the
            // record with the mouse.
            if(!BeginScratch(Platter)) return;
            jogAutoEngaged = true;
        }

        DateTime now = DateTime.UtcNow;
        lastJogTickAt = now;
        if(fromTopPlate) lastTopPlateAt = now;

        if(ticks != 0) NoteScratchMove();
        gestureOffsetSeconds += (double)ticks / ticksPerRevolution * VinylSecondsPerRevolution;
        engine.SetGestureTarget(gestureOffsetSeconds);
    }

    // The free platter - the rim pushed rather than the record held - and what it should do
    // depends on whether the deck is running.
    //
    //   stopped   there is nothing to bend, and the obvious reading of turning the platter is to
    //             scrub, which is what dragging the waveform does with a mouse. So it scrubs, by
    //             the same path and with the same gearing as a scratch.
    //   playing   the track keeps its position and is pushed along or held back by running a
    //             little fast or a little slow for as long as the rim keeps moving. That is what
    //             the SYNC arrows beside the tempo fader do while held, so this drives the same
    //             fader by the same amount - the two controls agree, and the tempo readout
    //             follows the bend instead of quietly disagreeing with it.
    public void JogBendByTicks(int ticks, int ticksPerRevolution) {
        if(engine == null || File == null || ticksPerRevolution <= 0) return;

        // A gesture is already running off the top plate, and this is the same turn reported a
        // second time. Drop it, and drop anything banked with it, so neither the bend nor the
        // scrub below doubles what the record is already doing.
        if(TopPlateActive) {
            Interlocked.Exchange(ref pendingBendTicks, 0);
            return;
        }

        if(!IsPlaying) {
            ScratchByTicks(ticks, ticksPerRevolution, false);
            return;
        }

        // Banked rather than acted on here. At a few hundred ticks a revolution a hand on the rim
        // is worth hundreds of messages a second, and the fader is a rendered control -
        // MonitorPlayback spends them at its own rate instead.
        Interlocked.Add(ref pendingBendTicks, ticks);
        pendingBendScale = ticksPerRevolution;
    }

    private int pendingBendTicks;
    private int pendingBendScale;
    private bool bending;
    private double bendBaseTempo;
    private double appliedBend;
    private DateTime lastBendAt = DateTime.MinValue;
    private DateTime lastBendSampleAt = DateTime.MinValue;

    // How far the fader is pushed when the rim is travelling as fast as the record plays. The SYNC
    // arrows step a flat 0.1 because a mouse has no speed to report; a platter does, so the bend
    // follows how hard it is being pushed and this is only the ceiling.
    private const double MaxBend = 0.25;

    // The fader is a rendered control, so it is moved only when the bend has actually changed by
    // something a listener could hear.
    private const double BendStep = 0.005;

    private void ApplyPendingBend() {
        if(MinimalMode) return;          // no tempo fader to bend

        DateTime now = DateTime.UtcNow;
        double elapsed = (now - lastBendSampleAt).TotalSeconds;
        lastBendSampleAt = now;

        int ticks = Interlocked.Exchange(ref pendingBendTicks, 0);

        // The same rule as in JogBendByTicks, applied where it is final: nothing the rim said can
        // move the tempo while the record is being held. This catches the ticks banked in the
        // instant before the plate was grabbed, which would otherwise land as one bend after it.
        // Falling through rather than returning is deliberate - a bend already under way when the
        // hand arrived still has to be put back, and that is what the tail below does.
        if(TopPlateActive) ticks = 0;

        if(ticks != 0 && IsPlaying && File != null && pendingBendScale > 0 && elapsed is > 0 and < 1) {
            // The first push of a bend remembers where the fader was, so that however the bend
            // wanders afterwards there is one true value to come back to.
            if(!bending) {
                bending = true;
                bendBaseTempo = TempoFader;
                appliedBend = 0;
            }

            // Rate rather than distance, expressed against the speed the record itself travels at:
            // 1.0 means the rim is being pushed exactly as fast as the music plays. That keeps the
            // feel the same whatever the platter's tick resolution turns out to be.
            double atPlaybackSpeed = pendingBendScale / VinylSecondsPerRevolution;
            double howHard = ticks / elapsed / atPlaybackSpeed;
            double offset = Math.Clamp(howHard, -1, 1) * MaxBend;

            if(Math.Abs(offset - appliedBend) >= BendStep) {
                appliedBend = offset;

                // The fader runs backwards - larger is slower, which is why SlowDown is the one
                // that adds - so pushing the platter forwards has to subtract.
                SetTempo(bendBaseTempo - offset);
            }

            lastBendAt = now;
            return;
        }

        if(!bending) return;
        if(IsPlaying && now - lastBendAt < JogIdleRelease) return;

        // The rim has stopped, or the deck has. Put the tempo back exactly as releasing the SYNC
        // arrow does.
        bending = false;
        appliedBend = 0;
        SetTempo(bendBaseTempo);
    }

    // Called for both edges of the platter's touch sensor. A release is honoured only once the
    // platter has actually stopped, because on this hardware the sensor drops out mid-turn and
    // acting on that would cut a gesture the platter is still driving.
    public void JogTouchChanged(bool touched) {
        if(touched) {
            // Re-grabbing an already engaged gesture would reset the accumulated displacement and
            // jump the record, so only a fresh grab begins one.
            if((engine == null || !engine.IsTouched || !Holds(Platter)) && !BeginScratch(Platter)) return;
            jogAutoEngaged = false;
            lastJogTickAt = DateTime.UtcNow;

            // Hardware that holds this signal for the whole grab hands the platter to the top
            // plate from the moment of contact, before a single tick has arrived. Hardware that
            // only pulses it - the DDJ-SB3 - drops straight back out below, and the rotation
            // itself does the same job through lastTopPlateAt. Gated on the gesture having
            // actually engaged, so a deck with scratching switched off keeps bending from the rim.
            jogTouchHeld = engine?.IsTouched ?? false;
            return;
        }

        jogTouchHeld = false;
        if(!Holds(Platter)) return;

        if(DateTime.UtcNow - lastJogTickAt > JogIdleRelease) {
            EndScratch(Platter);
            jogAutoEngaged = false;
        } else {
            // The hand let go of the sensor but the platter is still moving. Hand it to the idle
            // check rather than stopping a gesture in progress.
            jogAutoEngaged = true;
        }
    }

    // Runs on the MonitorPlayback tick. The fields it reads are written from the MIDI thread; both
    // are single values whose worst case is releasing one tick early or late.
    private void ReleaseIdleJog() {
        if(!jogAutoEngaged || engine == null || !engine.IsTouched) return;
        if(DateTime.UtcNow - lastJogTickAt < JogIdleRelease) return;

        jogAutoEngaged = false;
        EndScratch(Platter);
    }

    public void EndScratch(object who) {
        // Cleared whether or not there was a gesture to end: a stale hold would keep the rim
        // locked out of bending for as long as the deck lived.
        if(who == Platter) jogTouchHeld = false;

        if(!Holds(who)) return;
        if(engine is { IsTouched: true }) engine.Release();

        // Last, so that nobody can take the record between the two and have it let go for them.
        Interlocked.CompareExchange(ref hand, null, who);
    }

    public bool IsScratching => engine?.IsTouched ?? false;

    // Moves the playhead. The engine cannot be seeked by BASS (a STREAMPROC stream only accepts
    // position 0), so the move happens inside the engine and the chain is then reset to 0, which
    // flushes the FX and mixer buffers so the new position is heard straight away instead of
    // after the buffered audio drains.
    public void SeekSeconds(double seconds) {
        if(engine == null) return;

        engine.RequestSeek(seconds);
        if(masterSplitterHandle == 0) heldPosition = seconds;        // no output to seek; see ReleaseOutputs
        splitterStreams.ForEach(h => BassMix.BASS_Mixer_ChannelSetPosition(h, 0L, BASSMode.BASS_POS_BYTE
                                                                                 | BASSMode.BASS_POS_MIXER_RESET
                                                                                 | BASSMode.BASS_MIXER_CHAN_NORAMPIN
                                                                                 | BASSMode.BASS_POS_FLUSH));
    }

    public int InBeatIndex { get; private set; } = 1;

    public int WaveformBarWidth { get; set; }

    public void SetTempoRange(double range) {
        tempoMin = range / 100.0;
        tempoMax = -range / 100.0;
        tempoRange = tempoMax - tempoMin;
    }

    public void Play(bool autoSync) {
        if(masterSplitterHandle == 0) return;
        if(IsPlaying) {
            PauseOutputs();
            SetState(DeckStates.Stopped);
        } else if(state == DeckStates.WaitingForSync) {
            AbandonSync();        // a second click abandons the wait rather than stacking one
        } else {
            // Lift any halt left by a braked release before EITHER path starts the deck. The
            // synced path used to skip this, so a deck that had been scratched while paused came
            // back in the engine's Stopped state - which targets zero velocity. It played: it
            // crept for as long as the slew took and then sat still, with the transport running.
            engine?.Resume();

            if(autoSync && (Other?.IsPlaying ?? false)) {
                StartSynced();
            } else {
                PlayOutputs();
                SetState(DeckStates.Playing);
            }
        }
    }

    // Starts and stops the deck in the mixers. Everything that plays or pauses the splitters goes
    // through these two, because the effects have to change hands at the same moment: a deck that
    // stops while a delay or reverb is ringing hands them to the tail stream, so the repeats die
    // away instead of being cut off (and then coming back stale on the next play), and a deck that
    // starts takes them back first, so the two never run the same effect at once.
    private void PlayOutputs() {
        StopTail();
        splitterStreams.ForEach(h => BassMix.BASS_Mixer_ChannelPlay(h));
    }

    private void PauseOutputs() {
        splitterStreams.ForEach(h => BassMix.BASS_Mixer_ChannelPause(h));

        // A cue or a stop on a deck that is already stopped must not restart a tail that is
        // already ringing: the reset in PlayTail would drop a block of it.
        if(!MinimalMode && !Effects.IsTailing && Effects.StartTail()) PlayTail();
    }

    private void PlayTail() {
        // Drops anything a tail splitter still holds from the last tail. With a main and a monitor
        // output the two mixers do not consume in lockstep, and the slower one would otherwise
        // open with a scrap of an echo from minutes ago.
        int source = Effects.TailStream;
        if(source == 0 || tailSplitters.Count == 0) return;
        BassMix.BASS_Split_StreamReset(source);
        tailSplitters.ForEach(h => BassMix.BASS_Mixer_ChannelPlay(h));
    }

    private void StopTail() {
        Effects.StopTail();
        tailSplitters.ForEach(h => BassMix.BASS_Mixer_ChannelPause(h));
    }

    // Waits for the other deck to reach the place in the bar this one is parked at, then drops in on
    // it. Whatever ends the wait early moves the counter on, and that is how the waiting task finds out.
    private int syncWait;

    private void StartSynced() {
        int wait = Interlocked.Increment(ref syncWait);
        SetState(DeckStates.WaitingForSync);

        Task.Run(async () => {
            while(true) {
                await Task.Delay(1);
                if(Volatile.Read(ref syncWait) != wait) return;

                // Nothing left to sync to. Without this the loop spun at 1ms for the rest of
                // the session, and every further click added another one.
                if(Other == null || !Other.IsPlaying) {
                    AbandonSync();
                    return;
                }

                bool started = false;
                WithMixersHeld(() => started = Volatile.Read(ref syncWait) == wait && DropIn(Other));
                if(!started) continue;

                SetState(DeckStates.Playing);
                return;
            }
        });
    }

    // Starts this deck in time with the other one, if its moment has come. It comes just before the
    // two would meet, and the deck starts as much earlier in its track, so its first beat is whole.
    private bool DropIn(Deck other) {
        BeatGrid g = grid;
        double from = PositionSeconds, start = from;
        if(other.HasBeats) {
            double theirs = other.MixedSeconds + other.StretchLead;
            double mine = g.BarPhaseAt(from);

            // In a loop that never comes to this place in the bar, the same place in any beat will do.
            // In one too short even for that there is nothing to wait for.
            double bar = BeatGrid.BeatsPerBar;
            Loop loop = other.Loop;
            if(loop.Enabled && theirs >= loop.Start && theirs < loop.End) {
                if(double.IsNaN(other.grid.NearestBarPhase(theirs, mine, loop.Start, loop.End))) bar = 1;
                if(bar == 1 && double.IsNaN(other.grid.NearestBarPhase(theirs, mine, loop.Start, loop.End, true))) bar = 0;
            }

            double early = bar == 0 ? 0 : Math.IEEERemainder(mine - other.grid.BarPhaseAt(theirs), bar);
            double seconds = early * other.HeardBeatSeconds();
            if(seconds is > LeadIn or < -LeadIn) return false;

            // Too near the start of the track to begin any earlier: wait for the beat itself.
            start = g.Advance(from, -early) - StretchLead;
            if(start < 0 && early > 0) return false;
        }
        SeekSeconds(start);
        PlayOutputs();
        return true;
    }

    // How far from its moment a jump or a synced start may be made, in seconds. It is made exactly in
    // time wherever in this it falls; it has only to be longer than the timer that watches for it.
    private const double LeadIn = 0.03;

    // Runs `move` with nothing being mixed, so that where the decks are cannot change between reading
    // it and seeking: a block that got in there would put the deck out by its length.
    private static void WithMixersHeld(Action move) {
        List<int> mixers = [.. Program.BassMixHandles.Select(m => m.Handle)];
        mixers.ForEach(m => Bass.BASS_ChannelLock(m, true));
        try {
            move();
        } finally {
            mixers.ForEach(m => Bass.BASS_ChannelLock(m, false));
        }
    }

    private void AbandonSync() {
        Interlocked.Increment(ref syncWait);
        if(state == DeckStates.WaitingForSync) SetState(DeckStates.Stopped);
    }

    public void Stop(bool resetToCuePoint) {
        // Before anything else, or a deck stopped while waiting for its beat starts anyway.
        AbandonSync();
        if(masterSplitterHandle == 0) return;

        PauseOutputs();
        movedTo = double.NaN;
        SeekSeconds(resetToCuePoint ? cuePoint : 0);
        SetState(DeckStates.Stopped);
    }

    // The CUE button going down; letting it go is Stop(true). If the playhead has been moved since the
    // cue was last set, the cue is set there first, on the nearest beat if snap says so. A playing deck
    // has run on since it was moved, so there it is the place it was moved to that counts.
    public void CueDown(bool snap, bool autoSync) {
        double moved = movedTo;
        if(!double.IsNaN(moved)) {
            double position = SetCuePoint(IsPlaying ? moved : PositionSeconds, snap);
            if(!IsPlaying) SeekSeconds(position);
        }
        Play(autoSync);
    }

    public void SetTrackVolume(double value) {
        value = Math.Clamp(value, 0, 1);
        if(trackVolume == value) return;
        ApplyTrackVolume(value);
        Raise(Changed);
    }

    public void SetMonitorVolume(double value) {
        monitorVolume = value;
        SetAudioMatrixVolume();
    }

    public void SetMonitorMix(double value) {
        monitorMix = value;
        SetAudioMatrixVolume();
    }

    public void SetCrossFaderVolume(double value) {
        crossFaderVolume = value;
        SetAudioMatrixVolume();
    }

    private void ApplyTrackVolume(double value) {
        trackVolume = value;
        lock(controls) {
            if(faderHandle != 0) Bass.BASS_FXSetParameters(faderHandle, new BASS_BFX_VOLUME { fVolume = (float)trackVolume });
        }
        SetAudioMatrixVolume();
    }

    public void SetTempo(double value) {
        if(MinimalMode) return;          // no tempo fader

        value = Math.Clamp(value, 0, 1);
        if(TempoFader == value) return;
        TempoFader = value;
        ApplyTempo();
        Raise(Changed);
    }

    // How much faster the beat grid says this stretch of the track has to be played to sit on a
    // quantised beat. 1.0 on any track whose grid has not been edited, so nothing changes speed
    // until an anchor says the track drifts.
    private double warpFactor = 1.0;

    private float TempoPercent => (float)(((1.0 + ReScaleTempoFader()) * warpFactor - 1.0) * 100.0);

    private void ApplyTempo() {
        if(masterSplitterHandle == 0) return;

        // The fader is a percentage change and the warp is a multiplier on the resulting rate, so
        // they compose rather than add: pulling the fader on a warped track still gives the same
        // proportional change it would on any other.
        lock(controls) {
            Bass.BASS_ChannelSetAttribute(tempoHandle, BASSAttribute.BASS_ATTRIB_TEMPO, TempoPercent);
        }
        if(Program.Settings.Playback.SyncPlayersBpm) {
            // FIXME: Implement necessary checks to avoid infinite recursion
            //Other?.SyncBpmToOther();
        }
    }

    public void SyncBpmToOther() {
        if(File == null || Other?.File == null || File.BPM <= 0 || Other.File.BPM <= 0) return;

        double factor = (1.0 - Other.AdjustedBPM / File.BPM) * 1.0 / Math.Abs(tempoRange);
        SetTempo(factor + 0.5);
    }

    // The SYNC button. Takes on the other deck's tempo, unless told not to, and makes the shortest
    // jump that puts this deck's beat 1 on the other's. With either deck stopped there is nothing
    // to line up with, so it goes to the start of the bar it is in.
    public void SyncToOther(bool matchBpm) {
        if(File == null || IsScratching) return;

        if(matchBpm) {
            SyncBpmToOther();
            // A nudge still held goes back to this tempo when it is let go, not to the old one.
            currentTempoValue = bendBaseTempo = TempoFader;
        }
        if(HasBeats) WithMixersHeld(LineUpWithOther);
    }

    private void LineUpWithOther() {
        BeatGrid g = grid;
        Deck? other = Other;
        double here = MixedSeconds;
        if(!IsPlaying || other is not { IsPlaying: true, HasBeats: true }) {
            double start = g.BarStart(PositionSeconds);
            if(!IsPlaying) movedTo = start;
            SeekSeconds(start);
            return;
        }

        // A playing loop is not left. One too short to hold the right beat of the bar gets the beats
        // lined up, whichever they are.
        double from = 0, to = LengthSeconds;
        bool looping = Loop.Enabled && here >= Loop.Start && here < Loop.End;
        if(looping) (from, to) = (Loop.Start, Loop.End);

        double phase = other.grid.BarPhaseAt(other.MixedSeconds + other.StretchLead);
        double target = g.NearestBarPhase(here, phase, from, to);
        if(double.IsNaN(target) && looping) target = g.NearestBarPhase(here, phase, from, to, true);
        if(!double.IsNaN(target)) SeekSeconds(target - StretchLead);
    }

    // The track position going into the mixer now, which is where a seek comes in. PositionSeconds is
    // the one being heard, and that is older by whatever the sound card holds: 40 ms on an ordinary one.
    private double MixedSeconds {
        get {
            if(engine == null || masterSplitterHandle == 0) return 0;
            long outBytes = BassMix.BASS_Mixer_ChannelGetPositionEx(masterSplitterHandle, BASSMode.BASS_POS_BYTE, 0);
            return outBytes < 0 ? PositionSeconds : engine.SourceSecondsAtOutputFrame(outBytes / engine.BytesPerFrame);
        }
    }

    // How far ahead of its reported position a track sounds while the tempo stream is stretching it, in
    // seconds. The stream picks each piece from up to 28 ms further on, wherever it joins best. These are
    // averages measured on music, and alike from track to track; at its own tempo a track is not touched.
    private double StretchLead => TempoPercent switch { 0 => 0, < 0 => 0.012, _ => 0.006 };

    public void SyncKeyToOther() { // FIXME: This needs to accept a list of other players if we ever want to support more than 2 players
        if(File == null || Other?.File == null || File.Key == string.Empty || Other.File.Key == string.Empty) return;

        var otherKey = keyTools.ToMidiNote(Other.AdjustedKey);
        var thisKey = keyTools.ToMidiNote(File.Key);
        SetPitch(otherKey - thisKey);
    }

    public double ReScaleTempoFader() {
        return ReScaleTempoValue(TempoFader - 0.5);
    }

    private double ReScaleTempoValue(double value, double oldMin = double.MinValue, double oldMax = double.MaxValue, double newMin = double.MinValue, double newMax = double.MaxValue) {
        if(oldMin == double.MinValue) oldMin = -0.5;
        if(oldMax == double.MaxValue) oldMax = +0.5;
        if(newMin == double.MinValue) newMin = tempoMin;
        if(newMax == double.MaxValue) newMax = tempoMax;
        return (((value - oldMin) * (newMax - newMin)) / (oldMax - oldMin)) + newMin;
    }

    // The tempo and the key as they are heard, after the tempo fader and the key knob.
    public double AdjustedBPM {
        get => (File?.BPM ?? 0) * (1.0 + ReScaleTempoFader());
    }

    public int KeyShift => (int)Math.Ceiling(pitch.fSemitones);

    public string AdjustedKey {
        get {
            if(File == null || File.Key == string.Empty) return string.Empty;
            int semitones = KeyShift;
            if(semitones == 0) return File.Key;
            int keyNumber = keyTools.ToMidiNote(File.Key);
            return keyTools.FromMidiNote((int)(keyNumber + semitones), Program.Settings.KeyNotation);
        }
    }

    // The SYNC arrows on screen, held down and let go.
    public void SlowDown() {
        currentTempoValue = TempoFader;
        SetTempo(TempoFader + 0.1);
    }

    public void SpeedUp() {
        currentTempoValue = TempoFader;
        SetTempo(TempoFader - 0.1);
    }

    public void ResetTempo() => SetTempo(currentTempoValue);

    // The SYNC arrows for a controller. A release with no press before it is ignored, and so is a
    // second press while one is held: either would store or restore the wrong tempo.
    private int tempoNudge = 0;
    public void TempoNudge(int direction, bool pressed) {
        if(pressed) {
            if(tempoNudge != 0) return;
            tempoNudge = direction;
            currentTempoValue = TempoFader;
            SetTempo(TempoFader - direction * 0.1);
        } else if(tempoNudge == direction) {
            tempoNudge = 0;
            SetTempo(currentTempoValue);
        }
    }

    public void SetEqHi(double value) => SetEq(value, EqMid, EqLow);

    public void SetEqMid(double value) => SetEq(EqHi, value, EqLow);

    public void SetEqLow(double value) => SetEq(EqHi, EqMid, value);

    private void SetEq(double hi, double mid, double low) {
        if(hi == EqHi && mid == EqMid && low == EqLow) return;
        EqHi = hi;
        EqMid = mid;
        EqLow = low;
        ApplyEqValues();
        Raise(Changed);
    }

    private void ApplyEqValues() {
        lock(controls) {
            // Low
            eqParams.lBand = 0;
            eqParams.fCenter = eqProfile.Low;
            eqParams.fGain = (float)(EqLow * 30 - 15);
            Bass.BASS_FXSetParameters(eqHandle, eqParams);

            // Mid
            eqParams.lBand = 1;
            eqParams.fCenter = eqProfile.Mid;
            eqParams.fGain = (float)(EqMid * 30 - 15);
            Bass.BASS_FXSetParameters(eqHandle, eqParams);

            // Hi
            eqParams.lBand = 2;
            eqParams.fCenter = eqProfile.Hi;
            eqParams.fGain = (float)(EqHi * 30 - 15);
            Bass.BASS_FXSetParameters(eqHandle, eqParams);
        }
    }

    // The filter reads FilterColor for itself, on the audio thread.
    public void SetFilterColor(double value) {
        if(FilterColor == value) return;
        FilterColor = value;
        Raise(Changed);
    }

    // The KEY knob, whose whole travel is an octave.
    public void SetFilterKey(double value) {
        if(FilterKey == value) return;
        SetPitch((value - 0.5) * 12);
    }

    public double GetRemainingTime() {
        if(File?.Duration > 0) return (File?.Duration - playbackPosition) ?? 0;
        return 0;
    }

    // Tears the chain down in dependency order: the splitters reference the tempo stream, which
    // references the engine's stream, which reads from the master decode stream. The previous
    // code freed the middle of that chain and left the tempo stream dangling, leaking one per
    // track load; doing it in order both fixes that and keeps the engine's stream from being
    // freed twice.
    private void FreeStreams() {
        RemoveSplitters();

        // After the tail splitters are gone: this frees the tail stream they were reading.
        Effects.Detach();

        if(tempoHandle != 0) {
            Bass.BASS_StreamFree(tempoHandle);
            tempoHandle = 0;
        }

        engine?.Dispose();
        engine = null;
        streamHandle = 0;

        if(masterHandle != 0) {
            Bass.BASS_ChannelStop(masterHandle);
            Bass.BASS_StreamFree(masterHandle);
            masterHandle = 0;
        }

        heldPosition = 0;
        gainHandle = 0;
        eqHandle = 0;
        pitchHandle = 0;
        faderHandle = 0;

        // Or the next track inherits this one's correction until the first anchor crossing.
        warpFactor = 1.0;
    }

    // Loads a track. BeginLoad is separate so a view can show the new title while the streams are
    // being built, which over dropbox:// takes long enough to notice.
    public void Load(DFile file) {
        BeginLoad(file);
        FinishLoad();
    }

    public void BeginLoad(DFile file) {
        Stop(false);
        File = file;
        SetState(DeckStates.Loading);
    }

    // The same track again, from a copy that may carry edits made since.
    public void Reload(DFile file) {
        file.Bands ??= File?.Bands;          // or the colours go until they are looked up again
        File = file;
        SetParameters();
        Raise(Changed);
    }

    // Its cue points have been edited, here or in another copy of the track.
    public void TakeCues(DFile file) {
        if(File?.Filename != file.Filename) return;
        File.CuePoints = file.CuePoints;
        Raise(Changed);
    }

    public void FinishLoad() {
        SetState(DeckStates.Loading);        // whatever was pressed since BeginLoad was for the old track

        FreeStreams();
        Peaks = [];                          // or the last track's waveform stays up until the new one's is unpacked
        BeatMarkers = [];
        cuePoint = 0;                        // the last track's cue means nothing in this one
        movedTo = double.NaN;

        if(File == null) return;

        string failure = OpenTrack();

        trackGain = Math.Pow(10, (File.HasReplayGain ? File.ReplayGain : -2) / 20.0);
        ApplyTrackVolume(trackVolume);
        TempoFader = DefaultTempoFader;
        EqHi = EqMid = EqLow = 0.5;
        ApplyControls();
        if(Loop.Enabled) ToggleLoop(true);

        if(failure == "") SetState(DeckStates.Stopped); else Fail(failure);

        // Unpacking the waveform and building the grid takes long enough to be worth keeping off
        // the caller's thread, which is a browser's.
        Task.Run(async () => {
            while(!SetParameters()) {
                await Task.Delay(1000);
                if(disposed) return;
            }

            if(Program.Settings.Playback.SnapToDownBeatOnLoad) SnapTo(File?.DownbeatAt ?? 0, true);

            // The BPM, the key and the waveform are only known now, after the state above was set.
            Raise(Changed);
        });
    }

    // Builds the chain and returns why it could not, or nothing. Opening a track over dropbox:// asks a
    // web server first, and that throws when it fails - which must not reach MonitorPlayback's loop.
    private string OpenTrack() {
        (BASSError Error, string Message) r;
        try {
            r = CreateStreams();
        } catch(Exception ex) {
            r = (BASSError.BASS_ERROR_UNKNOWN, masterHandle == 0 ? nameof(masterHandle) : "");
            Program.Logger.LogError(ex, "Could not open a track");
        }
        if(r.Error == BASSError.BASS_OK) return "";

        Program.Logger.LogError($"Error creating stream ({r.Message}): {r.Error}");
        return r.Error == BASSError.BASS_ERROR_NOCHAN ? "" : DescribeFailure(r.Error, r.Message);
    }

    private void Fail(string reason) {
        FailureReason = reason;
        SetState(DeckStates.Failed);
    }

    private string DescribeFailure(BASSError error, string stage) {
        if(stage != nameof(masterHandle)) return "The audio could not be set up";      // the track itself opened

        string filename = File?.Filename ?? "";
        bool remote = BassStreamFactory.IsRemote(filename);
        if(!remote && !System.IO.File.Exists(filename)) return "The file is not there any more";
        if(error is BASSError.BASS_ERROR_FILEFORM or BASSError.BASS_ERROR_CODEC) return "The file is damaged, or of a kind Diyokee cannot play";
        return remote ? "It could not be read from Dropbox" : "The file could not be opened";
    }

    // Puts every control onto a chain that has just been built, which starts out with none of them.
    // The volume is not here: it goes on with the outputs, in CreateSplitters.
    private void ApplyControls() {
        SetGain(gain.fVolume);
        SetupEQ();
        ApplyTempo();
        if(!MinimalMode) ApplyPitch((FilterKey - 0.5) * 12);
    }

    private (BASSError Error, string Message) CreateStreams() {
        BASSError bassErrorCode = BASSError.BASS_OK;

        FreeStreams();

        // Master Stream
        masterHandle = BassStreamFactory.CreateStreamFile(File?.Filename ?? "", 0, 0, BASSFlag.BASS_STREAM_DECODE
                                                                        | BASSFlag.BASS_STREAM_PRESCAN
                                                                        | BASSFlag.BASS_ASYNCFILE
                                                                        | BASSFlag.BASS_SAMPLE_FLOAT
                                                                        | (Program.Settings.Playback.EnablePrescan ? BASSFlag.BASS_STREAM_PRESCAN : BASSFlag.BASS_DEFAULT));
        bassErrorCode = Bass.BASS_ErrorGetCode();
        // A Dropbox account that is not connected gives no handle without BASS having been asked, so no error.
        if(masterHandle == 0 && bassErrorCode == BASSError.BASS_OK) bassErrorCode = BASSError.BASS_ERROR_UNKNOWN;
        if(masterHandle == 0 || bassErrorCode != BASSError.BASS_OK) return (bassErrorCode, nameof(masterHandle));

        BASS_CHANNELINFO channelInfo = Bass.BASS_ChannelGetInfo(masterHandle);
        isMono = channelInfo.chans == 1;

        // Scratch engine. Replaces the BASS_FX reverse stream: it owns the playhead, applies
        // looping against it, and from Phase 2 will drive playback speed and direction. Pinned to
        // a Velocity of 1.0 it is a byte-for-byte pass-through of the master stream, so the audio
        // reaching the rest of the chain is unchanged.
        engine = new ScratchEngine(masterHandle, channelInfo.freq, channelInfo.chans, Loop);
        streamHandle = engine.StreamHandle;
        ApplyScratchSettings();
        bassErrorCode = Bass.BASS_ErrorGetCode();
        if(streamHandle == 0 || bassErrorCode != BASSError.BASS_OK) return (bassErrorCode, nameof(streamHandle));

        // On the engine's own stream, because that is the one place that knows which source
        // position every frame came from - see Metronome. Re-attached on every build: the DSP
        // goes with the stream it was set on.
        if(Metronome != null) {
            Metronome.Attach(streamHandle, engine, () => grid, channelInfo.freq, channelInfo.chans);

            // The fader goes in ahead of the click (FaderPriority runs first), so it fades the
            // track and leaves the click alone. See SetAudioMatrixVolume.
            faderHandle = Bass.BASS_ChannelSetFX(streamHandle, BASSFXType.BASS_FX_BFX_VOLUME, Metronome.FaderPriority);
            bassErrorCode = Bass.BASS_ErrorGetCode();
            if(faderHandle == 0 || bassErrorCode != BASSError.BASS_OK) return (bassErrorCode, nameof(faderHandle));

            // At the fader's current value at once: a new FX starts at unity, and a chain rebuilt
            // after a stall (MonitorPlayback) does not go back through ApplyTrackVolume.
            Bass.BASS_FXSetParameters(faderHandle, new BASS_BFX_VOLUME { fVolume = (float)trackVolume });
        }

        if(!MinimalMode) {
            // Gain Control
            gainHandle = Bass.BASS_ChannelSetFX(streamHandle, BASSFXType.BASS_FX_BFX_VOLUME, 0);
            bassErrorCode = Bass.BASS_ErrorGetCode();
            if(gainHandle == 0 || bassErrorCode != BASSError.BASS_OK) return (bassErrorCode, nameof(gainHandle));
        }

        // Tempo Control. Built in minimal mode too, unlike the rest of the chain: it is where the
        // beat grid's warp is applied, and the Track Properties preview is the one place a grid
        // gets judged by ear. Without it, gridding would be silent about the thing it is for.
        //
        // Deliberately without BASS_FX_FREESOURCE: the engine owns its own stream and frees it in
        // FreeStreams, so letting the tempo stream free it too would be a double free.
        tempoHandle = BassFx.BASS_FX_TempoCreate(streamHandle, BASSFlag.BASS_FX_TEMPO_ALGO_SHANNON
                                                               | BASSFlag.BASS_STREAM_DECODE);
        bassErrorCode = Bass.BASS_ErrorGetCode();
        if(tempoHandle == 0 || bassErrorCode != BASSError.BASS_OK) return (bassErrorCode, nameof(tempoHandle));

        if(!MinimalMode) {

            // Eq Control
            eqHandle = Bass.BASS_ChannelSetFX(tempoHandle, BASSFXType.BASS_FX_BFX_PEAKEQ, 0);
            bassErrorCode = Bass.BASS_ErrorGetCode();
            if(eqHandle == 0 || bassErrorCode != BASSError.BASS_OK) return (bassErrorCode, nameof(eqHandle));

            // Pitch Control
            pitchHandle = Bass.BASS_ChannelSetFX(tempoHandle, BASSFXType.BASS_FX_BFX_PITCHSHIFT, 0);
            bassErrorCode = Bass.BASS_ErrorGetCode();
            if(pitchHandle == 0 || bassErrorCode != BASSError.BASS_OK) return (bassErrorCode, nameof(pitchHandle));
            pitch.fPitchShift = 0;
            pitch.fSemitones = 0;
            //pitch.lFFTsize = 2048;
            pitch.lOsamp = 32;

            // Resonant Filter Control
            InitResonantFilter();
            int dspHandle = Bass.BASS_ChannelSetDSP(tempoHandle, dspResonantFilter, IntPtr.Zero, 0);
            bassErrorCode = Bass.BASS_ErrorGetCode();
            if(dspHandle == 0 || bassErrorCode != BASSError.BASS_OK) return (bassErrorCode, nameof(dspHandle));

            // Effects: the chopper on the engine's stream, the rest after the filter on this one.
            // Not in minimal mode - the Track Properties preview has no FX panel to drive them.
            Effects.Attach(tempoHandle, streamHandle, engine, () => grid, channelInfo.freq, channelInfo.chans);
            Effects.BeatSeconds = HeardBeatSeconds();
        }

        return CreateSplitters();
    }

    // Taps the chain into one splitter per output mixer. Split out of CreateStreams so the outputs
    // can be rebuilt on their own when the audio matrix gains or loses a device: everything above
    // the splitters - the decode stream, the engine and its playhead, and over dropbox:// the open
    // connection - is then left alone.
    //
    // splitterStreams is published by assignment rather than filled in place. The transport, the
    // MIDI thread and MonitorPlayback all walk it, and a ForEach over a list being rebuilt
    // underneath it throws; same reason BeatMarkers is built into a local and then assigned.
    private (BASSError Error, string Message) CreateSplitters() {
        List<int> splitters = [];

        (BASSError Error, string Message) Fail(BASSError error, string message) {
            foreach(int h in splitters) {
                if(!BassMix.BASS_Mixer_ChannelRemove(h)) Bass.BASS_StreamFree(h);   // not plugged in yet
            }
            return (error, message);
        }

        foreach(var mixHandle in Program.BassMixHandles) {
            int splitterHandle = BassMix.BASS_Split_StreamCreate(tempoHandle, BASSFlag.BASS_STREAM_DECODE, null);

            BASSError bassErrorCode = Bass.BASS_ErrorGetCode();
            if(splitterHandle == 0 || bassErrorCode != BASSError.BASS_OK) return Fail(bassErrorCode, nameof(splitterHandle));
            splitters.Add(splitterHandle);

            bool r = BassMix.BASS_Mixer_StreamAddChannel(mixHandle.Handle, splitterHandle, BASSFlag.BASS_MIXER_CHAN_PAUSE
                                                                                           | BASSFlag.BASS_MIXER_CHAN_NORAMPIN
                                                                                           | BASSFlag.BASS_MIXER_CHAN_BUFFER
                                                                                           | BASSFlag.BASS_STREAM_AUTOFREE
                                                                                           | BASSFlag.BASS_MIXER_CHAN_MATRIX);
            bassErrorCode = Bass.BASS_ErrorGetCode();
            if(!r || bassErrorCode != BASSError.BASS_OK) return Fail(bassErrorCode, nameof(BassMix.BASS_Mixer_StreamAddChannel));

            float[,] matrix = GetSpeakersMatrix(mixHandle.DeviceIndex);
            r = BassMix.BASS_Mixer_ChannelSetMatrix(splitterHandle, matrix);
            bassErrorCode = Bass.BASS_ErrorGetCode();
            if(!r || bassErrorCode != BASSError.BASS_OK) return Fail(bassErrorCode, nameof(BassMix.BASS_Mixer_ChannelSetMatrix));
        }

        // Every output was unchecked in the matrix. Nothing to play into, but the deck stays loaded
        // and comes back the moment an output is checked again.
        if(splitters.Count == 0) return (BASSError.BASS_ERROR_NOCHAN, "no audio outputs configured");

        splitterStreams = splitters;
        masterSplitterHandle = splitters[0];
        tailSplitters = CreateTailSplitters();

        SetAudioMatrixVolume();

        return (BASSError.BASS_OK, "");
    }

    // One tail splitter per output, beside the deck's, paused until a tail needs them. A failure
    // here costs the tails and nothing else, so it is logged rather than failing the deck - and it
    // drops all of them, since the list is only usable while it stays parallel to splitterStreams.
    private List<int> CreateTailSplitters() {
        int source = Effects.TailStream;
        if(MinimalMode || source == 0) return [];

        List<int> splitters = [];
        foreach(var mixHandle in Program.BassMixHandles) {
            int h = BassMix.BASS_Split_StreamCreate(source, BASSFlag.BASS_STREAM_DECODE, null);
            bool ok = h != 0;
            if(ok) {
                splitters.Add(h);
                ok = BassMix.BASS_Mixer_StreamAddChannel(mixHandle.Handle, h, BASSFlag.BASS_MIXER_CHAN_PAUSE
                                                                              | BASSFlag.BASS_MIXER_CHAN_NORAMPIN
                                                                              | BASSFlag.BASS_STREAM_AUTOFREE
                                                                              | BASSFlag.BASS_MIXER_CHAN_MATRIX)
                     && BassMix.BASS_Mixer_ChannelSetMatrix(h, GetSpeakersMatrix(mixHandle.DeviceIndex));
            }

            if(!ok) {
                Program.Logger.LogError($"Could not route the effects' tail: {Bass.BASS_ErrorGetCode()}");
                foreach(int s in splitters) {
                    if(!BassMix.BASS_Mixer_ChannelRemove(s)) Bass.BASS_StreamFree(s);
                }
                return [];
            }
        }
        return splitters;
    }

    // ---------------------------------------------------------------- live audio matrix

    // Every deck there is, including the MinimalMode one the TrackProperties dialog creates.
    private static readonly List<Deck> liveDecks = [];
    private static readonly object reconfigureLock = new();

    // Raised once the graph is running on the new configuration. The decks announce themselves
    // below; this is for everything else that reads Settings.Audio - the monitor controls over in
    // MainConsole - which would otherwise sit on stale state until some unrelated render came
    // along, because the change arrives on a background thread rather than from a UI event.
    public static event Action? AudioDevicesChanged;

    // Applies the current Settings.Audio to the running audio graph, so editing the audio matrix
    // takes effect without a restart. The splitters have to be unplugged before the mixers they
    // feed can be freed, and rebuilt once the new set is in place - hence the three phases. Only
    // the outputs are touched, so a deck keeps its track, its tempo and its position across the
    // change; it will glitch for as long as the rebuild takes.
    public static void ApplyAudioDeviceChanges() {
        lock(reconfigureLock) {
            Deck[] decks;
            lock(liveDecks) decks = [.. liveDecks];

            foreach(Deck d in decks) d.ReleaseOutputs();
            Program.ReconcileAudioDevices();
            foreach(Deck d in decks) d.RebuildOutputs();

            // The cue button is enabled by the presence of a monitor device, and SetAudioMatrixVolume
            // may just have dropped the cue itself, so the decks have to be redrawn either way.
            foreach(Deck d in decks) Raise(d.Changed);
            Raise(AudioDevicesChanged);
        }
    }

    private double heldPosition;
    private bool heldIsPlaying;

    private void ReleaseOutputs() {
        heldIsPlaying = IsPlaying;

        // With every output already unticked there is nothing to ask, and the answer would be 0: the
        // place it was held at last time still stands.
        if(masterSplitterHandle != 0) heldPosition = PositionSeconds;

        RemoveSplitters();
    }

    // Unplugs the deck's and the tail's splitters from every mixer. They carry BASS_STREAM_AUTOFREE,
    // so unplugging them frees them; freeing them here as well would risk hitting a handle BASS has
    // already recycled.
    private void RemoveSplitters() {
        List<int> released = splitterStreams;
        List<int> releasedTail = tailSplitters;
        splitterStreams = [];        // published by assignment; see CreateSplitters
        tailSplitters = [];
        masterSplitterHandle = 0;    // readers already bail on 0, which a freed handle would not do

        foreach(int h in released) BassMix.BASS_Mixer_ChannelRemove(h);
        foreach(int h in releasedTail) BassMix.BASS_Mixer_ChannelRemove(h);
    }

    private void RebuildOutputs() {
        if(engine == null || tempoHandle == 0) return;   // no track loaded

        var r = CreateSplitters();
        if(r.Error != BASSError.BASS_OK) {
            Program.Logger.LogError($"Error rebuilding deck outputs ({r.Message}): {r.Error}");
            return;
        }
        if(state == DeckStates.Failed) SetState(DeckStates.Stopped);     // an output was what it lacked

        // The engine pins its output-frame origin to the mixer's byte counter for this stream, and
        // fresh splitters start that counter at zero. A seek is what re-anchors the two, so the
        // playhead is restored through the same path a cue or a jump uses rather than by carrying
        // a correction around. It also flushes the chain, so the new routing is heard immediately.
        SeekSeconds(heldPosition);

        if(heldIsPlaying) {
            PlayOutputs();
        } else if(Effects.IsTailing) {
            PlayTail();              // stopped mid-tail: let it carry on ringing on the new outputs
        }
    }

    // Nothing else holds these streams, so left playing they could not be stopped by anything short
    // of closing the application.
    private volatile bool disposed;

    public void Dispose() {
        lock(reconfigureLock) {      // not in the middle of the outputs being rebuilt
            disposed = true;
            Interlocked.Increment(ref syncWait);
            state = DeckStates.Empty;        // before the streams go, or MonitorPlayback sees a track that ran out
            lock(liveDecks) liveDecks.Remove(this);
            FreeStreams();
        }
    }

    // ---------------------------------------------------------------- the stream's page

    // Whether the deck is playing and how loud is asked of the mixer, which is what is heard.
    public NowPlaying.Deck? OnAir(int slot) {
        DFile? file = File;
        int splitter = masterSplitterHandle;
        if(file == null || splitter == 0) return null;
        if(BassMix.BASS_Mixer_ChannelIsActive(splitter) != BASSActive.BASS_ACTIVE_PLAYING) return null;

        double level = StreamEncoder.LevelOf(splitter);
        if(level < NowPlaying.AudibleLevel) return null;

        PrivacyModes privacy = Program.Settings.Playback.PrivacyMode;
        bool named = privacy != PrivacyModes.Full;
        string key = AdjustedKey;
        if(key != "") key = keyTools.ConvertTo(key, Program.Settings.KeyNotation);

        return new(NowPlaying.IdOf(slot, file.Filename),
                   NowPlaying.Redact(file.Title, privacy),
                   NowPlaying.Redact(file.Artist, privacy),
                   named ? NowPlaying.Redact(file.Album, privacy) : "",
                   named && file.Year > 0 ? file.Year.ToString() : "",
                   Math.Round(AdjustedBPM, 1), key,
                   PositionSeconds, LengthSeconds, TrackSpeed(),
                   level, Settings.Color, Peaks);
    }

    // ---------------------------------------------------------------- effects

    // How long a beat lasts as the deck is being heard, which is what the delay and the flanger
    // are timed in. The grid's local tempo, through the warp (so a warped stretch reads as the
    // tempo it is corrected to) and the tempo fader.
    private double HeardBeatSeconds() {
        double bpm = grid.TempoAt(engine?.DecodeSeconds ?? 0);
        if(!(bpm > 0)) bpm = File?.BPM ?? 0;
        if(!(bpm > 0)) bpm = 120;

        double rate = (1.0 + ReScaleTempoFader()) * (double.IsFinite(warpFactor) ? warpFactor : 1.0);
        double seconds = 60.0 / (bpm * rate);
        return double.IsFinite(seconds) && seconds > 0 ? seconds : 0.5;
    }

    // The knobs as they were left last time. Whether an effect is on is not restored; see FxSettings.
    private void ApplyFxSettings() {
        FxSettings fx = Settings.Fx;
        Effects.Reverb.Size = fx.ReverbSize;
        Effects.Reverb.Tone = fx.ReverbTone;
        Effects.Reverb.Mix = fx.ReverbMix;
        Effects.Delay.Beats = fx.DelayBeats;
        Effects.Delay.Feedback = fx.DelayFeedback;
        Effects.Delay.Mix = fx.DelayMix;
        Effects.Flanger.Beats = fx.FlangerBeats;
        Effects.Flanger.Resonance = fx.FlangerResonance;
        Effects.Flanger.Mix = fx.FlangerMix;
        Effects.Chopper.StepBeats = fx.ChopperStepBeats;
        Effects.Chopper.Pattern = fx.ChopperPattern;
    }

    public void ToggleFx(FxUnits unit) {
        Effects.SetOn(unit, !Effects.IsOn(unit));
        Raise(FxChanged);
    }

    // Every change to an effect's controls comes through here - the FX panel and MIDI both - so the
    // saved setting and the running effect cannot disagree, and the panel hears about a change it
    // did not make.
    public void SetFxKnob(FxKnobs knob, double value) {
        if(!double.IsFinite(value)) return;
        value = Math.Clamp(value, 0, 1);

        FxSettings fx = Settings.Fx;
        switch(knob) {
            case FxKnobs.ReverbSize: fx.ReverbSize = value; Effects.Reverb.Size = value; break;
            case FxKnobs.ReverbTone: fx.ReverbTone = value; Effects.Reverb.Tone = value; break;
            case FxKnobs.ReverbMix: fx.ReverbMix = value; Effects.Reverb.Mix = value; break;
            case FxKnobs.DelayFeedback: fx.DelayFeedback = value; Effects.Delay.Feedback = value; break;
            case FxKnobs.DelayMix: fx.DelayMix = value; Effects.Delay.Mix = value; break;
            case FxKnobs.FlangerResonance: fx.FlangerResonance = value; Effects.Flanger.Resonance = value; break;
            case FxKnobs.FlangerMix: fx.FlangerMix = value; Effects.Flanger.Mix = value; break;
        }
        Raise(FxChanged);
    }

    public void SetChopperPattern(int[] pattern) {
        Settings.Fx.ChopperPattern = pattern;
        Effects.Chopper.Pattern = pattern;
        Raise(FxChanged);
    }

    public static double[] FxStepperChoices(FxSteppers stepper) => stepper switch {
        FxSteppers.DelayTime => Diyokee.Delay.BeatChoices,
        FxSteppers.FlangerRate => Flanger.BeatChoices,
        _ => Chopper.StepChoices,
    };

    public double GetFxStepper(FxSteppers stepper) => stepper switch {
        FxSteppers.DelayTime => Settings.Fx.DelayBeats,
        FxSteppers.FlangerRate => Settings.Fx.FlangerBeats,
        _ => Settings.Fx.ChopperStepBeats,
    };

    // To the neighbouring choice. wrap is for a button, which only ever goes one way: past the last
    // choice it comes back round to the first rather than sticking.
    public void StepFx(FxSteppers stepper, int direction, bool wrap = false) {
        double[] choices = FxStepperChoices(stepper);
        int at = NearestChoice(choices, GetFxStepper(stepper)) + Math.Sign(direction);
        at = wrap ? (at % choices.Length + choices.Length) % choices.Length : Math.Clamp(at, 0, choices.Length - 1);
        SetFxStepper(stepper, choices[at]);
    }

    // For a knob: its travel is split evenly between the choices.
    public void SetFxStepperAt(FxSteppers stepper, double position) {
        if(!double.IsFinite(position)) return;
        double[] choices = FxStepperChoices(stepper);
        int at = (int)Math.Round(Math.Clamp(position, 0, 1) * (choices.Length - 1));
        if(choices[at] == GetFxStepper(stepper)) return;
        SetFxStepper(stepper, choices[at]);
    }

    private void SetFxStepper(FxSteppers stepper, double beats) {
        FxSettings fx = Settings.Fx;
        switch(stepper) {
            case FxSteppers.DelayTime: fx.DelayBeats = beats; Effects.Delay.Beats = beats; break;
            case FxSteppers.FlangerRate: fx.FlangerBeats = beats; Effects.Flanger.Beats = beats; break;
            case FxSteppers.ChopperStep: fx.ChopperStepBeats = beats; Effects.Chopper.StepBeats = beats; break;
        }
        Raise(FxChanged);
    }

    // A value that is not one of the choices - a hand-edited settings file - counts as the nearest.
    private static int NearestChoice(double[] choices, double value) {
        int at = 0;
        for(int i = 1; i < choices.Length; i++) {
            if(Math.Abs(choices[i] - value) < Math.Abs(choices[at] - value)) at = i;
        }
        return at;
    }

    // Logged once per failing streak rather than per call: a pitch-bend wheel sends dozens a second.
    private bool pitchFailing;

    // Moves the KEY knob with it, past its ends if need be: a keyboard or a key match can ask for
    // more than the knob's own six semitones either way.
    public void SetPitch(double semiTones) {
        FilterKey = semiTones / 12.0 + 0.5;
        ApplyPitch(semiTones);
        Raise(Changed);
    }

    private void ApplyPitch(double semiTones) {
        bool accepted;
        lock(controls) {
            pitch.fSemitones = (float)semiTones;
            if(pitchHandle == 0) return;
            // Not BASS.NET's own overload: it sends the Windows layout everywhere. See PitchShiftParams.
            accepted = PitchShiftParams.Set(pitchHandle, pitch);
        }
        if(accepted) {
            pitchFailing = false;
        } else if(!pitchFailing) {
            pitchFailing = true;
            Program.Logger.LogError($"Pitch shift rejected by BASS_FX: {Bass.BASS_ErrorGetCode()}");
        }
    }

    public void SetGain(float value) {
        lock(controls) {
            gain.fVolume = value;
            if(gainHandle != 0) Bass.BASS_FXSetParameters(gainHandle, gain);
        }
    }

    private float[,] GetSpeakersMatrix(int deviceIndex) {
        float[,] matrix;
        var audioDevices = Program.Settings.Audio.MainOutputDevice.Concat(Program.Settings.Audio.MonitorDevice).ToArray();
        var speakers = audioDevices[deviceIndex].Speakers;
        int index = Program.GetDeviceIndexByName(audioDevices[deviceIndex].Name);
        Bass.BASS_SetDevice(index);
        switch(Bass.BASS_GetInfo().speakers) {
            case 2:
                matrix = new float[,] {
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.FrontLeft) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.FrontRight) != 0) ? 1 : 0
                            }
    };
                break;

            case 4:
                matrix = new float[,] {
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.FrontLeft) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.FrontRight) != 0) ? 1 : 0
                            },
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.SideLeft) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.SideRight) != 0) ? 1 : 0,
                            }
    };
                break;

            case 6:
                matrix = new float[,] {
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.FrontLeft) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.FrontRight) != 0) ? 1 : 0
                            },
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.Center) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.LFE) != 0) ? 1 : 0
                            },
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.SideLeft) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.SideRight) != 0) ? 1 : 0
                            }
    };
                break;

            case 8:
                matrix = new float[,] {
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.FrontLeft) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.FrontRight) != 0) ? 1 : 0
                            },
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.Center) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.LFE) != 0) ? 1 : 0
                            },
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.SideLeft) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.SideRight) != 0) ? 1 : 0
                            },
                            {
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.RearLeft) != 0) ? 1 : 0,
                                0
                            },
                            {
                                0,
                                speakers.Any(c => (c & AudioDevice.DeviceSpeakers.RearRight) != 0) ? 1 : 0
                            }
    };
                break;

            default:
                matrix = new float[,] {
                            {
                                0,
                                0
                            }
    };
                break;
        }

        return matrix;
    }

    private void SetupEQ() {
        if(MinimalMode) return;          // no EQ in its chain
        // setup the EQ bands
        eqParams.fQ = 0f;
        eqParams.fBandwidth = 2.5f;
        eqParams.lChannel = BASSFXChan.BASS_BFX_CHANALL;

        // create 1st band for bass
        eqParams.lBand = 0;
        eqParams.fCenter = eqProfile.Low;
        Bass.BASS_FXSetParameters(eqHandle, eqParams);

        // create 2nd band for mid
        eqParams.lBand = 1;
        eqParams.fCenter = eqProfile.Mid;
        Bass.BASS_FXSetParameters(eqHandle, eqParams);

        // create 3rd band for treble
        eqParams.lBand = 2;
        eqParams.fCenter = eqProfile.Hi;
        Bass.BASS_FXSetParameters(eqHandle, eqParams);

        ApplyEqValues();
    }

    public bool SetParameters() {
        if(File == null) return false;

        // Published once it is ready: a deck takes on its track's edited data while it plays.
        double[] peaks = File.WaveformUnZipped.Split('|').Select(p => double.TryParse(p, out var result) ? result : 0).ToArray();
        MaxPeak = peaks.Max();
        Peaks = peaks;

        WaveformWidth = Peaks.Length * WaveformBarWidth;
        SecondsToPosX = 1.0 / (File.Duration == 0 ? 1 : File.Duration) * WaveformWidth;

        BuildBeatGrid();
        MeasureBands();
        return true;
    }

    // Has the track's lows, mids and highs measured if the waveform is to be coloured by them and it is
    // not known yet. The waveforms pick them up from the file once they are there.
    public void MeasureBands() {
        if(!Program.Settings.Playback.ColorByFrequency || File is not { Bands: null } file) return;
        Task.Run(() => Program.Library.MeasureBands(file));
    }

    // Both the grid and its flat view are published by assignment rather than filled in place.
    // MonitorBeats walks the markers every millisecond, on a paused deck too - which is exactly
    // when a track is being loaded - and a reader indexing a list that is being cleared and
    // refilled underneath it throws, killing that loop for good.
    //
    // The two are assigned grid-first, so a reader that catches the swap sees either the old pair
    // or a grid that is at least as new as the markers, never markers newer than the grid.
    //
    // The live grid, for the waveform and the beat grid editor. Read-only to them: anchors are
    // edited on File.BeatGridMarkers and the grid is rebuilt from those.
    public BeatGrid Grid => grid;

    // Rebuilds after the editor has changed an anchor, and has the waveforms redrawn. Cheaper than
    // SetParameters, which also re-parses the whole waveform string out of the cached file.
    public void RefreshBeatGrid() {
        BuildBeatGrid();

        // The segment under the playhead may have just changed tempo, so the rate has to be
        // re-read now rather than at the next anchor crossing - otherwise a drag is silent until
        // playback happens to cross one.
        warpFactor = double.NaN;
        UpdateWarp();
        Raise(GridChanged);
    }

    private void BuildBeatGrid() {
        if(File == null) return;

        BeatGrid built = BeatGrid.FromFile(File, SecondsToPosX);

        grid = built;
        BeatMarkers = [.. built.Beats.Select(b => (b.X, b.Seconds))];
    }

    public void SnapToCuePoint(CuePoint cp) {
        if(File == null) return;
        cuePoint = cp.Position;
        movedTo = double.NaN;
        SeekSeconds(cuePoint);
    }

    // Snapping to beats takes a grid, and a caller who wants it. Whether to is passed in, because it
    // is the user's shift key that suppresses it and a deck does not know whose hands are on it.
    public bool HasBeats => BeatMarkers.Count > 0;

    public void SnapToClosestBeatMarker(bool snap) {
        if(BeatMarkers.Count == 0) return;
        SnapTo(PositionSeconds, snap);
    }

    private void SnapTo(double seconds, bool snap) => SeekSeconds(SetCuePoint(seconds, snap));

    // Returns the cue position in seconds, snapping to the nearest beat marker unless told not to,
    // and records it as the cue point.
    private double SetCuePoint(double seconds, bool snap) {
        cuePoint = Snapped(seconds, snap);
        movedTo = double.NaN;
        return cuePoint;
    }

    private double Snapped(double seconds, bool snap) => snap && HasBeats ? grid.NearestBeat(seconds) : seconds;

    public void ToggleLoop(bool snap) {
        if(File == null) return;
        Loop.Enabled = !Loop.Enabled;
        SetLoopSize(loopSize, true, snap);
    }

    public void LoopSizeIncrease(bool snap) {
        int index = Array.FindIndex(LoopSizes, s => s.Beats == loopSize);
        if(index != -1 && index < LoopSizes.Length - 1) SetLoopSize(LoopSizes[index + 1].Beats, snap);
    }

    public void LoopSizeDecrease(bool snap) {
        int index = Array.FindIndex(LoopSizes, s => s.Beats == loopSize);
        if(index != -1 && index > 0) SetLoopSize(LoopSizes[index - 1].Beats, snap);
    }

    public void JumpSizeIncrease(bool snap) {
        int index = Array.FindIndex(LoopSizes, s => s.Beats == jumpSize);
        if(index != -1 && index < LoopSizes.Length - 1) SetJumpSize(LoopSizes[index + 1].Beats, snap);
    }

    public void JumpSizeDecrease(bool snap) {
        int index = Array.FindIndex(LoopSizes, s => s.Beats == jumpSize);
        if(index != -1 && index > 0) SetJumpSize(LoopSizes[index - 1].Beats, snap);
    }

    public void JogWheelForward() => JogWheelNudge(+1);

    public void JogWheelBackward() => JogWheelNudge(-1);

    private void JogWheelNudge(int direction) {
        if(File == null) return;
        WithMixersHeld(() => JogBy(direction));
    }

    private void JogBy(int direction) {
        double here = IsPlaying ? MixedSeconds : PositionSeconds;
        double target = here + direction * (0.05 * 60.0 / Math.Max(1.0, grid.TempoAt(here)));
        if(target > LengthSeconds) return;
        if(target < 0) target = 0;
        movedTo = target;
        SeekSeconds(target);
    }

    public void SetLoopSize(double size, bool snap) => SetLoopSize(size, false, snap);

    private void SetLoopSize(double size, bool resetStart, bool snap) {
        ApplyLoopSize(size, resetStart, snap);
        Raise(Changed);
    }

    private void ApplyLoopSize(double size, bool resetStart, bool snap) {
        loopSize = size;
        if(loopJumpLock) jumpSize = loopSize;
        UpdateSettings(); // Before the returns below, or a size picked on an empty deck is never saved.

        if(File == null) return;

        double position = Snapped(PositionSeconds, snap);
        if(resetStart) Loop.Start = position;
        // Walked over the grid rather than divided by one tempo, so an 8-beat loop that straddles
        // a tempo change still ends on a beat instead of drifting off by however much the tempo moved.
        Loop.End = grid.Advance(Loop.Start, loopSize);

        if(Loop.Enabled) {
            if(Loop.End > LengthSeconds) {
                Loop.Enabled = false;
                return;
            }

            // Whether the new length applies right away or only from the next wrap. Starting a
            // loop always arms at once; so does shortening or lengthening it while the playhead
            // is still before the new end. Otherwise - the playhead has already run past where
            // the new loop would end, e.g. dropping to 4 beats at beat 13 of 16 - the current
            // pass is allowed to finish at the armed end first, and the new length takes over
            // when it wraps.
            if(resetStart || (position <= Loop.End && loopSize > 1)) engine?.ArmLoop(Loop.End);
        }
    }

    public void SetJumpSize(double size, bool snap) {
        if(loopJumpLock) {
            SetLoopSize(size, snap);
        } else {
            jumpSize = size;
        }
        UpdateSettings();
        Raise(Changed);
    }

    public void ToggleLoopJumpSync() {
        loopJumpLock = !loopJumpLock;
        if(loopJumpLock) jumpSize = loopSize;
        UpdateSettings();
        Raise(Changed);
    }

    private void UpdateSettings() {
        Settings.LoopJumpLock = loopJumpLock;
        Settings.LoopSize = loopSize;
        Settings.JumpSize = jumpSize;
        Program.Settings.Playback.EqProfile = eqProfile.Name;
    }

    // Jumps by jumpSize beats. A playing deck does it as a beat is about to begin, so that the beat is
    // heard whole. The jump is of exactly that many beats whenever it is made, which is what keeps
    // the deck in time.
    private bool jumpPending;

    public void JumpForward() {
        if(File != null) DoJump(+1);
    }

    public void JumpBackward() {
        if(File != null) DoJump(-1);
    }

    public void DoJump(int direction) {
        if(jumpPending) return;

        if(!IsPlaying) {
            Jump(direction);
            return;
        }

        jumpPending = true;
        Task.Run(async () => {
            try {
                long deadline = Environment.TickCount64 + (long)(60000.0 / Math.Max(1.0, grid.TempoAt(PositionSeconds))) + 50;
                while(HasBeats && !BeatIsNear() && Environment.TickCount64 < deadline) await Task.Delay(1);

                Jump(direction);
                Raise(Changed);
            } finally {
                jumpPending = false;
            }
        });
    }

    private bool BeatIsNear() {
        BeatGrid g = grid;
        double here = MixedSeconds;
        int next = g.IndexAtOrBefore(here) + 1;
        return next < g.Beats.Count && g.Beats[next].Seconds - here < LeadIn;
    }

    private void Jump(int direction) => WithMixersHeld(() => JumpBy(direction * jumpSize));

    private void JumpBy(double beats) {
        BeatGrid g = grid;
        double offset = g.Advance(IsPlaying ? MixedSeconds : PositionSeconds, beats);
        if(offset > LengthSeconds) return;
        if(offset < 0) {
            // As far back as there is track, which for a playing deck is the first place in time.
            offset = IsPlaying ? g.NearestBarPhase(0, g.BarPhaseAt(offset), 0, LengthSeconds) : 0;
            if(double.IsNaN(offset)) offset = 0;
        }

        movedTo = offset;
        SeekSeconds(offset);
    }

    public void ToggleSendToMonitor() {
        sendToMonitor = !sendToMonitor;
        SetAudioMatrixVolume();
        Raise(Changed);
    }

    public void ForceSendToMonitor() {
        sendToMonitor = true;
        SetAudioMatrixVolume();
        Raise(Changed);
    }

    private void SetAudioMatrixVolume() {
        lock(controls) ApplyAudioMatrixVolume();
    }

    private void ApplyAudioMatrixVolume() {
        if(File == null) return;

        // Cueing a deck with nowhere to cue it to. This used to return, which left the main outputs
        // sitting at whatever the last matrix said - so a deck cued when the monitor device was
        // removed stayed silent on the master until something else moved a fader.
        if(sendToMonitor && Program.Settings.Audio.MonitorDevice.Count == 0) sendToMonitor = false;

        int mainOutputDevicesCount = Program.Settings.Audio.MainOutputDevice.Count;

        // With a metronome the fader has already been applied upstream, before the click was added
        // (see faderHandle), so applying it here again would fade the click after all.
        double fader = faderHandle != 0 ? 1.0 : trackVolume;

        // Main output devices
        for(int mainDeviceIndex = 0; mainDeviceIndex < mainOutputDevicesCount; mainDeviceIndex++) {
            var speakersMatrix = GetSpeakersMatrix(mainDeviceIndex);
            for(int i = 0; i < speakersMatrix.GetLength(0); i++) {
                for(int j = 0; j < speakersMatrix.GetLength(1); j++) {
                    if(MinimalMode) {
                        // In minimal mode (TrackProperties) we mute the main output if the send to monitor toggle is ON (which should be by default)
                        // So, basically, in minimal mode, the send to monitor button behaves like a toggle
                        speakersMatrix[i, j] *= (float)(sendToMonitor ? 0 : fader);
                    } else {
                        speakersMatrix[i, j] *= (float)(fader * crossFaderVolume);
                    }
                }
            }
            // splitterStreams is parallel to Program.BassMixHandles, which ApplyAudioDeviceChanges
            // keeps in Settings.Audio order. The bound still matters: this runs from the MIDI and
            // monitor threads, which can catch the list mid-rebuild.
            SetOutputMatrix(mainDeviceIndex, speakersMatrix);
        }

        // Monitor devices
        for(int monitorDeviceIndex = 0; monitorDeviceIndex < Program.Settings.Audio.MonitorDevice.Count; monitorDeviceIndex++) {
            var speakersMatrix = GetSpeakersMatrix(mainOutputDevicesCount + monitorDeviceIndex);
            for(int i = 0; i < speakersMatrix.GetLength(0); i++) {
                for(int j = 0; j < speakersMatrix.GetLength(1); j++) {
                    speakersMatrix[i, j] *= (float)(sendToMonitor ? (fader * monitorMix) : (1.0 - monitorMix) * fader * crossFaderVolume * monitorVolume);
                }
            }
            // The offset used to be folded back into the loop variable, which then skipped every
            // other monitor device. Harmless while there was only ever one; not once the matrix
            // can add a second without a restart.
            SetOutputMatrix(mainOutputDevicesCount + monitorDeviceIndex, speakersMatrix);
        }
    }

    // The deck's splitter for one output, and its tail's: a tail is faded and routed exactly as
    // the deck is, which is what keeps it on the crossfader and off the cue when it should be.
    private void SetOutputMatrix(int index, float[,] matrix) {
        // Each list is read once: the MIDI and monitor threads can catch either mid-rebuild.
        List<int> splitters = splitterStreams;
        List<int> tails = tailSplitters;
        if(index < splitters.Count) BassMix.BASS_Mixer_ChannelSetMatrix(splitters[index], matrix);
        if(index < tails.Count) BassMix.BASS_Mixer_ChannelSetMatrix(tails[index], matrix);
    }

    private DSPPROC dspResonantFilter = null!;
    private void InitResonantFilter() {
        // Cascaded resonant lp/hp filter
        // https://www.musicdsp.org/en/latest/Filters/131-cascaded-resonant-lp-hp-filter.html
        // http://192.168.1.8:88/Filters/131-cascaded-resonant-lp-hp-filter.html (RPi4 (/home/xfx/musicdsp/build/html): sudo python -m http.server 88)
        // https://github.com/bdejong/musicdsp

        int step = isMono ? 1 : 2;
        const float lowPassMaxFreq = 0.95f;
        const float hiPassMinFreq = 0.03f;

        // The filter's memory, which has to last from one block to the next: starting each from zero
        // puts a step at every block's edge, heard as distortion in the bass.
        float n1_l = 0, n2_l = 0, n3_l = 0, n4_l = 0;
        float n1_r = 0, n2_r = 0, n3_r = 0, n4_r = 0;

        dspResonantFilter = new((int handle, int channel, IntPtr buffer, int length, IntPtr user) => {
            float res = (float)FilterColor;
            if(res == 0.5f) {
                n1_l = n2_l = n3_l = n4_l = 0;
                n1_r = n2_r = n3_r = n4_r = 0;
                return;
            }
            if(res >= lowPassMaxFreq) res = lowPassMaxFreq;
            if(res <= hiPassMinFreq) res = hiPassMinFreq;

            int len = length / sizeof(float);
            float[] input = new float[len];
            float[] result = new float[len];
            Marshal.Copy(buffer, input, 0, len);

            float cut_lp = res < 0.5f ? Math.Max(hiPassMinFreq, lowPassMaxFreq - 2.0f * (0.5f - res)) : lowPassMaxFreq; // cutoff frequency of the lowpass [0..1)
            float cut_hp = res > 0.5 ? Math.Min(2.0f * (res - 0.5f), lowPassMaxFreq) : hiPassMinFreq; // cutoff frequency of the hipass [0..1)
            float res_lp = res < 0.5f ? 2.0f * (0.5f - res) : 0.0f; // resonance of the lowpass (0..1)
            float res_hp = res > 0.5f ? 2.0f * (res - 0.5f) : 0.0f; // resonance of the hipass (0..1)

            float fb_lp = res_lp + res_lp / (1.0f - cut_lp);
            float fb_hp = res_hp + res_hp / (1.0f - cut_hp);

            // Limit feedback to prevent excessive resonance and clipping
            fb_lp = Math.Min(fb_lp, 4.0f);
            fb_hp = Math.Min(fb_hp, 4.0f);

            // Calculate gain compensation to prevent clipping in lowpass mode
            float gain_compensation_lp = 1.0f / (1.0f + fb_lp * 0.25f);
            float gain_compensation_hp = 1.0f / (1.0f + fb_hp * 0.25f);

            // Disabled for now
            float gain_compensation = res < 0.5f ? gain_compensation_lp : gain_compensation_hp;

            for(int i = 0; i < len; i += step) { // FIXME: No multichannel (+2) support for now; only mono and stereo are supported
                n1_l += cut_lp * (input[i] - n1_l + fb_lp * (n1_l - n2_l));
                n2_l += cut_lp * (n1_l - n2_l);
                n3_l += cut_hp * (input[i] - n3_l + fb_hp * (n3_l - n4_l));
                n4_l += cut_hp * (n3_l - n4_l);
                result[i] = (n2_l - n4_l) * gain_compensation;

                if(isMono) continue;
                n1_r += cut_lp * (input[i + 1] - n1_r + fb_lp * (n1_r - n2_r));
                n2_r += cut_lp * (n1_r - n2_r);
                n3_r += cut_hp * (input[i + 1] - n3_r + fb_hp * (n3_r - n4_r));
                n4_r += cut_hp * (n3_r - n4_r);
                result[i + 1] = (n2_r - n4_r) * gain_compensation;
            }

            Marshal.Copy(result, 0, buffer, len);
        });
    }

    // TODO: This is a very taxing operation, so it might be a good idea to allow the user to disable it
    // Disabling it would disable the playback sync and the beat monitor
    // TODO: Can we use the BASS channel syncs to do this more efficiently? !IMPORTANT
    private async Task MonitorBeats() {
        int interval = 0;
        while(!disposed) {
            await Task.Delay(1);

            if(masterSplitterHandle == 0) continue;

            // Deliberately not behind a "is it playing" check. Position and beat state have to
            // follow a seek on a PAUSED deck too: the readout froze
            // until the deck was running.
            playbackPosition = PositionSeconds;

            if(File != null) {
                BeatGrid g = grid;                                        // published by assignment
                int at = g.IndexAtOrBefore(playbackPosition);

                // Which half of the bar the playhead is inside, derived from where it is rather
                // than latched the last time a beat happened to be hit. The old version only
                // updated within 10 ms of a marker, and a scratch flies straight past that
                // window - so the VU sat on a stale colour, or flickered on a reverse pass. This
                // asks a question that has an answer at any speed and in either direction.
                if(at >= 0) InBeatIndex = (at + g.DownbeatIndex) % 2 + 1;
            }

            if(++interval > 30) {
                if(IsPlaying) {
                    float[]? levelsReal = BassMix.BASS_Mixer_ChannelGetLevel(handle: masterSplitterHandle, flags: BASSLevel.BASS_LEVEL_MONO);
                    // Behind an upstream fader the splitter's level is already post-fader.
                    double fader = faderHandle != 0 ? 1.0 : trackVolume;
                    if(levelsReal is { Length: > 0 }) RaiseLevels(levelsReal[0], levelsReal[0] * fader * crossFaderVolume);
                } else {
                    RaiseLevels(0, 0);
                }

                interval = 0;
            }
        }
    }

    // Makes the audio follow the grid. The grid is piecewise constant, so this only does anything
    // when the playhead crosses an anchor - which matters, because setting BASS_ATTRIB_TEMPO
    // re-initialises SoundTouch and doing that every tick would be audible.
    //
    // Driven by the ENGINE's position rather than the heard position: the tempo stream buffers, so
    // what is entering it is ahead of what is coming out, and the engine's playhead is what is
    // being fed in. Reading the heard position instead would apply each tempo change a buffer late.
    public void UpdateWarp() {
        if(engine == null || tempoHandle == 0) return;

        double wanted = grid.PlaybackRateAt(engine.DecodeSeconds);
        if(!(wanted > 0) || !double.IsFinite(wanted)) wanted = 1.0;
        if(Math.Abs(wanted - warpFactor) < 1e-9) return;

        warpFactor = wanted;
        ApplyTempo();
    }

    private async Task MonitorPlayback() {
        int delay = 30;

        while(!disposed) {
            await Task.Delay(delay);
            if(disposed) break;

            UpdateWarp();
            ReleaseIdleJog();
            ApplyPendingBend();
            if(!MinimalMode) Effects.BeatSeconds = HeardBeatSeconds();

            // A braked release finishes on the audio thread; the deck is parked here.
            if(engine != null && engine.ConsumeBrakeCompleted()) {
                PauseOutputs();
                if(IsPlaying) SetState(DeckStates.Stopped);
                scratchFromPaused = false;
            }

            // A tail that has died away stops being pulled through the mixers. Its splitters stay
            // in place, paused, for the next one. Tested again after collecting it, because a pause
            // from the MIDI thread may already have started a new tail on them.
            if(!MinimalMode && Effects.ConsumeTailFinished() && !Effects.IsTailing) {
                tailSplitters.ForEach(h => BassMix.BASS_Mixer_ChannelPause(h));
            }

            if(Bass.BASS_ChannelIsActive(masterSplitterHandle) == BASSActive.BASS_ACTIVE_PLAYING) {
                long dragged = Interlocked.Read(ref overviewDrag);
                if(dragged != NotDragging) {
                    movedTo = WaveformHeadToSeconds(dragged);
                    SeekSeconds(movedTo);
                    SampleHead(dragged, 0);
                } else {
                    // Both during normal playback and during a scratch the display follows the
                    // audio rather than the hand, so what is drawn is what is actually heard.
                    double headsPerSecond = WaveformBarWidth / DFile.TimeSlice;
                    SampleHead(PositionSeconds * headsPerSecond, TrackSpeed() * headsPerSecond);
                }
            } else if(IsPlaying && masterSplitterHandle != 0) {
                // The handle test keeps this off ApplyAudioDeviceChanges' back: the splitters are
                // gone for the length of a rebuild, which reads here exactly like a track that has
                // run out - and this branch would tear the whole chain down and rebuild it.
                Stop(false);
                string failure = OpenTrack();
                ApplyControls();
                if(failure == "") SeekSeconds(LengthSeconds); else Fail(failure);
            } else if(Interlocked.Read(ref overviewDrag) == NotDragging) {
                // Paused, but a cue, a jump or a beat snap still moves the playhead - so without
                // this the buttons looked dead even though the engine had moved. Speed 0: a
                // paused deck is not going anywhere, so the browser has nothing to extrapolate.
                SampleHead(PositionSeconds * WaveformBarWidth / DFile.TimeSlice, 0);
            }
        }
    }
}
