using System.Windows;
using BadCut.App.Dialogs;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Playback;

namespace BadCut.App;

/// <summary>Auto-ducking: the music dips under the voice (see <see cref="AutoDuck"/>).</summary>
public partial class MainWindow
{
    private DuckSettings _lastDuck = new();
    private bool _ducking;

    private async void AutoDuckMusic()
    {
        if (_ducking) return;
        if (!_s.Sequence.AudioTracks.Any(t => t.Clips.Count > 0)) { SetStatus("No audio on the timeline to duck"); return; }
        // Preferred music tracks: the selected audio track, or the tracks of the selected audio clips.
        var preferred = new HashSet<Guid>();
        if (_s.SelectedTrackId is Guid tid && _s.Sequence.FindTrack(tid) is { Kind: TrackKind.Audio }) preferred.Add(tid);
        foreach (var t in _s.Sequence.AudioTracks) if (t.Clips.Any(c => _s.SelectedClipIds.Contains(c.Id))) preferred.Add(t.Id);

        var dlg = DuckDialog.Ask(this, _s.Sequence, preferred, _lastDuck);
        if (dlg == null) return;
        var settings = _lastDuck = dlg.Settings;
        var music = dlg.MusicTracks.ToHashSet();
        var voice = dlg.VoiceTracks.ToList();
        if (_playing) StopPlayback();

        _ducking = true;
        try
        {
            var snapshot = _preview.LiveSnapshot();
            var seqId = _s.Sequence.Id;
            SetStatus("Auto-duck: listening to the voice…");
            var progress = new Progress<double>(f => SetStatus($"Auto-duck: listening to the voice… {f:P0}"));
            var levels = await Task.Run(() => AutoDuck.VoiceLevels(snapshot, seqId, voice, progress));
            var regions = AutoDuck.SpeechRegions(levels, settings);
            if (regions.Count == 0)
            {
                SetStatus($"Auto-duck: no voice louder than {settings.ThresholdDb:0} dB found. Try a more sensitive setting.", warn: true);
                return;
            }
            var env = AutoDuck.Envelope(regions, settings);
            int ducked = 0;
            _s.Execute("Auto-duck music", p =>
            {
                foreach (var t in p.ActiveSequence.AudioTracks.Where(t => music.Contains(t.Id) && !t.Locked))
                    foreach (var c in t.Clips.Where(c => c.Kind == ClipKind.Media))
                        if (AutoDuck.ApplyToClip(c, env)) ducked++;
            });
            double talk = regions.Sum(r => Flicks.ToSeconds(r.End - r.Start));
            App.Log("DUCK", $"{regions.Count} voice regions ({talk:0.0} s), {ducked} clips ducked by {settings.DuckDb:0} dB, threshold {settings.ThresholdDb:0} dB");
            SetStatus(ducked == 0
                ? "Auto-duck: voice found, but no music clip plays under it"
                : $"Auto-duck: {ducked} music clip(s) dip {-settings.DuckDb:0} dB under {regions.Count} stretch(es) of voice ({talk:0} s). Ctrl+Z to undo.");
        }
        catch (Exception ex)
        {
            App.Log("DUCK", ex.ToString());
            SetStatus("Auto-duck failed: " + ex.Message, warn: true);
        }
        finally { _ducking = false; }
    }
}
