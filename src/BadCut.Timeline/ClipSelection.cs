using BadCut.Core.Model;

namespace BadCut.Timeline;

/// <summary>
/// Clip selection rules, UI-free so they're unit-tested (the WPF timeline only translates mouse input
/// into these calls). Everything is stored by Id because undo/redo replaces the model objects.
/// </summary>
public sealed class ClipSelection
{
    private readonly Func<Sequence> _sequence;
    private Guid? _primary;

    public ClipSelection(Func<Sequence> sequence) => _sequence = sequence;

    public HashSet<Guid> Ids { get; } = [];
    /// <summary>
    /// When false ("ignore grouping", Ctrl+Shift+G), clicking a grouped clip selects just that clip, so it can be
    /// moved or trimmed on its own. The group itself is kept.
    /// </summary>
    public bool GroupingEnabled { get; set; } = true;
    public Guid? TrackId { get; private set; }
    public event Action? Changed;

    private Sequence Seq => _sequence();
    public IEnumerable<Clip> Clips => Seq.AllClips.Where(c => Ids.Contains(c.Id));
    public Clip? Primary => Clips.FirstOrDefault(c => c.Id == _primary) ?? Clips.FirstOrDefault();
    public bool Contains(Clip c) => Ids.Contains(c.Id);

    /// <summary>Replaces (or adds to) the selection. The first clip becomes the primary/anchor.</summary>
    public void Select(IEnumerable<Clip> clips, bool add = false, bool includeLinked = true)
    {
        // Materialize FIRST: callers may pass a lazy query over the current selection; clearing
        // before enumerating would empty it (this was a real bug: dragging deselected the rest).
        var input = clips.ToList();
        if (!add) Ids.Clear();
        foreach (var c in includeLinked && GroupingEnabled ? EditOps.WithLinked(Seq, input) : input) Ids.Add(c.Id);
        _primary = input.FirstOrDefault()?.Id ?? _primary;
        TrackId = null;
        Changed?.Invoke();
    }

    /// <summary>Ctrl+click: add or remove a clip (with its link partners).</summary>
    public void Toggle(Clip clip)
    {
        bool remove = Ids.Contains(clip.Id);
        foreach (var c in GroupingEnabled ? EditOps.WithLinked(Seq, [clip]) : [clip]) { if (remove) Ids.Remove(c.Id); else Ids.Add(c.Id); }
        _primary = remove ? null : clip.Id;
        Changed?.Invoke();
    }

    /// <summary>Shift+click (Vegas): select every clip in the rectangle spanned by the anchor and this clip.</summary>
    public void SelectRange(Clip clip)
    {
        var anchor = Primary;
        if (anchor == null || anchor == clip) { Select([clip]); return; }
        var tracks = Seq.Tracks;
        int a = tracks.IndexOf(Seq.FindTrackOf(anchor)!), b = tracks.IndexOf(Seq.FindTrackOf(clip)!);
        long from = Math.Min(anchor.Start, clip.Start), to = Math.Max(anchor.End, clip.End);
        var hits = new List<Clip> { anchor };   // anchor stays primary so further Shift+clicks extend from it
        for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++)
            hits.AddRange(tracks[i].Clips.Where(c => c != anchor && c.End > from && c.Start < to));
        Select(hits);
    }

    /// <summary>
    /// Mouse pressed on a clip to drag it (no modifiers). Pressing an unselected clip selects it alone;
    /// pressing a selected clip keeps the whole selection. Returns the clips the drag will move.
    /// </summary>
    public List<Clip> BeginDrag(Clip clip)
    {
        if (!Ids.Contains(clip.Id)) Select([clip]);
        else Select(Clips.Where(c => c != clip).Prepend(clip), includeLinked: false);
        return Clips.ToList();
    }

    public void SelectTrack(Track? t)
    {
        TrackId = t?.Id;
        Ids.Clear();
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (Ids.Count == 0 && TrackId == null) return;
        Ids.Clear();
        TrackId = null;
        Changed?.Invoke();
    }

    /// <summary>Drops ids that no longer exist (after undo/redo/delete).</summary>
    public void Prune()
    {
        var all = Seq.AllClips.Select(c => c.Id).ToHashSet();
        Ids.RemoveWhere(id => !all.Contains(id));
        if (TrackId is Guid tid && Seq.FindTrack(tid) == null) TrackId = null;
        Changed?.Invoke();
    }
}
