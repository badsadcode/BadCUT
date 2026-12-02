using NoorCut.Core.Model;
using NoorCut.Timeline;
using static NoorCut.Tests.TestUtil;

namespace NoorCut.Tests;

public class EditOpsTests
{
    [Fact]
    public void PlaceMedia_CreatesLinkedVideoAndAudio()
    {
        var (p, seq, m) = ProjectWithMedia();
        var clips = EditOps.PlaceMedia(p, seq, m, Sec(1), seq.V1(), seq.A1());
        Assert.Equal(2, clips.Count);
        Assert.NotNull(clips[0].LinkGroup);
        Assert.Equal(clips[0].LinkGroup, clips[1].LinkGroup);
        Assert.Equal(Sec(1), clips[0].Start);
        Assert.Equal(Sec(20), clips[0].Duration);
    }

    [Fact]
    public void Split_PreservesContentContinuity()
    {
        var (p, seq, m) = ProjectWithMedia();
        var clips = EditOps.PlaceMedia(p, seq, m, Sec(2), seq.V1(), seq.A1());
        var v = clips[0];
        v.SourceIn = Sec(3);
        clips[1].SourceIn = Sec(3);
        long sourceAtCutBefore = v.SourceTimeAt(Sec(7));

        var rights = EditOps.Split(seq, Sec(7), [v]);

        Assert.Equal(2, rights.Count);                         // linked audio split too
        var rv = rights.Single(r => seq.FindTrackOf(r)!.Kind == TrackKind.Video);
        Assert.Equal(Sec(7), v.End);
        Assert.Equal(Sec(7), rv.Start);
        Assert.Equal(sourceAtCutBefore, rv.SourceTimeAt(Sec(7)));
        Assert.Equal(Sec(22), rv.End);
        // Right halves share a new link group, distinct from the left halves.
        Assert.Equal(rights[0].LinkGroup, rights[1].LinkGroup);
        Assert.NotEqual(v.LinkGroup, rv.LinkGroup);
    }

    [Fact]
    public void Split_ReversedClip_KeepsSourceMapping()
    {
        var (p, seq, m) = ProjectWithMedia();
        var v = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        v.Reverse = true;
        long at3 = v.SourceTimeAt(Sec(3)), at15 = v.SourceTimeAt(Sec(15));
        var r = EditOps.Split(seq, Sec(10), [v]).Single();
        Assert.Equal(at3, v.SourceTimeAt(Sec(3)));
        Assert.Equal(at15, r.SourceTimeAt(Sec(15)));
    }

    [Fact]
    public void Split_ShiftsKeyframesOfRightHalf()
    {
        var (p, seq, m) = ProjectWithMedia();
        var v = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        var op = v.GetOrCreateParam(ParamIds.Opacity);
        op.SetKeyframe(0, 0);
        op.SetKeyframe(Sec(10), 100);
        double before = v.Param(ParamIds.Opacity, Sec(7));
        var r = EditOps.Split(seq, Sec(5), [v]).Single();
        Assert.Equal(before, r.Param(ParamIds.Opacity, Sec(7)), 6);
    }

    [Fact]
    public void TrimStart_CannotRevealBeforeSourceStart()
    {
        var (p, seq, m) = ProjectWithMedia();
        var v = EditOps.PlaceMedia(p, seq, m, Sec(5), seq.V1(), null)[0];
        v.SourceIn = Sec(1);
        EditOps.TrimStart(p, v, Sec(0));
        Assert.Equal(0, v.SourceIn);
        Assert.Equal(Sec(4), v.Start);
    }

    [Fact]
    public void TrimEnd_LimitedBySourceAndMinimumOneFrame()
    {
        var (p, seq, m) = ProjectWithMedia(10);
        var v = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        v.Loop = false;
        EditOps.TrimEnd(p, v, Sec(100));
        Assert.Equal(Sec(10), v.Duration);
        EditOps.TrimEnd(p, v, -Sec(5));
        Assert.Equal(p.FrameDuration, v.Duration);
    }

