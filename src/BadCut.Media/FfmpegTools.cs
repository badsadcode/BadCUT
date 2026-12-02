using System.Diagnostics;
using System.Text;

namespace BadCut.Media;

/// <summary>Receives a chunk of a process's stdout (valid only during the call).</summary>
public delegate void ByteChunkHandler(ReadOnlySpan<byte> data);

/// <summary>
/// Locates the ffmpeg/ffprobe executables (bundled "ffmpeg" folder next to the app first, then PATH)
/// and runs them with proper argument escaping, cancellation and captured output.
/// </summary>
public sealed class FfmpegTools
{
    public string FfmpegPath { get; }
    public string FfprobePath { get; }

    private FfmpegTools(string ffmpeg, string ffprobe)
    {
        FfmpegPath = ffmpeg;
        FfprobePath = ffprobe;
    }

    private static FfmpegTools? _cached;

    public static FfmpegTools? TryLocate(string? hintDir = null)
    {
        if (_cached != null && hintDir == null) return _cached;
        string exe = OperatingSystem.IsWindows() ? ".exe" : "";
        var dirs = new List<string>();
        if (hintDir != null) dirs.Add(hintDir);
        dirs.Add(Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
        dirs.Add(AppContext.BaseDirectory);
        var envDir = Environment.GetEnvironmentVariable("BADCUT_FFMPEG_DIR");
        if (!string.IsNullOrEmpty(envDir)) dirs.Insert(0, envDir);
        if (FindDevFolder() is string dev) dirs.Add(dev);
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (var d in dirs)
        {
            try
            {
                string f = Path.Combine(d, "ffmpeg" + exe), p = Path.Combine(d, "ffprobe" + exe);
                if (File.Exists(f) && File.Exists(p))
                {
                    var tools = new FfmpegTools(f, p);
                    if (hintDir == null) _cached = tools;
                    return tools;
                }
            }
            catch { /* invalid PATH entry */ }
        }
        return null;
    }

    /// <summary>
    /// Development checkout: the ".ffmpeg" folder at the repository root (build/get-ffmpeg.ps1 -Destination .ffmpeg),
    /// found by walking up from the running binary (bin/Debug/... of the app or the tests). It holds the shared
    /// build, so the CLI tools and native decoding (BadCut.Decode) use the very same FFmpeg. Null outside a checkout.
    /// </summary>
    public static string? FindDevFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, ".ffmpeg");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "BadCut.sln"))) return candidate;
        }
        return null;
    }

    public static FfmpegTools Locate() =>
        TryLocate() ?? throw new FileNotFoundException("FFmpeg was not found. Put ffmpeg.exe and ffprobe.exe in the 'ffmpeg' folder next to BadCUT, or on PATH.");

    public sealed record RunResult(int ExitCode, string StdOut, string StdErr, byte[]? StdOutBytes);

    public Task<RunResult> RunFfprobeAsync(IEnumerable<string> args, CancellationToken ct = default) =>
        RunAsync(FfprobePath, args, binaryStdout: false, ct);

    public Task<RunResult> RunFfmpegAsync(IEnumerable<string> args, CancellationToken ct = default, bool binaryStdout = false) =>
        RunAsync(FfmpegPath, args, binaryStdout, ct);

    /// <summary>
    /// Runs FFmpeg and hands stdout to <paramref name="onData"/> in chunks as it arrives (for long PCM streams
    /// that shouldn't be buffered whole). Returns the exit code and stderr.
    /// </summary>
    public async Task<(int ExitCode, string StdErr)> RunFfmpegStreamingAsync(IEnumerable<string> args, ByteChunkHandler onData, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(FfmpegPath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        proc.StandardInput.Close();
        using var reg = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { } });
        var errTask = proc.StandardError.ReadToEndAsync();
        var buffer = new byte[256 * 1024];
        var stream = proc.StandardOutput.BaseStream;
        int n;
        while ((n = await stream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
            onData(buffer.AsSpan(0, n));
        string err = await errTask.ConfigureAwait(false);
        await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (proc.ExitCode, err);
    }

    public static async Task<RunResult> RunAsync(string exe, IEnumerable<string> args, bool binaryStdout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!binaryStdout) psi.StandardOutputEncoding = Encoding.UTF8;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        proc.StandardInput.Close();
        using var reg = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { } });
        var errTask = proc.StandardError.ReadToEndAsync();
        string outText = "";
        byte[]? outBytes = null;
        if (binaryStdout)
        {
            using var ms = new MemoryStream();
            await proc.StandardOutput.BaseStream.CopyToAsync(ms).ConfigureAwait(false);
            outBytes = ms.ToArray();
        }
        else
        {
            outText = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        }
        string err = await errTask.ConfigureAwait(false);
        await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new RunResult(proc.ExitCode, outText, err, outBytes);
    }
}
