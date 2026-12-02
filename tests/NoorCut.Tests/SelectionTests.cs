using NoorCut.Core.Model;
using NoorCut.Timeline;
using static NoorCut.Tests.TestUtil;

namespace NoorCut.Tests;

public class SelectionTests
{
    private static (Project P, Sequence S, ClipSelection Sel, List<Clip> V, List<Clip> A) Setup()
    {
        var (p, seq, m) = ProjectWithMedia(5);
        var v = new List<Clip>(); var a = new List<Clip>();
        for (int i = 0; i < 3; i++)
        {
            var c = EditOps.PlaceMedia(p, seq, m, Sec(i * 6), seq.V1(), seq.A1());
            v.Add(c[0]); a.Add(c[1]);
        }
        return (p, seq, new ClipSelection(() => seq), v, a);
    }

    [Fact]
    public void DraggingOneOfSeveralSelected_MovesTheWholeSelection()
    {
        // Regression: pressing on a selected clip collapsed the selection to that clip.
        var (_, _, sel, v, _) = Setup();
        sel.Select([v[0]]);
        sel.Toggle(v[2]);
        var moving = sel.BeginDrag(v[2]);
        Assert.Equal(4, moving.Count);                 // two video clips + their linked audio
        Assert.Contains(v[0], moving);
        Assert.Same(v[2], sel.Primary);
    }

    [Fact]
    public void DraggingAnUnselectedClip_SelectsItAlone()
    {
        var (_, _, sel, v, a) = Setup();
        sel.Select([v[0], v[1]]);
        var moving = sel.BeginDrag(v[2]);
        Assert.Equal([v[2], a[2]], moving.OrderBy(c => c.Start).ThenBy(c => c == a[2]).ToList());
    }

    [Fact]
    public void Toggle_AddsAndRemovesLinkedPairs()
    {
        var (_, _, sel, v, a) = Setup();
        sel.Toggle(v[1]);
        Assert.True(sel.Contains(a[1]));
        sel.Toggle(a[1]);
        Assert.Empty(sel.Ids);
    }

    [Fact]
    public void ShiftClickRange_SpansTimeAndTracks_AndKeepsAnchor()
    {
        var (_, _, sel, v, a) = Setup();
        sel.Select([v[0]], includeLinked: false);
        sel.SelectRange(v[2]);
        Assert.True(v.All(sel.Contains));
        Assert.Same(v[0], sel.Primary);
        sel.SelectRange(v[1]);                          // shrink from the same anchor
        Assert.False(sel.Contains(v[2]));
        Assert.True(sel.Contains(v[1]));
    }

    [Fact]
    public void Prune_DropsClipsThatNoLongerExist()
    {
        var (_, seq, sel, v, _) = Setup();
        sel.Select(v);
        EditOps.Delete(seq, [v[1]]);
        sel.Prune();
        Assert.False(sel.Contains(v[1]));
        Assert.True(sel.Contains(v[0]));
    }
}
