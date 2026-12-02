using System.Security.Cryptography;
using BadCut.Core.Time;
using BadCut.Decode;

namespace BadCut.Tests;

/// <summary>The frame cache's rules, without FFmpeg (synthetic frames).</summary>
public class FrameCacheTests
{
    private const long S = Flicks.PerSecond;

    private static DecodedFrame F(long time, long until, long from = long.MinValue + 1, int bytes = 100) => new()
    {
        Time = time, Pts = time, Width = 1, Height = 1, Bgra = new byte[bytes],
        ShownFrom = from == long.MinValue + 1 ? time : from, ShownUntil = until,
    };

    [Fact]
    public void FindsTheFrameOnScreen_ByTime()
    {
        var c = new FrameCache(10_000);
        c.Add("a", F(0, S, from: long.MinValue));        // first frame: also covers before-start
        c.Add("a", F(S, 2 * S));
        c.Add("a", F(3 * S, long.MaxValue));             // last frame
        Assert.Equal(0, c.TryGet("a", -5 * S)!.Time);
        Assert.Equal(0, c.TryGet("a", S - 1)!.Time);
        Assert.Equal(S, c.TryGet("a", S)!.Time);
        Assert.Null(c.TryGet("a", 2 * S));              // gap: frame [2s,3s) isn't cached
        Assert.Equal(3 * S, c.TryGet("a", 100 * S)!.Time);
        Assert.Null(c.TryGet("b", 0));                   // other file
    }

    [Fact]
    public void CoveredUntil_FollowsAContiguousRun()
    {
        var c = new FrameCache(10_000);
        c.Add("a", F(0, S)); c.Add("a", F(S, 2 * S)); c.Add("a", F(2 * S, 3 * S)); c.Add("a", F(4 * S, 5 * S));
        Assert.Equal(3 * S, c.CoveredUntil("a", S / 2));
        Assert.Null(c.CoveredUntil("a", 3 * S + 1));
    }

    [Fact]
    public void StaysWithinBudget_DroppingLeastRecentlyUsed()
    {
        var c = new FrameCache(350);                     // room for 3 frames of 100 bytes
        c.Add("a", F(0, S)); c.Add("a", F(S, 2 * S)); c.Add("a", F(2 * S, 3 * S));
        Assert.NotNull(c.TryGet("a", 0));                // touch frame 0: now the most recently used
        c.Add("a", F(3 * S, 4 * S));                     // evicts the least recently used: frame 1
        Assert.True(c.Bytes <= 350);
        Assert.NotNull(c.TryGet("a", 0));
        Assert.Null(c.TryGet("a", S));
        Assert.Equal(1, c.Evictions);
    }

    [Fact]
    public void ProtectedLookAhead_SurvivesEviction_EvenWhenNotRecentlyUsed()
    {
        var c = new FrameCache(350);
        c.Add("a", F(2 * S, 3 * S));                     // upcoming frame, decoded ahead, never looked at
        c.Protect("a", 2 * S, 4 * S);                    // the look-ahead window
        c.Add("a", F(0, S)); c.Add("a", F(S, 2 * S));
        Assert.NotNull(c.TryGet("a", 0)); Assert.NotNull(c.TryGet("a", S));    // just played: recently used
        c.Add("a", F(3 * S, 4 * S));                     // over budget
        Assert.True(c.Contains("a", 2 * S), "the protected upcoming frame must not be the one evicted");
        Assert.False(c.Contains("a", 0));                // the least recently used UNprotected frame went
        c.Unprotect("a");
    }
}

/// <summary>Milestone 2 step 2: workers, generations, look-ahead, and that it all survives abuse.</summary>
[Collection("media")]
public class FrameServerTests(MediaFixture fx)
{
    private static string Hash(DecodedFrame f) => Convert.ToHexString(SHA1.HashData(f.Bgra));

    private bool Ready() => fx.Tools != null && NativeFfmpeg.TryInitialize();