    [Fact]
    public void SetSpeed_ChangesDurationNotSourceRange()
    {
        var (p, seq, m) = ProjectWithMedia(10);
        var v = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        EditOps.SetSpeed(p, v, 2.0);
        Assert.Equal(Sec(5), v.Duration);
        Assert.Equal(Sec(10), v.SourceLength);
        EditOps.SetSpeed(p, v, 0.5);
        Assert.Equal(Sec(20), v.Duration);
    }

    [Fact]
    public void RippleDelete_ClosesGap_ButNotOnLockedTracks()
    {
        var (p, seq, m) = ProjectWithMedia(5, audio: false);
        var a = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        var b = EditOps.PlaceMedia(p, seq, m, Sec(5), seq.V1(), null)[0];
        var c = EditOps.PlaceMedia(p, seq, m, Sec(10), seq.V1(), null)[0];
        var overlay = seq.Tracks[1];
        var o = EditOps.PlaceMedia(p, seq, m, Sec(12), overlay, null)[0];
        overlay.Locked = true;

        EditOps.RippleDelete(seq, [b]);

        Assert.DoesNotContain(b, seq.V1().Clips);
        Assert.Equal(Sec(5), c.Start);
        Assert.Equal(Sec(12), o.Start);   // locked track protected
        Assert.Equal(0, a.Start);
    }

    [Fact]
    public void RippleDelete_AffectedTracksScope_LeavesOthersAlone()
    {
        var (p, seq, m) = ProjectWithMedia(5, audio: false);
        var a = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        var c = EditOps.PlaceMedia(p, seq, m, Sec(5), seq.V1(), null)[0];
        var o = EditOps.PlaceMedia(p, seq, m, Sec(6), seq.Tracks[1], null)[0];
        EditOps.RippleDelete(seq, [a], EditOps.RippleScope.AffectedTracks);
        Assert.Equal(0, c.Start);
        Assert.Equal(Sec(6), o.Start);
    }

    [Fact]
    public void Roll_MovesCutOnly()
    {
        var (p, seq, m) = ProjectWithMedia(20, audio: false);
        var a = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        EditOps.TrimEnd(p, a, Sec(5));
        var b = EditOps.PlaceMedia(p, seq, m, Sec(5), seq.V1(), null)[0];
        b.SourceIn = Sec(5);
        EditOps.TrimEnd(p, b, Sec(10));
        EditOps.Roll(p, a, b, Sec(6));
        Assert.Equal(Sec(6), a.End);
        Assert.Equal(Sec(6), b.Start);
        Assert.Equal(Sec(10), b.End);
        Assert.Equal(Sec(6), b.SourceIn);
    }

    [Fact]
    public void Slip_ClampsToSource()
    {
        var (p, seq, m) = ProjectWithMedia(10, audio: false);
        var v = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        EditOps.TrimEnd(p, v, Sec(4));
        EditOps.Slip(p, v, Sec(100));
        Assert.Equal(Sec(6), v.SourceIn);
        EditOps.Slip(p, v, -Sec(100));
        Assert.Equal(0, v.SourceIn);
        Assert.Equal(0, v.Start);
    }

    [Fact]
    public void Slide_KeepsNeighboursAdjacent()
    {
        var (p, seq, m) = ProjectWithMedia(30, audio: false);
        var tr = seq.V1();
        var a = EditOps.PlaceMedia(p, seq, m, 0, tr, null)[0]; EditOps.TrimEnd(p, a, Sec(5));
        var b = EditOps.PlaceMedia(p, seq, m, Sec(5), tr, null)[0]; EditOps.TrimEnd(p, b, Sec(10));
        var c = EditOps.PlaceMedia(p, seq, m, Sec(10), tr, null)[0]; c.SourceIn = Sec(5); EditOps.TrimEnd(p, c, Sec(15));
        EditOps.Slide(p, tr, b, Sec(1));
        Assert.Equal(b.Start, a.End);
        Assert.Equal(b.End, c.Start);
        Assert.Equal(Sec(15), c.End);
    }

