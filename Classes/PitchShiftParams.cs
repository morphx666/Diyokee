using System.Runtime.InteropServices;
using Un4seen.Bass;
using Un4seen.Bass.AddOn.Fx;

namespace Diyokee;

// Sets BASS_FX's pitch-shift parameters with the structure laid out the way the native library
// expects it on the platform we are running on.
//
// bass_fx.h declares the FFT size and oversampling fields of BASS_BFX_PITCHSHIFT as C `long` - the
// only BASS_FX structure that does. A C long is 32-bit on Windows but 64-bit on 64-bit Linux and
// macOS, so the native structure is 20 bytes on Windows and 32 bytes there, with different offsets.
// BASS.NET declares both fields as Int32 and always sends the Windows layout, so on Linux and macOS
// BASS_FX read an FFT size of (lFFTsize | lOsamp << 32) - not a power of two, far above 8192 -
// rejected the call, and the effect stayed at its defaults: pitch and key shifting did nothing.
//
// CLong is .NET's C `long`, so this one definition is right on every platform, and on Windows it is
// byte-for-byte what BASS.NET was sending.
public static class PitchShiftParams {
    [StructLayout(LayoutKind.Sequential)]
    private struct Native {
        public float fPitchShift;
        public float fSemitones;
        public CLong lFFTsize;
        public CLong lOsamp;
        public int lChannel;
    }

    public static bool Set(int fxHandle, BASS_BFX_PITCHSHIFT p) {
        Native native = new() {
            fPitchShift = p.fPitchShift,
            fSemitones = p.fSemitones,
            lFFTsize = new CLong(p.lFFTsize),
            lOsamp = new CLong(p.lOsamp),
            lChannel = (int)p.lChannel
        };

        GCHandle pin = GCHandle.Alloc(native, GCHandleType.Pinned);
        try {
            return Bass.BASS_FXSetParameters(fxHandle, pin.AddrOfPinnedObject());
        } finally {
            pin.Free();
        }
    }
}
