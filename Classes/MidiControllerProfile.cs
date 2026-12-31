
using Newtonsoft.Json;
using Un4seen.Bass.AddOn.Midi;

namespace Diyokee {
    public class MidiControllerProfile : ICloneable {
        [AttributeUsage(AttributeTargets.Property)]
        public class DoNotRender : Attribute { }

        // Where a mapping sits in the settings panel, and what it is called there. The panel is
        // built by reflection like the dispatcher, so this is the only place a mapping's
        // presentation is decided: a mapping without one still appears, under "Other", with its
        // property name spelled out. Groups appear in the order their first mapping is declared.
        // {deck0} and {deck1} in a label become the decks' names.
        [AttributeUsage(AttributeTargets.Property)]
        public class Group(string name, string label) : Attribute {
            public string Name { get; } = name;
            public string Label { get; } = label;

            // A heading inside the group, for a run of mappings that belong to one thing - the
            // knobs of one effect.
            public string? Sub { get; init; }
        }

        // A control that reports where it is, or one that reports how far it has just moved.
        // A platter is the second kind: it has no position to report, only ticks since the last
        // message, so nothing about its value means anything without knowing which kind it is.
        public enum MappingModes { Absolute, Relative }

        // How a relative control signs a tick count into a 7-bit value. All three are in common
        // use, and a single message cannot tell them apart - +1 is 0x01 in all three - which is
        // why the learn flow captures a burst and turns the control both ways.
        public enum RelativeFormats { TwosComplement, SignedBit, BinaryOffset }

        public class MidiMapping {
            public BASSMIDIEvent EventType { get; set; } = BASSMIDIEvent.MIDI_EVENT_NONE;
            public int Note { get; set; } = -1;
            public int Channel { get; set; } = -1;
            public int Velocity { get; set; } = -1;
            public int Parameter { get; set; } = -1;
            public int Controller { get; set; } = -1;

            // Absent from an existing profile JSON, so every profile written before this keeps
            // deserializing and every control in it stays absolute, which is what it was.
            public MappingModes Mode { get; set; } = MappingModes.Absolute;
            public RelativeFormats RelativeFormat { get; set; } = RelativeFormats.TwosComplement;

            // Ticks in one full turn of the platter. Zero means not calibrated, and the jog path
            // does nothing at all until it is rather than inventing a scale - a wrong value here
            // is not a slightly wrong feel, it is the record moving the wrong distance.
            public int TicksPerRevolution { get; set; }

            // A fader or knob that counts the wrong way: some controllers put 0 at the end of the
            // tempo fader where others put 127. Positions only - see Mixer.MidiPosition.
            public bool Invert { get; set; }

            // The platter reports a grab and a push of the rim on the same control, so only the
            // touch sensor tells a scratch from a bend. Worked out by MidiTools.BuildDispatchTable
            // from the mappings, never stored.
            [JsonIgnore] public bool NeedsTouch { get; set; }

            public bool SameControlAs(MidiMapping other) {
                return EventType != BASSMIDIEvent.MIDI_EVENT_NONE
                    && EventType == other.EventType
                    && Channel == other.Channel
                    && EventType switch {
                        BASSMIDIEvent.MIDI_EVENT_NOTE => Note == other.Note,
                        BASSMIDIEvent.MIDI_EVENT_CONTROL => Controller == other.Controller,
                        _ => true,
                    };
            }
        }

        // Decoding a relative value with the wrong format does not scale the answer, it inverts or
        // wraps it, so the format belongs to the mapping rather than being guessed per message.
        public static int DecodeRelative(int value, RelativeFormats format) {
            value &= 0x7F;
            return format switch {
                RelativeFormats.TwosComplement => value < 64 ? value : value - 128,
                RelativeFormats.SignedBit => (value & 0x40) != 0 ? -(value & 0x3F) : value & 0x3F,
                RelativeFormats.BinaryOffset => value - 64,
                _ => 0,
            };
        }

        public class GeneralMapping {
            [Group("Browser", "Folders / files")] public MidiMapping FoldersFilesToggle { get; set; } = new();
            [Group("Browser", "Scroll up")] public MidiMapping BrowseUp { get; set; } = new();
            [Group("Browser", "Scroll down")] public MidiMapping BrowseDown { get; set; } = new();
            [Group("Browser", "Open folder")] public MidiMapping ExpandFolder { get; set; } = new();
            [Group("Browser", "Load to deck {deck0}")] public MidiMapping LoadSelectedFileToPlayer0 { get; set; } = new();
            [Group("Browser", "Load to deck {deck1}")] public MidiMapping LoadSelectedFileToPlayer1 { get; set; } = new();
            [Group("Master", "Gain")] public MidiMapping Gain { get; set; } = new();
            [Group("Master", "Crossfader")] public MidiMapping Crossfader { get; set; } = new();
        }

