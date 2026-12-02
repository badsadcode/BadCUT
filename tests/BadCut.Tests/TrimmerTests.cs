using System.Security.Cryptography;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Decode;
using BadCut.Gpu;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>The Trimmer: its scratch project, the mark rules, and placing just the marked part.</summary>
[Collection("media")]
public class TrimmerTests(MediaFixture fx)
{
    [Fact]
    public void Selection_FollowsTheMarks_OrTheWholeFile()
    {
        long d = Sec(10);
        Assert.Equal(new TrimRange(0, d), Trimmer.Selection(null, null, d));
        Assert.Equal(new TrimRange(Sec(2), d), Trimmer.Selection(Sec(2), null, d));
        Assert.Equal(new TrimRange(0, Sec(3)), Trimmer.Selection(null, Sec(3), d));
        Assert.Equal(new TrimRange(Sec(2), Sec(5)), Trimmer.Selection(Sec(5), Sec(2), d));    // set the wrong way round
        Assert.Equal(new TrimRange(Sec(4), d), Trimmer.Selection(Sec(4), Sec(4), d));
        Assert.Equal(new TrimRange(Sec(9), d), Trimmer.Selection(Sec(9), Sec(30), d));       // never past the end
    }

    [Fact]
    public async Task ScratchProject_IsTheFileAlone_AtItsOwnSizeAndRate()
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.MultiTrack);
        var p = Trimmer.BuildProject(m, FrameRates.Fps60);
        Assert.Equal(m.Width / 2 * 2, p.Settings.Width);
        Assert.Equal(m.Height / 2 * 2, p.Settings.Height);
        Assert.Equal(m.FrameRate, p.Settings.FrameRate);
        var clips = p.ActiveSequence.AllClips.ToList();
        Assert.Single(p.ActiveSequence.VideoTracks);
        Assert.Equal(1 + m.AudioStreamCount, clips.Count);
        Assert.All(clips, c => { Assert.Equal(0, c.Start); Assert.Equal(0, c.SourceIn); });
        Assert.NotSame(m, p.Media[0]);                                                // the main project's asset is never shared
    }

    [Fact]
    public async Task ScratchProject_ForAudio_HasNoPicture()
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.Wav);
        var p = Trimmer.BuildProject(m, FrameRates.Fps30);
        Assert.Empty(p.ActiveSequence.VideoTracks);
        Assert.Single(p.ActiveSequence.AllClips);
        Assert.Equal(FrameRates.Fps30, p.Settings.FrameRate);
    }

    [Fact]
    public async Task PlacingARange_PutsOnlyThatPart_OnEveryStream()
    {
        if (fx.Tools == null) return;
        var p = Project.CreateDefault();
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.MultiTrack);
        p.Media.Add(m);
        var s = p.ActiveSequence;
        var clips = EditOps.PlaceMediaAllStreams(p, s, m, Sec(1), s.V1(), EditOps.AudioTracksFor(s, null, m),
            range: new TrimRange(Sec(0.5), Sec(1.75)));
        Assert.Equal(1 + m.AudioStreamCount, clips.Count);
        Assert.All(clips, c =>
        {
            Assert.Equal(Sec(1), c.Start);
            Assert.Equal(Sec(0.5), c.SourceIn);
            Assert.Equal(FrameRates.SnapToFrame(Sec(1.25), p.Settings.FrameRate), c.Duration);
        });
        Assert.Single(clips.Select(c => c.LinkGroup).Distinct());
    }

    [Fact]
    public async Task WhatTheTrimmerShows_IsWhatLandsOnTheTimeline()
    {
        if (fx.Tools == null) return;
        using var gpu = GpuDevice.TryCreate(out _);
        if (gpu == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.Cfr60);
        var trim = Trimmer.BuildProject(m, FrameRates.Fps60);
        var range = new TrimRange(Sec(1.5), Sec(3));

        var main = Project.CreateDefault();
        main.Settings.Width = trim.Settings.Width; main.Settings.Height = trim.Settings.Height;
        main.Settings.FrameRate = trim.Settings.FrameRate;
        main.Media.Add(m);
        EditOps.PlaceMediaAllStreams(main, main.ActiveSequence, m, Sec(4), main.ActiveSequence.V1(), [], range: range);

        using var comp = new Compositor(gpu);
        using var dec = VideoDecoder.Open(fx.Cfr60);
        int w = trim.Settings.Width, h = trim.Settings.Height;
        foreach (double offset in new[] { 0.0, 0.5, 1.2 })
        {
            var inTrimmer = comp.Render(trim, trim.ActiveSequence, range.In + Sec(offset), w, h, (_, st) => dec.GetFrameAt(st));
            string a = Convert.ToHexString(SHA1.HashData(inTrimmer.Bgra));
            var onTimeline = comp.Render(main, main.ActiveSequence, Sec(4) + Sec(offset), w, h, (_, st) => dec.GetFrameAt(st));
            Assert.Equal(a, Convert.ToHexString(SHA1.HashData(onTimeline.Bgra)));
        }
    }
}
