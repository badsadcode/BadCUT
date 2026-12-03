namespace BadCut.Media;

public enum VideoCodecFamily { H264, Hevc, Av1, Vp9, ProRes, Dnxhr, Ffv1, Png }

public sealed record EncoderInfo(string FfmpegName, VideoCodecFamily Family, bool IsHardware, string Vendor);

public sealed record EncoderStatus(EncoderInfo Encoder, bool Available, string? Reason);

/// <summary>
/// Detects which encoders ACTUALLY work on this machine. Listing in `ffmpeg -encoders` only means the
/// build includes it; hardware encoders are verified by encoding a few tiny frames, because drivers,
/// GPU generation (e.g. no AV1 NVENC on RTX 30xx) and session limits decide at runtime.
/// </summary>
public static class EncoderCapabilities
{
    public static readonly IReadOnlyList<EncoderInfo> Known =
    [
        new("h264_nvenc", VideoCodecFamily.H264, true, "NVIDIA NVENC"),
        new("hevc_nvenc", VideoCodecFamily.Hevc, true, "NVIDIA NVENC"),
        new("av1_nvenc", VideoCodecFamily.Av1, true, "NVIDIA NVENC"),
        new("h264_amf", VideoCodecFamily.H264, true, "AMD AMF"),
        new("hevc_amf", VideoCodecFamily.Hevc, true, "AMD AMF"),
        new("av1_amf", VideoCodecFamily.Av1, true, "AMD AMF"),
        new("h264_qsv", VideoCodecFamily.H264, true, "Intel Quick Sync"),
        new("hevc_qsv", VideoCodecFamily.Hevc, true, "Intel Quick Sync"),
        new("av1_qsv", VideoCodecFamily.Av1, true, "Intel Quick Sync"),
        new("libx264", VideoCodecFamily.H264, false, "CPU (x264)"),
        new("libx265", VideoCodecFamily.Hevc, false, "CPU (x265)"),
        new("libsvtav1", VideoCodecFamily.Av1, false, "CPU (SVT-AV1)"),
        new("libaom-av1", VideoCodecFamily.Av1, false, "CPU (libaom)"),
        new("libvpx-vp9", VideoCodecFamily.Vp9, false, "CPU (libvpx)"),
        new("prores_ks", VideoCodecFamily.ProRes, false, "CPU"),
        new("dnxhd", VideoCodecFamily.Dnxhr, false, "CPU"),
        new("ffv1", VideoCodecFamily.Ffv1, false, "CPU"),
        new("png", VideoCodecFamily.Png, false, "CPU"),
    ];

    // Two caches: an answer where hardware encoders were really tried, and a quick one where they weren't. The quick one
    // must never answer a "test hardware" request: it lists GPU encoders as working without trying them, so an export
    // after a hardware-off export picked NVENC on a PC without NVIDIA and failed (CI caught it).
    private static IReadOnlyList<EncoderStatus>? _cache, _untested;

    public static async Task<IReadOnlyList<EncoderStatus>> DetectAsync(FfmpegTools tools, bool testHardware = true, CancellationToken ct = default)
    {
        if (_cache != null) return _cache;                     // tested answers serve both kinds of request
        if (!testHardware && _untested != null) return _untested;
        var r = await tools.RunFfmpegAsync(["-hide_banner", "-encoders"], ct).ConfigureAwait(false);
        var listed = new HashSet<string>(r.StdOut.Split('\n').Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length >= 2).Select(p => p[1]));
        var result = new List<EncoderStatus>();
        foreach (var e in Known)
        {
            if (!listed.Contains(e.FfmpegName)) { result.Add(new(e, false, "Not included in this FFmpeg build")); continue; }
            if (!e.IsHardware || !testHardware) { result.Add(new(e, true, null)); continue; }
            result.Add(await TestEncoderAsync(tools, e, ct).ConfigureAwait(false));
        }
        if (testHardware) _cache = result; else _untested = result;
        return result;
    }

    private static async Task<EncoderStatus> TestEncoderAsync(FfmpegTools tools, EncoderInfo e, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var r = await tools.RunFfmpegAsync(["-hide_banner", "-v", "error", "-f", "lavfi", "-i", "color=black:s=256x256:r=30:d=0.2", "-c:v", e.FfmpegName, "-f", "null", "-"], timeout.Token).ConfigureAwait(false);
            return r.ExitCode == 0 ? new(e, true, null) : new(e, false, Summarize(r.StdErr));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(e, false, "Encoder test timed out");
        }
    }

    private static string Summarize(string err)
    {
        var line = err.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())
            .FirstOrDefault(l => l.Contains("No capable devices", StringComparison.OrdinalIgnoreCase) || l.Contains("not supported", StringComparison.OrdinalIgnoreCase) || l.Contains("Cannot load", StringComparison.OrdinalIgnoreCase) || l.Contains("driver", StringComparison.OrdinalIgnoreCase))
            ?? MediaProbe.FirstLine(err);
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    /// <summary>Picks the best working encoder for a codec family. Returns the choice and a human explanation.</summary>
    public static (EncoderInfo? Encoder, string Explanation) Choose(IReadOnlyList<EncoderStatus> statuses, VideoCodecFamily family, bool preferHardware)
    {
        var candidates = statuses.Where(s => s.Encoder.Family == family).ToList();
        var hw = candidates.Where(s => s.Encoder.IsHardware).ToList();
        var sw = candidates.Where(s => !s.Encoder.IsHardware && s.Available).ToList();
        if (preferHardware)
        {
            var ok = hw.FirstOrDefault(s => s.Available);
            if (ok != null) return (ok.Encoder, $"Hardware: {ok.Encoder.Vendor} ({ok.Encoder.FfmpegName})");
            var why = hw.Count == 0 ? "no hardware encoder exists for this codec" :
                string.Join("; ", hw.Select(h => $"{h.Encoder.Vendor}: {h.Reason}").Distinct().Take(3));
            if (sw.Count > 0) return (sw[0].Encoder, $"Software fallback: {sw[0].Encoder.Vendor} — {why}");
            return (null, $"No working encoder for {family}: {why}");
        }
        if (sw.Count > 0) return (sw[0].Encoder, $"Software: {sw[0].Encoder.Vendor}");
        var anyHw = hw.FirstOrDefault(s => s.Available);
        return anyHw != null ? (anyHw.Encoder, $"Hardware: {anyHw.Encoder.Vendor} (no software encoder in this build)") : (null, $"No working encoder for {family}");
    }

    public static void ResetCache() { _cache = null; _untested = null; }
}
