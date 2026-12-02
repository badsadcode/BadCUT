using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Media;

namespace BadCut.App.Services;

/// <summary>
/// Async thumbnail + waveform provider for the UI. Requests never block: they return what's in memory
/// (or null) and schedule background generation; <see cref="Updated"/> fires so views redraw.
/// Generation is throttled so scrolling a big timeline doesn't spawn 200 FFmpeg processes.
/// </summary>
public sealed class AssetService
{
    private readonly EditorSession _s;
    private readonly Dispatcher _ui;
    private readonly Dictionary<string, BitmapSource?> _thumbs = [];
    private readonly Dictionary<(Guid Media, int Stream), float[]?> _waves = [];
    private readonly HashSet<string> _pending = [];
    private readonly SemaphoreSlim _gate = new(2);
    private bool _updateQueued;

    public AssetService(EditorSession s, Dispatcher ui)
    {
        _s = s;
        _ui = ui;
    }

    public event Action? Updated;

    /// <summary>Thumbnail at a source time, quantized to 1 s buckets for cache efficiency.</summary>
    public BitmapSource? Thumbnail(MediaAsset m, long sourceTime, int width = 160)
    {
        if (_s.Tools == null || !m.HasVideo || m.IsMissing) return null;
        long bucket = m.Kind == MediaKind.Image ? 0 : Math.Max(0, sourceTime / Flicks.PerSecond);
        string key = $"{m.Id}:{bucket}:{width}";
        lock (_thumbs)
        {
            if (_thumbs.TryGetValue(key, out var bmp)) return bmp;
            if (!_pending.Add(key)) return null;
        }
        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            BitmapSource? result = null;
            try
            {
                var path = await _s.Cache.GetThumbnailAsync(_s.Tools, m, bucket * Flicks.PerSecond + (m.Kind == MediaKind.Image ? 0 : Flicks.PerSecond / 10), width).ConfigureAwait(false);
                if (path != null) result = LoadFrozen(path);
            }
            catch (Exception ex)
            {
                App.Log("THUMB", ex.Message);
            }
            finally
            {
                _gate.Release();
            }
            lock (_thumbs) { _thumbs[key] = result; _pending.Remove(key); }
            QueueUpdate();
        });
        return null;
    }

    public float[]? Waveform(MediaAsset m, int audioStream = 0)
    {
        if (_s.Tools == null || !m.HasAudio || m.IsMissing) return null;
        string key = $"w:{m.Id}:{audioStream}";
        lock (_waves)
        {
            if (_waves.TryGetValue((m.Id, audioStream), out var w)) return w;
            if (!_pending.Add(key)) return null;
        }
        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            float[]? peaks = null;
            try { peaks = await _s.Cache.GetWaveformAsync(_s.Tools, m, audioStream).ConfigureAwait(false); }
            catch (Exception ex) { App.Log("WAVE", ex.Message); }
            finally { _gate.Release(); }
            lock (_waves) { _waves[(m.Id, audioStream)] = peaks; _pending.Remove(key); }
            QueueUpdate();
        });
        return null;
    }

    public void Forget(Guid mediaId)
    {
        lock (_waves) foreach (var k in _waves.Keys.Where(k => k.Media == mediaId).ToList()) _waves.Remove(k);
        lock (_thumbs) foreach (var k in _thumbs.Keys.Where(k => k.StartsWith(mediaId.ToString())).ToList()) _thumbs.Remove(k);
    }

    public static BitmapSource LoadFrozen(string path)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public static BitmapSource LoadFrozen(byte[] png)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(png);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void QueueUpdate()
    {
        // Coalesce many completions into one redraw.
        lock (_pending)
        {
            if (_updateQueued) return;
            _updateQueued = true;
        }
        _ui.BeginInvoke(DispatcherPriority.Background, () =>
        {
            lock (_pending) _updateQueued = false;
            Updated?.Invoke();
        });
    }
}
