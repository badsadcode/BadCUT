using System.Globalization;
using System.Security.Cryptography;
using BadCut.Core.Time;
using BadCut.Decode;

namespace BadCut.Tests;

/// <summary>
/// Milestone 2 step 1: native (in-process) decoding must agree with the FFmpeg CLI that the exporter uses —
/// same frames, same timestamps, same pixels — and random access must return exactly what straight-through
/// decoding returns. Skipped without FFmpeg shared libraries unless BADCUT_REQUIRE_FFMPEG=1.
/// </summary>
[Collection("media")]
public class DecodeTests(MediaFixture fx)
{
    private bool Ready()
    {
        if (fx.Tools == null) return false;
        if (NativeFfmpeg.TryInitialize()) return true;
        if (Environment.GetEnvironmentVariable("BADCUT_REQUIRE_FFMPEG") == "1")
            throw new InvalidOperationException("BADCUT_REQUIRE_FFMPEG=1 but native decoding is unavailable: " + NativeFfmpeg.Status);
        return false;
    }

    public static TheoryData<string> Files => new() { "Cfr60", "Ntsc", "Vfr", "Alpha", "TallGreen" };
    private string PathOf(string name) => (string)typeof(MediaFixture).GetProperty(name)!.GetValue(fx)!;

    /// <summary>Every frame's best-effort timestamp, in presentation order, as ffprobe reports it.</summary>
    private List<long> ProbePts(string file)
    {
        var r = fx.Tools!.RunFfprobeAsync(["-v", "error", "-select_streams", "v:0", "-show_entries", "frame=best_effort_timestamp", "-of", "csv=p=0", file]).GetAwaiter().GetResult();
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => long.Parse(s.TrimEnd(','), CultureInfo.InvariantCulture)).ToList();
    }

    /// <summary>The first <paramref name="count"/> frames as the CLI decodes them to BGRA (no frame-rate conversion).</summary>
    private byte[] CliFrames(string file, int count)
    {
        var r = fx.Tools!.RunFfmpegAsync(["-v", "error", "-noautorotate", "-i", file, "-map", "0:v:0", "-frames:v", count.ToString(CultureInfo.InvariantCulture),
            "-fps_mode", "passthrough", "-sws_flags", "bicubic+accurate_rnd+full_chroma_int", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"], default, binaryStdout: true).GetAwaiter().GetResult();
        Assert.Equal(0, r.ExitCode);
        return r.StdOutBytes!;
    }

    private static List<(long Time, string Hash)> DecodeAll(string file)
    {
        using var dec = VideoDecoder.Open(file);
        var all = new List<(long, string)>();
        while (dec.ReadNext() is { } f) all.Add((f.Time, Convert.ToHexString(SHA1.HashData(f.Bgra))));
        return all;
    }

    [Fact]
    public void LoadsTheFfmpegTheBindingsWereBuiltFor()
    {
        if (!Ready()) return;
        Assert.StartsWith("FFmpeg ", NativeFfmpeg.Status);
        Assert.Equal(63, NativeFfmpeg.ExpectedLibraries["avcodec"]);
    }

    [Theory, MemberData(nameof(Files))]
    public void SequentialDecode_MatchesTheCli_FramesTimestampsAndPixels(string name)
    {
        if (!Ready()) return;
        string file = PathOf(name);
        var expectedPts = ProbePts(file);

        using var dec = VideoDecoder.Open(file);
        var frames = new List<DecodedFrame>();
        while (dec.ReadNext() is { } f) frames.Add(f);
        Assert.Equal(expectedPts, frames.Select(f => f.Pts).ToList());                  // same frames, same order, same timestamps

        int n = Math.Min(12, frames.Count);
        var cli = CliFrames(file, n);
        int frameBytes = frames[0].Width * frames[0].Height * 4;
        Assert.Equal(n * frameBytes, cli.Length);
        long totalDiff = 0; int maxDiff = 0;
        for (int i = 0; i < n; i++)
            for (int b = 0; b < frameBytes; b++)
            {
                int d = Math.Abs(frames[i].Bgra[b] - cli[i * frameBytes + b]);
                totalDiff += d; maxDiff = Math.Max(maxDiff, d);
            }
        double meanDiff = totalDiff / (double)(n * frameBytes);
        // Same DLLs, same swscale path (sws_scale_frame reads the frame's colour tags like the scale filter does):
        // the pixels are expected to be IDENTICAL, not just close.
        Assert.True(maxDiff == 0, $"{name}: native vs CLI pixels differ (mean {meanDiff:0.000}, max {maxDiff})");
    }

    [Theory, MemberData(nameof(Files))]
    public void RandomAccess_ReturnsExactlyWhatSequentialDecodeReturns(string name)
    {
        if (!Ready()) return;
        string file = PathOf(name);
        var seq = DecodeAll(file);
        long first = seq[0].Time, last = seq[^1].Time;

        int Expected(long t) { int i = seq.FindLastIndex(f => f.Time <= t); return Math.Max(i, 0); }

        var rng = new Random(1234);
        var targets = new List<long>();
        for (int i = 0; i < 40; i++) targets.Add(first - Flicks.PerSecond / 2 + (long)(rng.NextDouble() * (last - first + Flicks.PerSecond)));
        foreach (int k in new[] { 0, 1, seq.Count / 2, seq.Count - 2, seq.Count - 1 })
        {
            targets.Add(seq[k].Time);                         // exactly on a frame
            targets.Add(seq[k].Time - 1);                     // one flick before it → previous frame
        }
        targets.Add(last + Flicks.PerSecond * 10);            // past the end → last frame
        targets.Add(long.MinValue / 4);                       // way before the start → first frame
        for (int i = seq.Count - 1; i >= 0; i -= Math.Max(1, seq.Count / 7)) targets.Add(seq[i].Time);   // walking backwards

        using var dec = VideoDecoder.Open(file);
        foreach (var t in targets)
        {
            var f = dec.GetFrameAt(t);
            int want = Expected(t);
            Assert.True(seq[want].Time == f.Time, $"{name} @ {Flicks.ToSeconds(t):0.0000}s: got frame at {Flicks.ToSeconds(f.Time):0.0000}s, want {Flicks.ToSeconds(seq[want].Time):0.0000}s");
            Assert.Equal(seq[want].Hash, Convert.ToHexString(SHA1.HashData(f.Bgra)));
            Assert.True(f.IsShownAt(t), $"{name}: frame [{f.ShownFrom}, {f.ShownUntil}) does not cover {t}");
        }
    }

    [Theory, MemberData(nameof(Files))]
    public void ShownIntervals_TileTheWholeTimeline(string name)
    {
        if (!Ready()) return;
        using var dec = VideoDecoder.Open(PathOf(name));
        var frames = new List<DecodedFrame>();
        while (dec.ReadNext() is { } f) frames.Add(f);
        Assert.Equal(long.MinValue, frames[0].ShownFrom);                         // first frame also covers before-start
        Assert.Equal(long.MaxValue, frames[^1].ShownUntil);                       // last frame covers past-the-end
        for (int i = 0; i + 1 < frames.Count; i++) Assert.Equal(frames[i + 1].Time, frames[i].ShownUntil);   // no gaps, no overlaps
        for (int i = 1; i < frames.Count; i++) Assert.Equal(frames[i].Time, frames[i].ShownFrom);
    }

    [Fact]
    public void PlaybackOrder_DecodesForwardWithoutSeeking_AndCrossesKeyframes()
    {
        if (!Ready()) return;
        // 60 fps, keyframe every 2 s: step through 3 s one frame at a time, as playback will.
        var seq = DecodeAll(fx.Cfr60);
        using var dec = VideoDecoder.Open(fx.Cfr60);
        for (int i = 60; i < 240; i++)
            Assert.Equal(seq[i].Hash, Convert.ToHexString(SHA1.HashData(dec.GetFrameAt(seq[i].Time).Bgra)));
    }

    [Fact]
    public void Timestamps_AreExactFlicks()
    {
        if (!Ready()) return;
        // MP4 at 60 fps stores 1/15360 s ticks: frame n is exactly n/60 s, which flicks represent exactly.
        using var dec = VideoDecoder.Open(fx.Cfr60);
        for (int n = 0; n < 200; n++) Assert.Equal(n * (Flicks.PerSecond / 60), dec.ReadNext()!.Time);
        Assert.Equal(new Rational(60, 1), dec.Info.AverageFrameRate);
    }

    [Fact]
    public void Alpha_IsKept()
    {
        if (!Ready()) return;
        using var dec = VideoDecoder.Open(fx.Alpha);
        Assert.True(dec.Info.HasAlpha);
        var f = dec.GetFrameAt(Flicks.PerSecond / 2);
        double alpha = 0;
        for (int i = 3; i < f.Bgra.Length; i += 4) alpha += f.Bgra[i];
        Assert.InRange(alpha / (f.Bgra.Length / 4), 120, 135);               // green@0.5
    }

    [Fact]
    public void AudioOnlyFile_SaysSoClearly()
    {
        if (!Ready()) return;
        var ex = Assert.Throws<NativeDecodeException>(() => VideoDecoder.Open(fx.Wav));
        Assert.Contains("no video stream", ex.Message);
    }
}
