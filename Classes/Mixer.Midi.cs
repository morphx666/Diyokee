using Un4seen.Bass.AddOn.Midi;

namespace Diyokee;

// What the MIDI controller does. It drives the decks directly, on the MIDI callback thread, so it
// works with no page open and does not queue behind a render. Only browsing, loading the selected
// track and the Track Properties preview need a page; see IConsolePage.
public sealed partial class Mixer {
    private readonly KeyTools midiKeyTools = new();
    private readonly List<int> midiPressedKeys = [];

    // Where BASS put the 0-127 value of a continuous control for this event type.
    //
    // BASS_MIDI_ConvertEvents gives a dedicated event type to the handful of CCs that have one -
    // CC 7 becomes MIDI_EVENT_VOLUME, CC 11 MIDI_EVENT_EXPRESSION, CC 1 MIDI_EVENT_MODULATION -
    // and for those param holds the value outright. Every other CC arrives as MIDI_EVENT_CONTROL
    // with the value packed into the high byte and the controller number in the low one. Reading
    // param the wrong way for the event at hand does not misread the value slightly, it reads a
    // completely different number, so this is the only place that decides.
    private static int MidiValue(BASS_MIDI_EVENT midiEvent) {
        return midiEvent.eventtype == BASSMIDIEvent.MIDI_EVENT_CONTROL
                ? (midiEvent.param >> 8) & 0xFF
                : midiEvent.param;
    }

    // Where a fader or knob is, 0 to 1, the right way round for controllers that count backwards.
    //
    // A knob at its centre sends 64, which is not half of 127: dividing by that put it at 0.504, where
    // the filter is on and the EQ is not flat. So each half of the travel has a scale of its own.
    private static double MidiPosition(MidiControllerProfile.MidiMapping mapping, BASS_MIDI_EVENT midiEvent) {
        int value = MidiValue(midiEvent);
        double position = value <= 64 ? value / 128.0 : 0.5 + (value - 64) / 126.0;
        return mapping.Invert ? 1.0 - position : position;
    }

    // How many clicks an endless encoder turned in the given direction, 0 when it turned the other
    // way. Two actions share one encoder - up and down, longer and shorter - and both hear each click.
    private static int MidiClicks(MidiControllerProfile.MidiMapping mapping, BASS_MIDI_EVENT midiEvent, int direction) {
        return Math.Max(0, direction * MidiControllerProfile.DecodeRelative(MidiValue(midiEvent), mapping.RelativeFormat));
    }

    // How hard a button was pressed, with 0 meaning released.
    //
    // A note and an ordinary CC both carry it in the high byte. A button sent on one of the CCs
    // BASS gives its own event type - CC 10 arrives as MIDI_EVENT_PAN, for one - carries it in
    // param outright, so reading the high byte there gives 0 and every press looks like a release.
    internal static int MidiVelocity(BASS_MIDI_EVENT midiEvent) {
        return midiEvent.eventtype is BASSMIDIEvent.MIDI_EVENT_NOTE or BASSMIDIEvent.MIDI_EVENT_CONTROL
                ? (midiEvent.param >> 8) & 0xFF
                : midiEvent.param;
    }

    // The deck mappings the Track Properties preview can honour. It is a MinimalMode deck: a
    // waveform, a volume fader and the transport buttons, and nothing else. There is no tempo
    // fader, no EQ, no filters and no loop panel, so this is a whitelist of what the preview
    // actually has rather than a filtered copy of the deck switch below. Everything else is
    // dropped, which is the point: a mapping with nowhere to go here must not fall through to the live deck A.
    //
    // Each of these but the beat snap has a visible counterpart in the dialog, so the controller and
    // the screen agree about what just happened.
    private void HandlePreviewMidiEvent(Deck preview, string propertyName, MidiControllerProfile.MidiMapping mapping, BASS_MIDI_EVENT midiEvent, int velocity, bool snap) {
        // Play is passed false throughout: the preview has no other deck, so there is nothing to
        // drop in on and Play would take the plain path whatever it was handed.
        switch(propertyName) {
            case "PlayPause":
                if(velocity > 0) preview.Play(false);
                return;
            case "Stop":
                if(velocity > 0) preview.Stop(false);
                return;
            case "Cue":
                if(velocity > 0) preview.CueDown(snap, false); else preview.Stop(true);
                return;
            case "SnapToBeatMarker":
                if(velocity > 0) preview.SnapToClosestBeatMarker(snap);
                return;
            case "Volume":
                double volume = MidiPosition(mapping, midiEvent);
                preview.SetTrackVolume(volume);
                return;
            case "JogWheelForward":
                if(mapping.Velocity == ((midiEvent.param >> 8) & 0xFF)) preview.JogWheelForward();
                return;
            case "JogWheelBackward":
                if(mapping.Velocity == ((midiEvent.param >> 8) & 0xFF)) preview.JogWheelBackward();
                return;

            case "JogTouch":
                preview.JogTouchChanged(velocity > 0);
                return;
            case "JogWheel":
                if(mapping.Mode != MidiControllerProfile.MappingModes.Relative) return;
                if(mapping.NeedsTouch && !preview.TopPlateActive) return;

                preview.ScratchByTicks(
                    MidiControllerProfile.DecodeRelative(MidiValue(midiEvent), mapping.RelativeFormat),
                    mapping.TicksPerRevolution);
                return;
            case "JogBend":
                // A paused preview scrubs, which is what this is for while gridding. A playing one
                // would want to bend the tempo fader the deck version reaches for, and the preview
                // has none - JogBendByTicks banks the ticks and ApplyPendingBend drops them.
                if(mapping.Mode != MidiControllerProfile.MappingModes.Relative) return;

                preview.JogBendByTicks(
                    MidiControllerProfile.DecodeRelative(MidiValue(midiEvent), mapping.RelativeFormat),
                    mapping.TicksPerRevolution);
                return;
        }
    }

