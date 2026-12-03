using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using BadCut.Core.Model;
using BadCut.Media;

namespace BadCut.Export;

/// <summary>
/// Title clips as images, for the GPU compositor (Milestone 2): each title is drawn ONCE by the exporter's own
/// drawtext filter (<see cref="TitleRenderer"/>), through the same pixel formats the export graph uses, and cached by
/// settings and size. Titles don't change over time (no keyframes on text), so one image per title is exact; the
/// GPU then moves, scales, rotates, grades and fades it like any other layer.
/// Thread-safe; the first request for a title runs FFmpeg once (tens of ms), later ones are free.
/// </summary>
public sealed class TitleImageCache
{
    private readonly FfmpegTools _tools;
    private readonly string _workDir;
    private readonly ConcurrentDictionary<string, Lazy<byte[]?>> _images = new();

    public TitleImageCache(FfmpegTools tools, string? workDir = null)
    {
        _tools = tools;
        _workDir = workDir ?? Path.Combine(Path.GetTempPath(), "BadCUT", "titles");
    }

    public int Count => _images.Count;

    /// <summary>The title as straight-alpha BGRA, <paramref name="width"/>×<paramref name="height"/>, or null if FFmpeg failed.</summary>
    /// <param name="visible">Typewriter: letters shown (-1 = all).</param>
    public byte[]? Get(TitleSettings title, int width, int height, int visible)
    {
        string key = JsonSerializer.Serialize(title) + "|" + width + "x" + height + "|" + visible;
        return _images.GetOrAdd(key, _ => new Lazy<byte[]?>(() => Render(title, width, height, visible))).Value;
    }

    private byte[]? Render(TitleSettings title, int width, int height, int visible)
    {
        if (TitleRasterizer.Current is { } shared) return shared.Render(title, width, height, visible).Bgra;      // same picture as the export
        // Exactly the exporter's title chain: transparent canvas → yuva444p → drawtext (scaled to this height) → the
        // yuva420p every layer passes through. Then to BGRA, precisely (see FilterGraphBuilder.SwsPrecision).
        string drawtext = TitleRenderer.DrawText(title, _workDir, height / 1080.0);
        string size = width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture);
        var r = _tools.RunFfmpegAsync(["-v", "error", "-f", "lavfi", "-i", $"color=c=black@0:s={size}:d=0.04,format=rgba",
            "-vf", $"format=yuva444p,{drawtext},format=yuva420p,scale=flags=bicubic+accurate_rnd+full_chroma_int,format=bgra",
            "-frames:v", "1", "-f", "rawvideo", "pipe:1"], default, binaryStdout: true).GetAwaiter().GetResult();
        return r.ExitCode == 0 && r.StdOutBytes is { } b && b.Length == width * height * 4 ? b : null;
    }
}
