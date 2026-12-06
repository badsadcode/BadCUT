using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BadCut.Playback;
using Xunit;

namespace BadCut.Tests;

/// <summary>The one-click captions install, against a little web server on this PC (no internet, no real 574 MB).</summary>
public class WhisperInstallerTests : IDisposable
{
    private readonly HttpListener _server = new();
    private readonly string _base, _dir;
    private readonly Dictionary<string, byte[]> _files = [];
    private readonly List<string> _rangeRequests = [];
    private int _served;
    private bool _corrupt;

    public WhisperInstallerTests()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        _base = $"http://localhost:{port}/";
        _server.Prefixes.Add(_base);
        _server.Start();
        _ = Task.Run(Serve);
        _dir = Path.Combine(Path.GetTempPath(), "badcut-whisper-test-" + Guid.NewGuid().ToString("N")[..8]);
    }

    private async Task Serve()
    {
        while (_server.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _server.GetContextAsync(); } catch { return; }
            var name = ctx.Request.Url!.AbsolutePath.Trim('/');
            if (!_files.TryGetValue(name, out var data)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); continue; }
            if (_corrupt) { data = (byte[])data.Clone(); data[^1] ^= 0xFF; }
            long from = 0;
            if (ctx.Request.Headers["Range"] is { } range && range.StartsWith("bytes="))
            {
                lock (_rangeRequests) _rangeRequests.Add(range);
                from = long.Parse(range[6..].TrimEnd('-'));
                ctx.Response.StatusCode = 206;
            }
            Interlocked.Increment(ref _served);
            ctx.Response.ContentLength64 = data.Length - from;
            try { await ctx.Response.OutputStream.WriteAsync(data.AsMemory((int)from)); } catch { }
            ctx.Response.Close();
        }
    }

    private (WhisperInstaller.Package Engine, WhisperInstaller.Package Model) Fixtures()
    {
        // A zip with a stand-in whisper-cli.exe, and 3 MB of "model".
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var w = new StreamWriter(zip.CreateEntry("Release/whisper-cli.exe").Open());
            w.Write("not really an exe");
        }
        var zipBytes = ms.ToArray();
        var model = new byte[3 * 1024 * 1024];
        new Random(7).NextBytes(model);
        _files["engine.zip"] = zipBytes;
        _files["ggml-test-base.bin"] = model;
        WhisperInstaller.Package P(string file, byte[] bytes, string folder, bool unzip) =>
            new(file, _base + file, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), file, folder, unzip, "test", "localhost");
        return (P("engine.zip", zipBytes, "bin", true), P("ggml-test-base.bin", model, "models", false));
    }

    [Fact]
    public async Task Installs_Checks_AndIsFoundAfterwards()
    {
        var (engine, model) = Fixtures();
        var steps = new List<WhisperInstaller.Progress>();
        await WhisperInstaller.InstallAsync(new SyncProgress<WhisperInstaller.Progress>(steps.Add), default, [engine, model], _dir);
        Assert.True(File.Exists(Path.Combine(_dir, "bin", "Release", "whisper-cli.exe")));
        Assert.True(File.Exists(Path.Combine(_dir, "models", "ggml-test-base.bin")));
        Assert.Equal(steps[^1].Total, steps[^1].Done);
        Assert.Equal(engine.Size + model.Size, steps[^1].Total);
        Assert.False(File.Exists(Path.Combine(_dir, "downloads", "ggml-test-base.bin")), "the big file isn't kept twice");

        Environment.SetEnvironmentVariable("BADCUT_WHISPER_DIR", _dir);
        try { Assert.NotNull(WhisperEngine.Locate(out _)); }
        finally { Environment.SetEnvironmentVariable("BADCUT_WHISPER_DIR", null); }

        int servedBefore = _served;
        await WhisperInstaller.InstallAsync(null, default, [engine], _dir);           // already there and correct: no download
        Assert.Equal(servedBefore, _served);
    }

    [Fact]
    public async Task AChangedFile_IsRefused_AndNotKept()
    {
        var (_, model) = Fixtures();
        _corrupt = true;
        var ex = await Assert.ThrowsAsync<IOException>(() => WhisperInstaller.InstallAsync(null, default, [model], _dir));
        Assert.Contains("checksum", ex.Message);
        Assert.False(File.Exists(Path.Combine(_dir, "models", model.FileName)));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "downloads")));
    }

    [Fact]
    public async Task AnInterruptedDownload_Resumes()
    {
        var (_, model) = Fixtures();
        // An earlier try that stopped half way.
        Directory.CreateDirectory(Path.Combine(_dir, "downloads"));
        File.WriteAllBytes(Path.Combine(_dir, "downloads", model.FileName + ".part"), _files[model.FileName].AsSpan(0, 1_000_000).ToArray());
        await WhisperInstaller.InstallAsync(null, default, [model], _dir);
        Assert.Contains("bytes=1000000-", _rangeRequests);
        Assert.Equal(_files[model.FileName], File.ReadAllBytes(Path.Combine(_dir, "models", model.FileName)));
    }

    [Fact]
    public async Task TheChosenFolder_IsWhereItGoes_AndWhereItIsFound()
    {
        var (engine, model) = Fixtures();
        var before = WhisperInstaller.ChosenFolder;
        WhisperInstaller.ChosenFolder = _dir;                                        // e.g. a folder on D:, picked by the user
        try
        {
            Assert.Equal(_dir, WhisperInstaller.Folder);
            Assert.Null(WhisperEngine.LocateIn(_dir, out var none));
            Assert.Equal("", none);                                                   // nothing there at all: no complaint
            await WhisperInstaller.InstallAsync(null, default, [engine], _dir);
            Assert.Null(WhisperEngine.LocateIn(_dir, out var why));
            Assert.Contains("no speech model", why);                                  // the exe alone isn't enough
            await WhisperInstaller.InstallAsync(null, default, [model], _dir);
            var found = WhisperEngine.LocateIn(_dir, out _);
            Assert.NotNull(found);
            Assert.StartsWith(_dir, found!.ModelPath);
            Assert.StartsWith(_dir, WhisperEngine.Locate(out _)!.CliPath);           // the app looks there first
        }
        finally { WhisperInstaller.ChosenFolder = before; }
        Assert.Equal(WhisperInstaller.DefaultFolder, WhisperInstaller.Folder);
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }

    public void Dispose()
    {
        _server.Stop();
        _server.Close();
        try { Directory.Delete(_dir, true); } catch { }
    }
}