    // While a control is being learned, on anybody's page, what is touched must not play anything. Until
    // disposed, and a moment longer: the button that was learned has still to come up, and the one
    // learned as a cue would stop the deck.
    private int learning;
    public IDisposable PauseMidi() {
        Interlocked.Increment(ref learning);
        return new MidiPause(this);
    }

    private sealed class MidiPause(Mixer mixer) : IDisposable {
        private int over;
        public void Dispose() {
            if(Interlocked.Exchange(ref over, 1) == 1) return;
            _ = Task.Delay(500).ContinueWith(_ => Interlocked.Decrement(ref mixer.learning));
        }
    }

    // Called by the MIDI driver, which an exception must not reach: it would end the application.
    public void HandleMidiEvent(string propertyName, string section, MidiControllerProfile.MidiMapping mapping, BASS_MIDI_EVENT midiEvent, double timestamp) =>
        HandleMidiEvent(propertyName, section, mapping, midiEvent, ConsoleSessions.ThisComputer);

    // The same from a controller on the given computer.
    public void HandleMidiEvent(string propertyName, string section, MidiControllerProfile.MidiMapping mapping, BASS_MIDI_EVENT midiEvent, string computer) {
        try {
            Act(propertyName, section, mapping, midiEvent, computer);
        } catch(Exception ex) {
            Program.Logger.LogError(ex, $"Could not act on a MIDI event ({propertyName})");
        }
    }

