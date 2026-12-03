using BadCut.Core.Model;
using BadCut.Core.Serialization;

namespace BadCut.ProjectIO;

public sealed record RecoveryCandidate(string AutosavePath, string? OriginalPath, string ProjectName, DateTime SavedUtc);

/// <summary>
/// Autosave + crash recovery. Autosaves go to a per-user folder (never next to media), named by the project id AND
/// the session (one running BadCUT) that wrote them. A clean exit deletes the autosave; leftovers are recovery
/// candidates, but only when the session that wrote them is gone: every session holds "&lt;session&gt;.lock" open
/// for its whole life (Windows releases it even on a crash), so a second BadCUT never mistakes a running one's
/// autosave for crash leftovers, and two windows on the same project never overwrite each other's autosave.
/// </summary>
public sealed class Recovery : IDisposable
{
    private readonly FileStream? _lock;

    public Recovery(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        SessionId = Guid.NewGuid().ToString("N")[..12];
        try { _lock = new FileStream(LockPath(SessionId), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch { /* can't lock (odd file system): recovery still works, just without the running-session check */ }
    }

    public string Folder { get; }

    /// <summary>This running BadCUT's id (in its autosave file names).</summary>
    public string SessionId { get; }

    private string LockPath(string session) => Path.Combine(Folder, session + ".lock");

    /// <summary>True while the BadCUT session that holds <paramref name="session"/>'s lock is running.</summary>
    public bool IsSessionRunning(string session)
    {
        if (session == SessionId) return true;
        string path = LockPath(session);
        if (!File.Exists(path)) return false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;                                   // we could open it exclusively: its owner is gone
        }
        catch (IOException) { return true; }                // held open by a running BadCUT
        catch (UnauthorizedAccessException) { return true; } // being deleted by a closing BadCUT: not a crash either
    }

    /// <summary>The session that wrote an autosave ("&lt;project&gt;.&lt;session&gt;.badcut.autosave"; null for older autosaves).</summary>
    public static string? SessionOf(string autosavePath)
    {
        var parts = Path.GetFileName(autosavePath).Split('.');
        return parts.Length == 4 ? parts[1] : null;
    }

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BadCUT", "Autosave");

    public string AutosavePathFor(Project p) => Path.Combine(Folder, $"{p.Id:N}.{SessionId}.badcut.autosave");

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
        foreach (var f in Directory.EnumerateFiles(Folder, "*.badcut.autosave"))
        {
            if (SessionOf(f) is { } owner && IsSessionRunning(owner)) continue;    // another BadCUT is working on it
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

    /// <summary>Removes an autosave the user declined (the file, its sidecar and its backups).</summary>
    public static void Delete(string autosavePath)
    {
        foreach (var f in new[] { autosavePath, autosavePath + ".origin", ProjectStore.BackupPath(autosavePath, 1), ProjectStore.BackupPath(autosavePath, 2), ProjectStore.BackupPath(autosavePath, 3) })
            ProjectStore.TryDelete(f);
    }

    /// <summary>Releases this session's lock (also happens automatically when the process ends).</summary>
    public void Dispose() => _lock?.Dispose();
}
