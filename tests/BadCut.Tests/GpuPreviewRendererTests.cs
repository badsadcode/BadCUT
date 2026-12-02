using System.Security.Cryptography;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Decode;
using BadCut.Gpu;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>Milestone 2 step 4: the preview's GPU renderer (render thread, latest-wins, fallbacks), without WPF.</summary>
[Collection("media")]
public class GpuPreviewRendererTests(MediaFixture fx)
{
    private GpuPreviewRenderer? Create() =>
        fx.Tools == null ? null : GpuPreviewRenderer.TryCreate(out _, cacheBudgetBytes: 256L * 1024 * 1024);

    private async Task<(Project P, Sequence S)> ProjectAsync(int w, int h, params string[] files)
    {
        var p = Project.CreateDefault("Preview test");
        p.Settings.Width = w; p.Settings.Height = h;
        foreach (var f in files) p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools!, f));
        return (p, p.ActiveSequence);
    }

    private static string Hash(byte[] b) => Convert.ToHexString(SHA1.HashData(b));

    [Fact]
    public async Task DrawsTheSamePixels_AsTheCompositorDirectly()
    {
        using var r = Create();
        if (r == null) return;
        var (p, s) = await ProjectAsync(640, 360, fx.Cfr60);
        EditOps.PlaceMedia(p, s, p.Media[0], 0, s.V1(), null);
        long t = Sec(1.5);
        var viaRenderer = await r.RenderAsync(p, s.Id, t, 640, 360);

        using var gpu = GpuDevice.TryCreate(out _)!;
        using var direct = new Compositor(gpu);
        using var dec = VideoDecoder.Open(fx.Cfr60);
        var expected = direct.Render(p, s, t, 640, 360, (_, st) => dec.GetFrameAt(st));
        Assert.NotNull(viaRenderer);
        Assert.Equal(Hash(expected.Bgra), Hash(viaRenderer!.Bgra));
    }

    [Fact]
    public async Task Scrubbing_LatestRequestWins_AndIsExact()
    {
        using var r = Create();
        if (r == null) return;
        var (p, s) = await ProjectAsync(640, 360, fx.Cfr60);
        EditOps.PlaceMedia(p, s, p.Media[0], 0, s.V1(), null);
        var times = Enumerable.Range(0, 40).Select(i => Sec(0.1 + i * 0.13)).ToList();    // a fast drag
        var tasks = times.Select(t => r.RenderAsync(p, s.Id, t, 640, 360)).ToList();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));

        int drawn = tasks.Count(t => t.Result != null);
        Assert.True(drawn < times.Count / 2, $"{drawn} of {times.Count} superseded requests were still drawn");
        var last = tasks[^1].Result;
        Assert.NotNull(last);                                                          // the newest position always arrives
        var settled = await r.RenderAsync(p, s.Id, times[^1], 640, 360);
        Assert.Equal(Hash(settled!.Bgra), Hash(last!.Bgra));
    }

    [Fact]
    public async Task Titles_AreReported_SoThePreviewCanFallBack()
    {
        using var r = Create();
        if (r == null) return;
        var (p, s) = await ProjectAsync(320, 180);
        EditOps.AddClip(s, s.V1(), new Clip { Kind = ClipKind.Title, Name = "Hi", Title = new TitleSettings { Text = "Hi" }, Duration = Sec(2) });
        var f = await r.RenderAsync(p, s.Id, Sec(1), 320, 180);
        Assert.Contains(f!.NotOnGpu, x => x.Contains("Hi"));
    }

    [Fact]
    public async Task Titles_WithATitleSource_DrawOnTheGpu()
    {
        using var r = Create();
        if (r == null) return;
        var cache = new BadCut.Export.TitleImageCache(fx.Tools!);
        r.TitleImages = cache.Get;
        var (p, s) = await ProjectAsync(320, 180);
        EditOps.AddClip(s, s.V1(), new Clip { Kind = ClipKind.Title, Name = "Hi", Title = new TitleSettings { Text = "Hi" }, Duration = Sec(2) });
        var f = await r.RenderAsync(p, s.Id, Sec(1), 320, 180);
        Assert.NotNull(f);
        Assert.Empty(f!.NotOnGpu);
        Assert.Contains(Enumerable.Range(0, 320 * 180), i => f.Bgra[i * 4] > 128);           // some white text was drawn
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public async Task UndecodableMedia_Fails_SoThePreviewCanFallBack()
    {
        using var r = Create();
        if (r == null) return;
        var (p, s) = await ProjectAsync(320, 180, fx.Cfr60);
        EditOps.PlaceMedia(p, s, p.Media[0], 0, s.V1(), null);
        p.Media[0].Path = Path.Combine(fx.Dir, "gone.mp4");                            // vanished after import
        await Assert.ThrowsAsync<NativeDecodeException>(() => r.RenderAsync(p, s.Id, Sec(1), 320, 180).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task StillImages_DecodeAndDraw()
    {
        using var r = Create();
        if (r == null) return;
        var (p, s) = await ProjectAsync(320, 180, fx.Still);                           // orange 1920×1080 PNG
        EditOps.PlaceMedia(p, s, p.Media[0], 0, s.V1(), null, Sec(2));
        var f = await r.RenderAsync(p, s.Id, Sec(1), 320, 180);
        int i = (90 * 320 + 160) * 4;
        Assert.InRange(f!.Bgra[i + 2], 240, 255);                                     // R
        Assert.InRange(f.Bgra[i + 1], 150, 175);                                      // G (orange = 255,165,0)
        Assert.InRange(f.Bgra[i], 0, 15);                                             // B
    }

    [Fact]
    public async Task Dispose_WhileBusy_DoesNotHang()
    {
        var r = Create();
        if (r == null) return;
        var (p, s) = await ProjectAsync(640, 360, fx.Cfr60, fx.Ntsc);
        EditOps.PlaceMedia(p, s, p.Media[0], 0, s.V1(), null);
        var pending = Enumerable.Range(0, 20).Select(i => r.RenderAsync(p, s.Id, Sec(i * 0.25), 640, 360)).ToList();
        await Task.Run(r.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
        await Task.WhenAll(pending.Select(t => t.ContinueWith(_ => { }))).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
