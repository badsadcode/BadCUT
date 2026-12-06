using System.IO;
using System.Text.Json;

namespace BadCut.App.Services;

/// <summary>Machine/user-specific settings (NOT stored in projects): recent files, cache, preview, layout.</summary>
public sealed class AppSettings
{
    public List<string> RecentProjects { get; set; } = [];
    /// <summary>
    /// The BadCUT data folder the user asked for (working files, logs, autosaves, cache); null = the Windows defaults.
    /// It takes effect at the next start, when <see cref="DataFolderInUse"/> catches up (see StorageMove).
    /// </summary>
    public string? DataFolder { get; set; }
    /// <summary>The data folder BadCUT is actually using (what was moved there at the last start).</summary>
    public string? DataFolderInUse { get; set; }
    public string? CacheFolder { get; set; }
    public long CacheLimitMB { get; set; } = 20_000;
    public int PreviewQuality { get; set; } = 2;  // 1 = full, 2 = half, 4 = quarter
    public int AutosaveMinutes { get; set; } = 2;
    public double LeftPanelWidth { get; set; } = 470;
    public double RightPanelWidth { get; set; } = 420;
    public double TimelineHeight { get; set; } = 360;
    public string LastExportFolder { get; set; } = "";
    public string LastExportPreset { get; set; } = "YouTube 1080p";
    public bool SnapEnabled { get; set; } = true;
    public bool RippleEnabled { get; set; }
    public bool RippleAllTracks { get; set; } = true;
    /// <summary>Render window: draw the frame being rendered.</summary>
    public bool ShowRenderPicture { get; set; } = true;
    /// <summary>Auto-captions: last language ("auto", "en", "pl"…) and the words to spell right.</summary>
    public string CaptionLanguage { get; set; } = "auto";
    public string CaptionPrompt { get; set; } = "";
    /// <summary>Auto-captions: the folder the user chose for the speech engine (null = the default under %LOCALAPPDATA%).</summary>
    public string? SpeechEngineFolder { get; set; }
    /// <summary>Inspector sections folded away (by title).</summary>
    public List<string> CollapsedInspectorSections { get; set; } = [];
    /// <summary>Title looks saved by the user (everything but the words), offered in every project.</summary>
    public List<SavedTitleStyle> TitleStyles { get; set; } = [];
    /// <summary>Scopes panel: which scopes are showing.</summary>
    public List<string> ScopesShown { get; set; } = [];
    /// <summary>Gallery categories starred by the user.</summary>
    public List<string> FavoritePresetGroups { get; set; } = [];
    /// <summary>Where the pop-out preview window was last (WPF units); null = never opened.</summary>
    public WindowBounds? PreviewWindow { get; set; }

    public sealed record SavedTitleStyle(string Name, Core.Model.TitleSettings Look);

    /// <summary>Panels torn off into their own windows, and where (WPF units).</summary>
    public List<FloatingPanel> FloatingPanels { get; set; } = [];

    public sealed record FloatingPanel(string Key, double Left, double Top, double Width, double Height, bool Maximized);

    public sealed record WindowBounds(double Left, double Top, double Width, double Height);

    /// <summary>%APPDATA%\BadCUT, or BADCUT_SETTINGS_DIR (test copies use their own, so they never change the user's layout).</summary>
    public static string Folder => Environment.GetEnvironmentVariable("BADCUT_SETTINGS_DIR") is { Length: > 0 } dir
        ? dir : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BadCUT");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex)
        {
            App.Log("SETTINGS", "Could not read settings, using defaults: " + ex.Message);
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            App.Log("SETTINGS", ex.Message);
        }
    }

    public void AddRecent(string path)
    {
        RecentProjects.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentProjects.Insert(0, path);
        if (RecentProjects.Count > 12) RecentProjects.RemoveRange(12, RecentProjects.Count - 12);
        Save();
    }
}
