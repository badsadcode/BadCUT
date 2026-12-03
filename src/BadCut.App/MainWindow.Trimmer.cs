using System.Windows.Controls;
using System.Windows.Media;
using BadCut.Core.Model;
using BadCut.Timeline;

namespace BadCut.App;

/// <summary>The Trimmer tab: open a file, mark the part you want, put just that part on the timeline (Vegas-style).</summary>
public partial class MainWindow
{
    private bool TrimmerActive => CenterTabs.SelectedItem == TrimmerTab;

    private void WireTrimmer()
    {
        TrimmerPanel.Attach(_trimmer, (m, stream) => _assets.Waveform(m, stream));
        _assets.Updated += TrimmerPanel.InvalidateWaveform;
        TrimmerPanel.AddRequested += AddFromTrimmer;
        CompositionTarget.Rendering += (_, _) => _trimmer.Tick();
        CenterTabs.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != CenterTabs) return;             // a ComboBox inside a tab, not the tabs themselves
            if (TrimmerActive) { if (_playing) StopPlayback(); TrimmerPanel.Focus(); }
            else _trimmer.Stop();
        };
    }

    /// <summary>Opens <paramref name="media"/> in the Trimmer (a clip's source range becomes the marks).</summary>
    private void OpenInTrimmer(MediaAsset media, TrimRange? range = null)
    {
        _trimmer.Open(media, range);
        CenterTabs.SelectedItem = TrimmerTab;
        TrimmerPanel.Focus();
    }

    /// <summary>A: the marked part goes on the timeline at the playhead, which then moves to its end (ready for the next).</summary>
    private void AddFromTrimmer()
    {
        if (_trimmer.Media is not { } m || _trimmer.Duration <= 0) return;
        if (_s.Project.FindMedia(m.Id) == null) { SetStatus("That file was removed from the project", warn: true); return; }
        _trimmer.Stop();
        var range = _trimmer.Selection;
        long before = _s.Playhead;
        PlaceMedia([m], before, null, range);
        var added = _s.SelectedClips.ToList();
        if (added.Count > 0) _s.Playhead = added.Max(c => c.End);
        SetStatus($"Added {m.Name} ({Core.Time.Timecode.Format(range.Length, _s.Fps)}) at {Core.Time.Timecode.Format(before, _s.Fps)}");
    }
}

/// <summary>Pan/Crop windows: one per clip, reused if already open.</summary>
public partial class MainWindow
{
    private readonly Dictionary<Guid, PanCropWindow> _panCrop = [];

    private void OpenPanCrop(Guid clipId)
    {
        if (_panCrop.TryGetValue(clipId, out var open)) { open.Activate(); return; }
        if (_playing) StopPlayback();
        var clip = _s.Sequence.AllClips.FirstOrDefault(c => c.Id == clipId);
        if (clip == null) return;
        if (_s.Playhead < clip.Start || _s.Playhead >= clip.End) _s.Playhead = clip.Start;   // the cursor lives in the clip
        var w = new PanCropWindow(this, _s, _preview, clipId);
        _panCrop[clipId] = w;
        w.Closed += (_, _) => _panCrop.Remove(clipId);
        w.Show();
    }
}
