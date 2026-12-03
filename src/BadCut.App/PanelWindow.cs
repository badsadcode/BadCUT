using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace BadCut.App;

/// <summary>
/// A BadCUT panel (Media, Inspector, Mixer, Trimmer…) in its own window, so it can live on another monitor.
/// Closing the window puts the panel back where it came from. Shortcuts typed here act on the editor (text boxes keep
/// their keys), exactly as in the main window.
/// </summary>
public sealed class PanelWindow : Window
{
    public string Key { get; }

    public PanelWindow(Window owner, string key, UIElement panel, Action<KeyEventArgs> forwardKey)
    {
        Key = key;
        Owner = owner;                                   // stays above the editor, minimises with it
        Title = $"{key} — BadCUT   (close to put it back)";
        Icon = owner.Icon;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Bg1");
        SetResourceReference(ForegroundProperty, "Text");
        Content = new Border { Child = panel, Padding = new Thickness(0, 4, 0, 0) };
        PreviewKeyDown += (_, e) => forwardKey(e);
        SourceInitialized += (_, _) => DarkTitleBar(this);
    }

    /// <summary>Takes the panel out (before it goes back into its tab).</summary>
    public UIElement? Release()
    {
        if (Content is not Border { Child: UIElement panel } border) return null;
        border.Child = null;
        return panel;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Windows 10 2004+ / 11: a dark title bar to match the editor (ignored where unsupported).</summary>
    public static void DarkTitleBar(Window w)
    {
        try
        {
            int on = 1;
            var h = new WindowInteropHelper(w).Handle;
            if (DwmSetWindowAttribute(h, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(h, 19, ref on, sizeof(int));
        }
        catch { }
    }
}
