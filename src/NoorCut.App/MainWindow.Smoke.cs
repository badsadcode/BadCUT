using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NoorCut.Core.Time;

namespace NoorCut.App;

public partial class MainWindow
{
    /// <summary>
    /// CI smoke test: proves the real WPF app starts on Windows, loads a project, renders a preview frame
    /// through FFmpeg, runs edit commands through the same paths as the keyboard, and draws its UI.
    /// Writes smoke-report.json + screenshot PNGs to <paramref name="outDir"/>. Exit code 0 = pass.
    /// </summary>
    public async Task<int> RunSmokeTestAsync(string outDir, string? project)
    {
        Directory.CreateDirectory(outDir);
        var report = new Dictionary<string, object?>();
        var sw = Stopwatch.StartNew();
        int code = 0;
        try
        {
            Width = 1600; Height = 900; Left = 0; Top = 0;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            report["ffmpegFound"] = _s.Tools != null;
            if (project != null)
            {
                OpenProject(project);
                report["projectLoaded"] = _s.Project.Name;
                report["clips"] = _s.Sequence.AllClips.Count();
                report["missingMedia"] = _s.Project.Media.Count(m => m.IsMissing);
            }
            Timeline.ZoomToFit();
            _s.Playhead = Flicks.FromSeconds(3);
            var first = _s.Sequence.AllClips.FirstOrDefault(c => c.Start <= _s.Playhead && c.End > _s.Playhead);
            if (first != null) _s.Select([first]);

            // Wait for an exact preview frame (FFmpeg render path).
            var wait = Stopwatch.StartNew();
            while (PreviewImage.Source == null && wait.Elapsed < TimeSpan.FromSeconds(90)) await Task.Delay(250);
            report["previewFrameRendered"] = PreviewImage.Source != null;
            report["previewWaitSeconds"] = Math.Round(wait.Elapsed.TotalSeconds, 2);
            if (PreviewImage.Source == null) code = 2;

            // Exercise editing through the command registry (same path as keyboard shortcuts).
            int before = _s.Sequence.AllClips.Count();
            _commands.Run("edit.split");
            int afterSplit = _s.Sequence.AllClips.Count();
            _commands.Run("edit.undo");
            int afterUndo = _s.Sequence.AllClips.Count();
            report["splitAddedClips"] = afterSplit - before;
            report["undoRestored"] = afterUndo == before;
            if (afterUndo != before || (project != null && afterSplit <= before)) code = code == 0 ? 4 : code;

            await Task.Delay(1500);   // let thumbnails/waveforms arrive
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Screenshot(Path.Combine(outDir, "noorcut-main-window.png"));
            RightTabs.SelectedIndex = 1;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Screenshot(Path.Combine(outDir, "noorcut-audio-mixer.png"));
            RightTabs.SelectedIndex = 0;
            report["statusGpu"] = StatusGpu.Text;
        }
        catch (Exception ex)
        {
            report["exception"] = ex.ToString();
            code = 1;
        }
        report["exitCode"] = code;
        report["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1);
        File.WriteAllText(Path.Combine(outDir, "smoke-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return code;
    }

    private void Screenshot(string path)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var root = (FrameworkElement)Content;
        int w = (int)(root.ActualWidth * dpi.DpiScaleX), h = (int)(root.ActualHeight * dpi.DpiScaleY);
        var rtb = new RenderTargetBitmap(w, h, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