    private void Act(string propertyName, string section, MidiControllerProfile.MidiMapping mapping, BASS_MIDI_EVENT midiEvent, string computer) {
        if(Volatile.Read(ref learning) > 0) return;
        IConsolePage? console = PageFor(computer);

        bool snap = console?.Snap ?? true;

        int velocity = MidiVelocity(midiEvent);

        if(section == "general") {
            switch(propertyName) {
                case "FoldersFilesToggle":
                    console?.ToggleFoldersFiles();
                    return;
                case "ExpandFolder":
                    console?.ExpandFolder();
                    return;
                case "Crossfader":
                    // This read the whole param, which is right only for a crossfader on CC 11,
                    // arriving as MIDI_EVENT_EXPRESSION - which is what the XDJ-RR sends, so it
                    // worked there. The DDJ-SB3 sends CC 31, where param is (value << 8) | 31, and
                    // the arithmetic collapsed to two reachable positions: 1 - 31/127 = 0.76 with
                    // the fader at the very bottom, and a negative number that SetValue clamps to
                    // 0 for every other value. Hence a smooth fader behaving like a two-way switch.
                    double crossfaderValue = 1.0 - MidiPosition(mapping, midiEvent);
                    SetCrossfader(crossfaderValue);
                    return;
                case "BrowseUp":
                    if(mapping.Mode == MidiControllerProfile.MappingModes.Relative) {
                        for(int i = MidiClicks(mapping, midiEvent, -1); i > 0; i--) console?.Browse(-1);
                        return;
                    }
                    if(mapping.Parameter != midiEvent.param) return;
                    console?.Browse(-1);
                    return;
                case "BrowseDown":
                    if(mapping.Mode == MidiControllerProfile.MappingModes.Relative) {
                        for(int i = MidiClicks(mapping, midiEvent, +1); i > 0; i--) console?.Browse(+1);
                        return;
                    }
                    if(mapping.Parameter != midiEvent.param) return;
                    console?.Browse(+1);
                    return;
                case "Gain":
                    // The mirror of the crossfader bug, and reachable the same way: assuming the
                    // value is always in the high byte reads 0 for every event of a type that puts
                    // it in param, so a gain mapped to CC 11 would sit at zero and never move.
                    double gainValue = MidiPosition(mapping, midiEvent);
                    SetGain(gainValue);
                    return;
            }
        }

        if(section.StartsWith("player")) {
            // Deck A's controls drive the Track Properties preview for as long as that dialog is
            // open. The dialog is modal, so the preview is the only deck the user can see or aim
            // at, and a platter that still moved the real deck A would be acting on something
            // hidden behind it. Deck B is deliberately left alone: it may well be what the room
            // is hearing, and nothing about editing a track's grid says to take it away.
            if(section == "player0" && console?.PreviewDeck is Deck preview) {
                HandlePreviewMidiEvent(preview, propertyName, mapping, midiEvent, velocity, snap);
                return;
            }

            Deck? target = section switch { "player0" => DeckA, "player1" => DeckB, _ => null };
            if(target == null) return;
            Deck deck = target;

            double value = MidiPosition(mapping, midiEvent);

            void Pressed(Action action) {
                if(velocity > 0) action();
            }

            // A button, or one direction of an endless encoder. One step per message however fast it
            // is turned: these walk a short list, and overshooting it is worse than turning again.
            void Stepped(int direction, Action action) {
                if(mapping.Mode == MidiControllerProfile.MappingModes.Relative) {
                    if(MidiClicks(mapping, midiEvent, direction) > 0) action();
                } else {
                    Pressed(action);
                }
            }

            switch(propertyName) {
                case "PlayPause":
                    if(velocity > 0) deck.Play(deck.HasBeats && snap && Program.Settings.Playback.SyncPlayback);
                    return;
                case "Stop":
                    if(velocity > 0) deck.Stop(false);
                    return;
                case "Cue":
                    if(velocity > 0) {
                        deck.CueDown(snap, deck.HasBeats && snap && Program.Settings.Playback.SyncPlayback);
                    } else {
                        deck.Stop(true);
                    }
                    return;
                case "LoadSelectedFile":
                    Pressed(() => console?.LoadSelectedFile(deck));
                    return;
                case "LoopJumpLockToggle":
                    Pressed(deck.ToggleLoopJumpSync);
                    return;
                case "LoopToggle":
                    Pressed(() => deck.ToggleLoop(snap));
                    return;
                case "LoopSizeIncrease":
                    Stepped(+1, () => deck.LoopSizeIncrease(snap));
                    return;
                case "LoopSizeDecrease":
                    Stepped(-1, () => deck.LoopSizeDecrease(snap));
                    return;
                case "JumpSizeIncrease":
                    Stepped(+1, () => deck.JumpSizeIncrease(snap));
                    return;
                case "JumpSizeDecrease":
                    Stepped(-1, () => deck.JumpSizeDecrease(snap));
                    return;
                case "JumpForward":
                    Stepped(+1, deck.JumpForward);
                    return;
                case "JumpBackward":
                    Stepped(-1, deck.JumpBackward);
                    return;
                // Held, not pressed: like the on-screen SYNC arrows, the tempo goes back to where
                // it was when the button is let go, so the release has to get through too.
                case "TempoUp":
                    deck.TempoNudge(+1, velocity > 0);
                    return;
                case "TempoDown":
                    deck.TempoNudge(-1, velocity > 0);
                    return;
                case "SnapToBeatMarker":
                    Pressed(() => deck.SnapToClosestBeatMarker(snap));
                    return;
                case "Volume":
                    double volume = value;
                    deck.SetTrackVolume(volume);
                    return;
                case "EqHi":
                    deck.SetEqHi(value);
                    return;
                case "EqMid":
                    deck.SetEqMid(value);
                    return;
                case "EqLow":
                    deck.SetEqLow(value);
                    return;
                case "Color":
                    deck.SetFilterColor(value);
                    return;
                case "JogWheelForward":
                    if(mapping.Velocity == ((midiEvent.param >> 8) & 0xFF)) deck.JogWheelForward();
                    return;
                case "JogWheelBackward":
                    if(mapping.Velocity == ((midiEvent.param >> 8) & 0xFF)) deck.JogWheelBackward();
                    return;
                case "JogTouch":
                    deck.JogTouchChanged(velocity > 0);
                    return;
                case "JogWheel":
                    // An absolute mapping here would be a mis-learn rather than a valid setup: a
                    // platter has no position to report, so a value read as one is meaningless.
                    if(mapping.Mode != MidiControllerProfile.MappingModes.Relative) return;
                    if(mapping.NeedsTouch && !deck.TopPlateActive) return;

                    deck.ScratchByTicks(
                        MidiControllerProfile.DecodeRelative(MidiValue(midiEvent), mapping.RelativeFormat),
                        mapping.TicksPerRevolution);
                    return;
                case "JogBend":
                    if(mapping.Mode != MidiControllerProfile.MappingModes.Relative) return;

                    deck.JogBendByTicks(
                        MidiControllerProfile.DecodeRelative(MidiValue(midiEvent), mapping.RelativeFormat),
                        mapping.TicksPerRevolution);
                    return;
                case "Tempo":
                    double tempo = 1.0 - value;
                    deck.SetTempo(tempo);
                    return;
                case "BpmMatch": {
                    deck.SyncBpmToOther();
                    return;
                }
                case "Sync":
                    Pressed(() => deck.SyncToOther(snap));
                    return;
                case "FxReverb":
                    if(velocity > 0) deck.ToggleFx(FxUnits.Reverb);
                    return;
                case "FxDelay":
                    if(velocity > 0) deck.ToggleFx(FxUnits.Delay);
                    return;
                case "FxFlanger":
                    if(velocity > 0) deck.ToggleFx(FxUnits.Flanger);
                    return;
                case "FxChopper":
                    if(velocity > 0) deck.ToggleFx(FxUnits.Chopper);
                    return;
                case "FxReverbSize": FxKnob(FxKnobs.ReverbSize); return;
                case "FxReverbTone": FxKnob(FxKnobs.ReverbTone); return;
                case "FxReverbMix": FxKnob(FxKnobs.ReverbMix); return;
                case "FxDelayFeedback": FxKnob(FxKnobs.DelayFeedback); return;
                case "FxDelayMix": FxKnob(FxKnobs.DelayMix); return;
                case "FxFlangerResonance": FxKnob(FxKnobs.FlangerResonance); return;
                case "FxFlangerMix": FxKnob(FxKnobs.FlangerMix); return;
                case "FxDelayTime": FxStepper(FxSteppers.DelayTime); return;
                case "FxFlangerRate": FxStepper(FxSteppers.FlangerRate); return;
                case "FxChopperStep": FxStepper(FxSteppers.ChopperStep); return;
            }

            void FxKnob(FxKnobs knob) {
                double v = value;
                deck.SetFxKnob(knob, v);
            }

            // The beat lengths take whatever the controller has in that spot - see PlayerMapping.
            void FxStepper(FxSteppers stepper) {
                if(midiEvent.eventtype == BASSMIDIEvent.MIDI_EVENT_NOTE) {
                    if(velocity > 0) deck.StepFx(stepper, +1, wrap: true);
                } else if(mapping.Mode == MidiControllerProfile.MappingModes.Relative) {
                    int direction = Math.Sign(MidiControllerProfile.DecodeRelative(MidiValue(midiEvent), mapping.RelativeFormat));
                    if(direction != 0) deck.StepFx(stepper, direction);
                } else {
                    double v = value;
                    deck.SetFxStepperAt(stepper, v);
                }
            }
        }

        if(section == "keyboard") {
            double pitch = 0;

            switch(propertyName) {
                case "Volume":
                    double volume = midiEvent.param / 127.0;
                    DeckA.SetTrackVolume(volume);
                    return;
                case "Pitch":
                    pitch = (midiEvent.param - 8192) / 8192.0 * 12.0; // +/- 12 semitones
                    DeckA.SetPitch(pitch);
                    return;
                default:
                    // FirstKey and LastKey mark the ends of the playable range rather than two
                    // separate actions, but MidiTools matches a note against both of them, so one
                    // key press lands here twice. Acting on both played, pitched and stopped the
                    // deck twice per press and pushed the key onto midiPressedKeys twice. Both
                    // dispatches still happen - the settings dialog needs them to learn either
                    // end of the range - so drop one of them here, where the action lives.
                    if(propertyName != nameof(MidiControllerProfile.KeyboardMapping.FirstKey)) return;

                    if(midiEvent.eventtype == BASSMIDIEvent.MIDI_EVENT_NOTE) {
                        if(DeckA is not { File: DFile file } deck) return;

                        int keyNumber = midiEvent.param & 0xFF;
                        int keyVelocity = (midiEvent.eventtype == BASSMIDIEvent.MIDI_EVENT_NOTE) ? (midiEvent.param >> 8) & 0xFF : -1;

                        if(keyVelocity > 0) {
                            string key = midiKeyTools.FromMidiNote(keyNumber, KeyTools.Notations.American, true);
                            double trackKeyNumber = midiKeyTools.ToMidiNote(file.Key ?? key);
                            pitch = keyNumber - trackKeyNumber;

                            if(deck.IsPlaying) deck.Stop(true); // Force no polyphony

                            deck.SetPitch(pitch);
                            deck.Play(false);

                            midiPressedKeys.Add(keyNumber);
                        } else {
                            int lastIndex = midiPressedKeys.LastIndexOf(keyNumber);
                            if(lastIndex >= 0) midiPressedKeys.RemoveAt(lastIndex);
                            if(midiPressedKeys.Count == 0) {
                                deck.SetPitch(0);
                                deck.Stop(true);
                            }
                        }
                    }
                    return;
            }
        }
    }
}
