using System.IO;
using System.Windows;
using Microsoft.Win32;
using BadCut.App.Dialogs;
using BadCut.Core.Time;
using BadCut.Playback;
using BadCut.Timeline;

namespace BadCut.App;

/// <summary>Auto-captions (offline speech recognition) and SRT import / export.</summary>
public partial class MainWindow
{
    private CancellationTokenSource? _captionsCts;

    private async void AutoCaptions()
    {
        if (_captionsCts != null) return;
        var engine = WhisperEngine.Locate(out var why);
        if (engine == null)
        {
            MessageBox.Show(this, why + "\n\nAuto-captions use whisper.cpp, a free offline speech recogniser. Put its Windows build and a model " +
                "(e.g. ggml-large-v3-turbo-q5_0.bin) in a \"whisper\" folder next to BadCUT. (A one-click download is planned.)",
                "Auto-captions", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!_s.Sequence.AudioTracks.Any(t => t.Clips.Count > 0)) { SetStatus("No audio on the timeline to caption"); return; }
        var dlg = CaptionsDialog.Ask(this, _s.Project, _s.Sequence, engine, _settings.CaptionLanguage, _settings.CaptionPrompt);
        if (dlg == null) return;
        _settings.CaptionLanguage = dlg.Language;
        _settings.CaptionPrompt = dlg.Prompt;
        if (_playing) StopPlayback();

        var seq = _s.Sequence;
        long from = dlg.SelectionOnly && seq.LoopStart is long a ? a : 0;
        long to = dlg.SelectionOnly && seq.LoopEnd is long b ? b : seq.Duration;
        var snapshot = _preview.LiveSnapshot();
        var cts = _captionsCts = new CancellationTokenSource();
        string work = Path.Combine(Path.GetTempPath(), "BadCUT", "captions_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var started = DateTime.Now;
        PreviewProgress.Visibility = Visibility.Visible;
        PreviewProgressBar.Value = 0;
        void Show(string text, double f) { PreviewProgressText.Text = text; PreviewProgressBar.Value = f; }
        try
        {
            Show("Captions: gathering the speech…", 0);
            string wav = Path.Combine(work, "speech.wav");
            var voice = dlg.VoiceTracks.ToList();
            var gather = new Progress<double>(f => Show($"Captions: gathering the speech… {f:P0}", f * 0.1));
            await Task.Run(() => SpeechToText.WriteVoiceWav(snapshot, seq.Id, voice, from, to, wav, gather, cts.Token), cts.Token);

            var listen = new Progress<double>(f => Show($"Captions: listening ({engine.ModelName})… {f:P0}", 0.1 + f * 0.9));
            var (words, lang) = await SpeechToText.TranscribeAsync(engine, wav, dlg.Language, dlg.Prompt, from, listen, cts.Token);
            var captions = Captions.Group(Captions.ApplySpellings(words, dlg.Prompt), dlg.Layout);
            if (captions.Count == 0) { SetStatus("Auto-captions: no speech found in that range", warn: true); return; }
            int made = 0;
            _s.Execute("Auto-captions", p => made = Captions.Place(p, p.ActiveSequence, captions, from, to).Count);
            var took = DateTime.Now - started;
            App.Log("CAPTIONS", $"{made} captions, {words.Count} words, language {lang}, model {engine.ModelName}, {Flicks.ToSeconds(to - from):0.0} s of timeline in {took.TotalSeconds:0.0} s");
            SetStatus($"Auto-captions: {made} captions ({LanguageName(lang)}) in {took:m\\:ss}. Edit any of them in the Inspector; File › Export captions writes an SRT.");
            _ = Task.Run(() => _preview.PrewarmTitles());                 // draw them once now, so playback doesn't wait
        }
        catch (OperationCanceledException) { SetStatus("Auto-captions cancelled"); }
        catch (Exception ex)
        {
            App.Log("CAPTIONS", ex.ToString());
            SetStatus("Auto-captions failed: " + ex.Message, warn: true);
            MessageBox.Show(this, ex.Message, "Auto-captions", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            PreviewProgress.Visibility = Visibility.Collapsed;
            _captionsCts = null;
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static string LanguageName(string code) =>
        CaptionsDialog.Languages.FirstOrDefault(l => l.Code == code).Name ?? (code.Length > 0 ? code : "unknown language");

    private void ExportCaptions()
    {
        var caps = Captions.FromTrack(_s.Sequence);
        if (caps.Count == 0) { SetStatus("No captions to export (they live on the \"Captions\" track)"); return; }
        var dlg = new SaveFileDialog { Filter = "SubRip subtitles|*.srt", FileName = Export.Stems.SafeName(_s.Project.Name) + ".srt", Title = "Export captions" };
        if (dlg.ShowDialog(this) != true) return;
        bool selection = _s.Sequence.LoopEnd > _s.Sequence.LoopStart && MessageBox.Show(this,
            "Export only the captions in the time selection (timed from its start, to go with a \"Selection\" export)?", "Export captions",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        long a = selection ? _s.Sequence.LoopStart!.Value : 0, b = selection ? _s.Sequence.LoopEnd!.Value : long.MaxValue;
        var chosen = caps.Where(c => c.End > a && c.Start < b).Select(c => c with { Start = Math.Max(c.Start, a), End = Math.Min(c.End, b) }).ToList();
        File.WriteAllText(dlg.FileName, Captions.ToSrt(chosen, a), new System.Text.UTF8Encoding(false));
        SetStatus($"Exported {chosen.Count} captions to {Path.GetFileName(dlg.FileName)}");
    }

    private void ImportCaptions()
    {
        var dlg = new OpenFileDialog { Filter = "Subtitles (*.srt;*.vtt)|*.srt;*.vtt|All files|*.*", Title = "Import captions" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var caps = Captions.ParseSrt(File.ReadAllText(dlg.FileName));
            if (caps.Count == 0) { SetStatus("No captions found in that file", warn: true); return; }
            long at = FrameRates.SnapToFrame(_s.Playhead, _s.Fps);
            var shifted = caps.Select(c => c with { Start = c.Start + at, End = c.End + at }).ToList();
            int made = 0;
            _s.Execute("Import captions", p => made = Captions.Place(p, p.ActiveSequence, shifted, shifted[0].Start, shifted[^1].End + 1).Count);
            SetStatus($"Imported {made} captions at {Timecode.Format(at, _s.Fps)}");
            _ = Task.Run(() => _preview.PrewarmTitles());
        }
        catch (Exception ex) { SetStatus("Import captions failed: " + ex.Message, warn: true); }
    }
}
