using BadCut.Media;

namespace BadCut.Export;

public enum ContainerFormat { Mp4, Mov, Mkv, WebM, PngSequence, Wav, Flac, Mp3 }
public enum RateControl { Quality, Bitrate, TargetSize }
public enum AudioCodec { Aac, Opus, Pcm, Flac, Mp3, None }

/// <summary>An export configuration. Presets are just named instances; users can save their own (JSON).</summary>
public sealed class ExportProfile
{
    public string Name { get; set; } = "Custom";
    public ContainerFormat Container { get; set; } = ContainerFormat.Mp4;
    public VideoCodecFamily VideoCodec { get; set; } = VideoCodecFamily.H264;
    public bool PreferHardware { get; set; } = true;
    /// <summary>0 = project resolution.</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>Null = project frame rate. Stored like "60000/1001".</summary>
    public string? FrameRate { get; set; }
    public RateControl RateControl { get; set; } = RateControl.Quality;
    /// <summary>CRF/CQ-style 0..51 (lower = better). Mapped per encoder.</summary>
    public int Quality { get; set; } = 20;
    public int VideoBitrateKbps { get; set; } = 12000;
    public double TargetSizeMB { get; set; } = 10;
    public string Preset { get; set; } = "medium";
    /// <summary>Keyframe interval in seconds.</summary>
    public double KeyframeIntervalSeconds { get; set; } = 2;
    public string PixelFormat { get; set; } = "yuv420p";
    public AudioCodec AudioCodec { get; set; } = AudioCodec.Aac;
    public int AudioBitrateKbps { get; set; } = 192;
    public int AudioChannels { get; set; } = 2;
    public int SampleRate { get; set; } = 48000;
    /// <summary>When set, the mix is measured (BS.1770) and gained to this integrated loudness before encoding.</summary>
    public double? NormalizeLufs { get; set; }
    /// <summary>Normalization never raises the true peak above this (dBTP).</summary>
    public double TruePeakCeiling { get; set; } = -1.0;
    /// <summary>
    /// When the target needs more gain than the peaks allow, limit the peaks (at the ceiling) instead of stopping
    /// short, by at most <see cref="MaxLimitingDb"/>. Off = never touch dynamics (the pre-limiter behaviour).
    /// </summary>
    public bool LimitPeaks { get; set; }
    /// <summary>Most peak reduction the limiter may apply; beyond this, normalization stops short and says so.</summary>
    public double MaxLimitingDb { get; set; } = 6.0;

    public bool HasVideo => Container is not (ContainerFormat.Wav or ContainerFormat.Flac or ContainerFormat.Mp3);
    public bool HasAudio => AudioCodec != AudioCodec.None && Container != ContainerFormat.PngSequence;

    public string Extension => Container switch
    {
        ContainerFormat.Mp4 => ".mp4",
        ContainerFormat.Mov => ".mov",
        ContainerFormat.Mkv => ".mkv",
        ContainerFormat.WebM => ".webm",
        ContainerFormat.PngSequence => ".png",
        ContainerFormat.Wav => ".wav",
        ContainerFormat.Flac => ".flac",
        ContainerFormat.Mp3 => ".mp3",
        _ => ".mp4",
    };

    public ExportProfile Clone() => (ExportProfile)MemberwiseClone();

    /// <summary>Which codecs make sense in which container — the UI only offers these.</summary>
    public static IReadOnlyList<VideoCodecFamily> CompatibleVideoCodecs(ContainerFormat c) => c switch
    {
        ContainerFormat.Mp4 => [VideoCodecFamily.H264, VideoCodecFamily.Hevc, VideoCodecFamily.Av1],
        ContainerFormat.Mov => [VideoCodecFamily.ProRes, VideoCodecFamily.Dnxhr, VideoCodecFamily.H264, VideoCodecFamily.Hevc],
        ContainerFormat.Mkv => [VideoCodecFamily.Ffv1, VideoCodecFamily.H264, VideoCodecFamily.Hevc, VideoCodecFamily.Av1],
        ContainerFormat.WebM => [VideoCodecFamily.Vp9, VideoCodecFamily.Av1],
        ContainerFormat.PngSequence => [VideoCodecFamily.Png],
        _ => [],
    };

