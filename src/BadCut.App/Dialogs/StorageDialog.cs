using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using BadCut.App.Services;
using BadCut.Core;

namespace BadCut.App.Dialogs;

/// <summary>
/// Tools › Storage: where BadCUT keeps its own files (working files, logs, autosaves, cache), shown with their sizes,
/// and one folder on any drive to move them all to. The move happens at the next start (see <see cref="StorageMove"/>).
/// </summary>
public sealed class StorageDialog : DialogBase
{
    private readonly TextBox _folder = new();
    private readonly TextBlock _note = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0) };

    /// <summary>The folder chosen (null = the Windows defaults).</summary>
    public string? Folder { get; private set; }

    private static string Size(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1_000_000_000.0:0.0} GB" : $"{bytes / 1_000_000.0:0} MB";

    private StorageDialog(Window owner, string? wanted, string? speechEngine) : base(owner, "Storage: where BadCUT keeps its files", 600)
    {
        var dim = (Style)Application.Current.Resources["Dim"];
        var root = new StackPanel { Margin = new Thickness(16) };
        var now = DataFolders.For(AppPaths.DataFolder);
        root.Children.Add(new TextBlock { Text = "BadCUT's own files are now in:", FontWeight = FontWeights.SemiBold });
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void Row(string what, string path, bool size = true)
        {
            int r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition());
            var a = new TextBlock { Text = what, Margin = new Thickness(0, 1, 12, 1) };
            var b = new TextBlock { Text = path, Style = dim, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = path, Margin = new Thickness(0, 1, 12, 1) };
            var c = new TextBlock { Text = size ? Size(DataFolders.SizeOf(path)) : "", Style = dim, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 1, 0, 1) };
            Grid.SetRow(a, r); Grid.SetRow(b, r); Grid.SetRow(c, r);
            Grid.SetColumn(b, 1); Grid.SetColumn(c, 2);
            grid.Children.Add(a); grid.Children.Add(b); grid.Children.Add(c);
        }
        Row("Working files", now.Temp);
        Row("Cache", now.Cache);
        Row("Autosaves", now.Autosave);
        Row("Logs", now.Logs);
        if (speechEngine != null) Row("Speech engine", speechEngine);
        Row("Settings (stay here)", AppSettings.Folder, size: false);
        root.Children.Add(grid);

        root.Children.Add(new TextBlock { Text = "Keep them all in this folder (any drive):", Margin = new Thickness(0, 14, 0, 4) });
        var row = new DockPanel();
        var browse = new Button { Content = "Browse…", Style = (Style)Application.Current.Resources["SecondaryButton"], Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var d = new OpenFolderDialog { Title = "Where should BadCUT keep its files?" };
            if (d.ShowDialog(this) == true) _folder.Text = DataFolders.IsUsable(d.FolderName) ? d.FolderName : Path.Combine(d.FolderName, "BadCUT data");
        };
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        _folder.Text = wanted ?? "";
        _folder.TextChanged += (_, _) => Update();
        _folder.GotKeyboardFocus += (_, _) => _folder.SelectAll();
        row.Children.Add(_folder);
        root.Children.Add(row);
        _note.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        root.Children.Add(_note);
        root.Children.Add(new TextBlock
        {
            Text = "The move happens the next time BadCUT starts: autosaves and logs go with it; the cache (thumbnails, waveforms, " +
                   "previews) and working files are deleted from the old place and rebuilt when needed. Your projects and media are " +
                   "never moved, and the speech engine keeps its own setting (Tools › Speech engine).",
            Style = dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
        });

        var defaults = new Button { Content = "Windows default", Style = (Style)Application.Current.Resources["SecondaryButton"], ToolTip = "Leave the folder empty: %LOCALAPPDATA%\\BadCUT and %TEMP%\\BadCUT" };
        defaults.Click += (_, _) => _folder.Text = "";
        var ok = Primary("Save");
        ok.Click += (_, _) => Save();
        root.Children.Add(Buttons(defaults, Secondary("Cancel"), ok));
        Content = root;
        Update();
    }

    private void Update()
    {
        var text = _folder.Text.Trim();
        if (text.Length == 0) { _note.Text = "Empty: the Windows defaults (on the Windows drive)."; return; }
        try
        {
            var full = Path.GetFullPath(text);
            var drive = new DriveInfo(Path.GetPathRoot(full)!);
            bool system = string.Equals(drive.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);
            _note.Text = $"{drive.Name.TrimEnd('\\')} has {Size(drive.AvailableFreeSpace)} free" + (system ? " (this is the Windows drive)." : ".") +
                         (DataFolders.IsUsable(full) ? "" : $" That folder already has other things in it, so BadCUT will use \"{Path.Combine(full, "BadCUT data")}\".");
        }
        catch (Exception) { _note.Text = "That isn't a folder path."; }
    }

    private void Save()
    {
        var text = _folder.Text.Trim();
        if (text.Length == 0) { Folder = null; DialogResult = true; return; }
        try
        {
            var full = Path.GetFullPath(text);
            if (!DataFolders.IsUsable(full)) full = Path.Combine(full, "BadCUT data");
            Directory.CreateDirectory(full);
            var probe = Path.Combine(full, ".badcut-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            Folder = full;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "BadCUT can't write to that folder:\n\n" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Returns true with the chosen folder (null = Windows defaults), or false if cancelled.</summary>
    public static bool Ask(Window owner, string? wanted, string? speechEngine, out string? folder)
    {
        var d = new StorageDialog(owner, wanted, speechEngine);
        bool ok = d.ShowDialog() == true;
        folder = d.Folder;
        return ok;
    }
}