    private static List<DecodedFrame> All(string file)
    {
        using var d = VideoDecoder.Open(file);
        var all = new List<DecodedFrame>();
        while (d.ReadNext() is { } f) all.Add(f);
        return all;
    }

    [Fact]
    public async Task ServesExactFrames_AndRepeatsComeFromTheCache()
    {
        if (!Ready()) return;
        var reference = All(fx.Vfr);
        using var server = new FrameServer();
        var rng = new Random(3);
        for (int i = 0; i < 30; i++)
        {
            var want = reference[rng.Next(reference.Count)];
            var got = await server.GetFrameAsync(fx.Vfr, want.Time);
            Assert.Equal(Hash(want), Hash(got));
        }
        long decoded = server.Stats.Decoded;
        var again = await server.GetFrameAsync(fx.Vfr, reference[5].Time);
        var again2 = await server.GetFrameAsync(fx.Vfr, reference[5].Time);
        Assert.Same(again, again2);
        Assert.True(server.Stats.Decoded <= decoded + 1);
    }

    [Fact]
    public async Task Prefetch_DecodesTheWindowAhead_SoPlaybackIsAllCacheHits()
    {
        if (!Ready()) return;
        var reference = All(fx.Cfr60);
        using var server = new FrameServer();
        server.Prefetch(fx.Cfr60, S(1), S(2));
        await server.WhenIdleAsync(TimeSpan.FromSeconds(20));
        long decodedBefore = server.Stats.Decoded;
        foreach (var f in reference.Where(f => f.Time >= S(1) && f.Time < S(2)))
        {
            var hit = server.TryGetCached(fx.Cfr60, f.Time);                  // playback asks the cache, never waits
            Assert.NotNull(hit);
            Assert.Equal(Hash(f), Hash(hit!));
        }
        Assert.Equal(decodedBefore, server.Stats.Decoded);
        Assert.InRange(server.Stats.Prefetched, 60, 61);
    }

    [Fact]
    public async Task Prefetch_NeverFillsMoreThanHalfTheCache()
    {
        if (!Ready()) return;
        long frameBytes = 1280L * 720 * 4;
        using var server = new FrameServer(cacheBudgetBytes: frameBytes * 20);
        server.Prefetch(fx.Cfr60, 0, S(6));                                   // 360 frames wanted, room for 20
        await server.WhenIdleAsync(TimeSpan.FromSeconds(20));
        Assert.InRange(server.Stats.Prefetched, 10, 11);
        Assert.True(server.Cache.Bytes <= server.Cache.BudgetBytes);
    }

    [Fact]
    public async Task TwoStreamPlayback_UnderATightBudget_DecodesEachFrameOnce()
    {
        if (!Ready()) return;
        // A crossfade: two files play together, each with a look-ahead window, in a cache that holds only ~3 windows.
        // Regression: plain LRU evicted the UPCOMING frames (decoded ahead, not looked at yet) instead of the ones
        // just shown, so they were decoded again and again (seek + re-decode thrash: 9 CPU cores, dropped frames).
        string a = fx.Cfr60, b = Path.Combine(fx.Dir, "gameplay_60fps_copy.mp4");   // two full-size streams
        if (!File.Exists(b)) File.Copy(a, b);
        var fa = All(a); var fb = All(b);
        long frameBytes = 1280L * 720 * 4;
        using var server = new FrameServer(cacheBudgetBytes: frameBytes * 40);
        long ahead = S(0.25);                                                  // 15 frames at 60 fps
        int steps = 0;
        for (long t = 0; t < S(4); t += S(1.0 / 60), steps++)
        {
            server.Prefetch(a, t, t + ahead);
            server.Prefetch(b, t, t + ahead);
            await server.WhenIdleAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(server.TryGetCached(a, t));                        // shown frames are always ready
            Assert.NotNull(server.TryGetCached(b, t));
        }
        int distinctA = fa.Count(f => f.Time < S(4) + ahead), distinctB = fb.Count(f => f.Time < S(4) + ahead);
        long decodes = server.Stats.Prefetched + server.Stats.Decoded;
        Assert.True(decodes <= (distinctA + distinctB) * 1.1, $"{decodes} decodes for {distinctA + distinctB} distinct frames: frames are being re-decoded");
    }

