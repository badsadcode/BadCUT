using System.Globalization;
using System.Text.Json;
using BadCut.Core.Model;
using BadCut.Core.Time;

namespace BadCut.Media;

public sealed class UnsupportedMediaException(string message) : Exception(message);

/// <summary>
/// Reads container/stream metadata with ffprobe and turns it into a <see cref="MediaAsset"/>.
/// Distinguishes the container (mp4/mkv/...) from codecs (h264/hevc/...), detects VFR, alpha,
/// HDR transfer functions and phone rotation metadata.
/// </summary>
public static class MediaProbe
{
    private static readonly HashSet<string> ImageFormats = ["image2", "png_pipe", "jpeg_pipe", "tiff_pipe", "webp_pipe", "bmp_pipe", "exr_pipe", "gif", "jpegls_pipe", "qoi_pipe"];
    private static readonly HashSet<string> ImageExtensions = [".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".webp", ".exr", ".tga"];

    public static async Task<MediaAsset> ProbeAsync(FfmpegTools tools, string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Media file not found.", path);
        var r = await tools.RunFfprobeAsync(["-v", "error", "-hide_banner", "-show_format", "-show_streams", "-of", "json", path], ct).ConfigureAwait(false);
        if (r.ExitCode != 0 || string.IsNullOrWhiteSpace(r.StdOut))
            throw new UnsupportedMediaException($"FFmpeg could not read '{Path.GetFileName(path)}': {FirstLine(r.StdErr)}");
        return Parse(r.StdOut, path);
    }

    public static MediaAsset Parse(string json, string path)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var fmt = root.TryGetProperty("format", out var f) ? f : default;
        string formatName = Str(fmt, "format_name") ?? "";
        var asset = new MediaAsset
        {
            Name = Path.GetFileName(path),
            Path = Path.GetFullPath(path),
            FileSize = new FileInfo(path).Length,
            Container = DescribeContainer(formatName, path),
        };

        JsonElement? video = null, audio = null;
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                string type = Str(s, "codec_type") ?? "";
                bool attachedPic = s.TryGetProperty("disposition", out var disp) && disp.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1;
                if (type == "video" && video == null && !attachedPic) video = s;
                else if (type == "audio")
                {
                    audio ??= s;
                    // Order matches FFmpeg's a:N specifier, which clips use to pick their stream.
                    asset.AudioStreams.Add(new AudioStreamInfo
                    {
                        Codec = Str(s, "codec_name"),
                        Channels = Int(s, "channels") ?? 2,
                        SampleRate = int.TryParse(Str(s, "sample_rate"), out var ssr) ? ssr : 48000,
                        Title = StreamTitle(s),
                    });
                }
            }
        }
        if (video == null && audio == null)
            throw new UnsupportedMediaException($"'{asset.Name}' has no video or audio streams BadCUT can use.");

        bool isImage = video != null && audio == null &&
                       (ImageFormats.Contains(formatName) || ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())) &&
                       (Dbl(fmt, "duration") is null or < 0.05 || ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()));

        if (video is JsonElement v)
        {
            asset.HasVideo = true;
            asset.VideoCodec = Str(v, "codec_name");
            asset.VideoProfile = Str(v, "profile");
            asset.Width = Int(v, "width") ?? 0;
            asset.Height = Int(v, "height") ?? 0;
            asset.PixelFormat = Str(v, "pix_fmt");
            asset.HasAlpha = asset.PixelFormat != null && (asset.PixelFormat.Contains("yuva") || asset.PixelFormat.Contains("rgba") || asset.PixelFormat.Contains("bgra") || asset.PixelFormat.Contains("argb") || asset.PixelFormat.StartsWith("gbrap") || asset.PixelFormat.StartsWith("ya"));
            asset.ColorPrimaries = Str(v, "color_primaries");
            asset.ColorTransfer = Str(v, "color_transfer");
            asset.ColorSpace = Str(v, "color_space");
            asset.ColorRange = Str(v, "color_range");
            asset.Rotation = ReadRotation(v);
            Rational.TryParse(Str(v, "r_frame_rate"), out var rRate);
            Rational.TryParse(Str(v, "avg_frame_rate"), out var avgRate);
            var rate = !avgRate.IsZero ? avgRate : rRate;
            if (rate.IsZero || rate.ToDouble() > 1000) rate = new Rational(30, 1);
            // Snap 59.94-ish averages from phones to the canonical rational.
            asset.FrameRate = FrameRates.FromApproximate(rate.ToDouble()) is var snapped && Math.Abs(snapped.ToDouble() - rate.ToDouble()) < 0.01 ? snapped : rate;
            asset.IsVariableFrameRate = !rRate.IsZero && !avgRate.IsZero && Math.Abs(rRate.ToDouble() - avgRate.ToDouble()) > 0.01;
            if (asset.Rotation is 90 or 270) (asset.Width, asset.Height) = (asset.Height, asset.Width);
        }
        if (audio is JsonElement a)
        {
            asset.HasAudio = true;
            asset.AudioCodec = Str(a, "codec_name");
            asset.AudioChannels = Int(a, "channels") ?? 2;
            asset.SampleRate = int.TryParse(Str(a, "sample_rate"), out var sr) ? sr : 48000;
        }

        asset.Kind = isImage ? MediaKind.Image : asset.HasVideo ? MediaKind.Video : MediaKind.Audio;
        asset.Bin = asset.Kind switch { MediaKind.Image => "Images", MediaKind.Audio => "Audio", _ => "Footage" };
        if (!isImage)
        {
            double? dur = Dbl(fmt, "duration") ?? (video is JsonElement vv ? Dbl(vv, "duration") : null) ?? (audio is JsonElement aa ? Dbl(aa, "duration") : null);
            if (dur is not > 0) throw new UnsupportedMediaException($"'{asset.Name}' has no readable duration (corrupt or still being recorded?).");
            asset.Duration = Flicks.FromSeconds(dur.Value);
        }
        return asset;
    }

    /// <summary>The stream's title tag, ignoring muxer boilerplate like MP4's "SoundHandler".</summary>
    private static string? StreamTitle(JsonElement s)
    {
        if (!s.TryGetProperty("tags", out var tags)) return null;
        foreach (var key in new[] { "title", "handler_name" })
        {
            string? t = Str(tags, key)?.Trim();
            if (!string.IsNullOrEmpty(t) && t is not ("SoundHandler" or "Sound Media Handler" or "Core Media Audio" or "Apple Sound Media Handler"))
                return t;
        }
        return null;
    }

    private static int ReadRotation(JsonElement v)
    {
        if (v.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var rot) && int.TryParse(rot.GetString(), out var r))
            return ((r % 360) + 360) % 360;
        if (v.TryGetProperty("side_data_list", out var sdl))
            foreach (var sd in sdl.EnumerateArray())
                if (sd.TryGetProperty("rotation", out var rr) && rr.TryGetDouble(out var d))
                    return (((int)Math.Round(-d) % 360) + 360) % 360;
        return 0;
    }

    private static string DescribeContainer(string formatName, string path)
    {
        string ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        if (formatName.Contains("mp4") || formatName.Contains("mov")) return ext is "MOV" ? "MOV" : ext is "M4A" ? "M4A" : "MP4";
        if (formatName.Contains("matroska")) return ext == "WEBM" ? "WebM" : "MKV";
        return string.IsNullOrEmpty(ext) ? formatName : ext;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;

    private static double? Dbl(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return null;
        if (p.ValueKind == JsonValueKind.Number) return p.GetDouble();
        return double.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    public static string FirstLine(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "unknown error";
}
