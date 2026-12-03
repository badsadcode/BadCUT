using System.Diagnostics;
using System.Globalization;
using System.Text;
using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Core.Time;
using BadCut.Media;

namespace BadCut.Export;

public sealed record ExportProgress(double Fraction, double Speed, string Stage)
{
    /// <summary>The full numbers while FFmpeg renders (null during the other stages).</summary>
    public RenderStats? Stats { get; init; }
    /// <summary>The encoder doing the work, e.g. "NVIDIA NVENC (h264_nvenc)".</summary>
    public string? Encoder { get; init; }
}

public sealed class ExportResult
{
    public bool Success { get; init; }
    public bool Cancelled { get; init; }
    public string? OutputPath { get; init; }
    public string? Error { get; init; }
    public string EncoderDescription { get; init; } = "";
    public List<string> Warnings { get; init; } = [];
    /// <summary>Informational notes (e.g. loudness before/after normalization).</summary>
    public List<string> Notes { get; init; } = [];
    public string LogPath { get; init; } = "";
    public double? MeasuredDurationSeconds { get; init; }
    public double ExpectedDurationSeconds { get; init; }
    public TimeSpan Elapsed { get; init; }
}

/// <summary>A queued export. Holds an IMMUTABLE snapshot of the project taken when it was queued.</summary>
public sealed class ExportJob
{
    public ExportJob(Project project, Guid sequenceId, ExportProfile profile, string outputPath, long rangeStart, long rangeEnd)
    {
        Snapshot = ProjectJson.DeepClone(project);
        foreach (var m in Snapshot.Media)
            m.IsMissing = project.FindMedia(m.Id)?.IsMissing ?? false;
        SequenceId = sequenceId;
        Profile = profile.Clone();
        OutputPath = outputPath;
        RangeStart = rangeStart;
        RangeEnd = rangeEnd;
    }

    public Guid Id { get; } = Guid.NewGuid();
    public Project Snapshot { get; }
    public Guid SequenceId { get; }
    public ExportProfile Profile { get; }
    public string OutputPath { get; }
    public long RangeStart { get; }
    public long RangeEnd { get; }
    public bool AllowOverwrite { get; init; }
}

