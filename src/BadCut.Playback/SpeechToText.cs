using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Core.Time;
using BadCut.Timeline;

namespace BadCut.Playback;

/// <summary>Where whisper.cpp and its speech model live (null when not installed).</summary>
public sealed record WhisperEngine(string CliPath, string ModelPath)
{
    public string ModelName => Path.GetFileNameWithoutExtension(ModelPath).Replace("ggml-", "");

    /// <summary>
    /// Looks in BADCUT_WHISPER_DIR, the folder the user chose (WhisperInstaller.Folder), the default install folder,
    /// "whisper" next to the app, then a ".whisper" development folder above it (like FFmpeg's ".ffmpeg").
    /// </summary>
    public static WhisperEngine? Locate(out string why)
    {
        var roots = new List<string>();
        if (Environment.GetEnvironmentVariable("BADCUT_WHISPER_DIR") is { Length: > 0 } env) roots.Add(env);
        roots.Add(WhisperInstaller.Folder);                                // the user's choice (or the default)
        roots.Add(WhisperInstaller.DefaultFolder);
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BadCUT", "whisper"));   // before data folders existed
        roots.Add(Path.Combine(AppContext.BaseDirectory, "whisper"));
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent) roots.Add(Path.Combine(d.FullName, ".whisper"));
        why = "The speech engine (whisper.cpp) isn't installed.";
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var engine = LocateIn(root, out var reason);
            if (engine != null) { why = ""; return engine; }
            if (reason.Length > 0) { why = reason; return null; }
        }
        return null;
    }

    /// <summary>
    /// The engine in one folder (searched with its sub-folders), or null: <paramref name="why"/> is empty when there is no
    /// whisper.cpp at all, and says what's missing when there is. The best model wins: large-v3-turbo, large, medium, small, base.
    /// </summary>
    public static WhisperEngine? LocateIn(string root, out string why)
    {
        why = "";
        if (!Directory.Exists(root)) return null;
        string? cli;
        List<string> models;
        try
        {
            cli = Directory.EnumerateFiles(root, "whisper-cli.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (cli == null) return null;
            models = Directory.EnumerateFiles(root, "ggml-*.bin", SearchOption.AllDirectories).Where(f => !f.Contains("silero")).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        string? model = new[] { "large-v3-turbo", "large", "medium", "small", "base", "tiny" }
            .Select(k => models.FirstOrDefault(m => Path.GetFileName(m).Contains(k))).FirstOrDefault(m => m != null);
        if (model == null) { why = $"whisper.cpp found in {root}, but no speech model (ggml-*.bin) next to it."; return null; }
        return new WhisperEngine(cli, model);
    }
}

/// <summary>
/// Offline speech recognition for auto-captions, with whisper.cpp (MIT; runs on the CPU, nothing leaves the PC):
///   1. the voice tracks are mixed alone by the live mixer (with their gains and fades) and turned into 16 kHz mono;
///   2. whisper-cli transcribes it with a timestamp per word ("-ml 1 -sow");
///   3. the words go back on the timeline and <see cref="Captions.Group"/> makes readable captions of them.
/// </summary>
public static class SpeechToText
{
    public const int WhisperRate = 16000;

    /// <summary>
    /// Writes the voice tracks alone, [from, to), to <paramref name="wavPath"/> as 16 kHz mono 16-bit (3:1 decimation
    /// through a windowed-sinc low-pass). Streams block by block, so an hour of audio needs no more memory than a second.
    /// Returns the number of 16 kHz samples written.
    /// </summary>
    public static long WriteVoiceWav(Project project, Guid sequenceId, IReadOnlyCollection<Guid> voiceTracks, long from, long to, string wavPath,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var p = ProjectJson.DeepClone(project);
        foreach (var m in p.Media) m.IsMissing = project.FindMedia(m.Id)?.IsMissing ?? false;
        var seq = p.Sequences.First(s => s.Id == sequenceId);
        foreach (var t in seq.AudioTracks) { t.Solo = false; t.Muted = !voiceTracks.Contains(t.Id); }

        long a = TimelineAudioMixer.SampleAt(from), b = TimelineAudioMixer.SampleAt(to);
        long total48 = Math.Max(0, b - a), total16 = total48 / 3;
        var taps = LowPass();
        int half = taps.Length / 2;
        // Mono 48 kHz history: the filter looks `half` samples back and ahead of each output sample.
        var mono = new float[48000 + taps.Length];
        int have = 0;                               // valid samples in `mono`
        long monoStart = -half;                     // 48 kHz index (from a) of mono[0]; starts with zero padding
        Array.Clear(mono);
        have = half;
        long written = 0;
        var block = new float[48000 * 2];
        using var f = new BinaryWriter(File.Create(wavPath));
        WriteHeader(f, total16);
        using var mixer = new TimelineAudioMixer(p, sequenceId);
        for (long s = 0; written < total16; s += 48000)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Clamp(total48 - s, 0, 48000);
            if (n > 0) mixer.Render(a + s, block.AsSpan(0, n * 2));
            // Append this block (zeros past the end), then emit every output sample whose window is complete.
            int add = n > 0 ? n : taps.Length;
            if (have + add > mono.Length) Array.Resize(ref mono, have + add);
            for (int i = 0; i < add; i++) mono[have + i] = i < n ? (block[i * 2] + block[i * 2 + 1]) * 0.5f : 0f;
            have += add;
            while (written < total16)
            {
                long centre = written * 3;                                   // 48 kHz index of this output sample
                int c = (int)(centre - monoStart);
                if (c + half >= have) break;                                 // needs samples not rendered yet
                double acc = 0;
                for (int k = 0; k < taps.Length; k++) acc += mono[c + k - half] * taps[k];
                f.Write((short)Math.Clamp(Math.Round(acc * 32767), -32768, 32767));
                written++;
            }
            // Keep only what the next outputs still need.
            int keepFrom = (int)Math.Max(0, written * 3 - half - monoStart);
            if (keepFrom > 0)
            {
                Array.Copy(mono, keepFrom, mono, 0, have - keepFrom);
                have -= keepFrom;
                monoStart += keepFrom;
            }
            progress?.Report(total16 == 0 ? 1 : written / (double)total16);
            if (n == 0 && written < total16) break;                          // safety: nothing more will come
        }
        return written;
    }

    private static void WriteHeader(BinaryWriter f, long samples)
    {
        int bytes = (int)Math.Min(int.MaxValue - 36, samples * 2);
        f.Write("RIFF"u8); f.Write(36 + bytes); f.Write("WAVE"u8);
        f.Write("fmt "u8); f.Write(16); f.Write((short)1); f.Write((short)1); f.Write(WhisperRate); f.Write(WhisperRate * 2); f.Write((short)2); f.Write((short)16);
        f.Write("data"u8); f.Write(bytes);
    }

    /// <summary>63-tap windowed sinc, cut at 7.2 kHz (below 16 kHz's Nyquist) for 48 → 16 kHz.</summary>
    private static double[] LowPass()
    {
        const int n = 63;
        double fc = 7200.0 / 48000;
        var h = new double[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            int m = i - n / 2;
            double sinc = m == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * m) / (Math.PI * m);
            double w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (n - 1));   // Blackman
            h[i] = sinc * w;
            sum += h[i];
        }
        for (int i = 0; i < n; i++) h[i] /= sum;
        return h;
    }

    /// <summary>
    /// Runs whisper-cli on <paramref name="wav"/>. <paramref name="language"/>: "auto" or a code ("en", "pl"…);
    /// <paramref name="prompt"/>: names and words to spell right. Word times are shifted by <paramref name="offset"/>
    /// (where the audio starts on the timeline).
    /// </summary>
    public static async Task<(List<CaptionWord> Words, string Language)> TranscribeAsync(WhisperEngine engine, string wav, string language,
        string? prompt, long offset, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        // whisper-cli reads its command line in the ANSI code page, so a path with "ł", "ä" or an emoji (a user name in
        // C:\Users, a project folder) reaches it mangled. So: it runs IN the audio's folder and gets plain relative file
        // names, and the model goes by its short 8.3 path when its real one isn't plain ASCII.
        string dir = Path.GetDirectoryName(Path.GetFullPath(wav))!, name = Path.GetFileNameWithoutExtension(wav);
        if (!IsAscii(name)) throw new ArgumentException("The audio file name must be plain ASCII for the speech engine.", nameof(wav));
        string model = AsciiPath(engine.ModelPath)
            ?? throw new InvalidOperationException($"The speech model's folder has characters the speech engine can't read: {engine.ModelPath}. Move it to a plain-ASCII folder.");
        var psi = new ProcessStartInfo(engine.CliPath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = dir,
        };
        string outBase = Path.Combine(dir, name);
        string threads = Math.Clamp(Environment.ProcessorCount - 2, 2, 16).ToString();
        foreach (var a in new[] { "-m", model, "-f", Path.GetFileName(wav), "-l", language, "-ml", "1", "-sow", "-oj", "-of", name, "-t", threads, "-pp", "-np" }) psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(prompt)) { psi.ArgumentList.Add("--prompt"); psi.ArgumentList.Add(prompt.Trim()); }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        using var reg = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { } });
        var errors = new StringBuilder();
        var pct = new Regex(@"progress\s*=\s*(\d+)%");
        async Task Pump(StreamReader r)
        {
            string? line;
            while ((line = await r.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (pct.Match(line) is { Success: true } m) progress?.Report(int.Parse(m.Groups[1].Value) / 100.0);
                else if (line.Contains("error", StringComparison.OrdinalIgnoreCase)) lock (errors) errors.AppendLine(line);
            }
        }
        await Task.WhenAll(Pump(proc.StandardOutput), Pump(proc.StandardError)).ConfigureAwait(false);
        await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        string json = outBase + ".json";
        if (proc.ExitCode != 0 || !File.Exists(json))
            throw new InvalidOperationException($"Speech recognition failed (exit {proc.ExitCode}). {errors.ToString().Trim()}");
        return ParseJson(await File.ReadAllTextAsync(json, ct).ConfigureAwait(false), offset);
    }

    private static bool IsAscii(string s) => s.All(c => c is >= ' ' and < (char)127);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint size);

    /// <summary>The path itself when plain ASCII, else its 8.3 short form (null if the volume has none).</summary>
    internal static string? AsciiPath(string path)
    {
        if (IsAscii(path)) return path;
        var sb = new StringBuilder(1024);
        uint n = GetShortPathName(path, sb, (uint)sb.Capacity);
        string shortPath = n > 0 && n < sb.Capacity ? sb.ToString() : "";
        return shortPath.Length > 0 && IsAscii(shortPath) ? shortPath : null;
    }

    /// <summary>Reads whisper-cli's JSON: one entry per word (with -ml 1 -sow), times in milliseconds.</summary>
    public static (List<CaptionWord> Words, string Language) ParseJson(string json, long offset)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string lang = root.TryGetProperty("result", out var r) && r.TryGetProperty("language", out var l) ? l.GetString() ?? "" : "";
        var words = new List<CaptionWord>();
        if (root.TryGetProperty("transcription", out var tr))
            foreach (var seg in tr.EnumerateArray())
            {
                string text = seg.GetProperty("text").GetString()?.Trim() ?? "";
                if (text.Length == 0 || text.StartsWith('[') && text.EndsWith(']')) continue;          // "[BLANK_AUDIO]", "[Music]"
                var o = seg.GetProperty("offsets");
                long a = offset + Flicks.FromSeconds(o.GetProperty("from").GetInt64() / 1000.0);
                long b = offset + Flicks.FromSeconds(o.GetProperty("to").GetInt64() / 1000.0);
                words.Add(new CaptionWord(text, a, Math.Max(a, b)));
            }
        return (words, lang);
    }
}
