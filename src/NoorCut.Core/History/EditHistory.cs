using NoorCut.Core.Model;
using NoorCut.Core.Serialization;

namespace NoorCut.Core.History;

/// <summary>
/// Transactional undo/redo based on whole-project snapshots (compact JSON).
/// Why snapshots instead of hand-written inverse commands? Every edit operation becomes
/// undoable for free, grouped operations are trivially atomic, and the snapshot path
/// constantly exercises the same serializer used for saving. Edit timelines are small
/// (KBs to a few MBs of JSON) so this is cheap; the depth is capped.
///
/// Usage:
///   history.Execute("Split", p => EditOps.Split(...));     // one step
///   history.Begin("Move clips"); ...mutate live during drag...; history.Commit();  // one step
/// </summary>
public sealed class EditHistory
{
    private sealed record Entry(string Label, byte[] Before, byte[] After, long RevisionBefore, long RevisionAfter);

    private readonly List<Entry> _undo = [];
    private readonly List<Entry> _redo = [];
    private byte[]? _txBefore;
    private string? _txLabel;
    private long _revision;
    private long _nextRevision = 1;
    private long _savedRevision;

    public EditHistory(Project project) => Project = project;

    public Project Project { get; private set; }
    public int MaxDepth { get; set; } = 200;
    public bool InTransaction => _txBefore != null;
    public bool CanUndo => _undo.Count > 0 && !InTransaction;
    public bool CanRedo => _redo.Count > 0 && !InTransaction;
    public string? UndoLabel => _undo.Count > 0 ? _undo[^1].Label : null;
    public string? RedoLabel => _redo.Count > 0 ? _redo[^1].Label : null;
    public IReadOnlyList<string> UndoLabels => _undo.Select(e => e.Label).Reverse().ToList();

    /// <summary>Changes whenever the project content changes (edit, undo, redo). Used for cache invalidation.</summary>
    public long Revision => _revision;
    public bool IsDirty => _revision != _savedRevision;

    /// <summary>Raised after any committed change, undo or redo. The bool is true when the Project instance was replaced.</summary>
    public event Action<bool>? Changed;

    public void MarkSaved() { _savedRevision = _revision; Changed?.Invoke(false); }

    /// <summary>Forces "unsaved" (e.g. after crash recovery) so closing prompts to save.</summary>
    public void MarkUnsaved() { _savedRevision = -1; Changed?.Invoke(false); }

    /// <summary>Replaces the project (open/new) and clears history.</summary>
    public void Reset(Project project)
    {
        Project = project;
        _undo.Clear();
        _redo.Clear();
        _txBefore = null;
        _revision = _nextRevision++;
        _savedRevision = _revision;
        Changed?.Invoke(true);
    }

    public void Begin(string label)
    {
        if (InTransaction) throw new InvalidOperationException($"Transaction '{_txLabel}' is already open.");
        _txLabel = label;
        _txBefore = Snapshot();
    }

    /// <summary>Commits the open transaction. Returns false (no step created) if nothing actually changed.</summary>
    public bool Commit()
    {
        if (_txBefore == null) return false;
        var before = _txBefore;
        var label = _txLabel!;
        _txBefore = null;
        _txLabel = null;
        var after = Snapshot();
        if (before.AsSpan().SequenceEqual(after)) return false;
        Push(label, before, after);
        return true;
    }

    /// <summary>Aborts the transaction and restores the state from before <see cref="Begin"/>.</summary>
    public void Cancel()
    {
        if (_txBefore == null) return;
        Project = ProjectJson.Deserialize(_txBefore);
        _txBefore = null;
        _txLabel = null;
        Changed?.Invoke(true);
    }

    /// <summary>Runs a mutation as a single undo step. If it throws, the project is rolled back.</summary>
    public bool Execute(string label, Action<Project> mutate)
    {
        Begin(label);
        try
        {
            mutate(Project);
        }
        catch
        {
            Cancel();
            throw;
        }
        return Commit();
    }

    /// <summary>Notify listeners about a live (uncommitted) change during a drag so views can redraw.</summary>
    public void NotifyLiveChange() => Changed?.Invoke(false);

    public bool Undo()
    {
        if (!CanUndo) return false;
        var e = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(e);
        Project = ProjectJson.Deserialize(e.Before);
        _revision = e.RevisionBefore;
        Changed?.Invoke(true);
        return true;
    }

    public bool Redo()
    {
        if (!CanRedo) return false;
        var e = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(e);
        Project = ProjectJson.Deserialize(e.After);
        _revision = e.RevisionAfter;
        Changed?.Invoke(true);
        return true;
    }

    private void Push(string label, byte[] before, byte[] after)
    {
        long revBefore = _revision;
        _revision = _nextRevision++;
        _undo.Add(new Entry(label, before, after, revBefore, _revision));
        _redo.Clear();
        if (_undo.Count > MaxDepth) _undo.RemoveAt(0);
        Changed?.Invoke(false);
    }

    private byte[] Snapshot() => ProjectJson.SerializeUtf8(Project);
}
