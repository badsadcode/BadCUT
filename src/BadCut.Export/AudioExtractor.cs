using BadCut.Core.Model;
using BadCut.Media;

namespace BadCut.Export;

/// <summary>How extracted audio is written.</summary>
public enum ExtractFormat
{
    /// <summary>The stream exactly as recorded (no re-encode, lossless, instant), in a container that fits its codec.</summary>
    Original,
    Wav,
    Flac,
    Mp3,
}

/// <summary>
/// "Extract audio…": every audio stream of a media file as its own file (an OBS recording's mix, game and mic tracks
/// come out separately), in one FFmpeg run. Files are written to "&lt;name&gt;.partial&lt;ext&gt;" and renamed when
/// FFmpeg succeeds, like exports, so nothing half-written ever carries the real name.
/// </summary>
public static class AudioExtractor
{
    /// <summary>The output file for stream <paramref name="i"/> ("Recording - 3 Mic.wav").</summary>
    public static string OutputPath(MediaAsset m, int i, ExtractFormat f, string folder)
    {
        string stem = Path.GetFileNameWithoutExtension(m.Name);
        string label = m.AudioStreamCount > 1 ? $" - {i + 1} {Stems.SafeName(m.AudioStreamLabel(i))}" : "";
        return Path.Combine(folder, $"{stem}{label}{Extension(m, i, f)}");
    }

    public static string Extension(MediaAsset m, int i, ExtractFormat f) => f switch
    {
        ExtractFormat.Wav => ".wav",
        ExtractFormat.Flac => ".flac",
        ExtractFormat.Mp3 => ".mp3",
        _ => (Codec(m, i)) switch
        {
            "aac" => ".m4a",
            "mp3" => ".mp3",
            "flac" => ".flac",
            "opus" => ".opus",
            "vorbis" => ".ogg",
            var c when c.StartsWith("pcm_", StringComparison.Ordinal) => ".wav",
            _ => ".mka",                                                      // Matroska audio holds anything
        },
    };

    private static string Codec(MediaAsset m, int i) =>
        (i < m.AudioStreams.Count ? m.AudioStreams[i].Codec : m.AudioCodec)?.ToLowerInvariant() ?? "";

    /// <summary>FFmpeg's encoder arguments for one output.</summary>
    public static string[] CodecArgs(ExtractFormat f) => f switch
    {
        ExtractFormat.Wav => ["-c:a", "pcm_s24le"],                          // 24-bit: no loss from a decoded source
        ExtractFormat.Flac => ["-c:a", "flac"],
        ExtractFormat.Mp3 => ["-c:a", "libmp3lame", "-b:a", "320k"],
        _ => ["-c:a", "copy"],
    };

    /// <summary>Extracts every audio stream (or just <paramref name="streams"/>). Returns the files written.</summary>
    public static async Task<List<string>> RunAsync(FfmpegTools tools, MediaAsset m, ExtractFormat f, string folder,
        bool overwrite, IReadOnlyCollection<int>? streams = null, CancellationToken ct = default)
    {
        var which = (streams ?? Enumerable.Range(0, m.AudioStreamCount).ToList()).Where(i => i >= 0 && i < m.AudioStreamCount).ToList();
        if (which.Count == 0) throw new InvalidOperationException($"'{m.Name}' has no audio.");
        Directory.CreateDirectory(folder);
        var targets = which.Select(i => (i, Final: OutputPath(m, i, f, folder))).ToList();
        if (!overwrite && targets.FirstOrDefault(t => File.Exists(t.Final)) is { Final: not null } clash)
            throw new IOException($"'{Path.GetFileName(clash.Final)}' already exists.");

        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-i", m.Path };
        var partials = new List<(string Partial, string Final)>();
        foreach (var (i, final) in targets)
        {
            string partial = Path.Combine(folder, Path.GetFileNameWithoutExtension(final) + ".partial" + Path.GetExtension(final));
            args.AddRange(["-map", $"0:a:{i}", "-vn", "-sn", "-dn"]);
            args.AddRange(CodecArgs(f));
            if (Path.GetExtension(final) == ".m4a") args.AddRange(["-movflags", "+faststart"]);
            args.Add(partial);
            partials.Add((partial, final));
        }
        var r = await tools.RunFfmpegAsync(args, ct).ConfigureAwait(false);
        if (r.ExitCode != 0 || partials.Any(p => !File.Exists(p.Partial) || new FileInfo(p.Partial).Length == 0))
        {
            foreach (var p in partials) TryDelete(p.Partial);
            throw new InvalidOperationException("FFmpeg could not extract the audio: " + r.StdErr.Trim().Split('\n').LastOrDefault());
        }
        foreach (var p in partials) File.Move(p.Partial, p.Final, overwrite: true);
        return partials.Select(p => p.Final).ToList();
    }

    private static void TryDelete(string f) { try { File.Delete(f); } catch { } }
}
