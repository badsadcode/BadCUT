using System.Text;
using System.Text.Json.Nodes;
using NoorCut.Core.Model;
using NoorCut.Core.Serialization;

namespace NoorCut.ProjectIO;

public sealed class ProjectLoadResult
{
    public required Project Project { get; init; }
    public List<MediaAsset> MissingMedia { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public bool WasMigrated { get; init; }
}

/// <summary>
/// Reads and writes .noorcut files (versioned JSON). Saving is atomic: write a temp file next to the
/// target, flush to disk, then swap it in with File.Replace (keeping the previous file as a backup).
/// </summary>
public static class ProjectStore
{
    public const string Extension = ".noorcut";
    public const int BackupCount = 3;

    public static void Save(Project project, string path)
    {
        path = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        UpdateRelativePaths(project, dir);

        string json = ProjectJson.Serialize(project);
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            {
                var bytes = new UTF8Encoding(false).GetBytes(json);
                fs.Write(bytes);
                fs.Flush(true);
            }
            // Sanity: what we wrote must parse back before we replace a good file with it.
            ProjectJson.Deserialize(File.ReadAllText(temp));

            if (File.Exists(path))
            {
                RotateBackups(path);
                string bak = BackupPath(path, 1);
                try
                {
                    File.Replace(temp, path, bak, ignoreMetadataErrors: true);
                }
                catch (PlatformNotSupportedException)
                {
                    File.Copy(path, bak, overwrite: true);
                    File.Move(temp, path, overwrite: true);
                }
            }
            else
            {
                File.Move(temp, path);
            }
        }
        finally
        {
            if (File.Exists(temp)) TryDelete(temp);
        }
    }

    public static string BackupPath(string path, int n) => $"{path}.bak{n}";

    private static void RotateBackups(string path)
    {
        for (int i = BackupCount; i >= 2; i--)
        {
            string from = BackupPath(path, i - 1), to = BackupPath(path, i);
            if (File.Exists(from)) File.Move(from, to, overwrite: true);
        }
    }

    public static ProjectLoadResult Load(string path)
    {
        path = Path.GetFullPath(path);
        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Could not read project '{path}': {ex.Message}", ex);
        }
        Project project;
        bool migrated;
        List<string> warnings;
        try
        {
            (var json, migrated, warnings) = Migrate(text);
            project = ProjectJson.Deserialize(json);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a valid NoorCut project: {ex.Message}", ex);
        }
        Validate(project, warnings);
        var missing = ResolveMedia(project, Path.GetDirectoryName(path)!);
        return new ProjectLoadResult { Project = project, MissingMedia = missing, Warnings = warnings, WasMigrated = migrated };
    }

    /// <summary>
    /// Upgrades older schema versions in JSON form, one step at a time. Refuses files from the future
    /// rather than silently dropping data.
    /// </summary>
    public static (string Json, bool Migrated, List<string> Warnings) Migrate(string json)
    {
        var warnings = new List<string>();
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("Project root must be a JSON object.");
        int version = root["schemaVersion"]?.GetValue<int>() ?? 0;
        if (version > Project.CurrentSchemaVersion)
            throw new InvalidDataException($"This project was saved by a newer NoorCut (schema v{version}). Please update NoorCut.");
        bool migrated = false;
        if (version < 1)
        {
            // v0 = pre-release drafts without a schemaVersion field. Nothing structural changed.
            root["schemaVersion"] = 1;
            warnings.Add("Upgraded project from pre-release format (v0) to v1.");
            migrated = true;
        }
        // Future: if (version < 2) { ...transform root...; root["schemaVersion"] = 2; }
        return (migrated ? root.ToJsonString() : json, migrated, warnings);
    }

    /// <summary>Repairs structural problems (duplicate ids, unsorted clips, missing sequence) instead of crashing.</summary>
    public static void Validate(Project p, List<string> warnings)
    {
        if (p.Sequences.Count == 0)
        {
            var d = Project.CreateDefault(p.Name);
            p.Sequences.Add(d.ActiveSequence);
            p.ActiveSequenceId = d.ActiveSequenceId;
            warnings.Add("Project had no sequence; an empty one was created.");
        }
        if (p.Sequences.All(s => s.Id != p.ActiveSequenceId)) p.ActiveSequenceId = p.Sequences[0].Id;
        var seen = new HashSet<Guid>();
        foreach (var c in p.Sequences.SelectMany(s => s.AllClips))
        {
            if (!seen.Add(c.Id)) { c.Id = Guid.NewGuid(); warnings.Add($"Duplicate clip id repaired ({c.Name})."); }
            if (c.Duration <= 0) { c.Duration = p.FrameDuration; warnings.Add($"Clip '{c.Name}' had no duration."); }
            if (c.Speed <= 0 || double.IsNaN(c.Speed)) c.Speed = 1;
            // Early builds let Ctrl-drag "speed up" still images; speed is meaningless there.
            if (Math.Abs(c.Speed - 1) > 1e-9 && (c.Kind != ClipKind.Media || p.FindMedia(c.MediaId)?.Kind == MediaKind.Image))
            {
                c.Speed = 1;
                warnings.Add($"Reset playback rate on still/title clip '{c.Name}'.");
            }
        }
        foreach (var t in p.Sequences.SelectMany(s => s.Tracks)) t.SortClips();
    }

    public static void UpdateRelativePaths(Project p, string projectDir)
    {
        foreach (var m in p.Media)
        {
            if (string.IsNullOrEmpty(m.Path)) continue;
            try
            {
                m.RelativePath = Path.GetRelativePath(projectDir, m.Path).Replace('\\', '/');
            }
            catch
            {
                m.RelativePath = null;
            }
        }
    }

    /// <summary>
    /// Finds each media file: absolute path first, then the relative path (portable project folders).
    /// Returns the ones that could not be found (marked <see cref="MediaAsset.IsMissing"/>).
    /// </summary>
    public static List<MediaAsset> ResolveMedia(Project p, string projectDir)
    {
        var missing = new List<MediaAsset>();
        foreach (var m in p.Media)
        {
            m.IsMissing = false;
            if (File.Exists(m.Path)) continue;
            if (!string.IsNullOrEmpty(m.RelativePath))
            {
                var candidate = Path.GetFullPath(Path.Combine(projectDir, m.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                if (File.Exists(candidate)) { m.Path = candidate; continue; }
            }
            m.IsMissing = true;
            missing.Add(m);
        }
        return missing;
    }

    /// <summary>
    /// Project-wide path remapping: every missing media whose path starts with <paramref name="oldPrefix"/>
    /// is redirected to <paramref name="newPrefix"/> if the file exists there. Returns how many were fixed.
    /// </summary>
    public static int RemapPaths(Project p, string oldPrefix, string newPrefix)
    {
        int fixedCount = 0;
        foreach (var m in p.Media.Where(m => m.IsMissing))
        {
            if (!m.Path.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = newPrefix + m.Path[oldPrefix.Length..];
            if (File.Exists(candidate)) { m.Path = candidate; m.IsMissing = false; fixedCount++; }
        }
        return fixedCount;
    }

    /// <summary>Searches a folder (recursively) for missing files by file name.</summary>
    public static int RelinkFromFolder(Project p, string folder)
    {
        int fixedCount = 0;
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            byName.TryAdd(Path.GetFileName(f), f);
        foreach (var m in p.Media.Where(m => m.IsMissing))
            if (byName.TryGetValue(Path.GetFileName(m.Path), out var found)) { m.Path = found; m.IsMissing = false; fixedCount++; }
        return fixedCount;
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
