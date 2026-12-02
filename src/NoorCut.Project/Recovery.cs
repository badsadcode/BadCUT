using NoorCut.Core.Model;
using NoorCut.Core.Serialization;

namespace NoorCut.ProjectIO;

public sealed record RecoveryCandidate(string AutosavePath, string? OriginalPath, string ProjectName, DateTime SavedUtc);

/// <summary>
/// Autosave + crash recovery. Autosaves go to a per-user folder (never next to media), named by the
/// project id. A clean exit deletes the autosave; leftovers at startup are recovery candidates.
/// </summary>
public sealed class Recovery
{
    public Recovery(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
    }

    public string Folder { get; }

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NoorCut", "Autosave");

    public string AutosavePathFor(Project p) => Path.Combine(Folder, $"{p.Id:N}.noorcut.autosave");

    public void Autosave(Project p, string? originalPath)
    {
        var path = AutosavePathFor(p);
        // Same atomic writer as normal saves; the original path is remembered in a sidecar.
        ProjectStore.Save(ProjectJson.DeepClone(p), path);
        File.WriteAllText(path + ".origin", originalPath ?? "");
    }

    public void Discard(Project p)
    {
        var path = AutosavePathFor(p);
        foreach (var f in new[] { path, path + ".origin", ProjectStore.BackupPath(path, 1), ProjectStore.BackupPath(path, 2), ProjectStore.BackupPath(path, 3) })
            ProjectStore.TryDelete(f);
    }

    public List<RecoveryCandidate> FindCandidates()
    {
        var list = new List<RecoveryCandidate>();
        foreach (var f in Directory.EnumerateFiles(Folder, "*.noorcut.autosave"))
        {
            try
            {
                var load = ProjectStore.Load(f);
                string? origin = File.Exists(f + ".origin") ? File.ReadAllText(f + ".origin") : null;
                list.Add(new RecoveryCandidate(f, string.IsNullOrWhiteSpace(origin) ? null : origin, load.Project.Name, File.GetLastWriteTimeUtc(f)));
            }
            catch
            {
                // Corrupt autosave: ignore, never block startup.
            }
        }
        return list.OrderByDescending(c => c.SavedUtc).ToList();
    }
}
