namespace BadCut.Core.Scopes;

/// <summary>
/// The numbers behind the video scopes, from one frame (8-bit BGRA, as the preview shows it):
///   • waveform: for each column band of the picture, how many pixels sit at each brightness (luma) level;
///   • RGB parade: the same, separately for red, green and blue;
///   • vectorscope: how many pixels have each colour (Cb, Cr: direction = hue, distance from the centre = saturation);
///   • histogram: how many pixels have each level, for R, G, B and luma.
/// Luma and colour use BT.709 (the project's colour space) on the picture's own 0–255 values. Big frames are sampled
/// on an even grid (≈ <see cref="MaxSamples"/> pixels): plenty for a scope, and cheap enough to run during playback.
/// </summary>
public sealed class ScopeAnalysis
{
    public const int Levels = 256;
    public const int MaxSamples = 250_000;

    /// <summary>Column bands of the waveform and of each parade channel.</summary>
    public int Columns { get; }
    public int Samples { get; private set; }
    /// <summary>[column · 256 + luma].</summary>
    public int[] Waveform { get; }
    /// <summary>[(channel · Columns + column) · 256 + level], channel 0 = R, 1 = G, 2 = B.</summary>
    public int[] Parade { get; }
    /// <summary>[(128 + Cr) · 256 + (128 + Cb)], each clamped to 0..255 (Cb right, Cr up when drawn).</summary>
    public int[] Vector { get; }
    /// <summary>[channel · 256 + level], channel 0 = R, 1 = G, 2 = B, 3 = luma.</summary>
    public int[] Histogram { get; }

    private ScopeAnalysis(int columns)
    {
        Columns = columns;
        Waveform = new int[columns * Levels];
        Parade = new int[3 * columns * Levels];
        Vector = new int[Levels * Levels];
        Histogram = new int[4 * Levels];
    }

    public static double Luma(double r, double g, double b) => 0.2126 * r + 0.7152 * g + 0.0722 * b;

    /// <summary>Cb, Cr of an RGB colour (0..255 in), scaled so a fully saturated colour reaches about ±127.</summary>
    public static (double Cb, double Cr) Chroma(double r, double g, double b)
    {
        double y = Luma(r, g, b);
        return ((b - y) / 1.8556, (r - y) / 1.5748);
    }

    public static ScopeAnalysis Analyze(ReadOnlySpan<byte> bgra, int width, int height, int stride, int columns = 256)
    {
        columns = Math.Clamp(columns, 1, Math.Max(1, width));
        var a = new ScopeAnalysis(columns);
        if (width <= 0 || height <= 0) return a;
        int step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((double)width * height / MaxSamples)));
        int samples = 0;
        for (int y = step / 2; y < height; y += step)
        {
            int row = y * stride;
            for (int x = step / 2; x < width; x += step)
            {
                int o = row + x * 4;
                int b = bgra[o], g = bgra[o + 1], r = bgra[o + 2];
                double yl = Luma(r, g, b);
                int l = (int)Math.Round(yl);
                int col = (int)((long)x * columns / width);
                a.Waveform[col * Levels + l]++;
                a.Parade[(0 * columns + col) * Levels + r]++;
                a.Parade[(1 * columns + col) * Levels + g]++;
                a.Parade[(2 * columns + col) * Levels + b]++;
                int u = Math.Clamp((int)Math.Round(128 + (b - yl) / 1.8556), 0, 255);
                int v = Math.Clamp((int)Math.Round(128 + (r - yl) / 1.5748), 0, 255);
                a.Vector[v * Levels + u]++;
                a.Histogram[r]++; a.Histogram[Levels + g]++; a.Histogram[2 * Levels + b]++; a.Histogram[3 * Levels + l]++;
                samples++;
            }
        }
        a.Samples = samples;
        return a;
    }
}
