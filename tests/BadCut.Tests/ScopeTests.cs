using BadCut.Core.Scopes;
using Xunit;

namespace BadCut.Tests;

public class ScopeTests
{
    private static byte[] Image(int w, int h, Func<int, int, (byte R, byte G, byte B)> pixel)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = pixel(x, y);
                int o = (y * w + x) * 4;
                px[o] = b; px[o + 1] = g; px[o + 2] = r; px[o + 3] = 255;
            }
        return px;
    }

    [Fact]
    public void HorizontalGradient_DrawsADiagonalOnTheWaveform()
    {
        var a = ScopeAnalysis.Analyze(Image(256, 64, (x, _) => ((byte)x, (byte)x, (byte)x)), 256, 64, 256 * 4, columns: 256);
        Assert.Equal(256 * 64, a.Samples);
        for (int col = 0; col < 256; col++)
            Assert.Equal(64, a.Waveform[col * 256 + col]);                       // column x: every pixel at level x
        Assert.Equal(64, a.Histogram[3 * 256 + 200]);                           // luma histogram: 64 pixels per level
        Assert.Equal(256 * 64, a.Vector[128 * 256 + 128]);                      // greys: all in the vectorscope's centre
    }

    [Fact]
    public void PureRed_SitsUpAndSlightlyLeft_OnTheVectorscope()
    {
        var a = ScopeAnalysis.Analyze(Image(32, 32, (_, _) => (255, 0, 0)), 32, 32, 32 * 4, columns: 8);
        var (cb, cr) = ScopeAnalysis.Chroma(255, 0, 0);
        Assert.True(cr > 100 && cb < 0 && cb > -40, $"red at Cb {cb:0.0}, Cr {cr:0.0}");
        int u = Math.Clamp((int)Math.Round(128 + cb), 0, 255), v = Math.Clamp((int)Math.Round(128 + cr), 0, 255);   // full red reaches the rim (Cr 127.5)
        Assert.Equal(32 * 32, a.Vector[v * 256 + u]);
        Assert.Equal(32 * 32, a.Histogram[255]);                                  // red channel all at 255
        Assert.Equal(32 * 32, a.Histogram[256 + 0]);                              // green at 0
        Assert.Equal(32 * 4, a.Parade[(0 * 8 + 3) * 256 + 255]);                  // red parade, band 3: 4 columns × 32 rows
        Assert.Equal((int)Math.Round(ScopeAnalysis.Luma(255, 0, 0)), Array.FindIndex(a.Histogram, 3 * 256, 256, n => n > 0) - 3 * 256);
    }

    [Fact]
    public void BigFrames_AreSampled_NotAllCounted()
    {
        var a = ScopeAnalysis.Analyze(new byte[1920 * 1080 * 4], 1920, 1080, 1920 * 4);
        Assert.InRange(a.Samples, ScopeAnalysis.MaxSamples / 2, ScopeAnalysis.MaxSamples);
        Assert.Equal(a.Samples, a.Histogram[3 * 256 + 0]);                        // black frame: all at level 0
    }
}
