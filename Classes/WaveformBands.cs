namespace Diyokee;

// How much of each bar of the waveform is lows, mids and highs, for the mode that colours the bars by
// it. The levels are measured with the waveform and kept in the cache (DFile.Bands); the colours are
// mixed from them when a track is drawn, so that changing how does not mean measuring again.
public sealed class WaveformBands(int rate) {
    public const int Count = 3;

    private const double LowCrossoverHz = 200;
    private const double HighCrossoverHz = 2500;

    // Not readonly: they are structs, and carry the filters' state.
    private OnsetEnvelope.Biquad low = OnsetEnvelope.Biquad.LowPass(LowCrossoverHz, rate);
    private OnsetEnvelope.Biquad midFrom = OnsetEnvelope.Biquad.HighPass(LowCrossoverHz, rate);
    private OnsetEnvelope.Biquad midTo = OnsetEnvelope.Biquad.LowPass(HighCrossoverHz, rate);
    private OnsetEnvelope.Biquad high = OnsetEnvelope.Biquad.HighPass(HighCrossoverHz, rate);

    private readonly List<byte> levels = [];

    // Three bytes a bar - low, mid, high - in the order the bars were added.
    public byte[] Levels => [.. levels];

    public void AddBar(ReadOnlySpan<short> samples) {
        double l = 0, m = 0, h = 0;
        foreach(short sample in samples) {
            double x = sample / 32768.0;
            double a = low.Process(x), b = midTo.Process(midFrom.Process(x)), c = high.Process(x);
            l += a * a;
            m += b * b;
            h += c * c;
        }
        levels.Add(Pack(l, samples.Length));
        levels.Add(Pack(m, samples.Length));
        levels.Add(Pack(h, samples.Length));
    }

    // The square root of the RMS, or a byte would leave quiet highs with a handful of steps.
    private static byte Pack(double sumOfSquares, int count) =>
        count == 0 ? (byte)0 : (byte)Math.Round(255 * Math.Min(1, Math.Pow(sumOfSquares / count, 0.25)));

    private static double Unpack(byte level) => level / 255.0 * (level / 255.0);

    public readonly record struct Rgb(byte R, byte G, byte B) {
        public override string ToString() => $"#{R:x2}{G:x2}{B:x2}";
    }

    // Lows, mids and highs. Fixed on purpose, not part of a theme: red has to mean bass whichever
    // theme is on.
    private static readonly Rgb[] bandColors = [new(255, 59, 48), new(52, 208, 88), new(58, 141, 255)];

    // Whatever else a waveform draws in the deck's colour, which comes from the theme: the loop, and
    // the bars of a track that is still being measured.
    public const string Neutral = "#aaaaaa";

    // One track's bars, coloured.
    public sealed class Colors {
        // Lows carry far more energy than highs in any music, so each band is judged against its own
        // loud moments. Only up to a point, or a track with no highs would have its hiss coloured.
        private const double MaxBoost = 20;

        private readonly byte[] levels;
        private readonly double[] gains = new double[Count];

        public int Bars => levels.Length / Count;

        // Three bytes a bar, for the browser.
        public byte[] Bytes { get; }

        public Colors(byte[] levels) {
            this.levels = levels;

            double[] loud = new double[Count];
            for(int band = 0; band < Count && Bars > 0; band++) {
                byte[] sorted = new byte[Bars];
                for(int i = 0; i < Bars; i++) sorted[i] = levels[i * Count + band];
                Array.Sort(sorted);
                loud[band] = Unpack(sorted[(int)((Bars - 1) * 0.95)]);
            }
            double loudest = Math.Max(loud.Max(), 1e-6);
            for(int band = 0; band < Count; band++) gains[band] = 1 / Math.Max(loud[band], loudest / MaxBoost);

            Bytes = new byte[Bars * 3];
            for(int i = 0; i < Bars; i++) {
                Rgb color = Between(i, i + 1);
                Bytes[i * 3] = color.R;
                Bytes[i * 3 + 1] = color.G;
                Bytes[i * 3 + 2] = color.B;
            }
        }

        // The colour of a stretch of bars taken together: `from` up to, not including, `to`.
        public Rgb Between(int from, int to) {
            from = Math.Clamp(from, 0, Bars);
            to = Math.Clamp(to, from, Bars);

            Span<double> amounts = stackalloc double[Count];
            for(int i = from; i < to; i++) {
                for(int band = 0; band < Count; band++) amounts[band] += Unpack(levels[i * Count + band]) * gains[band];
            }
            return Mix(amounts);
        }
    }

    // The band there is most of decides the colour and the others tint it. Averaging colours darkens
    // them, so the result is brought back up to the brightness of what went in.
    public static Rgb Mix(ReadOnlySpan<double> amounts) {
        double r = 0, g = 0, b = 0, brightness = 0, total = 0;
        for(int i = 0; i < Count; i++) {
            double weight = amounts[i] * amounts[i] * amounts[i];
            Rgb color = bandColors[i];
            r += weight * color.R;
            g += weight * color.G;
            b += weight * color.B;
            brightness += weight * Math.Max(color.R, Math.Max(color.G, color.B));
            total += weight;
        }
        double top = Math.Max(r, Math.Max(g, b));
        if(total <= 0 || top <= 0) return bandColors[0];

        double scale = brightness / total / top;
        return new((byte)Math.Round(r * scale), (byte)Math.Round(g * scale), (byte)Math.Round(b * scale));
    }
}
