using NoorCut.Core.Model;
using NoorCut.Core.Time;

namespace NoorCut.Tests;

internal static class TestUtil
{
    public static long Sec(double s) => Flicks.FromSeconds(s);

    public static (Project P, Sequence Seq, MediaAsset Media) ProjectWithMedia(double mediaSeconds = 20, bool audio = true)
    {
        var p = Project.CreateDefault("Test");
        var m = new MediaAsset { Name = "clip.mp4", Path = "/nonexistent/clip.mp4", Kind = MediaKind.Video, HasVideo = true, HasAudio = audio, Duration = Sec(mediaSeconds), Width = 1920, Height = 1080, FrameRate = FrameRates.Fps60 };
        p.Media.Add(m);
        return (p, p.ActiveSequence, m);
    }

    public static Track V1(this Sequence s) => s.Tracks.Where(t => t.Kind == TrackKind.Video).Last();
    public static Track A1(this Sequence s) => s.Tracks.First(t => t.Kind == TrackKind.Audio);
}
