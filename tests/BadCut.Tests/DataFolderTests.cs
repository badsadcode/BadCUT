using BadCut.Core;
using BadCut.Media;
using BadCut.ProjectIO;
using Xunit;

namespace BadCut.Tests;

/// <summary>Tools › Storage: BadCUT's own files follow the data folder, and moving it never touches anything not BadCUT's.</summary>
public class DataFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "badcut-datafolder-test-" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void EverythingFollowsTheDataFolder()
    {
        var keep = AppPaths.DataFolder;
        AppPaths.DataFolder = Path.Combine(_root, "D");
        try
        {
            foreach (var p in new[] { AppPaths.Temp, AppPaths.Logs, AppPaths.Autosave, AppPaths.Cache, AppPaths.SpeechEngine,
                                      MediaCache.DefaultRoot, Recovery.DefaultFolder, Playback.WhisperInstaller.DefaultFolder })
                Assert.StartsWith(AppPaths.DataFolder, p);
        }
        finally { AppPaths.DataFolder = keep; }
        Assert.StartsWith(Path.GetTempPath(), AppPaths.Temp);                      // and back to the Windows defaults
    }

    [Fact]
    public void Move_TakesAutosavesAndLogs_DropsCacheAndTemp()
    {
        string a = Path.Combine(_root, "A"), b = Path.Combine(_root, "B");
        DataFolders.Claim(a);
        var from = DataFolders.For(a);
        Write(Path.Combine(from.Autosave, "x.s1.badcut.autosave"), "project");
        Write(Path.Combine(from.Logs, "badcut_20261206.log"), "log");
        Write(Path.Combine(from.Cache, "thumbs", "t.jpg"), "thumb");
        Write(Path.Combine(from.Temp, "titles", "t.png"), "png");

        DataFolders.Claim(b);
        DataFolders.Move(a, b);
        var to = DataFolders.For(b);
        Assert.Equal("project", File.ReadAllText(Path.Combine(to.Autosave, "x.s1.badcut.autosave")));
        Assert.Equal("log", File.ReadAllText(Path.Combine(to.Logs, "badcut_20261206.log")));
        Assert.False(Directory.Exists(a), "the old data folder is gone once empty");
        Assert.True(File.Exists(Path.Combine(b, DataFolders.Marker)));
    }

    [Fact]
    public void Move_NeverDeletes_AFolderThatIsntBadCuts()
    {
        // Someone's own folder that happens to have "Cache" and "Temp" in it, used without BadCUT's marker.
        string mine = Path.Combine(_root, "Mine"), b = Path.Combine(_root, "B");
        Write(Path.Combine(mine, "Cache", "precious.txt"), "keep me");
        Write(Path.Combine(mine, "Temp", "also.txt"), "keep me too");
        Assert.False(DataFolders.IsUsable(mine));
        DataFolders.Move(mine, b);
        Assert.True(File.Exists(Path.Combine(mine, "Cache", "precious.txt")));
        Assert.True(File.Exists(Path.Combine(mine, "Temp", "also.txt")));
        Assert.True(DataFolders.IsUsable(b) && DataFolders.IsUsable(Path.Combine(_root, "Empty")));
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }
}
