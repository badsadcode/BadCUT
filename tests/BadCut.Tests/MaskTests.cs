using BadCut.Core.Model;
using Xunit;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

public class MaskTests
{
    private static Clip ClipWith(MaskShapeKind kind, Action<Clip, MaskShape>? setup = null)
    {
        var c = new Clip { Kind = ClipKind.Media, Duration = Sec(4) };
        var m = Masks.Add(c, kind);
        setup?.Invoke(c, m);
        return c;
    }

    private static void Set(Clip c, MaskShape m, string key, double v) => c.GetOrCreateParam(m.ParamId(key)).Value = v;
    private static byte At(byte[] img, int w, int x, int y) => img[y * w + x];

    [Fact]
    public void Ellipse_IsSolidInside_EmptyOutside_SoftAtTheEdge()
    {
        var c = ClipWith(MaskShapeKind.Ellipse, (c, m) => { Set(c, m, "w", 0.5); Set(c, m, "h", 0.5); Set(c, m, "feather", 40); });
        var img = Masks.Raster(c, 0, 400, 400, 1080);
        Assert.Equal(255, At(img, 400, 200, 200));                                  // centre
        Assert.Equal(0, At(img, 400, 5, 5));                                        // corner
        byte edge = At(img, 400, 300, 200);                                         // on the edge (radius 100 px): half way
        Assert.InRange(edge, 100, 155);
        Assert.True(At(img, 400, 280, 200) > edge && At(img, 400, 320, 200) < edge, "the feather ramps across the edge");
    }

    [Fact]
    public void Invert_And_Subtract_Work()
    {
        var c = ClipWith(MaskShapeKind.Rectangle, (c, m) => { m.Invert = true; Set(c, m, "feather", 0); });
        var img = Masks.Raster(c, 0, 200, 100, 1080);
        Assert.Equal(0, At(img, 200, 100, 50));                                     // inside an inverted box: hidden
        Assert.Equal(255, At(img, 200, 2, 2));

        var d = ClipWith(MaskShapeKind.Rectangle, (c, m) => { Set(c, m, "w", 1); Set(c, m, "h", 1); Set(c, m, "feather", 0); });
        var hole = Masks.Add(d, MaskShapeKind.Ellipse);
        hole.Combine = MaskCombine.Subtract;
        d.GetOrCreateParam(hole.ParamId("feather")).Value = 0;
        var img2 = Masks.Raster(d, 0, 200, 200, 1080);
        Assert.Equal(0, At(img2, 200, 100, 100));                                    // a hole in the middle
        Assert.Equal(255, At(img2, 200, 5, 5));
    }

    [Fact]
    public void Polygon_And_Rotation_And_Keyframes()
    {
        // A triangle pointing up: inside near the bottom middle, outside in the top corners.
        var c = ClipWith(MaskShapeKind.Polygon, (c, m) =>
        {
            m.Points = [new(0, -0.5), new(0.5, 0.5), new(-0.5, 0.5)];
            Set(c, m, "w", 0.8); Set(c, m, "h", 0.8); Set(c, m, "feather", 0);
        });
        var img = Masks.Raster(c, 0, 300, 300, 1080);
        Assert.Equal(255, At(img, 300, 150, 230));
        Assert.Equal(0, At(img, 300, 70, 70));
        Assert.Equal(0, At(img, 300, 230, 70));

        // A thin bar rotated 90° covers the vertical centre line, not the horizontal one.
        var bar = ClipWith(MaskShapeKind.Rectangle, (c, m) => { Set(c, m, "w", 0.9); Set(c, m, "h", 0.05); Set(c, m, "rotation", 90); Set(c, m, "feather", 0); });
        var b = Masks.Raster(bar, 0, 200, 200, 1080);
        Assert.Equal(255, At(b, 200, 100, 20));
        Assert.Equal(0, At(b, 200, 20, 100));

        // Keyframed position: the state key changes, so the preview and export know to redraw it.
        var moving = ClipWith(MaskShapeKind.Ellipse);
        var x = moving.GetOrCreateParam(moving.Masks[0].ParamId("x"));
        x.SetKeyframe(0, 0.2, Interpolation.Linear);
        x.SetKeyframe(Sec(2), 0.8, Interpolation.Linear);
        Assert.True(Masks.IsAnimated(moving));
        Assert.NotEqual(Masks.StateKey(moving, 0), Masks.StateKey(moving, Sec(1)));
        Assert.Equal(Masks.StateKey(moving, Sec(3)), Masks.StateKey(moving, Sec(4)));   // after the last key: still
    }
}
