using System.Buffers.Binary;
using BadCut.Media;

namespace BadCut.Tests;

/// <summary>
/// Generates representative real media with FFmpeg once per test run: CFR 60 fps with audio, 29.97 fps MKV,
/// a variable-frame-rate "phone" clip, a 4:4:4:4 ProRes clip with alpha, a PNG still, a WAV, a corrupt file,
/// and a sync clip (white flash + 1 kHz beep at exactly 2.000 s).
/// Integration tests are skipped (early return) when FFmpeg is absent, unless BADCUT_REQUIRE_FFMPEG=1.
/// </summary>
public sealed class MediaFixture : IDisposable
{
    public FfmpegTools? Tools { get; }
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "badcut-media-" + Guid.NewGuid().ToString("N")[..8], "Mëdia 🎞");
    public string Cfr60 => Path.Combine(Dir, "gameplay_60fps.mp4");
    public string Ntsc => Path.Combine(Dir, "camera_29.97.mkv");
    public string Vfr => Path.Combine(Dir, "phone_vfr.mp4");
    public string Alpha => Path.Combine(Dir, "overlay_alpha.mov");
    public string Still => Path.Combine(Dir, "still.png");
    public string Wav => Path.Combine(Dir, "music.wav");
    public string Corrupt => Path.Combine(Dir, "corrupt.mp4");
    public string Sync => Path.Combine(Dir, "sync_flash_beep.mp4");
    public string Red => Path.Combine(Dir, "red.mp4");
    public string Blue => Path.Combine(Dir, "blue.mp4");
    /// <summary>OBS-style recording: video + 3 audio streams (220 Hz ×0.125, 440 Hz ×0.25, 880 Hz ×0.5 titled "Mic").</summary>
    public string MultiTrack => Path.Combine(Dir, "obs_multitrack.mp4");
    /// <summary>Vertical 180×320 solid green.</summary>
    public string TallGreen => Path.Combine(Dir, "tall_green.mp4");
    /// <summary>Horizontal 320×180: left half red, right half blue.</summary>
    public string WideRedBlue => Path.Combine(Dir, "wide_red_blue.mp4");
    /// <summary>
    /// "Peaky" stereo WAV, 6 s: a quiet 440 Hz tone (×0.1, about −20.7 LUFS) with 2 ms clicks (+0.5) every 0.5 s
    /// starting at 0.25 s, so true peak is ≈ −4.4 dBTP. Reaching −14 LUFS needs ≈3 dB of peak limiting.
    /// </summary>
    public string PeakyWav => Path.Combine(Dir, "peaky.wav");
    public static readonly double[] MultiTrackFreqs = [220, 440, 880];
    public static readonly double[] MultiTrackPeaks = [0.125, 0.25, 0.5];

    public MediaFixture()
    {
        Core.Model.TitleRasterizer.Current ??= new Text.WpfTitleRasterizer();    // as the app does: titles drawn by the shared renderer
        Tools = FfmpegTools.TryLocate();
        if (Tools == null)
        {
            if (Environment.GetEnvironmentVariable("BADCUT_REQUIRE_FFMPEG") == "1")
                throw new InvalidOperationException("BADCUT_REQUIRE_FFMPEG=1 but FFmpeg was not found.");
            return;
        }
        Directory.CreateDirectory(Dir);
        Gen("-f lavfi -i testsrc2=s=1280x720:r=60:d=6 -f lavfi -i sine=f=330:d=6:sample_rate=48000 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 120 -c:a aac -shortest", Cfr60);
        Gen("-f lavfi -i testsrc=s=640x360:r=30000/1001:d=5 -f lavfi -i sine=f=550:d=5:sample_rate=44100 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a flac -shortest", Ntsc);
        Gen("-f lavfi -i testsrc2=s=480x854:r=60:d=4 -vf \"select='lt(n\\,60)+not(mod(n\\,3))'\" -fps_mode vfr -c:v libx264 -preset ultrafast -pix_fmt yuv420p", Vfr);
        Gen("-f lavfi -i \"color=c=green@0.5:s=320x240:r=30:d=2,format=yuva444p10le\" -c:v prores_ks -profile:v 4444 -pix_fmt yuva444p10le", Alpha);
        Gen("-f lavfi -i color=c=orange:s=1920x1080 -frames:v 1", Still);
        Gen("-f lavfi -i sine=f=220:d=8:sample_rate=48000 -ac 2 -c:a pcm_s16le", Wav);
        Gen("-f lavfi -i color=c=red:s=320x180:r=30:d=3 -f lavfi -i sine=f=200:d=3 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac -shortest", Red);
        Gen("-f lavfi -i color=c=blue:s=320x180:r=30:d=3 -f lavfi -i sine=f=300:d=3 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac -shortest", Blue);
        Gen("-f lavfi -i testsrc2=s=320x180:r=60:d=3 " +
            "-f lavfi -i sine=f=220:d=3:sample_rate=48000 -f lavfi -i sine=f=440:d=3:sample_rate=48000,volume=2 -f lavfi -i sine=f=880:d=3:sample_rate=48000,volume=4 " +
            "-map 0:v -map 1:a -map 2:a -map 3:a -metadata:s:a:2 handler_name=Mic " +
            "-c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac -b:a 192k -shortest", MultiTrack);
        Gen("-f lavfi -i color=c=0x00C000:s=180x320:r=30:d=2 -c:v libx264 -preset ultrafast -pix_fmt yuv420p", TallGreen);
        Gen("-f lavfi -i color=c=red:s=160x180:r=30:d=2 -f lavfi -i color=c=blue:s=160x180:r=30:d=2 -filter_complex hstack " +
            "-c:v libx264 -preset ultrafast -pix_fmt yuv420p", WideRedBlue);
        Gen("-f lavfi -i \"aevalsrc=exprs='0.1*sin(2*PI*440*t)+if(lt(mod(t+0.25\\,0.5)\\,0.002)\\,0.5\\,0)':s=48000:d=6\" -ac 2 -c:a pcm_s16le", PeakyWav);
        // Sync clip: black video with a white frame at 2.000 s, silence with a 1 kHz beep starting at 2.000 s.
        Gen("-f lavfi -i \"color=c=black:s=320x180:r=60:d=4,drawbox=c=white:t=fill:enable='between(t,2,2.016)'\" " +
            "-f lavfi -i \"sine=f=1000:sample_rate=48000:d=4,volume='if(between(t,2,2.1),1,0)':eval=frame\" " +
            "-c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 30 -c:a pcm_s16le -shortest", Sync.Replace(".mp4", ".mov"));
        File.Move(Sync.Replace(".mp4", ".mov"), Sync);
        File.WriteAllBytes(Corrupt, [0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 1, 2, 3, 4, 5, 6, 7, 8, 9]);
    }

    private void Gen(string args, string output)
    {
        var argList = SplitArgs(args).Prepend("-y").Prepend("error").Prepend("-v").Append(output).ToArray();
        var r = FfmpegTools.RunAsync(Tools!.FfmpegPath, argList, false, CancellationToken.None).GetAwaiter().GetResult();
        if (r.ExitCode != 0) throw new InvalidOperationException($"Could not generate {Path.GetFileName(output)}: {r.StdErr}");
    }

    private static IEnumerable<string> SplitArgs(string s)
    {
        var cur = new System.Text.StringBuilder();
        bool q = false;
        foreach (char ch in s)
        {
            if (ch == '"') { q = !q; continue; }
            if (ch == ' ' && !q) { if (cur.Length > 0) { yield return cur.ToString(); cur.Clear(); } continue; }
            cur.Append(ch);
        }
        if (cur.Length > 0) yield return cur.ToString();
    }

    /// <summary>Average luma per frame (tiny 16x9 gray decode).</summary>
    public double[] FrameLuma(string file)
    {
        var r = Tools!.RunFfmpegAsync(["-v", "error", "-i", file, "-vf", "scale=16:9,format=gray", "-f", "rawvideo", "pipe:1"], default, binaryStdout: true).GetAwaiter().GetResult();
        var b = r.StdOutBytes!;
        int n = b.Length / 144;
        var res = new double[n];
        for (int i = 0; i < n; i++) { double s = 0; for (int j = 0; j < 144; j++) s += b[i * 144 + j]; res[i] = s / 144; }
        return res;
    }

    // Colour readers convert with swscale's precise flags: its default fast path is off by 2–4 levels on saturated
    // colours, which once made a correct export look darker than it was (2026-12-02).

    /// <summary>Average RGB of one frame at time t.</summary>
    public (double R, double G, double B) FrameColor(string file, double t)
    {
        var r = Tools!.RunFfmpegAsync(["-v", "error", "-ss", t.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-vf", "scale=8:8:flags=bicubic+accurate_rnd+full_chroma_int,format=rgb24", "-f", "rawvideo", "pipe:1"], default, binaryStdout: true).GetAwaiter().GetResult();
        var b = r.StdOutBytes!;
        double R = 0, G = 0, B = 0;
        for (int i = 0; i < 64; i++) { R += b[i * 3]; G += b[i * 3 + 1]; B += b[i * 3 + 2]; }
        return (R / 64, G / 64, B / 64);
    }

    /// <summary>Average RGB of a rectangle (fractions of the frame: x0,y0,x1,y1 in 0..1) of the frame at time t.</summary>
    public (double R, double G, double B) RegionColor(string file, double t, double x0, double y0, double x1, double y1)
    {
        var size = Tools!.RunFfprobeAsync(["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", file], default).GetAwaiter().GetResult();
        var wh = size.StdOut.Trim().Split(',');
        int w = int.Parse(wh[0]), h = int.Parse(wh[1]);
        var r = Tools!.RunFfmpegAsync(["-v", "error", "-ss", t.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-sws_flags", "bicubic+accurate_rnd+full_chroma_int", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], default, binaryStdout: true).GetAwaiter().GetResult();
        var b = r.StdOutBytes!;
        double R = 0, G = 0, B = 0; int n = 0;
        for (int y = (int)(y0 * h); y < (int)(y1 * h); y++)
            for (int x = (int)(x0 * w); x < (int)(x1 * w); x++)
            {
                int i = (y * w + x) * 3;
                R += b[i]; G += b[i + 1]; B += b[i + 2]; n++;
            }
        return (R / n, G / n, B / n);
    }

    /// <summary>Mono 48 kHz samples of the audio track.</summary>
    public float[] Audio(string file)
    {
        var r = Tools!.RunFfmpegAsync(["-v", "error", "-i", file, "-vn", "-ac", "1", "-ar", "48000", "-f", "s16le", "pipe:1"], default, binaryStdout: true).GetAwaiter().GetResult();
        var b = r.StdOutBytes!;
        var s = new float[b.Length / 2];
        for (int i = 0; i < s.Length; i++) s[i] = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(i * 2)) / 32768f;
        return s;
    }

    /// <summary>Dominant frequency of a pure tone, from zero crossings over [from, to) seconds.</summary>
    public static double ToneFrequency(float[] s, double from, double to, int rate = 48000)
    {
        int a = (int)(from * rate), b = Math.Min(s.Length, (int)(to * rate)), crossings = 0;
        for (int i = a + 1; i < b; i++) if ((s[i - 1] < 0) != (s[i] < 0)) crossings++;
        return crossings / 2.0 / ((b - a) / (double)rate);
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(Dir)!, true); } catch { }
    }
}

[CollectionDefinition("media")]
public class MediaCollection : ICollectionFixture<MediaFixture> { }
