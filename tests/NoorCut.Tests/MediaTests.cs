using NoorCut.Core.Model;
using NoorCut.Core.Time;
using NoorCut.Media;

namespace NoorCut.Tests;

[Collection("media")]
public class MediaTests(MediaFixture fx)
{
    [Fact]
    public async Task Probe_Cfr60WithAudio()
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.Cfr60);
        Assert.Equal(MediaKind.Video, m.Kind);
        Assert.Equal("MP4", m.Container);
        Assert.Equal("h264", m.VideoCodec);
        Assert.Equal(FrameRates.Fps60, m.FrameRate);
        Assert.True(m.HasAudio);
        Assert.Equal("aac", m.AudioCodec);
        Assert.InRange(Flicks.ToSeconds(m.Duration), 5.9, 6.1);
        Assert.False(m.IsVariableFrameRate);
    }

    [Fact]
    public async Task Probe_Ntsc2997Mkv()
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.Ntsc);
        Assert.Equal(FrameRates.Fps29_97, m.FrameRate);
        Assert.Equal("MKV", m.Container);
        Assert.Equal("flac", m.AudioCodec);
        Assert.Equal(44100, m.SampleRate);
    }

    [Fact]
    public async Task Probe_DetectsVfr()
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.Vfr);
        Assert.True(m.IsVariableFrameRate, $"r/avg should differ for VFR; got {m.FrameRate}");
        Assert.False(m.HasAudio);
    }

    [Fact]
    public async Task Probe_AlphaProRes()
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.Alpha);
        Assert.True(m.HasAlpha);
        Assert.Equal("prores", m.VideoCodec);
        Assert.Equal("MOV", m.Container);
    }

    [Fact]
    public async Task Probe_StillAndWav()
    {
        if (fx.Tools == null) return;
        var img = await MediaProbe.ProbeAsync(fx.Tools, fx.Still);
        Assert.Equal(MediaKind.Image, img.Kind);
        Assert.Equal(1920, img.Width);
        var wav = await MediaProbe.ProbeAsync(fx.Tools, fx.Wav);
        Assert.Equal(MediaKind.Audio, wav.Kind);
        Assert.Equal(2, wav.AudioChannels);
        Assert.InRange(Flicks.ToSeconds(wav.Duration), 7.99, 8.01);
    }

    [Fact]
    public async Task Probe_CorruptFile_IsAFriendlyError()
    {
        if (fx.Tools == null) return;
        var ex = await Assert.ThrowsAsync<UnsupportedMediaException>(() => MediaProbe.ProbeAsync(fx.Tools, fx.Corrupt));
        Assert.Contains("corrupt.mp4", ex.Message);
    }

    [Fact]
    public async Task Thumbnail_And_Waveform_AreCached()
    {
        if (fx.Tools == null) return;
        var cache = new MediaCache(Path.Combine(fx.Dir, "cache"));
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.Cfr60);
        var thumb = await cache.GetThumbnailAsync(fx.Tools, m, Flicks.FromSeconds(1));
        Assert.True(File.Exists(thumb));
        var peaks = await cache.GetWaveformAsync(fx.Tools, m);
        Assert.NotNull(peaks);
        Assert.InRange(peaks!.Length, 590, 610);          // 100 peaks/s * 6 s
        Assert.True(peaks.Max() > 0.08);
        var again = await cache.GetWaveformAsync(fx.Tools, m);
        Assert.Equal(peaks, again);
        Assert.True(cache.SizeBytes() > 0);
        cache.Clear();
        Assert.Equal(0, cache.SizeBytes());
    }

    [Fact]
    public async Task EncoderDetection_FallsBackToSoftwareHonestly()
    {
        if (fx.Tools == null) return;
        var caps = await EncoderCapabilities.DetectAsync(fx.Tools);
        var (enc, why) = EncoderCapabilities.Choose(caps, VideoCodecFamily.H264, preferHardware: true);
        Assert.NotNull(enc);
        Assert.False(string.IsNullOrWhiteSpace(why));
        // In a GPU-less CI box the hardware encoders must be reported unavailable WITH a reason.
        foreach (var s in caps.Where(c => c.Encoder.IsHardware && !c.Available))
            Assert.False(string.IsNullOrWhiteSpace(s.Reason));
    }
}
