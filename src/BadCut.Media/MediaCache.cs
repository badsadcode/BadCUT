using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BadCut.Core.Model;
using BadCut.Core.Time;

namespace BadCut.Media;

/// <summary>
/// Disposable caches (thumbnails, waveform peaks, preview renders). Lives in LocalAppData by
/// default — never next to the original media. Keys include file size + mtime so a changed
/// source invalidates its cache entries automatically.
/// </summary>
public sealed class MediaCache
{
    public MediaCache(string? root = null)
    {
        Root = root ?? DefaultRoot;
        Directory.CreateDirectory(Root);
    }

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BadCUT", "Cache");

    public string Root { get; }

    public string KeyFor(MediaAsset m)
    {
        var fi = new FileInfo(m.Path);
        string raw = $"{m.Path}|{(fi.Exists ? fi.Length : 0)}|{(fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..24].ToLowerInvariant();
    }

    public string PathFor(string kind, string key, string ext)
    {
        var dir = Path.Combine(Root, kind);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, key + ext);
    }

    public long SizeBytes() =>
        Directory.Exists(Root) ? new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;

    /// <summary>Deletes everything (the "Clean cache" command). Caches are always regenerable.</summary>
    public void Clear()
    {
        if (!Directory.Exists(Root)) return;
        foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            try { File.Delete(f); } catch { }
    }

    /// <summary>Evicts least-recently-written files until the cache is under <paramref name="maxBytes"/>.</summary>
    public void Trim(long maxBytes)
    {
        var files = new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.LastAccessTimeUtc).ToList();
        long total = files.Sum(f => f.Length);
        foreach (var f in files)
        {
            if (total <= maxBytes) break;
            try { total -= f.Length; f.Delete(); } catch { }
        }
    }

    // ------------------------------------------------------------------ thumbnails

    /// <summary>Extracts a small JPEG frame at the given source time. Cached by (media, time, width).</summary>
    public async Task<string?> GetThumbnailAsync(FfmpegTools tools, MediaAsset m, long sourceTime, int width = 160, CancellationToken ct = default)
    {
        if (!m.HasVideo || m.IsMissing) return null;
        string key = $"{KeyFor(m)}_{sourceTime / (Flicks.PerSecond / 10)}_{width}";
        string path = PathFor("thumbs", key, ".jpg");
        if (File.Exists(path)) return path;
        string tmp = path + ".part.jpg";
        double sec = Math.Max(0, Flicks.ToSeconds(sourceTime));
        var args = new List<string> { "-v", "error", "-y" };
        if (m.Kind != MediaKind.Image) args.AddRange(["-ss", sec.ToString("0.###", CultureInfo.InvariantCulture)]);
        args.AddRange(["-i", m.Path, "-frames:v", "1", "-vf", $"scale={width}:-2", "-q:v", "4", tmp]);
        var r = await tools.RunFfmpegAsync(args, ct).ConfigureAwait(false);
        if (r.ExitCode != 0 || !File.Exists(tmp)) { try { File.Delete(tmp); } catch { } return null; }
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    // ------------------------------------------------------------------ waveforms

    public const int PeaksPerSecond = 100;

    /// <summary>
    /// Returns max-abs peaks (0..1) at <see cref="PeaksPerSecond"/> for a mono downmix, cached as a
    /// small binary file. Peak i covers source time [i/100 s, (i+1)/100 s).
    /// </summary>
    public async Task<float[]?> GetWaveformAsync(FfmpegTools tools, MediaAsset m, int audioStream = 0, CancellationToken ct = default)
    {
        if (!m.HasAudio || m.IsMissing || audioStream < 0 || audioStream >= m.AudioStreamCount) return null;
        // Stream 0 keeps the pre-multi-stream cache key so existing caches stay valid.
        string path = PathFor("waveforms", audioStream == 0 ? KeyFor(m) : $"{KeyFor(m)}_a{audioStream}", ".peaks");
        if (File.Exists(path))
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var cached = new float[bytes.Length / 4];
            for (int i = 0; i < cached.Length; i++) cached[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 4));
            return cached;
        }
        const int rate = 8000;
        var r = await tools.RunFfmpegAsync(["-v", "error", "-i", m.Path, "-map", $"0:a:{audioStream}", "-ac", "1", "-ar", rate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "-acodec", "pcm_s16le", "pipe:1"], ct, binaryStdout: true).ConfigureAwait(false);
        if (r.ExitCode != 0 || r.StdOutBytes == null) return null;
        var pcm = r.StdOutBytes;
        int samples = pcm.Length / 2, per = rate / PeaksPerSecond;
        var peaks = new float[(samples + per - 1) / per];
        for (int i = 0; i < samples; i++)
        {
            float s = Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2)) / 32768f);
            int b = i / per;
            if (s > peaks[b]) peaks[b] = s;
        }
        var outBytes = new byte[peaks.Length * 4];
        for (int i = 0; i < peaks.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(outBytes.AsSpan(i * 4), peaks[i]);
        await File.WriteAllBytesAsync(path, outBytes, ct).ConfigureAwait(false);
        return peaks;
    }
}
