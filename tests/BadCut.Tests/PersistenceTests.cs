using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Core.Time;
using BadCut.ProjectIO;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "badcut-test-" + Guid.NewGuid().ToString("N")[..8], "Prøjekt ünïcode 🎬");
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose() { try { Directory.Delete(System.IO.Path.GetDirectoryName(Path)!, true); } catch { } }
}

public class PersistenceTests
{
    [Fact]
    public void SaveLoad_RoundTripsEverything()
    {
        using var dir = new TempDir();
        var (p, seq, m) = ProjectWithMedia();
        m.Path = System.IO.Path.Combine(dir.Path, "media", "clip.mp4");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(m.Path)!);
        File.WriteAllText(m.Path, "fake");
        p.Settings.FrameRate = FrameRates.Fps29_97;
        var clips = EditOps.PlaceMedia(p, seq, m, Sec(1), seq.V1(), seq.A1());
        clips[0].GetOrCreateParam(ParamIds.Scale).SetKeyframe(Sec(1), 150, Interpolation.Bezier);
        clips[0].Speed = 1.5;
        EditOps.AddMarker(seq, Sec(3), "Cabin Reveal");

        string path = System.IO.Path.Combine(dir.Path, "trailer.badcut");
        ProjectStore.Save(p, path);
        var loaded = ProjectStore.Load(path);

