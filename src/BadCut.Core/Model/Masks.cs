using System.Globalization;
using System.Text;

namespace BadCut.Core.Model;

public enum MaskShapeKind { Rectangle, Ellipse, Polygon }
/// <summary>How a mask joins the ones above it in the list: add (union), subtract, or keep only the overlap.</summary>
public enum MaskCombine { Add, Subtract, Intersect }
/// <summary>What a clip's masks do: cut the picture (outside becomes transparent), or limit the clip's effects to them.</summary>
public enum MaskTarget { Picture, Effects }

public sealed class MaskPoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public MaskPoint() { }
    public MaskPoint(double x, double y) { X = x; Y = y; }
}

/// <summary>One mask on a clip. Its place, size, angle, feather and opacity are clip parameters ("mask:…"), so they keyframe.</summary>
public sealed class MaskShape
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Mask";
    public MaskShapeKind Kind { get; set; } = MaskShapeKind.Ellipse;
    /// <summary>Polygon points in the mask's own box, −0.5…0.5 on each axis (the box is then placed, sized and rotated).</summary>
    public List<MaskPoint> Points { get; set; } = [];
    public bool Invert { get; set; }
    public MaskCombine Combine { get; set; } = MaskCombine.Add;
    public bool Enabled { get; set; } = true;

    public string ParamId(string key) => Masks.ParamId(Id, key);
}

/// <summary>
/// Masks (Vegas's "Bézier masking"): shapes on a clip's picture that either cut the picture or limit the clip's effects
/// to them. They live in the picture's own space (after Pan/Crop and Fit/Fill, before transform), so they move with
/// the clip. ONE rasterizer (<see cref="Raster"/>) turns them into an 8-bit mask image; the GPU preview and the
/// exporter both use that very image, so the edge and its feather are the same in both.
/// </summary>
public static class Masks
{
    public static string ParamId(Guid mask, string key) => $"mask:{mask:N}:{key}";

    public static readonly IReadOnlyList<ParamDescriptor> Params =
    [
        new("x", "Masks", "Centre X", 0.5, -0.5, 1.5, "", 0.001),
        new("y", "Masks", "Centre Y", 0.5, -0.5, 1.5, "", 0.001),
        new("w", "Masks", "Width", 0.4, 0.005, 3, "", 0.001),
        new("h", "Masks", "Height", 0.4, 0.005, 3, "", 0.001),
        new("rotation", "Masks", "Rotation", 0, -360, 360, "°", 0.5),
        new("feather", "Masks", "Feather", 24, 0, 400, "px", 0.5),
        new("opacity", "Masks", "Opacity", 100, 0, 100, "%", 0.5),
    ];

    /// <summary>The descriptor for a "mask:…" parameter id (for the Inspector, the keyframe lane, ParamIds.Find).</summary>
    public static ParamDescriptor? Describe(string paramId)
    {
        var parts = paramId.Split(':');
        if (parts.Length != 3 || parts[0] != "mask") return null;
        return Params.FirstOrDefault(p => p.Id == parts[2]) is { } d ? d with { Id = paramId } : null;
    }

    public static MaskShape Add(Clip clip, MaskShapeKind kind, string? name = null)
    {
        var m = new MaskShape { Kind = kind, Name = name ?? (kind == MaskShapeKind.Polygon ? "Freehand" : kind.ToString()) };
        if (kind == MaskShapeKind.Polygon && m.Points.Count == 0)
            m.Points = [new(-0.5, -0.5), new(0.5, -0.5), new(0.5, 0.5), new(-0.5, 0.5)];
        clip.Masks.Add(m);
        foreach (var p in Params) clip.Params[m.ParamId(p.Id)] = new AnimatedValue(p.Default);
        return m;
    }

    public static void Remove(Clip clip, Guid id)
    {
        clip.Masks.RemoveAll(m => m.Id == id);
        string prefix = $"mask:{id:N}:";
        foreach (var k in clip.Params.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) clip.Params.Remove(k);
    }

    public static double Value(Clip clip, MaskShape m, string key, long t) =>
        clip.Params.TryGetValue(m.ParamId(key), out var v) ? v.Evaluate(t - clip.Start) : Params.First(p => p.Id == key).Default;

    /// <summary>The masks that take part (media clips only).</summary>
    public static IEnumerable<MaskShape> Active(Clip clip) =>
        clip.Kind == ClipKind.Media ? clip.Masks.Where(m => m.Enabled && (m.Kind != MaskShapeKind.Polygon || m.Points.Count >= 3)) : [];

    public static bool Any(Clip clip) => Active(clip).Any();

    public static bool IsAnimated(Clip clip) =>
        Active(clip).Any(m => Params.Any(p => clip.Params.TryGetValue(m.ParamId(p.Id), out var v) && v.IsAnimated));

