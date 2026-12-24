// MidiBurst on synthesised bursts. The case that needs it most is the one where the learn has to
// decide for itself whether a control is a knob or an endless encoder (relative: null - the FX beat
// lengths): a quick sweep skips most values and once read as an encoder, and an encoder turned
// back leaps 1 -> 127 and once read as a sweep. Both are here. Exit code = number of failures.
using Diyokee;
using Un4seen.Bass.AddOn.Midi;
using static Diyokee.MidiBurst;
int fails = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}"); if(!ok) fails++; }
List<Sample> CC(int cc, IEnumerable<int> values) => values.Select(v => new Sample(BASSMIDIEvent.MIDI_EVENT_CONTROL, 1, (v << 8) | cc)).ToList();

// A knob swept end to end, slowly and quickly.
var slow = Analyse(CC(20, Enumerable.Range(0, 128)), null)!.Value;
Check(slow.Mode == MidiControllerProfile.MappingModes.Absolute, $"slow sweep -> absolute ({slow.Summary})");
var fast = Analyse(CC(20, Enumerable.Range(0, 32).Select(i => i * 4)), null)!.Value;
Check(fast.Mode == MidiControllerProfile.MappingModes.Absolute, $"coarse sweep -> absolute ({fast.Summary})");
var back = Analyse(CC(20, Enumerable.Range(0, 128).Concat(Enumerable.Range(0, 128).Reverse())), null)!.Value;
Check(back.Mode == MidiControllerProfile.MappingModes.Absolute, $"sweep there and back -> absolute ({back.Summary})");
// Encoders: a few clicks each way in each format.
var twos = Analyse(CC(21, [1, 1, 1, 1, 127, 127, 127]), null)!.Value;
Check(twos.Mode == MidiControllerProfile.MappingModes.Relative && twos.Format == MidiControllerProfile.RelativeFormats.TwosComplement, $"two's complement encoder ({twos.Summary})");
var offs = Analyse(CC(21, [65, 65, 65, 63, 63, 63]), null)!.Value;
Check(offs.Mode == MidiControllerProfile.MappingModes.Relative && offs.Format == MidiControllerProfile.RelativeFormats.BinaryOffset, $"binary offset encoder ({offs.Summary})");
var sbit = Analyse(CC(21, [1, 1, 2, 65, 65, 66]), null)!.Value;
Check(sbit.Mode == MidiControllerProfile.MappingModes.Relative && sbit.Format == MidiControllerProfile.RelativeFormats.SignedBit, $"signed bit encoder ({sbit.Summary})");
var accel = Analyse(CC(21, [1, 1, 2, 2, 3, 1, 1, 127, 127, 126, 125, 127]), null)!.Value;
Check(accel.Mode == MidiControllerProfile.MappingModes.Relative, $"encoder spun a little faster stays relative ({accel.Summary})");
var wobble = Analyse(CC(20, [60, 62, 61, 66, 65, 70, 72, 71, 78, 84, 83, 90]), null)!.Value;
Check(wobble.Mode == MidiControllerProfile.MappingModes.Absolute, $"a jittery short sweep is absolute ({wobble.Summary})");
// A button stays a note.
var note = Analyse([new Sample(BASSMIDIEvent.MIDI_EVENT_NOTE, 0, (127 << 8) | 40)], null)!.Value;
Check(note.EventType == BASSMIDIEvent.MIDI_EVENT_NOTE && note.Mode == MidiControllerProfile.MappingModes.Absolute, $"button -> note ({note.Summary})");
// The existing callers are unchanged: false is absolute even for encoder values, true is relative.
Check(Analyse(CC(21, [1, 1, 127, 127]), false)!.Value.Mode == MidiControllerProfile.MappingModes.Absolute, "relative:false stays absolute");
Check(Analyse(CC(21, Enumerable.Range(0, 128)), true)!.Value.Summary.Contains("WARNING"), "relative:true still warns on a sweep");
// Channels read 1-16.
Check(slow.Summary.Contains("ch 2"), "summary channel is 1-based");
Console.WriteLine(fails == 0 ? "all passed" : $"{fails} failed"); return fails;