/// <summary>
/// Runs an export: render to "&lt;name&gt;.partial&lt;ext&gt;" next to the target, then validate and rename.
/// A failed or cancelled export never leaves a half-written file under the real name and never
/// silently overwrites an existing file.
/// </summary>
public static class ExportRunner
{
    public static async Task<ExportResult> RunAsync(FfmpegTools tools, ExportJob job, IProgress<ExportProgress>? progress, CancellationToken ct, string? logDir = null)
    {
        var sw = Stopwatch.StartNew();
        logDir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BadCUT", "Logs");
        Directory.CreateDirectory(logDir);
        string logPath = Path.Combine(logDir, $"export_{DateTime.Now:yyyyMMdd_HHmmss}_{job.Id.ToString("N")[..6]}.log");
        var log = new StringBuilder();
        string workDir = Path.Combine(Path.GetTempPath(), "BadCUT", "export_" + job.Id.ToString("N"));
        Directory.CreateDirectory(workDir);
        var prof = job.Profile;
        string target = Path.ChangeExtension(job.OutputPath, prof.Extension);
        string partial = prof.Container == ContainerFormat.PngSequence
            ? Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target) + ".partial")
            : Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target) + ".partial" + prof.Extension);

        ExportResult Fail(string error, List<string>? warnings = null, string enc = "")
        {
            log.AppendLine("ERROR: " + error);
            TryWrite(logPath, log);
            return new ExportResult { Error = error, LogPath = logPath, Warnings = warnings ?? [], EncoderDescription = enc, Elapsed = sw.Elapsed };
        }

        try
        {
            if (prof.Container != ContainerFormat.PngSequence && File.Exists(target) && !job.AllowOverwrite)
                return Fail($"'{Path.GetFileName(target)}' already exists. Choose another name or allow overwriting.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            var seq = job.Snapshot.Sequences.First(s => s.Id == job.SequenceId);
            EncoderInfo? encoder = null;
            string encExplain = "";
            if (prof.HasVideo)
            {
                progress?.Report(new ExportProgress(0, 0, "Checking encoders…"));
                var caps = await EncoderCapabilities.DetectAsync(tools, prof.PreferHardware, ct).ConfigureAwait(false);
                (encoder, encExplain) = EncoderCapabilities.Choose(caps, prof.VideoCodec, prof.PreferHardware);
                log.AppendLine("Encoder: " + encExplain);
                if (encoder == null) return Fail(encExplain);
            }

            // Loudness normalization: measure the exact mix first (same graph), then gain the master bus.
            var notes = new List<string>();
            double masterGain = 0;
            double? limiterCeiling = null;
            if (prof.NormalizeLufs is double targetLufs && prof.HasAudio)
            {
                var (line, gain, ceiling) = await PlanLoudnessAsync(tools, job, seq, prof, targetLufs, progress, ct).ConfigureAwait(false);
                masterGain = gain;
                limiterCeiling = ceiling;
                notes.Add(line);
                log.AppendLine(line);
            }

            var plan = FilterGraphBuilder.Build(job.Snapshot, seq, prof, encoder, job.RangeStart, job.RangeEnd, workDir, masterGain, limiterCeiling);
            string scriptPath = Path.Combine(workDir, "graph.txt");
            await File.WriteAllTextAsync(scriptPath, plan.FilterGraph, new UTF8Encoding(false), ct).ConfigureAwait(false);
            int major = await GetMajorVersionAsync(tools, ct).ConfigureAwait(false);

            var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-loglevel", "warning" };
            args.AddRange(plan.InputArgs);
            if (major >= 7) args.AddRange(["-/filter_complex", scriptPath]); else args.AddRange(["-filter_complex_script", scriptPath]);
            args.AddRange(plan.OutputArgs);
            if (prof.Container == ContainerFormat.PngSequence)
            {
                Directory.CreateDirectory(partial);
                args.Add(Path.Combine(partial, Path.GetFileNameWithoutExtension(target) + "_%06d.png"));
            }
            else
            {
                args.Add(partial);
            }

            log.AppendLine("FFmpeg major version: " + major);
            log.AppendLine("Filter graph:").AppendLine(plan.FilterGraph).AppendLine();
            log.AppendLine("Arguments:").AppendLine(string.Join(" ", args.Select(Quote))).AppendLine();
            foreach (var w in plan.Warnings) log.AppendLine("WARNING: " + w);

            double total = Flicks.ToSeconds(plan.Duration);
            double fps = !prof.HasVideo ? 0 : (prof.FrameRate != null && Rational.TryParse(prof.FrameRate, out var fr) ? fr : job.Snapshot.Settings.FrameRate).ToDouble();
            var stderr = new StringBuilder();
            int exit;
            if (plan.TwoPass)
            {
                // Pass 1 only analyses (output thrown away); pass 2 writes the file using what pass 1 learned. Both run in
                // the work folder, where the encoder keeps its pass statistics.
                var pass1 = args.Select(a => a.Replace("%PASS%", "1")).ToList();
                pass1[^1] = "NUL";
                pass1.Insert(pass1.Count - 1, "-f");
                pass1.Insert(pass1.Count - 1, "null");
                exit = await RunWithProgressAsync(tools.FfmpegPath, pass1, new RenderStatsTracker(total, fps), plan.EncoderDescription, progress, stderr, ct,
                    "Pass 1 of 2: analysing…", workDir).ConfigureAwait(false);
                if (exit == 0 && !ct.IsCancellationRequested)
                    exit = await RunWithProgressAsync(tools.FfmpegPath, args.Select(a => a.Replace("%PASS%", "2")).ToList(), new RenderStatsTracker(total, fps),
                        plan.EncoderDescription, progress, stderr, ct, "Pass 2 of 2: rendering…", workDir).ConfigureAwait(false);
            }
            else exit = await RunWithProgressAsync(tools.FfmpegPath, args, new RenderStatsTracker(total, fps), plan.EncoderDescription, progress, stderr, ct).ConfigureAwait(false);
            log.AppendLine("FFmpeg output:").AppendLine(stderr.ToString());

            if (ct.IsCancellationRequested) throw new OperationCanceledException();
            if (exit != 0)
            {
                Cleanup(partial);
                return Fail($"FFmpeg failed (exit {exit}): {LastMeaningfulLine(stderr.ToString())}", plan.Warnings, plan.EncoderDescription);
            }

            // Validate the output before giving it the real name.
            double? measured = null;
            if (prof.Container != ContainerFormat.PngSequence)
            {
                progress?.Report(new ExportProgress(1, 0, "Validating…"));
                if (!File.Exists(partial) || new FileInfo(partial).Length == 0) return Fail("FFmpeg reported success but produced no file.", plan.Warnings);
                try
                {
                    var probe = await MediaProbe.ProbeAsync(tools, partial, ct).ConfigureAwait(false);
                    measured = Flicks.ToSeconds(probe.Duration);
                    if (Math.Abs(measured.Value - total) > Math.Max(0.15, total * 0.01))
                        plan.Warnings.Add($"Output duration {measured:0.000}s differs from the timeline ({total:0.000}s).");
                }
                catch (Exception ex)
                {
                    Cleanup(partial);
                    return Fail("The rendered file could not be read back: " + ex.Message, plan.Warnings);
                }
                if (File.Exists(target)) File.Delete(target); // only reachable with AllowOverwrite
                File.Move(partial, target);
            }
            else
            {
                if (Directory.Exists(target)) return Fail($"Folder '{target}' already exists.");
                Directory.Move(partial, Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target)));
                target = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target));
            }
            log.AppendLine($"Done in {sw.Elapsed}. Output: {target}");
            TryWrite(logPath, log);
            return new ExportResult
            {
                Success = true, OutputPath = target, EncoderDescription = plan.EncoderDescription, Warnings = plan.Warnings, Notes = notes,
                LogPath = logPath, MeasuredDurationSeconds = measured, ExpectedDurationSeconds = total, Elapsed = sw.Elapsed,
            };
        }
        catch (OperationCanceledException)
        {
            Cleanup(partial);
            log.AppendLine("Cancelled by user.");
            TryWrite(logPath, log);
            return new ExportResult { Cancelled = true, LogPath = logPath, Elapsed = sw.Elapsed };
        }
        catch (Exception ex)
        {
            Cleanup(partial);
            return Fail(ex.Message);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static async Task<int> RunWithProgressAsync(string exe, List<string> args, RenderStatsTracker tracker, string encoder,
        IProgress<ExportProgress>? progress, StringBuilder stderr, CancellationToken ct, string stage = "Rendering…", string? workingDirectory = null)
    {
        var clock = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (workingDirectory != null) psi.WorkingDirectory = workingDirectory;
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { } // keep the editor responsive
        using var reg = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { } });
        var errTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
                lock (stderr) { if (stderr.Length < 200_000) stderr.AppendLine(line); }
        });
        // -progress writes blocks of key=value lines, each ending with "progress=continue" (or "end").
        var block = new Dictionary<string, string>();
        string? l;
        while ((l = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
        {
            int eq = l.IndexOf('=');
            if (eq < 0) continue;
            string key = l[..eq].Trim(), val = l[(eq + 1)..].Trim();
            block[key] = val;
            if (key != "progress") continue;
            var stats = tracker.Update(clock.Elapsed, block);
            progress?.Report(new ExportProgress(stats.Fraction, stats.Speed, stage) { Stats = stats, Encoder = encoder });
        }
        await errTask.ConfigureAwait(false);
        await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        return proc.ExitCode;
    }

    private static int? _major;

    /// <summary>
    /// Measures the exact mix (same graph as the export), plans gain + optional peak limiting, and returns the
    /// report line. When the limiter runs, the mix is measured a second time WITH it: limiting removes a little
    /// loudness, so the gain is topped up by the shortfall (within the limiting cap) to land on the target.
    /// </summary>
    private static async Task<(string Line, double GainDb, double? LimiterCeilingDb)> PlanLoudnessAsync(
        FfmpegTools tools, ExportJob job, Sequence seq, ExportProfile prof, double targetLufs, IProgress<ExportProgress>? progress, CancellationToken ct)
    {
        IProgress<double> Phase(string text) => new Progress<double>(f => progress?.Report(new ExportProgress(f, 0, text)));
        progress?.Report(new ExportProgress(0, 0, "Measuring loudness…"));
        var mix = await LoudnessAnalysis.AnalyzeTimelineAsync(tools, job.Snapshot, seq, job.RangeStart, job.RangeEnd, Phase("Measuring loudness…"), ct).ConfigureAwait(false);
        if (mix.IsSilent) return ("Loudness: the mix is silent, nothing to normalize.", 0, null);

        var target = new LoudnessTarget("custom", targetLufs, prof.TruePeakCeiling);
        var plan = LoudnessAnalysis.PlanNormalization(mix, target, prof.LimitPeaks, prof.MaxLimitingDb);
        double gain = plan.GainDb, limiting = plan.LimitingDb;
        double resultLufs = mix.IntegratedLufs + gain, resultPeak = Math.Min(mix.TruePeakDbtp + gain, prof.TruePeakCeiling);

        if (plan.LimiterCeilingDb is double ceiling)
        {
            var check = await LoudnessAnalysis.AnalyzeTimelineAsync(tools, job.Snapshot, seq, job.RangeStart, job.RangeEnd,
                Phase("Checking the limited mix…"), ct, gain, ceiling).ConfigureAwait(false);
            double shortfall = targetLufs - check.IntegratedLufs;
            if (!plan.StoppedShort && shortfall > 0.05)
            {
                double topUp = Math.Min(shortfall, Math.Max(0, prof.MaxLimitingDb - limiting));
                gain += topUp; limiting += topUp;
                resultLufs = check.IntegratedLufs + topUp;
            }
            else resultLufs = check.IntegratedLufs;
            resultPeak = check.TruePeakDbtp;
        }

        string line = $"Loudness: {mix.IntegratedLufs:0.0} → {resultLufs:0.0} LUFS (gain {gain:+0.0;-0.0} dB), true peak {resultPeak:0.0} dBTP";
        if (plan.LimiterCeilingDb != null) line += $", peaks limited by up to {limiting:0.0} dB to stay under {prof.TruePeakCeiling:0.0} dBTP";
        if (plan.StoppedShort)
            line += prof.LimitPeaks
                ? $". Stopped short of {targetLufs:0} LUFS: reaching it would need more than {prof.MaxLimitingDb:0} dB of peak limiting, which would audibly squash the mix."
                : $". Stopped short of {targetLufs:0} LUFS to keep true peak under {prof.TruePeakCeiling:0.0} dBTP (turn on \"Limit peaks\" to reach it).";
        return (line.TrimEnd('.') + ".", gain, plan.LimiterCeilingDb);
    }

    public static async Task<int> GetMajorVersionAsync(FfmpegTools tools, CancellationToken ct)
    {
        if (_major != null) return _major.Value;
        var r = await tools.RunFfmpegAsync(["-hide_banner", "-version"], ct).ConfigureAwait(false);
        // "ffmpeg version 7.1-full_build..." or "ffmpeg version N-118000-g..." (git master => treat as new)
        var parts = r.StdOut.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int idx = Array.IndexOf(parts, "version");
        int major = 7;
        if (idx >= 0 && idx + 1 < parts.Length)
        {
            string v = parts[idx + 1].TrimStart('n');
            int dot = v.IndexOfAny(['.', '-']);
            if (int.TryParse(dot > 0 ? v[..dot] : v, out var m)) major = m;
        }
        _major = major;
        return major;
    }

    private static string LastMeaningfulLine(string err) =>
        err.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "unknown error";

    private static void Cleanup(string partial)
    {
        try
        {
            if (File.Exists(partial)) File.Delete(partial);
            if (Directory.Exists(partial)) Directory.Delete(partial, true);
        }
        catch { }
    }

    private static void TryWrite(string path, StringBuilder sb)
    {
        try { File.WriteAllText(path, sb.ToString()); } catch { }
    }

    private static string Quote(string a) => a.Contains(' ') ? $"\"{a}\"" : a;
}

