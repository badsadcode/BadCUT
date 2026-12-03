using System.Numerics;
using BadCut.Core.Model;

namespace BadCut.Gpu;

/// <summary>Where a layer's four corners land in the output frame, and which source UV each corner shows.</summary>
public readonly record struct Quad(Vector2 TopLeft, Vector2 TopRight, Vector2 BottomLeft, Vector2 BottomRight);

/// <summary>
/// Layer geometry, mirroring the exporter's FFmpeg graph step by step (FilterGraphBuilder) so the GPU preview and the
/// export put pixels in the same place:
///   1. Fit / Fill / Blur size: even-truncated (Fit, Blur) or even-ceiled (Fill) like the exporter's scale filter;
///      titles/solids are frame-sized.
///   2. Static scale: even-truncated, at least 2 px (animated scale is continuous, like zoompan).
///   3. Rotation (clockwise, degrees) about the clip's centre; FFmpeg's rotate makes a hypot(w, h) canvas.
///   4. Overlay at (W − w)/2 + X·posScale, truncated and aligned to EVEN pixels (overlay on 4:2:0 output does that).
/// Pure maths: unit-tested without a GPU.
/// </summary>
public static class Placement
{
    /// <summary>The clip's size after Fit/Fill — same numbers as the exporter's FittedSize.</summary>
    /// <param name="picture">The picture's size when it isn't the media's own (a Pan/Crop part).</param>
    public static (double W, double H) Fitted(MediaAsset? media, ClipKind kind, FrameFit fit, int frameW, int frameH, (int W, int H)? picture = null)
    {
        if (kind != ClipKind.Media || media == null || media.Width <= 0 || media.Height <= 0) return (frameW, frameH);
        double mw = picture?.W ?? media.Width, mh = picture?.H ?? media.Height;
        double sx = frameW / mw, sy = frameH / mh;
        if (fit == FrameFit.Fill)
        {
            double cover = Math.Max(sx, sy);
            return (Math.Ceiling(mw * cover / 2) * 2, Math.Ceiling(mh * cover / 2) * 2);
        }
        double s = Math.Min(sx, sy);
        return (Math.Floor(mw * s / 2) * 2, Math.Floor(mh * s / 2) * 2);
    }

    /// <summary>
    /// Stretch (Width/Height %) on the fitted size: even-truncated, at least 2 px, like the exporter's scale filter
    /// right after the clip's effects.
    /// </summary>
    public static (double W, double H) Stretched((double W, double H) fitted, double stretchX, double stretchY)
    {
        if (Math.Abs(stretchX - 100) < 1e-6 && Math.Abs(stretchY - 100) < 1e-6) return fitted;
        return (Math.Max(2, Math.Truncate(fitted.W * stretchX / 100 / 2) * 2), Math.Max(2, Math.Truncate(fitted.H * stretchY / 100 / 2) * 2));
    }

    /// <summary>The clip's stretch (Width %, Height %): one value per clip.</summary>
    public static (double X, double Y) Stretch(Clip c) =>
        (c.Params.TryGetValue(ParamIds.StretchX, out var x) ? x.Value : 100, c.Params.TryGetValue(ParamIds.StretchY, out var y) ? y.Value : 100);

    public static Quad Corners(int frameW, int frameH, (double W, double H) fitted, double scale, bool scaleAnimated,
        double rotationDeg, double x, double y, double posScale)
    {
        double w = fitted.W, h = fitted.H;
        if (Math.Abs(scale - 1) > 1e-6)
        {
            if (scaleAnimated) { w *= scale; h *= scale; }
            else { w = Math.Max(2, Math.Truncate(w * scale / 2) * 2); h = Math.Max(2, Math.Truncate(h * scale / 2) * 2); }
        }
        bool rotated = Math.Abs(rotationDeg) > 1e-6;
        double boxW = rotated ? Math.Truncate(Math.Sqrt(w * w + h * h)) : w;
        double boxH = rotated ? boxW : h;
        double left = TruncEven((frameW - boxW) / 2 + x * posScale);
        double top = TruncEven((frameH - boxH) / 2 + y * posScale);
        var centre = new Vector2((float)(left + boxW / 2), (float)(top + boxH / 2));

        double a = rotationDeg * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
        Vector2 Corner(double dx, double dy) =>                                // clockwise on screen (y points down)
            centre + new Vector2((float)(dx * cos - dy * sin), (float)(dx * sin + dy * cos));
        return new Quad(Corner(-w / 2, -h / 2), Corner(w / 2, -h / 2), Corner(-w / 2, h / 2), Corner(w / 2, h / 2));
    }

    /// <summary>FFmpeg overlay: (int)value, then cleared to even for chroma-subsampled output.</summary>
    public static int TruncEven(double v) => ((int)Math.Truncate(v)) & ~1;

    /// <summary>
    /// Source-texture UV for a point given in DISPLAY UV (0..1 of the upright picture). Phone videos carry rotation
    /// metadata (clockwise degrees); the decoder returns the stored frame, the exporter auto-rotates. So do we.
    /// </summary>
    public static Vector2 DisplayToSourceUv(Vector2 d, int rotation) => (((rotation % 360) + 360) % 360) switch
    {
        90 => new Vector2(d.Y, 1 - d.X),
        180 => new Vector2(1 - d.X, 1 - d.Y),
        270 => new Vector2(1 - d.Y, d.X),
        _ => d,
    };
}