    [Fact]
    public async Task ScrubStorm_NoDeadlock_StaleWorkCancelled_MemoryBounded_FinalFramesExact()
    {
        if (!Ready()) return;
        string[] files = [fx.Cfr60, fx.Ntsc, fx.Vfr, fx.Alpha, fx.TallGreen];
        var reference = files.ToDictionary(f => f, All);
        long budget = 64L * 1024 * 1024;
        long baseline = GC.GetTotalMemory(true);

        using var server = new FrameServer(budget, maxOpenDecoders: 2);
        var tasks = new System.Collections.Concurrent.ConcurrentBag<Task<DecodedFrame>>();
        var storm = Enumerable.Range(0, 4).Select(seed => Task.Run(() =>
        {
            var rng = new Random(seed);
            for (int i = 0; i < 300; i++)
            {
                if (rng.Next(5) == 0) server.NewGeneration();                // the user drags the playhead
                var file = files[rng.Next(files.Length)];
                var frames = reference[file];
                long t = frames[0].Time - S(0.2) + (long)(rng.NextDouble() * (frames[^1].Time - frames[0].Time + S(0.4)));
                if (rng.Next(10) == 0) server.Prefetch(file, t, t + S(0.5));
                tasks.Add(server.GetFrameAsync(file, t));
            }
        })).ToArray();
        await Task.WhenAll(storm).WaitAsync(TimeSpan.FromSeconds(30));

        // Mouse released: the final positions must come back exact.
        server.NewGeneration();
        foreach (var file in files)
        {
            var want = reference[file][reference[file].Count / 3];
            var got = await server.GetFrameAsync(file, want.Time).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(Hash(want), Hash(got));
        }

        // Every request finished: answered or cancelled, never faulted, never stuck.
        var all = tasks.ToArray();
        await Task.WhenAll(all.Select(t => t.ContinueWith(_ => { }))).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.DoesNotContain(all, t => t.IsFaulted);
        Assert.True(server.Stats.Cancelled > 0, "a scrub storm should cancel stale requests");
        Assert.Contains(all, t => t.IsCompletedSuccessfully);

        // Bounded: the cache respects its budget, and the process didn't grow by much more than it.
        Assert.True(server.Cache.Bytes <= budget);
        await server.WhenIdleAsync(TimeSpan.FromSeconds(30));
        Assert.True(server.Stats.OpenDecoders <= 2 + 4, $"{server.Stats.OpenDecoders} decoders open");
        GC.Collect(); GC.WaitForPendingFinalizers();
        long grown = GC.GetTotalMemory(true) - baseline;
        long referenceBytes = reference.Values.Sum(l => l.Sum(f => f.SizeBytes));
        Assert.True(grown < referenceBytes + budget + 64L * 1024 * 1024, $"managed memory grew {grown / 1048576} MB");
    }

    [Fact]
    public async Task Dispose_WhileBusy_CancelsWhatsLeft_AndDoesNotHang()
    {
        if (!Ready()) return;
        var server = new FrameServer();
        var pending = Enumerable.Range(0, 200).Select(i => server.GetFrameAsync(fx.Cfr60, S(i * 0.03 % 6))).ToArray();
        server.Prefetch(fx.Ntsc, 0, S(5));
        await Task.Run(server.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
        await Task.WhenAll(pending.Select(t => t.ContinueWith(_ => { }))).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(pending, t => t.IsFaulted);
    }

    [Fact]
    public async Task MissingFile_FailsTheRequest_InsteadOfHanging()
    {
        if (!Ready()) return;
        using var server = new FrameServer();
        var task = server.GetFrameAsync(Path.Combine(fx.Dir, "nope.mp4"), 0);
        await Assert.ThrowsAsync<NativeDecodeException>(() => task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private static long S(double seconds) => Flicks.FromSeconds(seconds);
}
