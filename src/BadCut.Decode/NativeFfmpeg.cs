using FFmpeg.AutoGen;

namespace BadCut.Decode;

/// <summary>
/// Loads the FFmpeg shared libraries (avcodec-63.dll etc.) for in-process decoding. Searched in the same places as
/// the CLI tools: BADCUT_FFMPEG_DIR, the "ffmpeg" folder next to the app, the app folder. A static FFmpeg build
/// (one big ffmpeg.exe, no DLLs) can't be used here; the CLI paths keep working with it.
/// Initialisation happens once; <see cref="Status"/> says what happened, in words for Diagnostics.
/// </summary>
public static class NativeFfmpeg
{
    private static readonly object Gate = new();
    private static bool _tried;

    public static bool IsAvailable { get; private set; }
    /// <summary>"FFmpeg n9.1 from D:\…" or why native decoding is unavailable.</summary>
    public static string Status { get; private set; } = "not initialised";
    public static string? Directory { get; private set; }

    /// <summary>Required library majors (from the bindings). The DLLs in the folder must match exactly.</summary>
    public static IReadOnlyDictionary<string, int> ExpectedLibraries => ffmpeg.LibraryVersionMap;

    public static bool TryInitialize()
    {
        lock (Gate)
        {
            if (_tried) return IsAvailable;
            _tried = true;
            foreach (var dir in CandidateDirectories())
            {
                if (!System.IO.Directory.Exists(dir) || !HasAvcodec(dir)) continue;
                try
                {
                    ffmpeg.RootPath = dir;
                    string version = ffmpeg.av_version_info();
                    int avcodecMajor = (int)(ffmpeg.avcodec_version() >> 16);
                    if (avcodecMajor != ffmpeg.LibraryVersionMap["avcodec"])
                    {
                        Status = $"FFmpeg in {dir} has avcodec {avcodecMajor}, the bindings need {ffmpeg.LibraryVersionMap["avcodec"]}";
                        continue;
                    }
                    ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
                    Directory = dir;
                    IsAvailable = true;
                    Status = $"FFmpeg {version} from {dir}";
                    return true;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or NotSupportedException or BadImageFormatException)
                {
                    Status = $"could not load FFmpeg libraries from {dir}: {ex.Message}";
                }
            }
            if (!IsAvailable && Status == "not initialised")
                Status = $"no FFmpeg shared libraries (avcodec-{ffmpeg.LibraryVersionMap["avcodec"]}) found; run build/get-ffmpeg.ps1 or set BADCUT_FFMPEG_DIR";
            return IsAvailable;
        }
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        var env = Environment.GetEnvironmentVariable("BADCUT_FFMPEG_DIR");
        if (!string.IsNullOrEmpty(env)) yield return env;
        yield return Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        yield return AppContext.BaseDirectory;
        if (Media.FfmpegTools.FindDevFolder() is string dev) yield return dev;   // same build the CLI tools use
    }

    private static bool HasAvcodec(string dir)
    {
        int major = ffmpeg.LibraryVersionMap["avcodec"];
        return File.Exists(Path.Combine(dir, $"avcodec-{major}.dll"))                 // Windows
            || File.Exists(Path.Combine(dir, $"libavcodec.so.{major}"))               // Linux
            || File.Exists(Path.Combine(dir, $"libavcodec.{major}.dylib"));           // macOS
    }

    internal static void ThrowIfError(int ret, string what)
    {
        if (ret >= 0) return;
        throw new NativeDecodeException($"{what}: {ErrorText(ret)}");
    }

    internal static unsafe string ErrorText(int ret)
    {
        const int size = 256;
        byte* buf = stackalloc byte[size];
        ffmpeg.av_strerror(ret, buf, size);
        return System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)buf) ?? $"error {ret}";
    }
}

public sealed class NativeDecodeException(string message) : Exception(message);