        Assert.Empty(loaded.MissingMedia);
        Assert.Equal(ProjectJson.Serialize(p), ProjectJson.Serialize(loaded.Project));
        Assert.Equal(FrameRates.Fps29_97, loaded.Project.Settings.FrameRate);
        Assert.Contains("\"30000/1001\"", File.ReadAllText(path));
    }

    [Fact]
    public void Save_KeepsRotatingBackups_AndLeavesNoTempFiles()
    {
        using var dir = new TempDir();
        var p = Project.CreateDefault("v1");
        string path = System.IO.Path.Combine(dir.Path, "a.badcut");
        for (int i = 1; i <= 5; i++) { p.Name = "v" + i; ProjectStore.Save(p, path); }
        Assert.Equal("v5", ProjectStore.Load(path).Project.Name);
        Assert.Equal("v4", ProjectStore.Load(ProjectStore.BackupPath(path, 1)).Project.Name);
        Assert.Equal("v2", ProjectStore.Load(ProjectStore.BackupPath(path, 3)).Project.Name);
        Assert.False(File.Exists(ProjectStore.BackupPath(path, 4)));
        Assert.DoesNotContain(Directory.GetFiles(dir.Path), f => f.Contains(".tmp-"));
    }

    [Fact]
    public void Load_FindsMediaViaRelativePathAfterProjectFolderMoves()
    {
        using var dir = new TempDir();
        var (p, seq, m) = ProjectWithMedia();
        string projDir = System.IO.Path.Combine(dir.Path, "proj");
        Directory.CreateDirectory(System.IO.Path.Combine(projDir, "Media"));
        m.Path = System.IO.Path.Combine(projDir, "Media", "clip.mp4");
        File.WriteAllText(m.Path, "x");
        ProjectStore.Save(p, System.IO.Path.Combine(projDir, "p.badcut"));

        string moved = System.IO.Path.Combine(dir.Path, "moved");
        Directory.Move(projDir, moved);
        var loaded = ProjectStore.Load(System.IO.Path.Combine(moved, "p.badcut"));
        Assert.Empty(loaded.MissingMedia);
        Assert.StartsWith(moved, loaded.Project.Media[0].Path);
    }

    [Fact]
    public void Load_ReportsMissingMedia_AndRelinkFromFolderFixesIt()
    {
        using var dir = new TempDir();
        var (p, _, m) = ProjectWithMedia();
        m.Path = System.IO.Path.Combine(dir.Path, "gone", "clip.mp4");
        m.RelativePath = null;
        string path = System.IO.Path.Combine(dir.Path, "p.badcut");
        ProjectStore.Save(p, path);
        var loaded = ProjectStore.Load(path);
        Assert.Single(loaded.MissingMedia);
        Assert.True(loaded.Project.Media[0].IsMissing);

        string found = System.IO.Path.Combine(dir.Path, "found", "deep");
        Directory.CreateDirectory(found);
        File.WriteAllText(System.IO.Path.Combine(found, "clip.mp4"), "x");
        Assert.Equal(1, ProjectStore.RelinkFromFolder(loaded.Project, System.IO.Path.Combine(dir.Path, "found")));
        Assert.False(loaded.Project.Media[0].IsMissing);
    }

    [Fact]
    public void Load_RejectsGarbageAndFutureVersions()
    {
        using var dir = new TempDir();
        string bad = System.IO.Path.Combine(dir.Path, "bad.badcut");
        File.WriteAllText(bad, "{ this is not json");
        Assert.Throws<InvalidDataException>(() => ProjectStore.Load(bad));
        File.WriteAllText(bad, "{\"schemaVersion\": 999}");
        var ex = Assert.Throws<InvalidDataException>(() => ProjectStore.Load(bad));
        Assert.Contains("newer", ex.Message);
    }

    [Fact]
    public void Load_MigratesV0AndRepairsStructure()
    {
        using var dir = new TempDir();
        string f = System.IO.Path.Combine(dir.Path, "old.badcut");
        File.WriteAllText(f, "{\"name\":\"Old\",\"sequences\":[]}");
        var r = ProjectStore.Load(f);
        Assert.True(r.WasMigrated);
        Assert.Single(r.Project.Sequences);
        Assert.Equal(Project.CurrentSchemaVersion, r.Project.SchemaVersion);
    }

    [Fact]
    public void Recovery_FindsAutosaveOfAnEndedSession_AndDiscardRemovesIt()
    {
        using var dir = new TempDir();
        string folder = System.IO.Path.Combine(dir.Path, "auto");
        var p = Project.CreateDefault("Crashy");
        var crashed = new Recovery(folder);
        crashed.Autosave(p, "C:/x/Crashy.badcut");
        crashed.Dispose();                                       // the process is gone (a crash releases the lock too)

        using var rec = new Recovery(folder);
        var c = Assert.Single(rec.FindCandidates());
        Assert.Equal("Crashy", c.ProjectName);
        Assert.Equal("C:/x/Crashy.badcut", c.OriginalPath);
        Recovery.Delete(c.AutosavePath);
        Assert.Empty(rec.FindCandidates());
    }

    [Fact]
    public void Recovery_IgnoresAutosavesOfARunningBadCut()
    {
        using var dir = new TempDir();
        string folder = System.IO.Path.Combine(dir.Path, "auto");
        var p = Project.CreateDefault("Busy");
        var running = new Recovery(folder);
        running.Autosave(p, null);

        using var second = new Recovery(folder);                 // a second BadCUT starts while the first runs
        Assert.Empty(second.FindCandidates());
        Assert.Empty(running.FindCandidates());                  // nor does a session offer its own autosave

        running.Dispose();                                       // now the first one is gone without a clean exit
        Assert.Single(second.FindCandidates());
    }

    [Fact]
    public void Recovery_TwoWindowsOnOneProject_KeepSeparateAutosaves()
    {
        using var dir = new TempDir();
        string folder = System.IO.Path.Combine(dir.Path, "auto");
        var p = Project.CreateDefault("Shared");
        using var a = new Recovery(folder);
        using var b = new Recovery(folder);
        Assert.NotEqual(a.AutosavePathFor(p), b.AutosavePathFor(p));
        a.Autosave(p, null);
        b.Autosave(p, null);
        b.Discard(p);
        Assert.True(File.Exists(a.AutosavePathFor(p)));          // closing one window leaves the other's alone
    }

    [Fact]
    public void Recovery_StillOffersAutosavesFromOlderVersions()
    {
        using var dir = new TempDir();
        string folder = System.IO.Path.Combine(dir.Path, "auto");
        using var rec = new Recovery(folder);
        var p = Project.CreateDefault("Old");
        ProjectStore.Save(p, System.IO.Path.Combine(folder, $"{p.Id:N}.badcut.autosave"));   // pre-session file name
        Assert.Equal("Old", Assert.Single(rec.FindCandidates()).ProjectName);
    }

    [Fact]
    public void CollectMedia_UsesCollisionSafeNames()
    {
        using var dir = new TempDir();
        var p = Project.CreateDefault("Col");
        foreach (var sub in new[] { "a", "b" })
        {
            string f = System.IO.Path.Combine(dir.Path, sub, "same.mp4");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f)!);
            File.WriteAllText(f, sub);
            p.Media.Add(new MediaAsset { Name = "same.mp4", Path = f });
        }
        var plan = MediaCollector.Plan(p);
        Assert.Equal(["same.mp4", "same (2).mp4"], plan.Select(x => x.TargetFileName));
        string projPath = MediaCollector.Collect(p, System.IO.Path.Combine(dir.Path, "out"));
        Assert.True(File.Exists(projPath));
        Assert.True(File.Exists(System.IO.Path.Combine(dir.Path, "out", "manifest.json")));
        Assert.Equal("b", File.ReadAllText(System.IO.Path.Combine(dir.Path, "out", "Media", "same (2).mp4")));
    }
}

public class ProjectFormatTests
{
    [Fact]
    public void ComputedProperties_AreNotPersisted()
    {
        var (p, seq, m) = ProjectWithMedia();
        EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), seq.A1());
        string json = ProjectJson.Serialize(p);
        foreach (var computed in new[] { "\"activeSequence\"", "\"allClips\"", "\"videoTracks\"", "\"frameDuration\"", "\"end\"", "\"sourceLength\"", "\"summary\"", "\"isAnimated\"", "\"isMissing\"" })
            Assert.DoesNotContain(computed, json);
    }
}
