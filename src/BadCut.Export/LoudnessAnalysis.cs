using System.Runtime.InteropServices;
using System.Text;
using BadCut.Audio;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Media;

namespace BadCut.Export;

/// <summary>A delivery loudness target (LUFS) with a true-peak ceiling.</summary>
public sealed record LoudnessTarget(string Name, double Lufs, double TruePeakCeiling = -1.0)
{
    public static readonly IReadOnlyList<LoudnessTarget> Common =
    [
        new("YouTube / Spotify / most streaming (−14 LUFS)", -14),
        new("Apple Music / Apple Podcasts (−16 LUFS)", -16),
        new("EBU R128 broadcast (−23 LUFS)", -23),
        new("ATSC A/85 US broadcast (−24 LUFS)", -24, -2.0),
    ];
}

/// <summary>
/// Measures loudness with BadCUT's own BS.1770 meter. FFmpeg only decodes (or mixes the timeline through
/// the same filter graph as export) and streams float PCM; the measuring is ours.
/// </summary>
public static class LoudnessAnalysis
{
    public const int SampleRate = 48000;

    /// <summary>Measures one audio stream of a media file (all channels, resampled to 48 kHz).</summary>
    public static async Task<LoudnessResult> AnalyzeFileAsync(FfmpegTools tools, string path, int channels, CancellationToken ct = default, int audioStream = 0)
    {
        channels = Math.Max(1, channels);
        var meter = new LoudnessMeter(channels, SampleRate);
        var feeder = new PcmFeeder(meter);
        var (code, err) = await tools.RunFfmpegStreamingAsync(
            ["-v", "error", "-nostdin", "-i", path, "-map", $"0:a:{audioStream}", "-f", "f32le", "-acodec", "pcm_f32le", "-ac", channels.ToString(), "-ar", SampleRate.ToString(), "pipe:1"],
            feeder.Push, ct).ConfigureAwait(false);
        if (code != 0) throw new InvalidOperationException("Could not decode audio: " + MediaProbe.FirstLine(err));
        return meter.Result;
    }

    /// <summary>
    /// Mixes the timeline's audio for [start, end) exactly as export would (same filter graph, same track
    /// volumes, fades, crossfades) and measures it. Stereo, 48 kHz.
    /// </summary>
    public static async Task<LoudnessResult> AnalyzeTimelineAsync(FfmpegTools tools, Project p, Sequence seq, long start, long end, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var prof = new ExportProfile { Name = "Loudness", Container = ContainerFormat.Wav, AudioCodec = AudioCodec.Pcm, SampleRate = SampleRate, AudioChannels = 2 };
        string work = Path.Combine(Path.GetTempPath(), "BadCUT", "loudness_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var plan = FilterGraphBuilder.Build(p, seq, prof, null, start, end, work);
            string script = Path.Combine(work, "graph.txt");
            await File.WriteAllTextAsync(script, plan.FilterGraph, new UTF8Encoding(false), ct).ConfigureAwait(false);
            int major = await ExportRunner.GetMajorVersionAsync(tools, ct).ConfigureAwait(false);
            var args = new List<string> { "-v", "error", "-nostdin" };
            args.AddRange(plan.InputArgs);
            if (major >= 7) args.AddRange(["-/filter_complex", script]); else args.AddRange(["-filter_complex_script", script]);
            args.AddRange(["-map", "[aout]", "-f", "f32le", "-acodec", "pcm_f32le", "-ac", "2", "-ar", SampleRate.ToString(), "pipe:1"]);

            var meter = new LoudnessMeter(2, SampleRate);
            long total = Math.Max(1, plan.SampleCount);
            long seen = 0;
            var feeder = new PcmFeeder(meter, frames =>
            {
                seen += frames;
                progress?.Report(Math.Min(1, seen / (double)total));
            });
            var (code, err) = await tools.RunFfmpegStreamingAsync(args, feeder.Push, ct).ConfigureAwait(false);
            if (code != 0) throw new InvalidOperationException("Could not mix the timeline audio: " + MediaProbe.FirstLine(err));
            return meter.Result;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>
    /// Gain that moves <paramref name="measured"/> to the target without letting true peak exceed the ceiling.
    /// Returns the gain and whether the ceiling limited it.
    /// </summary>
    public static (double GainDb, bool LimitedByPeak) NormalizationGain(LoudnessResult measured, LoudnessTarget target)
    {
        if (measured.IsSilent) return (0, false);
        double gain = target.Lufs - measured.IntegratedLufs;
        double maxGain = target.TruePeakCeiling - measured.TruePeakDbtp;
        if (gain > maxGain) return (Math.Round(maxGain, 2), true);
        return (Math.Round(gain, 2), false);
    }

    public static string Describe(LoudnessResult r) =>
        r.IsSilent ? "Silent" : $"{r.IntegratedLufs:0.0} LUFS integrated · LRA {r.LoudnessRangeLu:0.0} LU · true peak {r.TruePeakDbtp:0.0} dBTP · max short-term {r.MaxShortTermLufs:0.0} LUFS";

    /// <summary>Converts a raw little-endian f32 byte stream (any chunking) into whole frames for the meter.</summary>
    private sealed class PcmFeeder(LoudnessMeter meter, Action<long>? onFrames = null)
    {
        private readonly byte[] _carry = new byte[64];
        private int _carryLen;
        private int FrameBytes => 4 * Channels;
        private int Channels { get; } = meter.Channels;

        public void Push(ReadOnlySpan<byte> data)
        {
            // Complete a frame left over from the previous chunk.
            if (_carryLen > 0)
            {
                int need = FrameBytes - _carryLen;
                if (data.Length < need) { data.CopyTo(_carry.AsSpan(_carryLen)); _carryLen += data.Length; return; }
                data[..need].CopyTo(_carry.AsSpan(_carryLen));
                meter.Process(MemoryMarshal.Cast<byte, float>(_carry.AsSpan(0, FrameBytes)));
                onFrames?.Invoke(1);
                data = data[need..];
                _carryLen = 0;
            }
            int whole = data.Length / FrameBytes * FrameBytes;
            if (whole > 0)
            {
                meter.Process(MemoryMarshal.Cast<byte, float>(data[..whole]));
                onFrames?.Invoke(whole / FrameBytes);
            }
            var rest = data[whole..];
            rest.CopyTo(_carry);
            _carryLen = rest.Length;
        }
    }
}
