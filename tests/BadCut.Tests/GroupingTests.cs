using BadCut.Core.Model;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>Groups (G / Ctrl+G) and the "ignore grouping" toggle (Ctrl+Shift+G).</summary>
public class GroupingTests
{
    /// <summary>A silent video on V1 and a separate music file on A1, like the demo project: not linked.</summary>
    private static (Project P, Sequence S, ClipSelection Sel, Clip Video, Clip Music) Setup()
    {
        var (p, seq, video) = ProjectWithMedia(10, audio: false);
        var music = new MediaAsset { Name = "music.flac", Path = "/nonexistent/music.flac", Kind = MediaKind.Audio, HasAudio = true, Duration = Sec(30) };
        p.Media.Add(music);
        var v = EditOps.PlaceMedia(p, seq, video, Sec(2), seq.V1(), null).Single();
        var m = EditOps.PlaceMedia(p, seq, music, 0, null, seq.A1()).Single();
        return (p, seq, new ClipSelection(() => seq), v, m);
    }

    [Fact]
    public void SeparateFiles_MoveIndependently_UntilGrouped()
    {
        var (_, _, sel, v, m) = Setup();
        Assert.Equal([v], sel.BeginDrag(v));

        EditOps.Group([v, m]);
        sel.Clear();
        var moving = sel.BeginDrag(v);                  // press the video…
        Assert.Equal(2, moving.Count);                  // …and the music comes along
        Assert.Contains(m, moving);
    }

    [Fact]
    public void Ungroup_DissolvesTheWholeGroup_FromAnyMember()
    {
        var (_, seq, sel, v, m) = Setup();
        EditOps.Group([v, m]);
        EditOps.Unlink(seq, [m]);
        Assert.Null(v.LinkGroup);
        Assert.Null(m.LinkGroup);
        Assert.Equal([v], sel.BeginDrag(v));
    }

    [Fact]
    public void IgnoreGrouping_SelectsAndMovesOneClip_ButKeepsTheGroup()
    {
        var (_, _, sel, v, m) = Setup();
        EditOps.Group([v, m]);
        sel.GroupingEnabled = false;
        Assert.Equal([v], sel.BeginDrag(v));
        sel.Toggle(m);
        Assert.Equal(2, sel.Ids.Count);                 // Ctrl+click adds just that clip
        Assert.Equal(v.LinkGroup, m.LinkGroup);        // the group survives

        sel.GroupingEnabled = true;
        sel.Clear();
        Assert.Equal(2, sel.BeginDrag(v).Count);
    }

    [Fact]
    public void Split_WithGroupingIgnored_SplitsOnlyTheGivenClip_AndKeepsItGrouped()
    {
        var (_, seq, _, v, m) = Setup();
        EditOps.Group([v, m]);
        var rights = EditOps.Split(seq, Sec(5), [v], includeLinked: false);
        var right = Assert.Single(rights);
        Assert.Single(seq.A1().Clips);                  // music untouched: still one clip
        Assert.Equal(v.LinkGroup, right.LinkGroup);
        Assert.Equal(3, EditOps.WithLinked(seq, [m]).Count);
    }

    [Fact]
    public void Split_WithGrouping_SplitsPartnersToo_AndHalvesFormTwoGroups()
    {
        var (_, seq, _, v, m) = Setup();
        EditOps.Group([v, m]);
        var rights = EditOps.Split(seq, Sec(5), [v]);
        Assert.Equal(2, rights.Count);
        Assert.Equal(rights[0].LinkGroup, rights[1].LinkGroup);
        Assert.NotEqual(v.LinkGroup, rights[0].LinkGroup);
        Assert.Equal(2, EditOps.WithLinked(seq, [v]).Count);
    }
}