    public static IReadOnlyList<AudioCodec> CompatibleAudioCodecs(ContainerFormat c) => c switch
    {
        ContainerFormat.Mp4 => [AudioCodec.Aac, AudioCodec.None],
        ContainerFormat.Mov => [AudioCodec.Pcm, AudioCodec.Aac, AudioCodec.None],
        ContainerFormat.Mkv => [AudioCodec.Flac, AudioCodec.Pcm, AudioCodec.Aac, AudioCodec.Opus, AudioCodec.None],
        ContainerFormat.WebM => [AudioCodec.Opus, AudioCodec.None],
        ContainerFormat.Wav => [AudioCodec.Pcm],
        ContainerFormat.Flac => [AudioCodec.Flac],
        ContainerFormat.Mp3 => [AudioCodec.Mp3],
        _ => [AudioCodec.None],
    };
}

public static class ExportPresets
{
    public static IReadOnlyList<ExportProfile> All { get; } =
    [
        new() { Name = "YouTube 1080p", Width = 1920, Height = 1080, Quality = 19, Preset = "slow", AudioBitrateKbps = 256 },
        new() { Name = "YouTube 4K", Width = 3840, Height = 2160, VideoCodec = VideoCodecFamily.Hevc, Quality = 20, AudioBitrateKbps = 320 },
        new() { Name = "Game trailer 1080p60", Width = 1920, Height = 1080, FrameRate = "60", Quality = 17, Preset = "slow", AudioBitrateKbps = 320 },
        new() { Name = "Vertical 1080×1920", Width = 1080, Height = 1920, Quality = 20 },
        new() { Name = "Discord (10 MB)", Width = 1280, Height = 720, FrameRate = "30", RateControl = RateControl.TargetSize, TargetSizeMB = 9.5, AudioBitrateKbps = 96, PreferHardware = false, Preset = "medium" },
        new() { Name = "Archival lossless (FFV1/MKV)", Container = ContainerFormat.Mkv, VideoCodec = VideoCodecFamily.Ffv1, PixelFormat = "yuv422p10le", AudioCodec = AudioCodec.Flac, PreferHardware = false },
        new() { Name = "ProRes 422 HQ (MOV)", Container = ContainerFormat.Mov, VideoCodec = VideoCodecFamily.ProRes, PixelFormat = "yuv422p10le", AudioCodec = AudioCodec.Pcm, PreferHardware = false },
        new() { Name = "ProRes 4444 + alpha (MOV)", Container = ContainerFormat.Mov, VideoCodec = VideoCodecFamily.ProRes, PixelFormat = "yuva444p10le", AudioCodec = AudioCodec.Pcm, PreferHardware = false },
        new() { Name = "WebM VP9", Container = ContainerFormat.WebM, VideoCodec = VideoCodecFamily.Vp9, Quality = 31, AudioCodec = AudioCodec.Opus, PreferHardware = false },
        new() { Name = "PNG image sequence", Container = ContainerFormat.PngSequence, VideoCodec = VideoCodecFamily.Png, PixelFormat = "rgba", AudioCodec = AudioCodec.None, PreferHardware = false },
        new() { Name = "Audio only — WAV", Container = ContainerFormat.Wav, AudioCodec = AudioCodec.Pcm },
        new() { Name = "Audio only — FLAC", Container = ContainerFormat.Flac, AudioCodec = AudioCodec.Flac },
        new() { Name = "Audio only — MP3", Container = ContainerFormat.Mp3, AudioCodec = AudioCodec.Mp3, AudioBitrateKbps = 256 },
        new() { Name = "Preview (fast, quarter res)", Width = 0, Height = 0, Quality = 28, Preset = "ultrafast", PreferHardware = false, AudioBitrateKbps = 128 },
    ];

    public static ExportProfile Get(string name) => All.First(p => p.Name == name).Clone();
}
