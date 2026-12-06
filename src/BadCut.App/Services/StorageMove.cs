using System.Diagnostics;
using BadCut.Core;

namespace BadCut.App.Services;

/// <summary>
/// Applies the data folder chosen in Tools › Storage. It happens at start-up, before anything is open, so no file is
/// in use; the moving itself is <see cref="DataFolders.Move"/>.
/// </summary>
public static class StorageMove
{
    public static void ApplyAtStartup()
    {
        var s = AppSettings.Load();
        string? want = DataFolders.Normalize(s.DataFolder), have = DataFolders.Normalize(s.DataFolderInUse);
        AppPaths.DataFolder = have;
        if (DataFolders.Same(want, have)) return;
        if (Process.GetProcessesByName("BadCUT").Length > 1)
        {
            App.Log("STORAGE", "Another BadCUT is running: the data folder moves the next time BadCUT starts on its own");
            return;
        }
        try
        {
            if (want != null) DataFolders.Claim(want);
            DataFolders.Move(have, want);
        }
        catch (Exception ex)
        {
            App.Log("STORAGE", $"Could not move to {want ?? "the Windows default"}, staying in {have ?? "the Windows default"}: {ex.Message}");
            return;
        }
        AppPaths.DataFolder = want;
        s.DataFolderInUse = want;
        s.Save();
        App.Log("STORAGE", $"Data folder is now {want ?? "the Windows default"} (was {have ?? "the Windows default"})");
    }
}
