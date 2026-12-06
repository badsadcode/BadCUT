using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using BadCut.Playback;

namespace BadCut.App.Dialogs;

/// <summary>
/// Where the auto-captions speech engine lives: download it into a folder the user picks (any drive), or point BadCUT
/// at a folder that already has it. Shows what would be downloaded, from where, and the free space on the chosen drive.
/// </summary>
public sealed class SpeechEngineDialog : DialogBase
{
    public enum Choice { Download, UseExisting }

    private readonly TextBox _folder = new();
    private readonly TextBlock _space = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0) };

    public Choice Chosen { get; private set; }
    public string Folder { get; private set; } = "";

    private static string Mb(long bytes) => $"{bytes / 1_000_000.0:0} MB";
    private static string Gb(long bytes) => $"{bytes / 1_000_000_000.0:0.#} GB";

    private SpeechEngineDialog(Window owner, string folder, WhisperEngine? current) : base(owner, "Auto-captions: speech engine", 560)
    {
        var dim = (Style)Application.Current.Resources["Dim"];
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = current != null
                ? $"BadCUT uses the speech engine in:\n{EngineRoot(current)}  (model {current.ModelName})"
                : "Auto-captions need a speech engine. It runs on this PC: your audio is never uploaded.",
            TextWrapping = TextWrapping.Wrap,
        });

        root.Children.Add(new TextBlock { Text = (current != null ? "Or download it into another folder" : "Download") + $" ({Mb(WhisperInstaller.TotalBytes(WhisperInstaller.Packages))} in all, once):", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) });
        foreach (var p in WhisperInstaller.Packages)
            root.Children.Add(new TextBlock { Text = $"•  {p.Name}: {Mb(p.Size)}, {p.Licence} licence, from {p.Home}", Style = dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 1, 0, 1) });

        root.Children.Add(new TextBlock { Text = "Into this folder (any drive):", Margin = new Thickness(0, 12, 0, 4) });
        var row = new DockPanel();
        var browse = new Button { Content = "Browse…", Style = (Style)Application.Current.Resources["SecondaryButton"], Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var d = new OpenFolderDialog { Title = "Where should the speech engine go?", InitialDirectory = ExistingParent(_folder.Text) };
            if (d.ShowDialog(this) == true) _folder.Text = d.FolderName;
        };
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        _folder.Text = folder;
        _folder.TextChanged += (_, _) => UpdateSpace();
        _folder.GotKeyboardFocus += (_, _) => _folder.SelectAll();
        _folder.PreviewMouseLeftButtonDown += (_, e) => { if (!_folder.IsKeyboardFocusWithin) { _folder.Focus(); e.Handled = true; } };
        row.Children.Add(_folder);
        root.Children.Add(row);
        _space.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        root.Children.Add(_space);
        root.Children.Add(new TextBlock
        {
            Text = "Every file is checked against a known fingerprint before it is used, and an interrupted download continues where it stopped next time.",
            Style = dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
        });

        var have = new Button { Content = "I already have it…", Style = (Style)Application.Current.Resources["SecondaryButton"], ToolTip = "Use a folder that already has whisper.cpp and a speech model (nothing is downloaded)" };
        have.Click += (_, _) => UseExisting();
        var download = Primary("Download");
        download.Click += (_, _) => Download();
        var buttons = Buttons(have, Secondary("Cancel"), download);
        root.Children.Add(buttons);
        Content = root;
        UpdateSpace();
    }

    /// <summary>The folder the engine was found in: the one holding both its bin and models folders, or the exe's.</summary>
    private static string EngineRoot(WhisperEngine e)
    {
        var a = Path.GetDirectoryName(e.CliPath)!;
        var b = Path.GetDirectoryName(e.ModelPath)!;
        while (!b.StartsWith(a, StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(a) is { } up) a = up;
        return a;
    }

    private static string? ExistingParent(string path)
    {
        try
        {
            for (var d = path.Trim(); d.Length > 0; d = Path.GetDirectoryName(d) ?? "")
                if (Directory.Exists(d)) return d;
        }
        catch (ArgumentException) { }
        return null;
    }

    private void UpdateSpace()
    {
        try
        {
            var full = Path.GetFullPath(_folder.Text.Trim());
            var drive = new DriveInfo(Path.GetPathRoot(full)!);
            bool system = string.Equals(drive.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);
            _space.Text = $"Needs about {Mb(WhisperInstaller.TotalBytes(WhisperInstaller.Packages) + 30_000_000)}. " +
                          $"{drive.Name.TrimEnd('\\')} has {Gb(drive.AvailableFreeSpace)} free" + (system ? " (this is the Windows drive)." : ".");
        }
        catch (Exception)
        {
            _space.Text = "Choose a folder.";
        }
    }

    private void Download()
    {
        string folder;
        try
        {
            folder = Path.GetFullPath(_folder.Text.Trim());
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".badcut-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            long free = new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace;
            if (free < WhisperInstaller.TotalBytes(WhisperInstaller.Packages) + 30_000_000)
            {
                MessageBox.Show(this, $"There isn't enough free space there ({Gb(free)} free). Choose another folder.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "BadCUT can't write to that folder:\n\n" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Folder = folder;
        Chosen = Choice.Download;
        DialogResult = true;
    }

    private void UseExisting()
    {
        var d = new OpenFolderDialog { Title = "Choose the folder that has whisper.cpp and the speech model", InitialDirectory = ExistingParent(_folder.Text) };
        if (d.ShowDialog(this) != true) return;
        var engine = WhisperEngine.LocateIn(d.FolderName, out var why);
        if (engine == null)
        {
            MessageBox.Show(this, (why.Length > 0 ? why : $"There's no whisper.cpp (whisper-cli.exe) in {d.FolderName} or its sub-folders.") +
                                  "\n\nChoose the folder that has both whisper-cli.exe and a ggml-*.bin model (sub-folders count).",
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Folder = d.FolderName;
        Chosen = Choice.UseExisting;
        DialogResult = true;
    }

    public static SpeechEngineDialog? Ask(Window owner, string folder, WhisperEngine? current)
    {
        var d = new SpeechEngineDialog(owner, folder, current);
        return d.ShowDialog() == true ? d : null;
    }
}
