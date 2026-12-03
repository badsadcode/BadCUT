using BadCut.Core.Model;
using BadCut.Text;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>The Windows title renderer: layout and look, and the export using the very same picture as the preview.</summary>
[Collection("media")]
public class TitleRendererTests(MediaFixture fx)
{
    private static readonly WpfTitleRasterizer R = new();

    private static (int A, double X0, double X1, double Y0, double Y1) Ink(TitleImage img)
    {
        int n = 0; double x0 = double.MaxValue, x1 = 0, y0 = double.MaxValue, y1 = 0;
        for (int y = 0; y < img.Height; y++)
            for (int x = 0; x < img.Width; x++)
                if (img.Bgra[(y * img.Width + x) * 4 + 3] > 128) { n++; x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
        return (n, x0, x1, y0, y1);
    }

    [Fact]
    public void Draws_Text_WhereItShould()
    {
        var img = R.Render(new TitleSettings { Text = "Nerah", FontSize = 120, Shadow = false }, 640, 360);
        var (n, x0, x1, y0, y1) = Ink(img);
        Assert.True(n > 1000, "no text drawn");
        Assert.InRange((x0 + x1) / 2, 300, 340);                       // centred
        Assert.InRange((y0 + y1) / 2, 160, 200);
        Assert.InRange(img.X, x0 - 4, x0 + 4);                         // reported bounds match the ink
    }

    [Fact]
    public void Alignment_Anchors_AndLetterSpacing_MoveTheText()
    {
        var left = Ink(R.Render(new TitleSettings { Text = "Hi", Shadow = false, HorizontalAnchor = 0 }, 640, 360));
        var right = Ink(R.Render(new TitleSettings { Text = "Hi", Shadow = false, HorizontalAnchor = 1 }, 640, 360));
        Assert.True(left.X0 < 10 && right.X1 > 630, $"left {left.X0}, right {right.X1}");
        var tight = Ink(R.Render(new TitleSettings { Text = "WIDE", Shadow = false }, 640, 360));
        var spaced = Ink(R.Render(new TitleSettings { Text = "WIDE", Shadow = false, LetterSpacing = 30 }, 640, 360));
        Assert.True(spaced.X1 - spaced.X0 > tight.X1 - tight.X0 + 25, "letter spacing should widen the word");
    }

    [Fact]
    public void Gradient_ShadowAndGlow_ShowUp()
    {
        var t = new TitleSettings { Text = "I", FontSize = 300, Shadow = false, Color = "#FF0000", Color2 = "#0000FF" };
        var img = R.Render(t, 640, 360);
        var (_, x0, x1, y0, y1) = Ink(img);
        int cx = (int)((x0 + x1) / 2);
        byte[] Px(int y) => img.Bgra.AsSpan(((int)y * 640 + cx) * 4, 4).ToArray();
        var top = Px((int)y0 + 3); var bottom = Px((int)y1 - 3);
        Assert.True(top[2] > top[0] + 60, $"top should be red (B{top[0]} R{top[2]})");
        Assert.True(bottom[0] > bottom[2] + 60, $"bottom should be blue (B{bottom[0]} R{bottom[2]})");

        var plain = Ink(R.Render(new TitleSettings { Text = "x", Shadow = false }, 640, 360)).A;
        var glow = Ink(R.Render(new TitleSettings { Text = "x", Shadow = false, GlowColor = "#FFFF00", GlowSize = 20 }, 640, 360)).A;
        var soft = Ink(R.Render(new TitleSettings { Text = "x", Shadow = true, ShadowBlur = 12, ShadowDistance = 20 }, 640, 360)).A;
        Assert.True(glow > plain && soft > plain, $"plain {plain}, glow {glow}, shadow {soft}");
    }

    [Fact]
    public async Task ExportUsesThePreviewsPicture()
    {
        if (fx.Tools == null) return;
        Assert.NotNull(TitleRasterizer.Current);
        var p = Project.CreateDefault("Title export");
        p.Settings.Width = 640; p.Settings.Height = 360;
        var s = p.ActiveSequence;
        var title = new TitleSettings { Text = "MEET NERAH", Color = "#FFD27A", Color2 = "#FF5AA0", GlowColor = "#FF5AA0", ShadowBlur = 8, BoxRadius = 12, Italic = true, LetterSpacing = 8 };
        EditOps.AddClip(s, s.V1(), new Clip { Kind = ClipKind.Title, Name = "t", Title = title, Duration = Sec(2) });
        var png = await Export.FrameRenderer.RenderPngAsync(fx.Tools, p, s, Sec(1), 640, 360, default);
        Assert.NotNull(png);
        var reference = R.Render(title, 640, 360);
        var decoded = DecodePng(png!);
        // The export composites the picture over black through 4:2:0: compare where the text is solid.
        double diff = 0; int n = 0;
        for (int i = 0; i < reference.Bgra.Length; i += 4)
            if (reference.Bgra[i + 3] == 255) { n++; for (int c = 0; c < 3; c++) diff += Math.Abs(reference.Bgra[i + c] - decoded[i + c]); }
        Assert.True(n > 500, "the title should have solid pixels");
        Assert.InRange(diff / (n * 3), 0, 4);
    }

    private static byte[] DecodePng(byte[] png)
    {
        using var ms = new MemoryStream(png);
        var frame = System.Windows.Media.Imaging.BitmapDecoder.Create(ms, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
        var bgra = new System.Windows.Media.Imaging.FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var px = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(px, bgra.PixelWidth * 4, 0);
        return px;
    }
}
