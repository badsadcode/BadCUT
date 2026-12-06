namespace BadCut.Core;

/// <summary>
/// Where BadCUT keeps its own files: working files (temporary), logs, autosaves, the thumbnail/waveform cache and the
/// default speech-engine folder. By default these are the usual Windows places (on the system drive); when the user picks
/// a data folder (Tools › Storage), they all live under it instead, so BadCUT needs next to nothing on C:.
/// Only settings.json stays in %APPDATA%\BadCUT, because it is where the choice itself is remembered.
/// </summary>
public static class AppPaths
{
    /// <summary>The user's data folder, or null for the Windows defaults. Set once at start-up, before anything is opened.</summary>
    public static string? DataFolder { get; set; }

    private static string LocalDefault =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BadCUT");

    /// <summary>BadCUT's folders for a given data folder (null = the Windows defaults), without changing anything.</summary>
    public readonly record struct Places(string Temp, string Logs, string Autosave, string Cache, string SpeechEngine);

    public static Places For(string? dataFolder)
    {
        string? chosen = dataFolder is { Length: > 0 } d ? d : null;
        string root = chosen ?? LocalDefault;
        return new(chosen != null ? Path.Combine(chosen, "Temp") : Path.Combine(Path.GetTempPath(), "BadCUT"),
                   Path.Combine(root, "Logs"), Path.Combine(root, "Autosave"), Path.Combine(root, "Cache"), Path.Combine(root, "whisper"));
    }

    /// <summary>Working files made while previewing, exporting and captioning (title pictures, masks, audio for whisper…).</summary>
    public static string Temp => For(DataFolder).Temp;
    public static string Logs => For(DataFolder).Logs;
    public static string Autosave => For(DataFolder).Autosave;
    /// <summary>Thumbnails, waveforms and pre-rendered previews: rebuilt whenever needed.</summary>
    public static string Cache => For(DataFolder).Cache;
    /// <summary>Suggested folder for the auto-captions speech engine (the user can still put it anywhere).</summary>
    public static string SpeechEngine => For(DataFolder).SpeechEngine;

    /// <summary>A working sub-folder of <see cref="Temp"/>.</summary>
    public static string TempFor(string name) => Path.Combine(Temp, name);
}
