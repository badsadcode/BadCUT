using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NoorCut.App.Dialogs;

/// <summary>Shared look for small dark dialogs (built in code to keep XAML lean).</summary>
public class DialogBase : Window
{
    protected DialogBase(Window owner, string title, double width)
    {
        Owner = owner;
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = (System.Windows.Media.Brush)Application.Current.Resources["Bg1"];
        Foreground = (System.Windows.Media.Brush)Application.Current.Resources["Text"];
        FontFamily = (System.Windows.Media.FontFamily)Application.Current.Resources["UiFont"];
        FontSize = 12.5;
        UseLayoutRounding = true;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; } };
    }

    protected static StackPanel Buttons(params Button[] buttons)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        foreach (var b in buttons) { b.Margin = new Thickness(6, 0, 0, 0); sp.Children.Add(b); }
        return sp;
    }

    protected static Button Primary(string text) => new() { Content = text, Style = (Style)Application.Current.Resources["AccentButton"], IsDefault = true };
    protected static Button Secondary(string text) => new() { Content = text, Style = (Style)Application.Current.Resources["SecondaryButton"], IsCancel = true };
}

public sealed class InputDialog : DialogBase
{
    private readonly TextBox _box;

    private InputDialog(Window owner, string title, string prompt, string value) : base(owner, title, 420)
    {
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 8) });
        _box = new TextBox { Text = value };
        sp.Children.Add(_box);
        var ok = Primary("OK");
        ok.Click += (_, _) => DialogResult = true;
        sp.Children.Add(Buttons(Secondary("Cancel"), ok));
        Content = sp;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }

    /// <summary>Returns the entered text, or null if cancelled.</summary>
    public static string? Ask(Window owner, string title, string prompt, string value)
    {
        var d = new InputDialog(owner, title, prompt, value);
        return d.ShowDialog() == true ? d._box.Text.Trim() : null;
    }
}

public sealed class TextViewer : DialogBase
{
    private TextViewer(Window owner, string title, string text) : base(owner, title, 760)
    {
        SizeToContent = SizeToContent.Manual;
        Height = 560;
        ResizeMode = ResizeMode.CanResize;
        var dp = new DockPanel { Margin = new Thickness(14) };
        var close = Primary("Close");
        close.Click += (_, _) => Close();
        var copy = Secondary("Copy");
        copy.IsCancel = false;
        copy.Click += (_, _) => Clipboard.SetText(text);
        var buttons = Buttons(copy, close);
        DockPanel.SetDock(buttons, Dock.Bottom);
        dp.Children.Add(buttons);
        dp.Children.Add(new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top,
            FontFamily = (System.Windows.Media.FontFamily)Application.Current.Resources["MonoFont"], FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, AcceptsReturn = true,
        });
        Content = dp;
    }

    public static void Show(Window owner, string title, string text) => new TextViewer(owner, title, text).ShowDialog();
}

/// <summary>Searchable list of every command (Ctrl+Shift+P).</summary>
public sealed class CommandPalette : DialogBase
{
    private readonly ListBox _list = new() { Height = 340, Margin = new Thickness(0, 8, 0, 0) };
    private readonly List<Services.EditorCommand> _all;
    private string? _chosen;

    private CommandPalette(Window owner, IEnumerable<Services.EditorCommand> commands) : base(owner, "Command palette", 560)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = owner.Left + (owner.ActualWidth - 560) / 2;
        Top = owner.Top + 70;
        _all = commands.ToList();
        var sp = new StackPanel { Margin = new Thickness(12) };
        var box = new TextBox { Padding = new Thickness(8, 6, 8, 6), FontSize = 14 };
        sp.Children.Add(box);
        sp.Children.Add(_list);
        Content = sp;
        box.TextChanged += (_, _) => Filter(box.Text);
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Down) { _list.SelectedIndex = Math.Min(_list.Items.Count - 1, _list.SelectedIndex + 1); _list.ScrollIntoView(_list.SelectedItem); e.Handled = true; }
            if (e.Key == Key.Up) { _list.SelectedIndex = Math.Max(0, _list.SelectedIndex - 1); _list.ScrollIntoView(_list.SelectedItem); e.Handled = true; }
            if (e.Key == Key.Enter) { Choose(); e.Handled = true; }
        };
        _list.MouseDoubleClick += (_, _) => Choose();
        Filter("");
        Loaded += (_, _) => box.Focus();
    }

    private void Filter(string q)
    {
        var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var items = _all.Where(c => words.All(w => (c.Category + " " + c.Title).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Select(c =>
            {
                var g = new Grid { Tag = c.Id };
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var t = new TextBlock();
                t.Inlines.Add(new System.Windows.Documents.Run(c.Category + ": ") { Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextDim"] });
                t.Inlines.Add(new System.Windows.Documents.Run(c.Title));
                g.Children.Add(t);
                var k = new TextBlock { Text = c.GestureText, Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextFaint"] };
                Grid.SetColumn(k, 1);
                g.Children.Add(k);
                return g;
            }).ToList();
        _list.ItemsSource = items;
        _list.SelectedIndex = items.Count > 0 ? 0 : -1;
    }

    private void Choose()
    {
        if (_list.SelectedItem is Grid g) { _chosen = (string)g.Tag; DialogResult = true; }
    }

    public static string? Show(Window owner, IEnumerable<Services.EditorCommand> commands)
    {
        var d = new CommandPalette(owner, commands);
        return d.ShowDialog() == true ? d._chosen : null;
    }
}
