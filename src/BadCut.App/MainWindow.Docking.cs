using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BadCut.App.Services;

namespace BadCut.App;

/// <summary>
/// Panels in their own windows (for a second monitor): drag a panel's tab out of its place, or right-click the tab, or
/// View › Panels. Closing the panel's window puts it back. Where each torn-off panel was is remembered, and a panel
/// whose monitor is gone comes back on a screen that's there. When every panel on one side is out, that side folds
/// away so the preview and timeline get the room.
/// </summary>
public partial class MainWindow
{
    private sealed class PanelSlot(string key, TabControl host, TabItem tab)
    {
        public string Key { get; } = key;
        public TabControl Host { get; } = host;
        public TabItem Tab { get; } = tab;
        public PanelWindow? Window { get; set; }
    }

    private readonly List<PanelSlot> _slots = [];
    private PanelSlot? _dragSlot;
    private Point _dragStart;
    private bool _closingMain;
    private double _leftWidthBeforeFold, _rightWidthBeforeFold;

    private void WireDocking()
    {
        foreach (var host in new[] { LeftTabs, RightTabs })
            foreach (var tab in host.Items.OfType<TabItem>()) AddSlot(host, tab);
        AddSlot(CenterTabs, TrimmerTab);
        App.Log("PANELS", $"Detachable panels: {string.Join(", ", _slots.Select(x => x.Key))}");

        AddHandler(PreviewMouseMoveEvent, new MouseEventHandler((_, e) =>
        {
            if (_dragSlot is not { } slot) return;
            if (e.LeftButton != MouseButtonState.Pressed) { _dragSlot = null; return; }
            var p = e.GetPosition(slot.Host);
            bool outside = p.X < -24 || p.Y < -24 || p.X > slot.Host.ActualWidth + 24 || p.Y > slot.Host.ActualHeight + 24;
            // Inside its own panel area, a drag only counts once it's well below the tab strip (a real "pull out").
            bool pulled = (e.GetPosition(this) - _dragStart).Length > 12 && p.Y > 90;
            if (!outside && !pulled) return;
            _dragSlot = null;
            var screen = PointToScreen(e.GetPosition(this));
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            Float(slot, new Rect(screen.X / dpi.DpiScaleX - 60, screen.Y / dpi.DpiScaleY - 16, 0, 0));
        }), handledEventsToo: true);
        AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => _dragSlot = null), handledEventsToo: true);
        // Every new press starts clean (this runs before the tab's own handler, which may set it again): a tab press
        // whose release never arrived must not turn a later drag elsewhere (a gallery tile…) into pulling the tab out.
        AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => _dragSlot = null), handledEventsToo: true);

        // Last session's torn-off panels, once the window has its size.
        Loaded += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            foreach (var saved in _settings.FloatingPanels.ToList())
                if (_slots.FirstOrDefault(s => s.Key == saved.Key) is { } slot)
                    Float(slot, new Rect(saved.Left, saved.Top, saved.Width, saved.Height), saved.Maximized, remember: false);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void AddSlot(TabControl host, TabItem tab)
    {
        string key = tab.Header is StackPanel sp ? sp.Children.OfType<TextBlock>().LastOrDefault()?.Text ?? "Panel" : tab.Header?.ToString() ?? "Panel";
        var slot = new PanelSlot(key, host, tab);
        _slots.Add(slot);
        tab.ToolTip = "Drag this tab out (or right-click it) to give the panel its own window, e.g. on another monitor";
        var menu = new ContextMenu();
        var pop = new MenuItem { Header = $"Open {key} in its own window" };
        pop.Click += (_, _) => Float(slot, null);
        menu.Items.Add(pop);
        // Something above the tabs marks their mouse presses handled, so listen to handled events too, and open the
        // menu ourselves.
        // Presses inside the panel's CONTENT are routed through its tab too (logical tree): only a press on the tab
        // header itself may start pulling the panel out, or open the tab's menu.
        tab.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (!OnHeader(tab, e.OriginalSource)) return;
            _dragSlot = slot; _dragStart = e.GetPosition(this);
        }), handledEventsToo: true);
        // Opened on the press (the release doesn't reliably reach the tab), a moment later so the release can't close it.
        tab.AddHandler(PreviewMouseRightButtonDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (!OnHeader(tab, e.OriginalSource)) return;                  // a right-click inside the panel keeps its own menus
            e.Handled = true;
            Dispatcher.BeginInvoke(() => { menu.PlacementTarget = tab; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; menu.IsOpen = true; },
                System.Windows.Threading.DispatcherPriority.Input);
        }), handledEventsToo: true);
    }

    /// <summary>Takes a panel out of its tab into its own window (at <paramref name="at"/>'s top-left, sized like the panel when no size).</summary>
    private void Float(PanelSlot slot, Rect? at, bool maximized = false, bool remember = true)
    {
        if (slot.Window != null) { slot.Window.Activate(); return; }
        if (slot.Tab.Content is not UIElement panel) return;
        double w = Math.Max(380, slot.Host.ActualWidth), h = Math.Max(460, slot.Host.ActualHeight);
        if (slot.Tab == TrimmerTab) { w = Math.Max(w, 900); h = Math.Max(h, 560); }

        slot.Tab.Content = null;
        slot.Tab.Visibility = Visibility.Collapsed;
        if (slot.Host.SelectedItem == slot.Tab || slot.Host.SelectedItem == null)
            slot.Host.SelectedItem = slot.Host.Items.OfType<TabItem>().FirstOrDefault(t => t.Visibility == Visibility.Visible);

        var window = new PanelWindow(this, slot.Key, panel, e => OnPreviewKeyDown(this, e));
        double step = 32 * _slots.Count(x => x.Window != null);                     // cascade, so new windows don't hide each other
        var near = new Rect(Left + 60 + step, Top + 60 + step, w, h);
        var bounds = at is { } r && r.Width > 100 && r.Height > 100 ? r : at is { } p ? new Rect(p.Left, p.Top, w, h) : near;
        if (!IsOnSomeScreen(bounds)) bounds = near;                                  // its monitor is gone: bring it here
        window.Left = bounds.Left; window.Top = bounds.Top; window.Width = bounds.Width; window.Height = bounds.Height;
        window.Closed += (_, _) => { if (!_closingMain) PutBack(slot); };
        if (slot.Tab == TrimmerTab)
        {
            // Like switching to the Trimmer tab: the timeline stops; leaving the Trimmer stops its player.
            window.Activated += (_, _) => { if (_playing) StopPlayback(); };
            window.Deactivated += (_, _) => _trimmer.Stop();
        }
        slot.Window = window;
        window.Show();
        if (maximized) window.WindowState = WindowState.Maximized;
        FoldEmptySides();
        if (remember) SaveFloatingLayout();
        SetStatus($"{slot.Key} is in its own window: close it to put it back");
    }

    /// <summary>Puts a torn-off panel back into its tab.</summary>
    private void PutBack(PanelSlot slot)
    {
        if (slot.Window is not { } window) return;
        slot.Window = null;
        var panel = window.Release();
        if (window.IsVisible) window.Close();
        slot.Tab.Content = panel;
        slot.Tab.Visibility = Visibility.Visible;
        FoldEmptySides();
        slot.Host.SelectedItem = slot.Tab;
        SaveFloatingLayout();
    }

    private void DockAll()
    {
        foreach (var s in _slots.Where(s => s.Window != null).ToList()) PutBack(s);
    }

    /// <summary>A side whose panels are all out folds away (and comes back at its old width).</summary>
    private void FoldEmptySides()
    {
        var grid = (Grid)LeftTabs.Parent;
        void Side(TabControl host, ColumnDefinition col, ColumnDefinition splitter, ref double before, double min)
        {
            bool empty = host.Items.OfType<TabItem>().All(t => t.Visibility != Visibility.Visible);
            if (empty && col.MinWidth > 0)
            {
                before = col.ActualWidth;
                col.MinWidth = 0; col.Width = new GridLength(0); splitter.Width = new GridLength(0);
                host.Visibility = Visibility.Collapsed;
            }
            else if (!empty && col.MinWidth == 0)
            {
                col.MinWidth = min; col.Width = new GridLength(Math.Max(min, before)); splitter.Width = new GridLength(5);
                host.Visibility = Visibility.Visible;
            }
        }
        Side(LeftTabs, LeftCol, grid.ColumnDefinitions[1], ref _leftWidthBeforeFold, 240);
        Side(RightTabs, RightCol, grid.ColumnDefinitions[3], ref _rightWidthBeforeFold, 280);
    }

    /// <summary>Widths to remember for the docked sides (a folded side keeps its width from before).</summary>
    private double LeftWidthToSave => LeftCol.MinWidth == 0 ? _leftWidthBeforeFold : LeftCol.ActualWidth;
    private double RightWidthToSave => RightCol.MinWidth == 0 ? _rightWidthBeforeFold : RightCol.ActualWidth;

    private void SaveFloatingLayout()
    {
        _settings.FloatingPanels = _slots.Where(s => s.Window != null).Select(s =>
        {
            var w = s.Window!;
            var r = w.WindowState == WindowState.Normal ? new Rect(w.Left, w.Top, w.Width, w.Height) : w.RestoreBounds;
            return new AppSettings.FloatingPanel(s.Key, r.Left, r.Top, r.Width, r.Height, w.WindowState == WindowState.Maximized);
        }).ToList();
        _settings.Save();
    }

    /// <summary>Shows a panel: selects its tab, or (when it's in its own window) brings that window up if asked.</summary>
    private void ShowPanel(TabItem tab, bool activateWindow = false)
    {
        var slot = _slots.FirstOrDefault(s => s.Tab == tab);
        if (slot?.Window is { } w)
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            if (activateWindow) w.Activate();
            return;
        }
        if (tab.Host() is { } host) host.SelectedItem = tab;
    }

    private void ShowInspector() => ShowPanel((TabItem)RightTabs.Items[0]);

    /// <summary>View › Panels: each panel's window on or off, and "put them all back".</summary>
    private void BuildPanelsMenu(MenuItem view)
    {
        var panels = new MenuItem { Header = "Panels in their own windows" };
        panels.SubmenuOpened += (_, e) =>
        {
            if (e.OriginalSource != panels) return;
            panels.Items.Clear();
            foreach (var slot in _slots)
            {
                var s = slot;
                var mi = new MenuItem { Header = s.Key, IsCheckable = true, IsChecked = s.Window != null };
                mi.Click += (_, _) => { if (s.Window != null) PutBack(s); else Float(s, null); };
                panels.Items.Add(mi);
            }
            panels.Items.Add(new Separator());
            var all = new MenuItem { Header = "Put all panels back", IsEnabled = _slots.Any(s => s.Window != null) };
            all.Click += (_, _) => DockAll();
            panels.Items.Add(all);
        };
        panels.Items.Add(new MenuItem());                    // so the submenu arrow shows; filled when opened
        view.Items.Add(panels);
    }

    /// <summary>True when <paramref name="source"/> is part of the tab's header (its visual tree), not the panel's content.</summary>
    private static bool OnHeader(TabItem tab, object source)
    {
        for (var d = source as DependencyObject; d != null; d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d == tab) return true;
            if (d is TabControl) return false;                            // reached the panel area first: it's content
        }
        return false;
    }

    private static bool IsOnSomeScreen(Rect r) =>
        System.Windows.Forms.Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(
            new System.Drawing.Rectangle((int)r.Left + 40, (int)r.Top + 10, (int)Math.Max(1, r.Width - 80), 40)));   // the title bar must be reachable
}

internal static class TabItemExtensions
{
    public static TabControl? Host(this TabItem tab) => ItemsControl.ItemsControlFromItemContainer(tab) as TabControl;
}