    [Fact]
    public void ClearRange_OverwritesMiddleOfClip()
    {
        var (p, seq, m) = ProjectWithMedia(20, audio: false);
        var v = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        EditOps.ClearRange(p, seq.V1(), Sec(5), Sec(8));
        var clips = seq.V1().Clips;
        Assert.Equal(2, clips.Count);
        Assert.Equal(Sec(5), clips[0].End);
        Assert.Equal(Sec(8), clips[1].Start);
        Assert.Equal(Sec(8), clips[1].SourceTimeAt(Sec(8)));
    }

    [Fact]
    public void Duplicate_RemapsLinkGroups()
    {
        var (p, seq, m) = ProjectWithMedia(5);
        var clips = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), seq.A1());
        var copies = EditOps.Duplicate(seq, [clips[0]]);
        Assert.Equal(2, copies.Count);
        Assert.All(copies, c => Assert.Equal(Sec(5), c.Start));
        Assert.Equal(copies[0].LinkGroup, copies[1].LinkGroup);
        Assert.NotEqual(clips[0].LinkGroup, copies[0].LinkGroup);
    }

    [Fact]
    public void Move_NeverGoesNegative_AndSkipsLocked()
    {
        var (p, seq, m) = ProjectWithMedia(5, audio: false);
        var v = EditOps.PlaceMedia(p, seq, m, Sec(2), seq.V1(), null)[0];
        EditOps.Move(seq, [v], -Sec(10));
        Assert.Equal(0, v.Start);
        seq.V1().Locked = true;
        EditOps.Move(seq, [v], Sec(3));
        Assert.Equal(0, v.Start);
    }

    [Fact]
    public void Crossfade_EnvelopeFromOverlap()
    {
        var (p, seq, m) = ProjectWithMedia(10, audio: false);
        var a = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        var b = EditOps.PlaceMedia(p, seq, m, Sec(8), seq.V1(), null)[0];
        var ea = ClipTiming.GetEnvelope(seq.V1(), a);
        var eb = ClipTiming.GetEnvelope(seq.V1(), b);
        Assert.True(ea.CrossfadeOut);
        Assert.True(eb.CrossfadeIn);
        Assert.Equal(Sec(2), eb.FadeIn);

        // Mid-crossfade: outgoing stays opaque underneath, incoming at ~50%.
        var layers = TimelineEvaluator.EvaluateVideo(p, seq, Sec(9));
        Assert.Equal(2, layers.Count);
        Assert.Equal(1.0, layers[0].Opacity, 3);
        Assert.Equal(0.5, layers[1].Opacity, 2);
        Assert.Same(b, layers[1].Clip);
    }

    [Fact]
    public void Evaluator_RespectsTrackOrderMuteSolo()
    {
        var (p, seq, m) = ProjectWithMedia(10, audio: false);
        var bottom = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        var top = EditOps.PlaceMedia(p, seq, m, 0, seq.Tracks[0], null)[0];
        var layers = TimelineEvaluator.EvaluateVideo(p, seq, Sec(1));
        Assert.Same(bottom, layers[0].Clip);
        Assert.Same(top, layers[1].Clip);
        seq.Tracks[0].Hidden = true;
        Assert.Single(TimelineEvaluator.EvaluateVideo(p, seq, Sec(1)));
        seq.Tracks[0].Hidden = false;
        seq.V1().Solo = true;
        Assert.Same(bottom, TimelineEvaluator.EvaluateVideo(p, seq, Sec(1)).Single().Clip);
    }

    [Fact]
    public void AudioCrossfade_IsEqualPower()
    {
        var (p, seq, m) = ProjectWithMedia(10);
        var a = EditOps.PlaceMedia(p, seq, m, 0, null, seq.A1())[0];
        var b = EditOps.PlaceMedia(p, seq, m, Sec(8), null, seq.A1())[0];
        var src = TimelineEvaluator.EvaluateAudio(p, seq, Sec(9));
        double power = src.Sum(s => s.Gain * s.Gain);
        Assert.Equal(1.0, power, 3);
    }

    [Fact]
    public void Snapping_PrefersTargetsWithinThreshold()
    {
        var (p, seq, m) = ProjectWithMedia(5, audio: false);
        EditOps.PlaceMedia(p, seq, m, Sec(2), seq.V1(), null);
        var cands = Snapping.Candidates(seq, SnapTargets.All, Sec(10));
        var (t, hit) = Snapping.Snap(Sec(7.02), cands, Sec(0.05), SnapTargets.All, p.Settings.FrameRate);
        Assert.True(hit);
        Assert.Equal(Sec(7), t);
        var (t2, hit2) = Snapping.Snap(Sec(8.509), cands, Sec(0.05), SnapTargets.All, p.Settings.FrameRate);
        Assert.False(hit2);
        Assert.Equal(0, t2 % p.FrameDuration);
    }
}