    /// <summary>Everything the mask image depends on at time <paramref name="t"/> (equal keys = equal images).</summary>
    public static string StateKey(Clip clip, long t)
    {
        var sb = new StringBuilder();
        foreach (var m in Active(clip))
        {
            sb.Append(m.Kind).Append(m.Invert ? 'i' : 'n').Append(m.Combine);
            foreach (var p in Params) sb.Append(':').Append(Value(clip, m, p.Id, t).ToString("R", CultureInfo.InvariantCulture));
            if (m.Kind == MaskShapeKind.Polygon)
                foreach (var pt in m.Points) sb.Append('|').Append(pt.X.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(pt.Y.ToString("R", CultureInfo.InvariantCulture));
            sb.Append(';');
        }
        return sb.ToString();
    }

    /// <summary>
    /// The clip's masks at time <paramref name="t"/> as an 8-bit image of the picture at <paramref name="width"/>×<paramref name="height"/>
    /// (255 = fully inside). <paramref name="frameHeight"/> is the output frame's height: feathers are pixels of a 1080-line frame.
    /// </summary>
    public static byte[] Raster(Clip clip, long t, int width, int height, int frameHeight)
    {
        var masks = Active(clip).ToList();
        var outMask = new float[width * height];
        double px = frameHeight / 1080.0;
        for (int mi = 0; mi < masks.Count; mi++)
        {
            var m = masks[mi];
            double cx = Value(clip, m, "x", t) * width, cy = Value(clip, m, "y", t) * height;
            double a = Math.Max(0.5, Value(clip, m, "w", t) * width / 2), b = Math.Max(0.5, Value(clip, m, "h", t) * height / 2);
            double rot = Value(clip, m, "rotation", t) * Math.PI / 180, cos = Math.Cos(rot), sin = Math.Sin(rot);
            double feather = Math.Max(0, Value(clip, m, "feather", t) * px), opacity = Math.Clamp(Value(clip, m, "opacity", t) / 100, 0, 1);
            var poly = m.Kind == MaskShapeKind.Polygon ? m.Points.Select(p => (X: p.X * 2 * a, Y: p.Y * 2 * b)).ToArray() : null;
            var combine = mi == 0 ? MaskCombine.Add : m.Combine;
            bool first = mi == 0;
            Parallel.For(0, height, y =>
            {
                for (int x = 0; x < width; x++)
                {
                    // Pixel centre in the mask's own (unrotated) frame, in pixels.
                    double dx = x + 0.5 - cx, dy = y + 0.5 - cy;
                    double lx = dx * cos + dy * sin, ly = -dx * sin + dy * cos;
                    double d = m.Kind switch
                    {
                        MaskShapeKind.Rectangle => BoxDistance(lx, ly, a, b),
                        MaskShapeKind.Ellipse => EllipseDistance(lx, ly, a, b),
                        _ => PolygonDistance(lx, ly, poly!),
                    };
                    double s = feather < 1 ? Math.Clamp(0.5 - d, 0, 1) : Math.Clamp(0.5 - d / feather, 0, 1);
                    double v = (feather < 1 ? s : s * s * (3 - 2 * s)) * opacity;
                    if (m.Invert) v = 1 - v;
                    int i = y * width + x;
                    outMask[i] = first ? (float)v : combine switch
                    {
                        MaskCombine.Subtract => (float)(outMask[i] * (1 - v)),
                        MaskCombine.Intersect => (float)Math.Min(outMask[i], v),
                        _ => (float)Math.Max(outMask[i], v),
                    };
                }
            });
        }
        var bytes = new byte[width * height];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)Math.Round(Math.Clamp(outMask[i], 0, 1) * 255);
        return bytes;
    }

    /// <summary>Signed distance to a box of half-size a×b (negative inside).</summary>
    private static double BoxDistance(double x, double y, double a, double b)
    {
        double qx = Math.Abs(x) - a, qy = Math.Abs(y) - b;
        double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
        return Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0);
    }

    /// <summary>Signed distance to an ellipse, close enough for a soft edge (scaled radial distance).</summary>
    private static double EllipseDistance(double x, double y, double a, double b)
    {
        double k = Math.Sqrt(x * x / (a * a) + y * y / (b * b));
        if (k < 1e-9) return -Math.Min(a, b);
        // Distance along the ray from the centre to the ellipse's edge.
        double r = Math.Sqrt(x * x + y * y);
        return r - r / k;
    }

    /// <summary>Signed distance to a closed polygon (even–odd inside test).</summary>
    private static double PolygonDistance(double x, double y, (double X, double Y)[] p)
    {
        double best = double.MaxValue;
        bool inside = false;
        for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
        {
            double ex = p[i].X - p[j].X, ey = p[i].Y - p[j].Y;
            double wx = x - p[j].X, wy = y - p[j].Y;
            double len2 = ex * ex + ey * ey;
            double tt = len2 < 1e-12 ? 0 : Math.Clamp((wx * ex + wy * ey) / len2, 0, 1);
            double ddx = wx - ex * tt, ddy = wy - ey * tt;
            best = Math.Min(best, ddx * ddx + ddy * ddy);
            if ((p[i].Y > y) != (p[j].Y > y) && x < (p[j].X - p[i].X) * (y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X) inside = !inside;
        }
        double dist = Math.Sqrt(best);
        return inside ? -dist : dist;
    }
}
