using System.Runtime.InteropServices;
using Un4seen.Bass;
using Un4seen.Bass.AddOn.Enc;
using Un4seen.Bass.AddOn.EncMp3;

namespace Diyokee {
    // The master output as an MP3 stream any media player can tune in to (Settings.Encoder).
    //
    // The output mixers have eight channels, so the audio matrix can route a deck to any speaker,
    // and LAME takes one or two. Started on the mixer itself, as it used to be, the encoder fails
    // with BASS_ERROR_FORMAT - which it did, silently, from the day the matrix arrived. So the
    // encoder runs on a stereo dummy stream instead, and a DSP on the master mixer feeds it a
    // downmix of the speakers the master is routed to, picked out with the row layout
    // Player.GetSpeakersMatrix writes. The encoding itself is queued off the mixer's thread.
    public static class StreamEncoder {
        public enum States { Off, Running, Unsupported, NoOutput, Failed }

        // What the stream is doing right now, for the settings dialog: the settings only say what
        // was asked for, and a port another program holds is otherwise news only to the log.
        public static States State { get; private set; } = States.Off;
        public static string Error { get; private set; } = "";

        // The mixer's channels for each device speaker count, in the order GetSpeakersMatrix lays
        // out its rows. Even rows carry the deck's left input, odd rows its right.
        private static readonly AudioDevice.DeviceSpeakers[] Stereo = [AudioDevice.DeviceSpeakers.FrontLeft, AudioDevice.DeviceSpeakers.FrontRight];
        private static readonly AudioDevice.DeviceSpeakers[] Quad = [.. Stereo, AudioDevice.DeviceSpeakers.SideLeft, AudioDevice.DeviceSpeakers.SideRight];
        private static readonly AudioDevice.DeviceSpeakers[] Surround51 = [.. Stereo, AudioDevice.DeviceSpeakers.Center, AudioDevice.DeviceSpeakers.LFE, AudioDevice.DeviceSpeakers.SideLeft, AudioDevice.DeviceSpeakers.SideRight];
        private static readonly AudioDevice.DeviceSpeakers[] Surround71 = [.. Surround51, AudioDevice.DeviceSpeakers.RearLeft, AudioDevice.DeviceSpeakers.RearRight];

        // The mixer channels averaged into each side of the stream. Averaged rather than summed: a
        // master sent to the front and the rear pair carries the same signal on both, and summing
        // them would double it.
        private sealed record Downmix(int[] Left, int[] Right);

        private static readonly DSPPROC Proc = Feed;

        private static int mixer, dsp, feed, encoder, mixerChannels;
        private static bool isFloat;
        private static volatile Downmix downmix = new([0], [1]);

        // Grown, never shrunk, so the audio thread allocates only until it has seen its largest block.
        private static float[] floatIn = [], floatOut = [];
        private static short[] shortIn = [], shortOut = [];

        public static bool IsOn(int mixerHandle) => encoder != 0 && mixer == mixerHandle;

        // Starts the stream on the master mixer, or keeps the one already running there. The
        // downmix is rebuilt either way: the audio matrix applies live, so the master's speakers
        // can change under a running stream. `restart` is for a saved change of port, mount point
        // or bitrate, and drops everyone listening.
        public static void Attach(int mixerHandle, AudioDevice device, int deviceSpeakers, Settings.EncoderOptions options, bool restart) {
            BASS_CHANNELINFO? info = Bass.BASS_ChannelGetInfo(mixerHandle);
            if(info is null) {
                Stop();
                Fail($"The master output could not be read ({Bass.BASS_ErrorGetCode()})");
                return;
            }

            downmix = BuildDownmix(device, deviceSpeakers, info.chans);
            if(!restart && IsOn(mixerHandle)) return;

            Stop();

            isFloat = (info.flags & BASSFlag.BASS_SAMPLE_FLOAT) != 0;
            if(!isFloat && (info.flags & BASSFlag.BASS_SAMPLE_8BITS) != 0) {
                Fail("The master output is 8-bit, which the stream does not support");
                return;
            }
            mixerChannels = info.chans;

            feed = Bass.BASS_StreamCreate(info.freq, 2, BASSFlag.BASS_STREAM_DECODE | (isFloat ? BASSFlag.BASS_SAMPLE_FLOAT : BASSFlag.BASS_DEFAULT), BASSStreamProc.STREAMPROC_DUMMY);
            if(feed == 0) {
                Fail($"The stream could not be created ({Bass.BASS_ErrorGetCode()})");
                return;
            }

            encoder = BassEnc_Mp3.BASS_Encode_MP3_Start(feed, $"-b{options.Bitrate}", BASSEncode.BASS_ENCODE_NOHEAD | BASSEncode.BASS_ENCODE_QUEUE, null, IntPtr.Zero);
            if(encoder == 0) {
                BASSError error = Bass.BASS_ErrorGetCode();
                Stop();
                Fail($"The MP3 encoder could not start ({error})");
                return;
            }

            // Returns the port it bound, or 0. BUSY is the common failure: another program - or a
            // second copy of Diyokee - already has the port.
            if(BassEnc.BASS_Encode_ServerInit(encoder, $"{options.Port}/{options.Url}", 16384 / 2, 16384, BASSEncodeServer.BASS_ENCODE_SERVER_DEFAULT, null, IntPtr.Zero) == 0) {
                BASSError error = Bass.BASS_ErrorGetCode();
                Stop();
                Fail(error switch {
                    BASSError.BASS_ERROR_BUSY => $"Port {options.Port} is already in use by another program",
                    BASSError.BASS_ERROR_ILLPARAM => $"Port {options.Port} or mount point \"{options.Url}\" is not valid",
                    _ => $"The stream server could not start on port {options.Port} ({error})"
                });
                return;
            }

            // Last in the mixer's chain, so the stream carries what the speakers get.
            mixer = mixerHandle;
            dsp = Bass.BASS_ChannelSetDSP(mixerHandle, Proc, IntPtr.Zero, -1000);
            if(dsp == 0) {
                BASSError error = Bass.BASS_ErrorGetCode();
                Stop();
                Fail($"The stream could not be attached to the master output ({error})");
                return;
            }

            State = States.Running;
            Error = "";
        }

