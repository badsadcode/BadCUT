using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BadCut.App.Services;

namespace BadCut.App;

/// <summary>
/// A second view of the preview picture: a pop-out window you can move and resize anywhere, or full screen on a monitor.
/// Shows the picture only (no badge or messages): the very same bitmap as the main preview (paused, scrubbing, live
/// playback), or a mirror of the prerender player during prerendered playback.
///   Double-click / F11: toggle full screen on the monitor the window is on.   Esc: leave full screen, then close.
///   Every other BadCUT shortcut (Space, arrows, J/K/L…) is passed to the main window.
/// The pop-out size and position are remembered between sessions.
/// </summary>
public sealed class PreviewOutputWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Action<KeyEventArgs> _forwardKey;
    private readonly DispatcherTimer _hideCursor = new() { Interval = TimeSpan.FromSeconds(2) };
    private Rect _floatingBounds;

    public bool IsFullScreen { get; private set; }

    public PreviewOutputWindow(Window owner, Image previewImage, MediaElement previewMedia, AppSettings settings, Action<KeyEventArgs> forwardKey)
    {
        Owner = owner;
        _settings = settings;
        _forwardKey = forwardKey;
        Title = "BadCUT — Preview";
        Background = Brushes.Black;
        ShowInTaskbar = true;
        Icon = owner.Icon;

        // The picture: the main preview's own bitmap (no copy), or a live mirror of the prerender player.
        var image = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        image.SetBinding(Image.SourceProperty, new Binding(nameof(Image.Source)) { Source = previewImage });
        image.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = previewImage });
        var media = new Rectangle { Fill = new VisualBrush(previewMedia) { Stretch = Stretch.Uniform } };
        media.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = previewMedia });
        Content = new Grid { Children = { image, media } };

        // Pop-out bounds: last time's, or a 16:9 window beside the main one.
        _floatingBounds = settings.PreviewWindow is { Width: > 100, Height: > 60 } b && IsOnSomeScreen(new Rect(b.Left, b.Top, b.Width, b.Height))
            ? new Rect(b.Left, b.Top, b.Width, b.Height)
            : new Rect(owner.Left + 80, owner.Top + 80, 960, 540 + SystemParameters.WindowCaptionHeight + 16);
        ApplyFloating();

        MouseDoubleClick += (_, _) => ToggleFullScreen();
        PreviewKeyDown += OnKey;
        MouseMove += (_, _) => { if (IsFullScreen) { Cursor = null; _hideCursor.Stop(); _hideCursor.Start(); } };
        _hideCursor.Tick += (_, _) => { _hideCursor.Stop(); if (IsFullScreen) Cursor = Cursors.None; };
        Closing += (_, _) => { if (!IsFullScreen) RememberFloating(); };
    }

    /// <summary>Full screen on the given monitor (device-pixel bounds from System.Windows.Forms.Screen).</summary>
    public void ShowFullScreenOn(System.Drawing.Rectangle screenBounds)
    {
        if (!IsVisible) Show();
        if (!IsFullScreen) RememberFloating();
        IsFullScreen = true;
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        // Put the window on that monitor, then maximize there (Windows sizes it to that monitor, whatever its DPI).
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = screenBounds.Left / dpi.DpiScaleX + 20;
        Top = screenBounds.Top / dpi.DpiScaleY + 20;
        WindowState = WindowState.Maximized;
        Cursor = Cursors.None;
        Activate();
    }

    public void ShowFloating()
    {
        IsFullScreen = false;
        ApplyFloating();
        if (!IsVisible) Show();
        Activate();
    }

    private void ToggleFullScreen()
    {
        if (IsFullScreen) { ShowFloating(); return; }
        var here = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        ShowFullScreenOn(here.Bounds);
    }

    private void ApplyFloating()
    {
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        Topmost = false;
        Cursor = null;
        Left = _floatingBounds.Left; Top = _floatingBounds.Top;
        Width = _floatingBounds.Width; Height = _floatingBounds.Height;
    }

    private void RememberFloating()
    {
        if (WindowState != WindowState.Normal || IsFullScreen) return;
        _floatingBounds = new Rect(Left, Top, Width, Height);
        _settings.PreviewWindow = new AppSettings.WindowBounds(Left, Top, Width, Height);
        _settings.Save();
    }

    private static bool IsOnSomeScreen(Rect r) =>
        System.Windows.Forms.Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new System.Drawing.Rectangle((int)r.Left, (int)r.Top, (int)Math.Max(1, r.Width), (int)Math.Max(1, r.Height))));

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { if (IsFullScreen) ShowFloating(); else Close(); e.Handled = true; return; }
        if (e.Key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None) { ToggleFullScreen(); e.Handled = true; return; }
        _forwardKey(e);                                           // Space, arrows, J/K/L… act on the editor
    }
}