        public class PlayerMapping {
            public int Index { get; set; } = 0;
            [Group("Transport", "Play / pause")] public MidiMapping PlayPause { get; set; } = new();
            [Group("Transport", "Stop")] public MidiMapping Stop { get; set; } = new();
            [Group("Transport", "Cue")] public MidiMapping Cue { get; set; } = new();
            [Group("Transport", "Snap to beat")] public MidiMapping SnapToBeatMarker { get; set; } = new();
            [Group("Transport", "Load selected track")] public MidiMapping LoadSelectedFile { get; set; } = new();
            [Group("Tempo", "Sync BPM")] public MidiMapping BpmMatch { get; set; } = new();
            [Group("Tempo", "Sync BPM and downbeat")] public MidiMapping Sync { get; set; } = new();
            [Group("Mixer", "Volume")] public MidiMapping Volume { get; set; } = new();
            [Group("Tempo", "Tempo fader")] public MidiMapping Tempo { get; set; } = new();
            [Group("Mixer", "EQ high")] public MidiMapping EqHi { get; set; } = new();
            [Group("Mixer", "EQ mid")] public MidiMapping EqMid { get; set; } = new();
            [Group("Mixer", "EQ low")] public MidiMapping EqLow { get; set; } = new();
            [Group("Mixer", "Color filter")] public MidiMapping Color { get; set; } = new();
            [Group("Tempo", "Nudge faster")] public MidiMapping TempoUp { get; set; } = new();
            [Group("Tempo", "Nudge slower")] public MidiMapping TempoDown { get; set; } = new();
            [Group("Loops & jumps", "Loop / jump lock")] public MidiMapping LoopJumpLockToggle { get; set; } = new();
            [Group("Loops & jumps", "Loop on / off")] public MidiMapping LoopToggle { get; set; } = new();
            [Group("Loops & jumps", "Loop longer")] public MidiMapping LoopSizeIncrease { get; set; } = new();
            [Group("Loops & jumps", "Loop shorter")] public MidiMapping LoopSizeDecrease { get; set; } = new();
            [Group("Loops & jumps", "Jump longer")] public MidiMapping JumpSizeIncrease { get; set; } = new();
            [Group("Loops & jumps", "Jump shorter")] public MidiMapping JumpSizeDecrease { get; set; } = new();
            [Group("Loops & jumps", "Jump forward")] public MidiMapping JumpForward { get; set; } = new();
            [Group("Loops & jumps", "Jump back")] public MidiMapping JumpBackward { get; set; } = new();
            [Group("Platter", "Jog forward (button)")] public MidiMapping JogWheelForward { get; set; } = new();
            [Group("Platter", "Jog back (button)")] public MidiMapping JogWheelBackward { get; set; } = new();

            // The platter proper, as opposed to the two discrete nudges above, which stay for
            // controllers that have no platter. JogTouch is the capacitive top plate, a note on
            // and off; JogWheel is the rotation, a relative CC. Both are picked up by the
            // dispatcher and by the settings UI by property name, like every other mapping.
            [Group("Platter", "Touch")] public MidiMapping JogTouch { get; set; } = new();
            [Group("Platter", "Scratch")] public MidiMapping JogWheel { get; set; } = new();

            // A platter reports its rotation on two different controls, and which one it uses says
            // what the hand is doing. JogWheel is the one it sends while the top plate is held -
            // the record has been grabbed. JogBend is the one it sends while the plate is free,
            // which is the rim being pushed rather than the record being held.
            [Group("Platter", "Bend (rim)")] public MidiMapping JogBend { get; set; } = new();

