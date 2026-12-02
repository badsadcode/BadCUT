using NoorCut.Core.History;
using NoorCut.Core.Model;
using NoorCut.Timeline;
using static NoorCut.Tests.TestUtil;

namespace NoorCut.Tests;

public class HistoryTests
{
    [Fact]
    public void UndoRedo_RestoresExactState()
    {
        var (p, seq, m) = ProjectWithMedia();
        var h = new EditHistory(p);
        h.Execute("Place", pr => EditOps.PlaceMedia(pr, pr.ActiveSequence, pr.Media[0], 0, pr.ActiveSequence.V1(), pr.ActiveSequence.A1()));
        h.Execute("Split", pr => EditOps.Split(pr.ActiveSequence, Sec(5)));
        Assert.Equal(4, h.Project.ActiveSequence.AllClips.Count());
        Assert.True(h.Undo());
        Assert.Equal(2, h.Project.ActiveSequence.AllClips.Count());
        Assert.True(h.Redo());
        Assert.Equal(4, h.Project.ActiveSequence.AllClips.Count());
    }

    [Fact]
    public void Transaction_GroupsManyLiveChangesIntoOneStep()
    {
        var (p, seq, m) = ProjectWithMedia();
        var h = new EditHistory(p);
        h.Execute("Place", pr => EditOps.PlaceMedia(pr, pr.ActiveSequence, pr.Media[0], 0, pr.ActiveSequence.V1(), null));
        var clip = h.Project.ActiveSequence.AllClips.Single();
        h.Begin("Move");
        for (int i = 0; i < 300; i++) { clip.Start += Sec(0.01); h.NotifyLiveChange(); }  // a drag
        h.Commit();
        Assert.Equal(["Move", "Place"], h.UndoLabels);
        h.Undo();
        Assert.Equal(0, h.Project.ActiveSequence.AllClips.Single().Start);
    }

    [Fact]
    public void NoOpTransaction_CreatesNoStep()
    {
        var h = new EditHistory(Project.CreateDefault());
        h.Begin("Nothing");
        Assert.False(h.Commit());
        Assert.False(h.CanUndo);
        Assert.False(h.IsDirty);
    }

    [Fact]
    public void Execute_RollsBackOnException()
    {
        var h = new EditHistory(Project.CreateDefault());
        Assert.Throws<InvalidOperationException>(() => h.Execute("Boom", pr =>
        {
            pr.Name = "Changed";
            throw new InvalidOperationException();
        }));
        Assert.Equal("Untitled", h.Project.Name);
        Assert.False(h.CanUndo);
    }

    [Fact]
    public void Dirty_TracksSavePointThroughUndo()
    {
        var h = new EditHistory(Project.CreateDefault());
        h.Execute("Rename", pr => pr.Name = "A");
        h.MarkSaved();
        Assert.False(h.IsDirty);
        h.Undo();
        Assert.True(h.IsDirty);
        h.Redo();
        Assert.False(h.IsDirty);
    }
}

public class HistoryTransactionTests
{
    [Fact]
    public void ChangesMadeInsideTransaction_AreUndoable_ButChangesBeforeBeginAreNot()
    {
        var h = new EditHistory(Project.CreateDefault());
        // This is the bug class the timeline had: mutate first, then Begin → nothing recorded.
        h.Begin("Loop");
        h.Project.ActiveSequence.LoopStart = 5;
        h.Project.ActiveSequence.LoopEnd = 10;
        Assert.True(h.Commit());
        h.Undo();
        Assert.Null(h.Project.ActiveSequence.LoopStart);
    }

    [Fact]
    public void MarkUnsaved_MakesProjectDirty()
    {
        var h = new EditHistory(Project.CreateDefault());
        Assert.False(h.IsDirty);
        h.MarkUnsaved();
        Assert.True(h.IsDirty);
        h.MarkSaved();
        Assert.False(h.IsDirty);
    }
}