        public static void Stop(States state = States.Off) {
            // The DSP first, so nothing writes to an encoder that is going away.
            if(dsp != 0) Bass.BASS_ChannelRemoveDSP(mixer, dsp);
            if(encoder != 0) BassEnc.BASS_Encode_Stop(encoder);
            if(feed != 0) Bass.BASS_StreamFree(feed);
            mixer = dsp = feed = encoder = 0;

            State = state;
            Error = "";
        }

        private static void Fail(string error) {
            State = States.Failed;
            Error = error;
            Program.Logger.LogError(error);
        }

        private static Downmix BuildDownmix(AudioDevice device, int deviceSpeakers, int channels) {
            AudioDevice.DeviceSpeakers[] layout = deviceSpeakers switch {
                4 => Quad,
                6 => Surround51,
                8 => Surround71,
                _ => Stereo
            };

            List<int> left = [], right = [];
            for(int row = 0; row < layout.Length && row < channels; row++) {
                if(device.Speakers.Any(s => (s & layout[row]) != 0)) (row % 2 == 0 ? left : right).Add(row);
            }

            // Routed nowhere this layout can name: the front pair is the best guess there is.
            if(left.Count == 0) left.Add(0);
            if(right.Count == 0) right.Add(Math.Min(1, channels - 1));
            return new([.. left], [.. right]);
        }

        // Runs on the mixer's thread: copy out, downmix, hand to the queue - nothing that can block.
        private static void Feed(int handle, int channel, IntPtr buffer, int length, IntPtr user) {
            int target = encoder, channels = mixerChannels;
            if(target == 0 || channels == 0 || length <= 0) return;
            Downmix mix = downmix;

            try {
                if(isFloat) {
                    int samples = length / sizeof(float), frames = samples / channels;
                    if(floatIn.Length < samples) floatIn = new float[samples];
                    if(floatOut.Length < frames * 2) floatOut = new float[frames * 2];
                    Marshal.Copy(buffer, floatIn, 0, samples);

                    for(int f = 0; f < frames; f++) {
                        int at = f * channels;
                        floatOut[2 * f] = Average(floatIn, at, mix.Left);
                        floatOut[2 * f + 1] = Average(floatIn, at, mix.Right);
                    }
                    BassEnc.BASS_Encode_Write(target, floatOut, frames * 2 * sizeof(float));
                } else {
                    int samples = length / sizeof(short), frames = samples / channels;
                    if(shortIn.Length < samples) shortIn = new short[samples];
                    if(shortOut.Length < frames * 2) shortOut = new short[frames * 2];
                    Marshal.Copy(buffer, shortIn, 0, samples);

                    for(int f = 0; f < frames; f++) {
                        int at = f * channels;
                        shortOut[2 * f] = Average(shortIn, at, mix.Left);
                        shortOut[2 * f + 1] = Average(shortIn, at, mix.Right);
                    }
                    BassEnc.BASS_Encode_Write(target, shortOut, frames * 2 * sizeof(short));
                }
            } catch {
                // An exception must not cross back into BASS's thread; the stream drops a block.
            }
        }

        private static float Average(float[] frame, int at, int[] channels) {
            float sum = 0;
            foreach(int c in channels) sum += frame[at + c];
            return sum / channels.Length;
        }

        private static short Average(short[] frame, int at, int[] channels) {
            int sum = 0;
            foreach(int c in channels) sum += frame[at + c];
            return (short)(sum / channels.Length);
        }
    }
}
