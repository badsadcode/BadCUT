using System.Buffers.Binary;
using System.Globalization;
using BadCut.Core.Time;
using BadCut.Decode;

namespace BadCut.Tests;

/// <summary>Milestone 2 step 5: native audio decoding must give what the FFmpeg CLI gives (48 kHz stereo float).</summary>
[Collection("media")]
public class AudioDecodeTests(MediaFixture fx)
{
    private bool Ready() => fx.Tools != null && NativeFfmpeg.TryInitialize();

    /// <summary>The CLI's 48 kHz stereo float decode, optionally from -ss (the exporter's per-clip input).</summary>
    private float[] Cli(string file, double? ss, int frames)
    {
        var args = new List<string> { "-v", "error" };
        if (ss is double s) args.AddRange(["-ss", s.ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(["-i", file, "-map", "0:a:0", "-ac", "2", "-ar", "48000", "-f", "f32le", "-acodec", "pcm_f32le", "pipe:1"]);
        var r = fx.Tools!.RunFfmpegAsync(args, default, binaryStdout: true).GetAwaiter().GetResult();
        var b = r.StdOutBytes!;
        int n = Math.Min(frames * 2, b.Length / 4);
        var f = new float[n];
        for (int i = 0; i < n; i++) f[i] = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(i * 4));
        return f;
    }

    private static float[] Native(string file, double? ss, int frames)
    {
        using var d = AudioDecoder.Open(file);
        if (ss is double s) d.Seek(Flicks.FromSeconds(s));
        var buf = new float[frames * 2];
        int got = 0;
        while (got < frames) { int n = d.Read(buf.AsSpan(got * 2)); if (n == 0) break; got += n; }
        return buf[..(got * 2)];
    }

    public static TheoryData<string, double?> Cases => new()
    {
        { "Wav", null }, { "Wav", 2.5 },              // 48 kHz stereo PCM
        { "Ntsc", null }, { "Ntsc", 1.75 },           // 44.1 kHz FLAC in MKV: resampled
        { "Cfr60", null }, { "Cfr60", 3.2 },          // AAC in MP4 (priming samples, frame-based)
    };

    [Theory, MemberData(nameof(Cases))]
    public void MatchesTheCli(string name, double? ss)
    {
        if (!Ready()) return;
        string file = (string)typeof(MediaFixture).GetProperty(name)!.GetValue(fx)!;
        int frames = 48000;                                         // one second
        var cli = Cli(file, ss, frames);
        var native = Native(file, ss, frames);
        Assert.Equal(cli.Length, native.Length);
        double maxDiff = 0;
        for (int i = 0; i < cli.Length; i++) maxDiff = Math.Max(maxDiff, Math.Abs(cli[i] - native[i]));
        Assert.True(maxDiff < 1e-4, $"{name} from {ss?.ToString() ?? "start"}: max sample difference {maxDiff:0.000000}");
    }

    [Fact]
    public void SecondAudioStream_IsTheSecondStream()
    {
        if (!Ready()) return;
        // obs_multitrack: stream 1 is a 440 Hz tone, stream 2 an 880 Hz tone.
        foreach (var (stream, hz) in new[] { (1, 440.0), (2, 880.0) })
        {
            using var d = AudioDecoder.Open(fx.MultiTrack, stream);
            var buf = new float[48000 * 2];
            d.Seek(Flicks.FromSeconds(0.5));
            Assert.Equal(48000, d.Read(buf));
            var left = Enumerable.Range(0, 48000).Select(i => buf[i * 2]).ToArray();
            Assert.InRange(MediaFixture.ToneFrequency(left, 0, 1), hz * 0.98, hz * 1.02);
        }
    }

    [Fact]
    public void MissingStream_SaysSo()
    {
        if (!Ready()) return;
        var ex = Assert.Throws<NativeDecodeException>(() => AudioDecoder.Open(fx.Wav, 3));
        Assert.Contains("no audio stream 4", ex.Message);
    }
}