/// <summary>Sequential render queue. Each job renders from its own snapshot, so editing continues safely.</summary>
public sealed class RenderQueue
{
    private readonly FfmpegTools _tools;
    private readonly Queue<ExportJob> _pending = new();
    private CancellationTokenSource? _currentCts;
    private bool _running;

    public RenderQueue(FfmpegTools tools) => _tools = tools;

    public event Action<ExportJob, ExportProgress>? Progress;
    public event Action<ExportJob, ExportResult>? Completed;
    public event Action<ExportJob>? Started;
    public ExportJob? Current { get; private set; }
    public int PendingCount => _pending.Count;

    public void Enqueue(ExportJob job)
    {
        _pending.Enqueue(job);
        if (!_running) _ = PumpAsync();
    }

    public void CancelCurrent() => _currentCts?.Cancel();

    public void CancelAll()
    {
        _pending.Clear();
        CancelCurrent();
    }

    private async Task PumpAsync()
    {
        _running = true;
        try
        {
            while (_pending.Count > 0)
            {
                var job = _pending.Dequeue();
                Current = job;
                _currentCts = new CancellationTokenSource();
                Started?.Invoke(job);
                var progress = new Progress<ExportProgress>(p => Progress?.Invoke(job, p));
                var result = await ExportRunner.RunAsync(_tools, job, progress, _currentCts.Token);
                Completed?.Invoke(job, result);
            }
        }
        finally
        {
            Current = null;
            _running = false;
        }
    }
}
