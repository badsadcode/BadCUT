namespace BadCut.Core;

/// <summary>
/// Moving BadCUT's own files from one data folder to another (see <see cref="AppPaths"/>): autosaves and logs are moved;
/// the cache and working files are left behind and deleted (they're rebuilt when needed). Only folders BadCUT owns are
/// ever deleted: the Windows defaults, or a data folder carrying BadCUT's <see cref="Marker"/> file.
/// </summary>
public static class DataFolders
{
    /// <summary>Written into a data folder BadCUT uses, so it knows the folder (and its Temp and Cache) is its own.</summary>
    public const string Marker = ".badcut-data-folder";

    public static AppPaths.Places For(string? root) => AppPaths.For(root);

    public static string? Normalize(string? folder) =>
        string.IsNullOrWhiteSpace(folder) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));

    public static bool Same(string? a, string? b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when BadCUT may put its files straight into <paramref name="folder"/>: empty, missing, or already its own.</summary>
    public static bool IsUsable(string folder) =>
        !Directory.Exists(folder) || File.Exists(Path.Combine(folder, Marker)) || !Directory.EnumerateFileSystemEntries(folder).Any();

    /// <summary>Marks <paramref name="folder"/> as BadCUT's own data folder.</summary>
    public static void Claim(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, Marker), "BadCUT keeps its working files, logs, autosaves and cache here. Change it in BadCUT: Tools > Storage.\r\n");
    }

    /// <summary>Moves autosaves and logs from one data folder to another; deletes the old cache and working files if they're BadCUT's own.</summary>
    public static void Move(string? fromRoot, string? toRoot)
    {
        AppPaths.Places from = For(fromRoot), to = For(toRoot);
        MoveFiles(from.Autosave, to.Autosave);
        MoveFiles(from.Logs, to.Logs);
        bool owned = fromRoot == null || File.Exists(Path.Combine(fromRoot, Marker));
        if (!owned) return;
        TryDelete(from.Cache);
        TryDelete(from.Temp);
        if (fromRoot != null)
        {
            foreach (var d in new[] { from.Autosave, from.Logs }) TryDeleteIfEmpty(d);
            if (!Directory.EnumerateFileSystemEntries(fromRoot).Any(e => !Path.GetFileName(e).Equals(Marker, StringComparison.OrdinalIgnoreCase)))
            {
                File.Delete(Path.Combine(fromRoot, Marker));
                TryDeleteIfEmpty(fromRoot);
            }
        }
    }

    private static void MoveFiles(string from, string to)
    {
        if (!Directory.Exists(from) || Same(from, to)) return;
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from))
        {
            var dest = Path.Combine(to, Path.GetFileName(f));
            try { if (!File.Exists(dest)) File.Move(f, dest); }
            catch (IOException) { }                                   // in use: it stays where it was
        }
        TryDeleteIfEmpty(from);
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteIfEmpty(string dir)
    {
        try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Total size of a folder (0 if it isn't there).</summary>
    public static long SizeOf(string dir)
    {
        try { return Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}
