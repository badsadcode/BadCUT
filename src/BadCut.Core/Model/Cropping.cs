namespace BadCut.Core.Model;

/// <summary>The visible part of a picture, as fractions (0..1) cut off each edge of the upright (display) picture.</summary>
public readonly record struct CropRect(double Left, double Top, double Right, double Bottom)
{
    public static readonly CropRect None = new(0, 0, 0, 0);
    public double Width => 1 - Left - Right;
    public double Height => 1 - Top - Bottom;
    public bool IsNone => Left <= 0 && Top <= 0 && Right <= 0 && Bottom <= 0;
}

/// <summary>
/// Pan/Crop (Vegas's Event Pan/Crop): which part of a media clip's picture is used. The cropped part then IS the
/// picture: Fit/Fill/Blur, scale, rotation and position work on it exactly as they would on an uncropped clip. So a
/// crop with the frame's shape, animated, is a Ken Burns pan-and-zoom.
///
/// One set of rules for the GPU preview, the exporter and the Pan/Crop window:
///   • a STILL crop snaps to whole even pixels of the source (the exporter's crop filter cuts whole pixels; even
///     keeps 4:2:0 colour aligned);
///   • an ANIMATED crop is continuous (sub-pixel), and its picture size is the crop at the clip's start, so the
///     shape must stay the same while it moves (the window keeps it; the exporter warns otherwise).
/// </summary>
public static class Cropping
{
    /// <summary>Smallest visible part (fraction of a side).</summary>
    public const double MinSize = 0.01;

    public static bool IsAnimated(Clip c) =>
        ParamIds.Crop.Any(d => c.Params.TryGetValue(d.Id, out var v) && v.IsAnimated);

    /// <summary>True when any edge is cropped (now or at any keyframe).</summary>
    public static bool HasCrop(Clip c) =>
        c.Kind == ClipKind.Media && ParamIds.Crop.Any(d => c.Params.TryGetValue(d.Id, out var v) && (v.Value > 0 || v.Keyframes.Any(k => k.Value > 0)));

    /// <summary>The crop at clip-local time <paramref name="local"/> (flicks), clamped to something visible.</summary>
    public static CropRect At(Clip c, long local)
    {
        if (c.Kind != ClipKind.Media) return CropRect.None;
        double V(string id) => c.Params.TryGetValue(id, out var v) ? Math.Clamp(v.Evaluate(local) / 100.0, 0, 1) : 0;
        return Clamp(new CropRect(V(ParamIds.CropLeft), V(ParamIds.CropTop), V(ParamIds.CropRight), V(ParamIds.CropBottom)));
    }

    public static CropRect Clamp(CropRect r)
    {
        double l = Math.Clamp(r.Left, 0, 1 - MinSize), t = Math.Clamp(r.Top, 0, 1 - MinSize);
        double rr = Math.Clamp(r.Right, 0, 1 - MinSize - l), b = Math.Clamp(r.Bottom, 0, 1 - MinSize - t);
        return new CropRect(l, t, rr, b);
    }

    /// <summary>A still crop in whole even source pixels (x, y, w, h) of a <paramref name="mw"/>×<paramref name="mh"/> picture.</summary>
    public static (int X, int Y, int W, int H) Pixels(CropRect r, int mw, int mh)
    {
        static int Even(double v) => (int)Math.Round(v / 2) * 2;
        int x = Math.Clamp(Even(r.Left * mw), 0, mw - 2), y = Math.Clamp(Even(r.Top * mh), 0, mh - 2);
        int x2 = Math.Clamp(Even((1 - r.Right) * mw), x + 2, mw), y2 = Math.Clamp(Even((1 - r.Bottom) * mh), y + 2, mh);
        return (x, y, x2 - x, y2 - y);
    }

    /// <summary>
    /// The crop actually used at clip-local time <paramref name="local"/>: a still crop snapped to its pixels
    /// (as fractions again), an animated one as is.
    /// </summary>
    public static CropRect Effective(Clip c, MediaAsset m, long local)
    {
        var r = At(c, local);
        if (r.IsNone || IsAnimated(c) || m.Width <= 0 || m.Height <= 0) return r;
        var (x, y, w, h) = Pixels(r, m.Width, m.Height);
        return new CropRect(x / (double)m.Width, y / (double)m.Height, 1 - (x + w) / (double)m.Width, 1 - (y + h) / (double)m.Height);
    }

    /// <summary>
    /// The size the cropped picture counts as for Fit/Fill/scale (pixels): a still crop's pixel size; an animated
    /// crop's size at the clip's start (even, at least 2). No crop: the media size.
    /// </summary>
    public static (int W, int H) PictureSize(Clip c, MediaAsset m)
    {
        if (!HasCrop(c) || m.Width <= 0 || m.Height <= 0) return (m.Width, m.Height);
        var r = At(c, 0);
        if (!IsAnimated(c)) { var p = Pixels(r, m.Width, m.Height); return (p.W, p.H); }
        return (Math.Max(2, (int)Math.Round(r.Width * m.Width / 2) * 2), Math.Max(2, (int)Math.Round(r.Height * m.Height / 2) * 2));
    }

    /// <summary>True when an animated crop changes shape (the export keeps the starting shape and says so).</summary>
    public static bool ChangesShape(Clip c, MediaAsset m)
    {
        if (!IsAnimated(c)) return false;
        var times = ParamIds.Crop.SelectMany(d => c.Params.TryGetValue(d.Id, out var v) ? v.Keyframes.Select(k => k.Time) : []).Append(0).Distinct();
        var r0 = At(c, 0);
        double a0 = r0.Width * m.Width / (r0.Height * m.Height);
        return times.Any(t => { var r = At(c, t); return Math.Abs(r.Width * m.Width / (r.Height * m.Height) / a0 - 1) > 0.01; });
    }
}