public class StillSpeedTests
{
    [Fact]
    public void CtrlStretch_OnStill_IsATrim_NotASpeedChange()
    {
        var p = Project.CreateDefault();
        var img = new MediaAsset { Name = "nerah.png", Kind = MediaKind.Image, HasVideo = true, Width = 1536, Height = 1024 };
        p.Media.Add(img);
        var seq = p.ActiveSequence;
        var c = EditOps.PlaceMedia(p, seq, img, 0, seq.V1(), null, Sec(5))[0];
        EditOps.StretchEnd(p, c, Sec(8));
        Assert.Equal(1.0, c.Speed);
        Assert.Equal(Sec(8), c.Duration);
        EditOps.SetSpeed(p, c, 2);
        Assert.Equal(1.0, c.Speed);
    }

    [Fact]
    public void CtrlStretch_OnVideo_ChangesSpeed()
    {
        var (p, seq, m) = ProjectWithMedia(10, audio: false);
        var c = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        EditOps.StretchEnd(p, c, Sec(5));
        Assert.Equal(2.0, c.Speed, 3);
    }
}

public class LoopTests
{
    [Fact]
    public void TrimPastEnd_Loops_WithNotchesAndWrappedSourceTime()
    {
        var (p, seq, m) = ProjectWithMedia(4, audio: false);
        var c = EditOps.PlaceMedia(p, seq, m, Sec(1), seq.V1(), null)[0];
        c.SourceIn = Sec(1);
        EditOps.TrimEnd(p, c, Sec(1) + Sec(10));
        Assert.Equal(Sec(10), c.Duration);
        Assert.True(c.IsLooping(m.Duration));
        // Source 1..4 s plays first, then wraps to 0 at timeline 1 + 3 = 4 s, and again at 8 s.
        Assert.Equal([Sec(4), Sec(8)], c.LoopPoints(m.Duration));
        Assert.Equal(Sec(3.5), c.SourceTimeAt(Sec(3.5), m.Duration));
        Assert.Equal(Sec(0.5), c.SourceTimeAt(Sec(4.5), m.Duration));
        Assert.Equal(Sec(2), c.SourceTimeAt(Sec(10), m.Duration));
    }

    [Fact]
    public void LoopPoints_RespectSpeed_AndNoneWhenNotLooping()
    {
        var (p, seq, m) = ProjectWithMedia(4, audio: false);
        var c = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        Assert.Empty(c.LoopPoints(m.Duration));
        EditOps.SetSpeed(p, c, 2);                 // 4 s of media now plays in 2 s
        EditOps.TrimEnd(p, c, Sec(5));
        Assert.Equal([Sec(2), Sec(4)], c.LoopPoints(m.Duration));
    }

    [Fact]
    public void Slip_OnLongLoop_RotatesInsteadOfClamping()
    {
        var (p, seq, m) = ProjectWithMedia(4, audio: false);
        var c = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        EditOps.TrimEnd(p, c, Sec(10));
        EditOps.Slip(p, c, Sec(5));
        Assert.Equal(Sec(1), c.SourceIn);
        EditOps.Slip(p, c, -Sec(2));
        Assert.Equal(Sec(3), c.SourceIn);
    }

    [Fact]
    public void LoopOff_ClampsToMedia()
    {
        var (p, seq, m) = ProjectWithMedia(4, audio: false);
        var c = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        c.Loop = false;
        EditOps.TrimEnd(p, c, Sec(10));
        Assert.Equal(Sec(4), c.Duration);
    }
}
