using NoorCut.Core.History;
using NoorCut.Core.Model;
using NoorCut.Core.Time;
using NoorCut.Media;
using NoorCut.ProjectIO;
using NoorCut.Timeline;

namespace NoorCut.App.Services;

/// <summary>
/// The editor's single source of UI state: project (via undo history), selection, playhead, toggles.
/// Views never cache model objects across edits: undo/redo replace the whole Project instance, so
/// everything is addressed by stable Ids.
/// </summary>
public sealed class EditorSession
{
    public EditorSession(AppSettings settings)
    {
        Settings = settings;
        History = new EditHistory(Project.CreateDefault());
        History.Changed += replaced =>
        {
            if (replaced) PruneSelection();
            ProjectChanged?.Invoke();
        };
        Tools = FfmpegTools.TryLocate();
        Cache = new MediaCache(settings.CacheFolder);
        Recovery = new Recovery(Recovery.DefaultFolder);
        SnapEnabled = settings.SnapEnabled;
        RippleEnabled = settings.RippleEnabled;
    }

    public AppSettings Settings { get; }
    public EditHistory History { get; }
    public FfmpegTools? Tools { get; }
    public MediaCache Cache { get; }
    public Recovery Recovery { get; }
    public Project Project => History.Project;
    public Sequence Sequence => Project.ActiveSequence;
    public string? ProjectPath { get; set; }
    public Rational Fps => Project.Settings.FrameRate;
    public long FrameDuration => Project.FrameDuration;

    public event Action? ProjectChanged;
    public event Action? SelectionChanged;
    public event Action? PlayheadChanged;
    public event Action? TogglesChanged;

    // ---------------------------------------------------------------- playhead
    private long _playhead;
    public long Playhead
    {
        get => _playhead;
        set
        {
            long v = Math.Max(0, value);
            if (v == _playhead) return;
            _playhead = v;
            PlayheadChanged?.Invoke();
        }
    }

    public void SeekFrame(long frames) => Playhead = FrameRates.FrameToFlicks(FrameRates.FlicksToFrame(Playhead, Fps) + frames, Fps);

    // ---------------------------------------------------------------- selection
    public HashSet<Guid> SelectedClipIds { get; } = [];
    public Guid? SelectedTrackId { get; private set; }

    public IEnumerable<Clip> SelectedClips => Sequence.AllClips.Where(c => SelectedClipIds.Contains(c.Id));
    public Clip? PrimaryClip => SelectedClips.FirstOrDefault(c => c.Id == _primary) ?? SelectedClips.FirstOrDefault();
    private Guid? _primary;

    public void Select(IEnumerable<Clip> clips, bool add = false, bool includeLinked = true)
    {
        // Materialize FIRST: callers often pass a lazy query over the current selection
        // (e.g. "SelectedClips + this one"); clearing before enumerating would empty it.
        var input = clips.ToList();
        if (!add) SelectedClipIds.Clear();
        var list = includeLinked ? EditOps.WithLinked(Sequence, input) : input;
        foreach (var c in list) SelectedClipIds.Add(c.Id);
        _primary = input.FirstOrDefault()?.Id ?? _primary;
        SelectedTrackId = null;
        SelectionChanged?.Invoke();
    }

    public void Toggle(Clip clip)
    {
        var group = EditOps.WithLinked(Sequence, [clip]);
        bool remove = SelectedClipIds.Contains(clip.Id);
        foreach (var c in group) { if (remove) SelectedClipIds.Remove(c.Id); else SelectedClipIds.Add(c.Id); }
        _primary = remove ? null : clip.Id;
        SelectionChanged?.Invoke();
    }

    public void SelectTrack(Track? t)
    {
        SelectedTrackId = t?.Id;
        SelectedClipIds.Clear();
        SelectionChanged?.Invoke();
    }

    public void ClearSelection()
    {
        if (SelectedClipIds.Count == 0 && SelectedTrackId == null) return;
        SelectedClipIds.Clear();
        SelectedTrackId = null;
        SelectionChanged?.Invoke();
    }

    private void PruneSelection()
    {
        var all = Sequence.AllClips.Select(c => c.Id).ToHashSet();
        SelectedClipIds.RemoveWhere(id => !all.Contains(id));
        if (SelectedTrackId is Guid tid && Sequence.FindTrack(tid) == null) SelectedTrackId = null;
        SelectionChanged?.Invoke();
    }

    // ---------------------------------------------------------------- toggles
    private bool _snap = true, _ripple;
    public bool SnapEnabled { get => _snap; set { _snap = value; Settings.SnapEnabled = value; TogglesChanged?.Invoke(); } }
    public bool RippleEnabled { get => _ripple; set { _ripple = value; Settings.RippleEnabled = value; TogglesChanged?.Invoke(); } }
    public EditOps.RippleScope RippleScope => Settings.RippleAllTracks ? EditOps.RippleScope.AllTracks : EditOps.RippleScope.AffectedTracks;
    public SnapTargets SnapTargets => SnapEnabled ? SnapTargets.All : SnapTargets.Frames;

    // ---------------------------------------------------------------- editing helpers
    public bool Execute(string label, Action<Project> mutate) => History.Execute(label, mutate);

    public void ResetProject(Project p, string? path)
    {
        ProjectPath = path;
        SelectedClipIds.Clear();
        SelectedTrackId = null;
        _playhead = 0;
        History.Reset(p);
        PlayheadChanged?.Invoke();
        SelectionChanged?.Invoke();
    }

    public (long Start, long End) ExportRangeLoopOrAll() =>
        Sequence.LoopStart is long a && Sequence.LoopEnd is long b && b > a ? (a, b) : (0, Sequence.Duration);
}
