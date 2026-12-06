using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using BadCut.App.Dialogs;
using BadCut.App.Services;
using BadCut.Core.Model;
using Track = BadCut.Core.Model.Track;
using BadCut.Media;
using BadCut.Timeline;

namespace BadCut.App;

public partial class MainWindow
{
    private static readonly string[] Bins = ["All media", "Footage", "Audio", "Images", "★ Favorites", "Unused", "Missing"];
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".mts", ".m2ts", ".ts", ".flv", ".wmv", ".mxf",
        ".wav", ".flac", ".mp3", ".aac", ".m4a", ".ogg", ".opus", ".aiff", ".aif",
        ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".webp", ".exr", ".tga", ".gif",
    };
    private string _mediaKey = "";
    private Point _mediaDragStart;

    private void BuildMediaPanel()
    {
        BinList.ItemsSource = Bins;
        BinList.SelectedIndex = 0;
        BinList.SelectionChanged += (_, _) => RefreshMediaList(force: true);
        MediaSearch.TextChanged += (_, _) => RefreshMediaList(force: true);
        ImportButton.Click += (_, _) => _commands.Run("file.import");
        _assets.Updated += () =>
        {
            foreach (MediaItem item in MediaList.Items) item.Thumbnail ??= _assets.Thumbnail(item.Asset, item.Asset.Duration / 10);
        };

        MediaList.PreviewMouseLeftButtonDown += (_, e) => _mediaDragStart = e.GetPosition(MediaList);
        MediaList.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || MediaList.SelectedItems.Count == 0) return;
            var p = e.GetPosition(MediaList);
            if (Math.Abs(p.X - _mediaDragStart.X) < 6 && Math.Abs(p.Y - _mediaDragStart.Y) < 6) return;
            var ids = string.Join(";", MediaList.SelectedItems.Cast<MediaItem>().Select(m => m.Asset.Id));
            DragDrop.DoDragDrop(MediaList, new DataObject("BadCut.Media", ids), DragDropEffects.Copy);
        };
        MediaList.MouseDoubleClick += (_, _) =>       // Vegas: double-click opens the file in the Trimmer
        {
            if (MediaList.SelectedItem is MediaItem { Asset: var a }) OpenInTrimmer(a);
        };
        MediaList.Drop += async (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files) await ImportFilesAsync(files);
        };
        MediaList.KeyDown += (_, e) => { if (e.Key == Key.Delete) { RemoveSelectedMedia(); e.Handled = true; } };
        MediaList.ContextMenuOpening += (_, _) => MediaList.ContextMenu = BuildMediaContextMenu();
        MediaList.ContextMenu = new ContextMenu();

        Timeline.DropRequested += async (data, t, track) =>
        {
            if (data.GetData(Controls.PresetGallery.DataFormat) is string presetId)
            {
                if (_gallery.Find(presetId) is not { } preset) return;
                if (preset.Kind == PresetKind.Generator) UsePreset(preset, t, track);
                else if (track?.Clips.FirstOrDefault(c => c.Contains(t)) is { } onto) UsePreset(preset, target: onto);
                else if (track != null && track.Kind == (preset.IsAudio ? TrackKind.Audio : TrackKind.Video)) UsePreset(preset, track: track);   // empty space: the whole track
                else SetStatus($"Drop '{preset.Name}' onto {(preset.IsAudio ? "an audio" : "a video")} clip or track", warn: true);
                return;
            }
            List<MediaAsset> assets = [];
            TrimRange? range = null;
            if (data.GetData("BadCut.Media") is string ids)
                assets = ids.Split(';').Select(x => _s.Project.FindMedia(Guid.Parse(x))).OfType<MediaAsset>().ToList();
            else if (data.GetData(DataFormats.FileDrop) is string[] files)
                assets = await ImportFilesAsync(files);
            if (data.GetData("BadCut.TrimRange") is string r && r.Split(';') is [var a, var b])    // dragged from the Trimmer
                range = new TrimRange(long.Parse(a), long.Parse(b));
            if (assets.Count > 0) PlaceMedia(assets, t, track, range);
        };
    }

    private ContextMenu BuildMediaContextMenu()
    {
        var menu = new ContextMenu();
        var sel = MediaList.SelectedItems.Cast<MediaItem>().Select(m => m.Asset).ToList();
        void Add(string header, Action a, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        Add("Open in Trimmer", () => OpenInTrimmer(sel[0]), sel.Count == 1);
        Add("Add to timeline at playhead", AddSelectedMediaAtPlayhead, sel.Count > 0);
        Add(sel.Count == 1 && sel[0].AudioStreamCount > 1 ? $"Extract audio ({sel[0].AudioStreamCount} tracks)…" : "Extract audio…",
            () => ExtractAudio(sel[0]), sel.Count == 1 && sel[0].AudioStreamCount > 0 && !sel[0].IsMissing && _s.Tools != null);
        Add(sel.All(m => m.Favorite) && sel.Count > 0 ? "Remove from favorites" : "Add to favorites", () =>
        {
            var ids = sel.Select(m => m.Id).ToHashSet();
            bool fav = !sel.All(m => m.Favorite);
            _s.Execute("Favorite", p => { foreach (var m in p.Media.Where(m => ids.Contains(m.Id))) m.Favorite = fav; });
            RefreshMediaList(force: true);
        }, sel.Count > 0);
        Add("Add tag…", () =>
        {
            var tag = InputDialog.Ask(this, "Tag media", "Tag:", "");
            if (string.IsNullOrWhiteSpace(tag)) return;
            var ids = sel.Select(m => m.Id).ToHashSet();
            _s.Execute("Tag media", p => { foreach (var m in p.Media.Where(m => ids.Contains(m.Id) && !m.Tags.Contains(tag))) m.Tags.Add(tag.Trim()); });
        }, sel.Count > 0);
        Add("Replace / relink file…", () => ReplaceMedia(sel[0]), sel.Count == 1);
        Add("Show in Explorer", () => Process.Start("explorer.exe", $"/select,\"{sel[0].Path}\""), sel.Count == 1 && !sel[0].IsMissing);
        Add("Properties…", () => TextViewer.Show(this, sel[0].Name, DescribeMedia(sel[0])), sel.Count == 1);
        menu.Items.Add(new Separator());
        Add("Remove from project", RemoveSelectedMedia, sel.Count > 0);
        return menu;
    }

    private static string DescribeMedia(MediaAsset m) =>
        $"File:        {m.Path}\nSize:        {m.FileSize / 1048576.0:0.0} MB\nContainer:   {m.Container}\nKind:        {m.Kind}\n" +
        (m.HasVideo ? $"\nVIDEO\nCodec:       {m.VideoCodec} {m.VideoProfile}\nResolution:  {m.Width}×{m.Height}{(m.Rotation != 0 ? $" (rotated {m.Rotation}°)" : "")}\nFrame rate:  {m.FrameRate} ({m.FrameRate.ToDouble():0.###} fps){(m.IsVariableFrameRate ? "  VARIABLE" : "")}\nPixel fmt:   {m.PixelFormat}{(m.HasAlpha ? "  (alpha)" : "")}\nColour:      primaries={m.ColorPrimaries ?? "?"}  transfer={m.ColorTransfer ?? "?"}  matrix={m.ColorSpace ?? "?"}  range={m.ColorRange ?? "?"}\n" : "") +
        DescribeAudio(m) +
        $"\nDuration:    {BadCut.Core.Time.Flicks.ToSeconds(m.Duration):0.000} s\nTags:        {string.Join(", ", m.Tags)}";

    private static string DescribeAudio(MediaAsset m)
    {
        if (!m.HasAudio) return "";
        if (m.AudioStreams.Count <= 1)
            return $"\nAUDIO\nCodec:       {m.AudioCodec}\nChannels:    {m.AudioChannels}\nSample rate: {m.SampleRate} Hz\n";
        var sb = new System.Text.StringBuilder($"\nAUDIO ({m.AudioStreams.Count} tracks, each placed on its own timeline track)\n");
        for (int i = 0; i < m.AudioStreams.Count; i++)
        {
            var a = m.AudioStreams[i];
            sb.Append($"{i + 1}. {m.AudioStreamLabel(i),-12} {a.Codec}  {a.Channels} ch  {a.SampleRate} Hz\n");
        }
        return sb.ToString();
    }

    private void RefreshMediaList(bool force = false)
    {
        string bin = BinList.SelectedItem as string ?? "All media";
        string q = MediaSearch.Text.Trim();
        var used = _s.Project.Sequences.SelectMany(s => s.AllClips).Select(c => c.MediaId).ToHashSet();
        string key = bin + "|" + q + "|" + string.Join(",", _s.Project.Media.Select(m => $"{m.Id}{m.IsMissing}{m.Favorite}{m.Path.Length}{used.Contains(m.Id)}"));
        if (!force && key == _mediaKey) return;
        _mediaKey = key;
        var items = _s.Project.Media.Where(m => bin switch
        {
            "Footage" => m.Kind == MediaKind.Video,
            "Audio" => m.Kind == MediaKind.Audio,
            "Images" => m.Kind == MediaKind.Image,
            "★ Favorites" => m.Favorite,
            "Unused" => !used.Contains(m.Id),
            "Missing" => m.IsMissing,
            _ => true,
        }).Where(m => q.Length == 0 || m.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || (m.VideoCodec ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || m.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)))
          .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
          .Select(m => new MediaItem(m) { Thumbnail = _assets.Thumbnail(m, m.Duration / 10) })
          .ToList();
        MediaList.ItemsSource = items;
        BinEmptyText.Visibility = _s.Project.Media.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ImportDialog()
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Title = "Import media",
            Filter = "Media files|" + string.Join(";", MediaExtensions.Select(e => "*" + e)) + "|All files|*.*",
        };
        if (dlg.ShowDialog(this) == true) _ = ImportFilesAsync(dlg.FileNames);
    }

    /// <summary>Probes files (folders are scanned), adds them to the project in ONE undo step, returns the assets.</summary>
    private async Task<List<MediaAsset>> ImportFilesAsync(IEnumerable<string> paths)
    {
        if (_s.Tools == null) { SetStatus("Cannot import: FFmpeg not found", warn: true); return []; }
        var files = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p)) files.AddRange(Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Where(f => MediaExtensions.Contains(Path.GetExtension(f))).OrderBy(f => f));
            else files.Add(p);
        }
        var result = new List<MediaAsset>();
        var added = new List<MediaAsset>();
        var errors = new List<string>();
        int i = 0;
        foreach (var f in files)
        {
            i++;
            var existing = _s.Project.Media.FirstOrDefault(m => string.Equals(m.Path, Path.GetFullPath(f), StringComparison.OrdinalIgnoreCase));
            if (existing != null) { result.Add(existing); continue; }
            SetStatus($"Importing {i}/{files.Count}: {Path.GetFileName(f)}");
            try
            {
                var asset = await MediaProbe.ProbeAsync(_s.Tools, f);
                added.Add(asset);
                result.Add(asset);
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(f)} — {ex.Message}");
            }
        }
        if (added.Count > 0) _s.Execute(added.Count == 1 ? $"Import {added[0].Name}" : $"Import {added.Count} files", p => p.Media.AddRange(added));
        // Execute stored clones of nothing: the assets were added by reference, look them up again by id.
        result = result.Select(a => _s.Project.FindMedia(a.Id) ?? a).ToList();
        SetStatus(added.Count > 0 ? $"Imported {added.Count} file(s)" : errors.Count > 0 ? "Import failed" : "Already imported");
        if (errors.Count > 0)
            TextViewer.Show(this, "Some files could not be imported",
                "These files were skipped. BadCUT uses FFmpeg to read media; the container may be fine while the codec inside is not supported, or the file may be damaged/incomplete.\n\n" + string.Join("\n", errors));
        foreach (var a in added)
        {
            for (int s = 0; s < a.AudioStreamCount; s++) _assets.Waveform(a, s);
            _assets.Thumbnail(a, a.Duration / 10);
        }
        return result;
    }

    /// <summary>Every audio stream of a file as its own file (OBS mic / game / mix separately), in one FFmpeg run.</summary>
    private async void ExtractAudio(MediaAsset m)
    {
        string folder = Directory.Exists(_settings.LastExportFolder) ? _settings.LastExportFolder : Path.GetDirectoryName(m.Path) ?? "";
        var dlg = ExtractAudioDialog.Ask(this, m, folder);
        if (dlg == null || _s.Tools == null) return;
        _settings.LastExportFolder = dlg.Folder;
        SetStatus($"Extracting audio from {m.Name}…");
        try
        {
            var files = await Export.AudioExtractor.RunAsync(_s.Tools, m, dlg.Format, dlg.Folder, dlg.Overwrite, dlg.Streams);
            App.Log("EXTRACT", $"{m.Name}: {string.Join(", ", files)}");
            SetStatus($"Extracted {files.Count} audio file(s) to {dlg.Folder}");
            string list = string.Join(Environment.NewLine, files.Select(Path.GetFileName));
            if (MessageBox.Show(this, $"Done:{Environment.NewLine}{Environment.NewLine}{list}{Environment.NewLine}{Environment.NewLine}Show in Explorer?", "Extract audio",
                    MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                Process.Start("explorer.exe", $"/select,\"{files[0]}\"");
        }
        catch (Exception ex)
        {
            App.Log("EXTRACT", ex.ToString());
            SetStatus("Extract audio failed: " + ex.Message, warn: true);
            MessageBox.Show(this, ex.Message, "Extract audio", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddSelectedMediaAtPlayhead()
    {
        var sel = MediaList.SelectedItems.Cast<MediaItem>().Select(m => m.Asset).ToList();
        if (sel.Count > 0) PlaceMedia(sel, _s.Playhead, null);
    }

    /// <summary>Places media one after another starting at <paramref name="t"/>. Video goes to the drop track (or V1), its audio streams to A1, A2, …</summary>
    private void PlaceMedia(List<MediaAsset> assets, long t, Track? dropTrack, TrimRange? range = null)
    {
        Guid? dropId = dropTrack?.Id;
        List<Clip> created = [];
        _s.Execute(assets.Count == 1 ? $"Add {assets[0].Name}" : $"Add {assets.Count} clips", p =>
        {
            var seq = p.ActiveSequence;
            var drop = dropId is Guid d ? seq.FindTrack(d) : null;
            if (drop?.Locked == true) drop = null;
            long cursor = t;
            foreach (var a in assets)
            {
                var media = p.FindMedia(a.Id)!;
                Track? v = null;
                if (media.Kind != MediaKind.Audio)
                {
                    v = drop?.Kind == TrackKind.Video ? drop : seq.VideoTracks.LastOrDefault(x => !x.Locked) ?? EditOps.AddTrack(seq, TrackKind.Video);
                }
                // One audio track per stream (OBS-style recordings carry mix/game/mic as separate streams).
                var au = EditOps.AudioTracksFor(seq, drop?.Kind == TrackKind.Audio ? drop : null, media);
                var clips = EditOps.PlaceMediaAllStreams(p, seq, media, cursor, v, au, range: range);
                created.AddRange(clips);
                if (clips.Count > 0) cursor = clips.Max(c => c.End);
            }
        });
        _s.Select(created);
    }

    private void ReplaceMedia(MediaAsset asset)
    {
        var dlg = new OpenFileDialog { Title = $"Replace '{asset.Name}' with…" };
        if (dlg.ShowDialog(this) != true || _s.Tools == null) return;
        _ = ReplaceAsync();
        async Task ReplaceAsync()
        {
            try
            {
                var probed = await MediaProbe.ProbeAsync(_s.Tools, dlg.FileName);
                var id = asset.Id;
                _s.Execute("Replace media", p =>
                {
                    var m = p.FindMedia(id)!;
                    probed.Id = id;           // keep identity so every clip follows
                    probed.Tags = m.Tags;
                    probed.Favorite = m.Favorite;
                    probed.Bin = m.Bin;
                    p.Media[p.Media.IndexOf(m)] = probed;
                });
                _assets.Forget(id);
                RefreshMediaList(force: true);
                SetStatus($"Replaced with {probed.Name}");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Replace failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void RemoveSelectedMedia()
    {
        var ids = MediaList.SelectedItems.Cast<MediaItem>().Select(m => m.Asset.Id).ToHashSet();
        if (ids.Count == 0) return;
        int usedBy = _s.Project.Sequences.SelectMany(s => s.AllClips).Count(c => ids.Contains(c.MediaId));
        if (usedBy > 0 && MessageBox.Show(this, $"{usedBy} clip(s) on the timeline use this media. Remove the media AND those clips from the project?\n(Your files on disk are never deleted.)",
                "Remove media", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        _s.Execute("Remove media", p =>
        {
            foreach (var s in p.Sequences) foreach (var t in s.Tracks) t.Clips.RemoveAll(c => ids.Contains(c.MediaId) && c.Kind == ClipKind.Media);
            p.Media.RemoveAll(m => ids.Contains(m.Id));
        });
    }
}
