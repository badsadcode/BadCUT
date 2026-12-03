using System.IO;
using System.Windows;
using Microsoft.Win32;
using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.ProjectIO;

namespace BadCut.App;

public partial class MainWindow
{
    private const string ProjectFilter = "BadCUT project (*.badcut)|*.badcut";

    /// <summary>Returns true if it's OK to throw away the current project (saved, or user said so).</summary>
    private bool ConfirmDiscardChanges()
    {
        if (!_s.History.IsDirty || App.IsSmokeTest) return true;
        var r = MessageBox.Show(this, $"Save changes to '{_s.Project.Name}'?", "BadCUT", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        if (r == MessageBoxResult.Yes) return SaveProject(false);
        return true;
    }

    private void NewProject()
    {
        if (!ConfirmDiscardChanges()) return;
        StopPlayback();
        DiscardAutosaves();
        _s.ResetProject(Project.CreateDefault(), null);
        Timeline.ZoomToFit();
        SetStatus("New project");
    }

    private void OpenProjectDialog()
    {
        if (!ConfirmDiscardChanges()) return;
        var dlg = new OpenFileDialog { Filter = ProjectFilter, Title = "Open project" };
        if (dlg.ShowDialog(this) == true) OpenProject(dlg.FileName);
    }

    private void OpenProject(string path)
    {
        StopPlayback();
        try
        {
            var result = ProjectStore.Load(path);
            DiscardAutosaves();
            _s.ResetProject(result.Project, path);
            _settings.AddRecent(path);
            Timeline.ZoomToFit();
            foreach (var w in result.Warnings) App.Log("LOAD", w);
            SetStatus($"Opened {Path.GetFileName(path)}" + (result.WasMigrated ? " (upgraded from an older format — save to keep the upgrade)" : ""));
            if (result.MissingMedia.Count > 0 && !App.IsSmokeTest) OfferRelink(result.MissingMedia);
        }
        catch (Exception ex)
        {
            App.Log("OPEN", ex.ToString());
            if (App.IsSmokeTest) throw;
            MessageBox.Show(this, ex.Message, "Could not open project", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OfferRelink(List<MediaAsset> missing)
    {
        string list = string.Join("\n", missing.Take(8).Select(m => "  • " + m.Name)) + (missing.Count > 8 ? $"\n  …and {missing.Count - 8} more" : "");
        var r = MessageBox.Show(this, $"{missing.Count} media file(s) could not be found:\n\n{list}\n\nSearch a folder for them now? (You can also do this later from File › Relink missing media.)",
            "Missing media", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r == MessageBoxResult.Yes) RelinkMissing();
        RefreshMediaList(force: true);
    }

    /// <summary>Saves; returns false if the user cancelled or the save failed.</summary>
    private bool SaveProject(bool saveAs)
    {
        string? path = _s.ProjectPath;
        if (saveAs || path == null)
        {
            var dlg = new SaveFileDialog { Filter = ProjectFilter, FileName = MediaCollector.SafeFileName(_s.Project.Name) + ProjectStore.Extension, Title = "Save project" };
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
            if (_s.Project.Name == "Untitled") _s.Project.Name = Path.GetFileNameWithoutExtension(path);
        }
        try
        {
            ProjectStore.Save(_s.Project, path);
            _s.ProjectPath = path;
            _s.History.MarkSaved();
            if (_recoveredAutosave != null) { Recovery.Delete(_recoveredAutosave); _recoveredAutosave = null; }   // saved for real
            _settings.AddRecent(path);
            SetStatus($"Saved {Path.GetFileName(path)}");
            return true;
        }
        catch (Exception ex)
        {
            App.Log("SAVE", ex.ToString());
            // The previous file is untouched (atomic save), so say so clearly.
            MessageBox.Show(this, $"{ex.Message}\n\nYour previous saved version was NOT modified. Free some disk space or choose another location (Save As).",
                "Save failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private string? _recoveredAutosave;      // the crashed session's autosave we recovered from: kept until ours exists

    /// <summary>The current project's autosave is no longer needed (saved, closed, or replaced).</summary>
    private void DiscardAutosaves()
    {
        try { _s.Recovery.Discard(_s.Project); } catch { }
        if (_recoveredAutosave != null) { Recovery.Delete(_recoveredAutosave); _recoveredAutosave = null; }
    }

    private async Task AutosaveAsync()
    {
        if (!_s.History.IsDirty || _s.History.InTransaction) return;
        var snapshot = ProjectJson.DeepClone(_s.Project);
        string? origin = _s.ProjectPath;
        try
        {
            await Task.Run(() => _s.Recovery.Autosave(snapshot, origin));
            AutosaveText.Text = $"✓ Autosave {DateTime.Now:HH:mm}";
            if (_recoveredAutosave != null) { Recovery.Delete(_recoveredAutosave); _recoveredAutosave = null; }   // ours replaces it
        }
        catch (Exception ex)
        {
            AutosaveText.Text = "Autosave failed";
            App.Log("AUTOSAVE", ex.ToString());
        }
    }

    /// <summary>Looks for autosaves left by a crash. Returns true if a project was recovered.</summary>
    private bool OfferRecovery()
    {
        List<RecoveryCandidate> candidates;
        try { candidates = _s.Recovery.FindCandidates(); }
        catch { return false; }
        if (candidates.Count == 0) return false;
        var c = candidates[0];
        var r = MessageBox.Show(this,
            $"BadCUT found unsaved work from a session that didn't close normally:\n\n  Project: {c.ProjectName}\n  Autosaved: {c.SavedUtc.ToLocalTime():g}\n  Original file: {c.OriginalPath ?? "(never saved)"}\n\nRecover it? (Choosing No deletes this autosave.)",
            "Recover unsaved work", MessageBoxButton.YesNo, MessageBoxImage.Question);
        try
        {
            if (r == MessageBoxResult.Yes)
            {
                var load = ProjectStore.Load(c.AutosavePath);
                _s.ResetProject(load.Project, c.OriginalPath);
                _s.History.MarkUnsaved();      // recovered work is not saved anywhere permanent yet
                _recoveredAutosave = c.AutosavePath;
                SetStatus("Recovered from autosave — save to keep it");
                foreach (var other in candidates.Skip(1)) App.Log("RECOVERY", "Additional autosave kept: " + other.AutosavePath);
                if (load.MissingMedia.Count > 0) OfferRelink(load.MissingMedia);
                return true;
            }
            Recovery.Delete(c.AutosavePath);
        }
        catch (Exception ex)
        {
            App.Log("RECOVERY", ex.ToString());
        }
        return false;
    }

    private void RelinkMissing()
    {
        var missing = _s.Project.Media.Where(m => m.IsMissing).ToList();
        if (missing.Count == 0) { SetStatus("No missing media 🎉"); return; }
        var dlg = new OpenFolderDialog { Title = $"Choose a folder to search for {missing.Count} missing file(s)" };
        if (dlg.ShowDialog(this) != true) return;
        int fixedCount = 0;
        _s.Execute("Relink media", p => fixedCount = ProjectStore.RelinkFromFolder(p, dlg.FolderName));
        foreach (var m in missing) _assets.Forget(m.Id);
        SetStatus($"Relinked {fixedCount} of {missing.Count} missing file(s)", warn: fixedCount < missing.Count);
        RefreshMediaList(force: true);
    }

    private async void CollectMedia()
    {
        var plan = MediaCollector.Plan(_s.Project);
        long bytes = MediaCollector.EstimatedBytes(plan);
        var dlg = new OpenFolderDialog { Title = "Choose an EMPTY folder for the collected project" };
        if (dlg.ShowDialog(this) != true) return;
        if (Directory.EnumerateFileSystemEntries(dlg.FolderName).Any())
        {
            MessageBox.Show(this, "Please choose an empty folder so nothing gets overwritten.", "Collect media", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(this, $"Copy {plan.Count} file(s), about {bytes / 1048576.0:0.#} MB, into\n{dlg.FolderName}?\n\nOriginals are copied, never moved. A manifest.json lists every file.",
                "Collect media", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var copy = ProjectJson.DeepClone(_s.Project);
        try
        {
            SetStatus("Collecting media…");
            string folder = dlg.FolderName;
            string path = await Task.Run(() => MediaCollector.Collect(copy, folder, new Progress<double>(f => Dispatcher.BeginInvoke(() => SetStatus($"Collecting media… {f:P0}")))));
            SetStatus($"Collected project saved to {path}");
            if (MessageBox.Show(this, $"Done! Open the collected project now?\n{path}", "Collect media", MessageBoxButton.YesNo) == MessageBoxResult.Yes && ConfirmDiscardChanges())
                OpenProject(path);
        }
        catch (Exception ex)
        {
            App.Log("COLLECT", ex.ToString());
            MessageBox.Show(this, ex.Message, "Collect media failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
