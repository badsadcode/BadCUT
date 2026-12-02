using System.Text.Json;
using NoorCut.Core.Model;

namespace NoorCut.ProjectIO;

public sealed record CollectPlanItem(MediaAsset Media, string Source, string TargetFileName, long Size);

/// <summary>"Collect media": copies every referenced original into a project folder with collision-safe names.</summary>
public static class MediaCollector
{
    public static List<CollectPlanItem> Plan(Project p)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<CollectPlanItem>();
        foreach (var m in p.Media.Where(m => !m.IsMissing && File.Exists(m.Path)))
        {
            string name = Path.GetFileName(m.Path);
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 2; !used.Add(name); i++) name = $"{stem} ({i}){ext}";
            items.Add(new CollectPlanItem(m, m.Path, name, new FileInfo(m.Path).Length));
        }
        return items;
    }

    public static long EstimatedBytes(IEnumerable<CollectPlanItem> plan) => plan.Sum(i => i.Size);

    /// <summary>Copies media into &lt;folder&gt;/Media, saves the project there and writes a manifest.</summary>
    public static string Collect(Project p, string folder, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var plan = Plan(p);
        string mediaDir = Path.Combine(folder, "Media");
        Directory.CreateDirectory(mediaDir);
        long total = Math.Max(1, EstimatedBytes(plan)), done = 0;
        var manifest = new List<object>();
        foreach (var item in plan)
        {
            ct.ThrowIfCancellationRequested();
            string target = Path.Combine(mediaDir, item.TargetFileName);
            File.Copy(item.Source, target, overwrite: false);
            item.Media.Path = target;
            done += item.Size;
            progress?.Report(done / (double)total);
            manifest.Add(new { id = item.Media.Id, original = item.Source, collected = "Media/" + item.TargetFileName, bytes = item.Size });
        }
        string projectPath = Path.Combine(folder, SafeFileName(p.Name) + ProjectStore.Extension);
        ProjectStore.Save(p, projectPath);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new { project = p.Name, created = DateTime.UtcNow, files = manifest }, new JsonSerializerOptions { WriteIndented = true }));
        return projectPath;
    }

    public static string SafeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "Project" : name.Trim();
    }
}
