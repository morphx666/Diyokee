namespace Diyokee;

// Small pieces every deck effect shares. Kept free of BASS so tools/fxtest can compile the effects
// on their own and drive them with synthesised audio.
internal static class FxMath {
    // The dry/wet curve the MIX knobs follow, the way a DJ mixer's FX knob behaves rather than a
    // plain crossfade: the track stays at full level up to the halfway point while the effect comes
    // up underneath it, and only past halfway does the track itself start to drop out. A linear
    // crossfade would dip the track by 6dB at the very position people leave the knob most.
    public static float Dry(double mix) => (float)Math.Clamp(2.0 - 2.0 * mix, 0, 1);
    public static float Wet(double mix) => (float)Math.Clamp(2.0 * mix, 0, 1);

    // Coefficient for a one-pole filter `y += a * (x - y)` with its corner at `hz`.
    public static float OnePole(double hz, int sampleRate) => (float)(1.0 - Math.Exp(-2.0 * Math.PI * hz / sampleRate));

    // Per-frame increment for a linear ramp that covers 0..1 in `seconds`. Every gain an effect
    // changes goes through one of these: a gain that steps from one block to the next clicks.
    public static float RampStep(double seconds, int sampleRate) => (float)(1.0 / Math.Max(1.0, seconds * sampleRate));

    public static float Toward(float value, float target, float step) {
        if(value < target) return Math.Min(target, value + step);
        if(value > target) return Math.Max(target, value - step);
        return value;
    }

    // Anything quieter than this is treated as silence when deciding whether a tail has finished
    // ringing. -100dBFS: far below what any output stage reproduces.
    public const float Silence = 1e-5f;
}
