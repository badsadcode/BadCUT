using BadCut.Core.History;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Media;
using BadCut.ProjectIO;
using BadCut.Timeline;

namespace BadCut.App.Services;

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
        Selection = new ClipSelection(() => Project.ActiveSequence);
        Selection.Changed += () => SelectionChanged?.Invoke();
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

    /// <summary>The mask being edited on the preview (its handles show there), or null.</summary>
    public Guid? ActiveMask { get => _activeMask; set { if (_activeMask == value) return; _activeMask = value; ActiveMaskChanged?.Invoke(); } }
    private Guid? _activeMask;
    public event Action? ActiveMaskChanged;
    /// <summary>Set when "Freehand" was chosen: the next drag on the preview draws the mask's shape.</summary>
    public bool DrawingMask { get; set; }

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

    // ---------------------------------------------------------------- selection (rules live in BadCut.Timeline.ClipSelection)
    public ClipSelection Selection { get; }
    public HashSet<Guid> SelectedClipIds => Selection.Ids;
    public Guid? SelectedTrackId => Selection.TrackId;
    public IEnumerable<Clip> SelectedClips => Selection.Clips;
    public Clip? PrimaryClip => Selection.Primary;
    public void Select(IEnumerable<Clip> clips, bool add = false, bool includeLinked = true) => Selection.Select(clips, add, includeLinked);
    public void Toggle(Clip clip) => Selection.Toggle(clip);
    public void SelectTrack(Track? t) => Selection.SelectTrack(t);
    public void ClearSelection() => Selection.Clear();
    private void PruneSelection() => Selection.Prune();

    // ---------------------------------------------------------------- toggles
    private bool _snap = true, _ripple;
    public bool SnapEnabled { get => _snap; set { _snap = value; Settings.SnapEnabled = value; TogglesChanged?.Invoke(); } }
    public bool RippleEnabled { get => _ripple; set { _ripple = value; Settings.RippleEnabled = value; TogglesChanged?.Invoke(); } }
    /// <summary>Off = "ignore grouping": clicks select single clips and splits leave partners alone. Session-only.</summary>
    public bool GroupingEnabled { get => Selection.GroupingEnabled; set { Selection.GroupingEnabled = value; TogglesChanged?.Invoke(); } }
    public EditOps.RippleScope RippleScope => Settings.RippleAllTracks ? EditOps.RippleScope.AllTracks : EditOps.RippleScope.AffectedTracks;
    public SnapTargets SnapTargets => SnapEnabled ? SnapTargets.All : SnapTargets.Frames;

    // ---------------------------------------------------------------- editing helpers
    public bool Execute(string label, Action<Project> mutate) => History.Execute(label, mutate);

    public void ResetProject(Project p, string? path)
    {
        ProjectPath = path;
        Selection.Clear();
        _playhead = 0;
        History.Reset(p);
        PlayheadChanged?.Invoke();
        SelectionChanged?.Invoke();
    }

    public (long Start, long End) ExportRangeLoopOrAll() =>
        Sequence.LoopStart is long a && Sequence.LoopEnd is long b && b > a ? (a, b) : (0, Sequence.Duration);
}
