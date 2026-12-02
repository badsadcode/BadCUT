using NoorCut.Core.Model;
using NoorCut.Core.Time;
using NoorCut.Media;

namespace NoorCut.Export;

/// <summary>
/// Interim preview (Milestone 1): renders ONE composited frame at a timeline time through exactly the
/// same filter graph as export, returned as PNG bytes. Slow-ish (one FFmpeg process per frame, ~100–400 ms)
/// but pixel-identical to the final render. The planned D3D11 compositor replaces this for real-time preview.
/// </summary>
public static class FrameRenderer
{
    public static async Task<byte[]?> RenderPngAsync(FfmpegTools tools, Project p, Sequence seq, long time, int width, int height, CancellationToken ct)
    {
        time = Math.Max(0, FrameRates.SnapToFrame(time, p.Settings.FrameRate));
        var prof = new ExportProfile
        {
            Name = "Frame", Container = ContainerFormat.PngSequence, VideoCodec = VideoCodecFamily.Png, PixelFormat = "rgb24",
            AudioCodec = AudioCodec.None, Width = width, Height = height, PreferHardware = false,
        };
        string work = Path.Combine(Path.GetTempPath(), "NoorCut", "frames");
        var plan = FilterGraphBuilder.Build(p, seq, prof, new EncoderInfo("png", VideoCodecFamily.Png, false, "CPU"), time, time + p.FrameDuration, work);
        int major = await ExportRunner.GetMajorVersionAsync(tools, ct).ConfigureAwait(false);
        string script = Path.Combine(work, $"frame_{Guid.NewGuid():N}.txt");
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(script, plan.FilterGraph, ct).ConfigureAwait(false);
        try
        {
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            args.AddRange(plan.InputArgs);
            if (major >= 7) args.AddRange(["-/filter_complex", script]); else args.AddRange(["-filter_complex_script", script]);
            args.AddRange(["-map", "[vout]", "-frames:v", "1", "-c:v", "png", "-f", "image2pipe", "pipe:1"]);
            var r = await tools.RunFfmpegAsync(args, ct, binaryStdout: true).ConfigureAwait(false);
            return r.ExitCode == 0 && r.StdOutBytes is { Length: > 0 } ? r.StdOutBytes : null;
        }
        finally
        {
            try { File.Delete(script); } catch { }
        }
    }
}
