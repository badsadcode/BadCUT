using System.IO;
using System.Windows;
using Microsoft.Win32;
using BadCut.App.Dialogs;
using BadCut.Core.Time;
using BadCut.Core;
using BadCut.Playback;
using BadCut.Timeline;

namespace BadCut.App;

/// <summary>Auto-captions (offline speech recognition) and SRT import / export.</summary>
public partial class MainWindow
{
    private CancellationTokenSource? _captionsCts;

    /// <summary>
    /// Tools › Speech engine: shows where the engine is, and lets the user download it into another folder (any
    /// drive) or point BadCUT at a folder that already has it. The choice is remembered.
    /// </summary>
    private async void ChooseSpeechEngine()
    {
        if (_captionsCts != null) return;
        await InstallSpeechEngineAsync(WhisperEngine.Locate(out _));
    }

    /// <summary>Tools › Storage: one folder for BadCUT's own files (any drive); moved at the next start.</summary>
    private void ChooseStorage()
    {
        var engine = WhisperEngine.Locate(out _);
        string? enginePath = engine != null ? Path.GetDirectoryName(Path.GetDirectoryName(engine.ModelPath)) : null;
        if (!Dialogs.StorageDialog.Ask(this, _settings.DataFolder, enginePath, out var folder)) return;
        if (DataFolders.Same(folder, _settings.DataFolder)) return;
        _settings.DataFolder = folder;
        _settings.Save();
        App.Log("STORAGE", $"Data folder chosen: {folder ?? "the Windows default"} (moves at the next start)");
        bool pending = !DataFolders.Same(folder, _settings.DataFolderInUse);
        SetStatus(pending ? "BadCUT moves its files there the next time it starts" : "Storage unchanged");
        if (pending)
            MessageBox.Show(this, $"Saved. The next time BadCUT starts, it moves its files to:\n{folder ?? "the Windows default folders"}",
                "Storage", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RememberSpeechEngineFolder(string folder)
    {
        WhisperInstaller.ChosenFolder = _settings.SpeechEngineFolder = folder;
        _settings.Save();
    }

    /// <summary>
    /// Asks where the speech engine should go (what would be downloaded, from where, how big, which licence, free space),
    /// or which folder already has it; on Download fetches it there, with progress and Cancel in the preview area.
    /// Returns the engine, or null.
    /// </summary>
    private async Task<WhisperEngine?> InstallSpeechEngineAsync(WhisperEngine? current = null)
    {
        static string Mb(long bytes) => $"{bytes / 1_000_000.0:0} MB";
        var dlg = SpeechEngineDialog.Ask(this, WhisperInstaller.Folder, current);
        if (dlg == null) return null;
        if (dlg.Chosen == SpeechEngineDialog.Choice.UseExisting)
        {
            RememberSpeechEngineFolder(dlg.Folder);
            var found = WhisperEngine.LocateIn(dlg.Folder, out _);
            App.Log("CAPTIONS", $"Speech engine folder set to {dlg.Folder}");
            SetStatus($"Auto-captions use the speech engine in {dlg.Folder}");
            return found;
        }
        RememberSpeechEngineFolder(dlg.Folder);

        var cts = _captionsCts = new CancellationTokenSource();
        PreviewProgress.Visibility = Visibility.Visible;
        PreviewProgressBar.Value = 0;
        var started = DateTime.Now;
        var progress = new Progress<WhisperInstaller.Progress>(pr =>
        {
            double f = pr.Total > 0 ? pr.Done / (double)pr.Total : 0;
            double secs = (DateTime.Now - started).TotalSeconds;
            string speed = secs > 2 && pr.Done > 0 ? $" \u00b7 {pr.Done / secs / 1_000_000:0.0} MB/s" : "";
            PreviewProgressText.Text = $"{pr.Step} {Mb(pr.Done)} of {Mb(pr.Total)}{speed}";
            PreviewProgressBar.Value = f;
        });
        try
        {
            await Task.Run(() => WhisperInstaller.InstallAsync(progress, cts.Token, folder: dlg.Folder), cts.Token);
            var engine = WhisperEngine.LocateIn(dlg.Folder, out var why);
            if (engine == null) throw new IOException("Installed, but the engine still can't be found: " + why);
            App.Log("CAPTIONS", $"Speech engine installed in {dlg.Folder} ({(DateTime.Now - started).TotalSeconds:0} s)");
            SetStatus("Speech engine installed: auto-captions are ready");
            return engine;
        }
        catch (OperationCanceledException) { SetStatus("Download cancelled: next time it continues where it stopped"); return null; }
        catch (Exception ex)
        {
            App.Log("CAPTIONS", "Install failed: " + ex);
            MessageBox.Show(this, "The speech engine couldn't be installed:\n\n" + ex.Message, "Auto-captions", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        finally
        {
            PreviewProgress.Visibility = Visibility.Collapsed;
            _captionsCts = null;
        }
    }

    private async void AutoCaptions()
    {
        if (_captionsCts != null) return;
        var engine = WhisperEngine.Locate(out _) ?? await InstallSpeechEngineAsync();
        if (engine == null) return;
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
        string work = Path.Combine(BadCut.Core.AppPaths.Temp, "captions_" + Guid.NewGuid().ToString("N")[..8]);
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