            // The deck's effects. The switches toggle on press. The knobs are absolute, like the
            // EQ. The three beat lengths step through their choices and take whatever the
            // controller has there: a knob sweeps the choices, an endless encoder steps one per
            // tick, a button steps forward and wraps - which is why only they are learned by
            // looking at the control, see MidiControllers.LearnKind.
            [Group("Effects", "On / off", Sub = "Reverb")] public MidiMapping FxReverb { get; set; } = new();
            [Group("Effects", "Size", Sub = "Reverb")] public MidiMapping FxReverbSize { get; set; } = new();
            [Group("Effects", "Tone", Sub = "Reverb")] public MidiMapping FxReverbTone { get; set; } = new();
            [Group("Effects", "Mix", Sub = "Reverb")] public MidiMapping FxReverbMix { get; set; } = new();
            [Group("Effects", "On / off", Sub = "Delay")] public MidiMapping FxDelay { get; set; } = new();
            [Group("Effects", "Time", Sub = "Delay")] public MidiMapping FxDelayTime { get; set; } = new();
            [Group("Effects", "Feedback", Sub = "Delay")] public MidiMapping FxDelayFeedback { get; set; } = new();
            [Group("Effects", "Mix", Sub = "Delay")] public MidiMapping FxDelayMix { get; set; } = new();
            [Group("Effects", "On / off", Sub = "Flanger")] public MidiMapping FxFlanger { get; set; } = new();
            [Group("Effects", "Rate", Sub = "Flanger")] public MidiMapping FxFlangerRate { get; set; } = new();
            [Group("Effects", "Resonance", Sub = "Flanger")] public MidiMapping FxFlangerResonance { get; set; } = new();
            [Group("Effects", "Mix", Sub = "Flanger")] public MidiMapping FxFlangerMix { get; set; } = new();
            [Group("Effects", "On / off", Sub = "Chopper")] public MidiMapping FxChopper { get; set; } = new();
            [Group("Effects", "Step", Sub = "Chopper")] public MidiMapping FxChopperStep { get; set; } = new();
        }

        public class KeyboardMapping {
            [Group("Keyboard", "Volume")] public MidiMapping Volume { get; set; } = new();
            [Group("Keyboard", "Pitch bend")] public MidiMapping Pitch { get; set; } = new();
            [Group("Keyboard", "Lowest key")] public MidiMapping FirstKey { get; set; } = new();
            [Group("Keyboard", "Highest key")] public MidiMapping LastKey { get; set; } = new();
            [DoNotRender] public MidiMapping TargetPlayer { get; set; } = new(); // TODO: Add UI controls to select target player for keyboard
        }

        public string Name { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public GeneralMapping General { get; set; } = new();
        public PlayerMapping[] Players { get; set; } = [
            new() { Index = 0 },
            new() { Index = 1 },
        ];
        public KeyboardMapping Keyboard { get; set; } = new();

        public static async Task<List<MidiControllerProfile>> LoadAll() {
            string workingDirectory = AppDomain.CurrentDomain.RelativeSearchPath ?? AppDomain.CurrentDomain.BaseDirectory;
            string profilesPath = Path.Combine(workingDirectory, "controllers");
            if(!Directory.Exists(profilesPath)) Directory.CreateDirectory(profilesPath);

            List<MidiControllerProfile> profiles = [];
            foreach(string file in Directory.GetFiles(profilesPath, "*.json")) {
                MidiControllerProfile profile = JsonConvert.DeserializeObject<MidiControllerProfile>(await File.ReadAllTextAsync(Path.Combine(workingDirectory, file))) ?? new();
                profiles.Add(profile);
            }

            return profiles;
        }

        public static async Task SaveAll(List<MidiControllerProfile> profiles) {
            string workingDirectory = AppDomain.CurrentDomain.RelativeSearchPath ?? AppDomain.CurrentDomain.BaseDirectory;
            string profilesPath = Path.Combine(workingDirectory, "controllers");
            if(!Directory.Exists(profilesPath)) Directory.CreateDirectory(profilesPath);

            foreach(MidiControllerProfile profile in profiles) {
                string filePath = Path.Combine(profilesPath, $"{profile.Name}.json");
                await File.WriteAllTextAsync(filePath, JsonConvert.SerializeObject(profile, Formatting.Indented));
            }
        }

        public static string GetProfilePath(string fileName) {
            string workingDirectory = AppDomain.CurrentDomain.RelativeSearchPath ?? AppDomain.CurrentDomain.BaseDirectory;
            string profilesPath = Path.Combine(workingDirectory, "controllers");
            if(!Directory.Exists(profilesPath)) Directory.CreateDirectory(profilesPath);
            return Path.Combine(profilesPath, fileName + ".json");
        }

        public override string ToString() {
            return Name;
        }

        public object Clone() {
            return JsonConvert.DeserializeObject<MidiControllerProfile>(JsonConvert.SerializeObject(this)) ?? new MidiControllerProfile();
        }
    }
}