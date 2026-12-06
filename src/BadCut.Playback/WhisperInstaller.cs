using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace BadCut.Playback;

/// <summary>
/// One-click install of the auto-captions engine: whisper.cpp (CPU build) and its speech model, from their official
/// homes, into BadCUT's own folder (no admin rights). Only ever started by the user, after a dialog that shows what,
/// from where, how big and under which licence. Every file is checked against a SHA-256 pinned here, so a corrupted or
/// altered download is refused, and an interrupted download resumes where it stopped.
/// </summary>
public static class WhisperInstaller
{
    /// <param name="Folder">Sub-folder of the install folder the file ends up in (zips are unpacked there).</param>
    public sealed record Package(string Name, string Url, long Size, string Sha256, string FileName, string Folder, bool Unzip, string Licence, string Home);

    public static readonly Package Engine = new(
        "whisper.cpp speech engine (b5907, CPU build)",
        "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip",
        9_168_428, "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b",
        "whisper-bin-x64.zip", "bin", Unzip: true, "MIT", "github.com/ggml-org/whisper.cpp");

    public static readonly Package Model = new(
        "Speech model: Whisper large-v3-turbo (q5_0)",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q5_0.bin",
        574_041_195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2",
        "ggml-large-v3-turbo-q5_0.bin", "models", Unzip: false, "MIT (OpenAI's Whisper weights, converted by the ggml authors)", "huggingface.co/ggerganov/whisper.cpp");

    public static IReadOnlyList<Package> Packages => [Engine, Model];

    /// <summary>%LOCALAPPDATA%\BadCUT\whisper: the suggestion when the user hasn't chosen a folder.</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BadCUT", "whisper");

    /// <summary>
    /// The folder the user chose for the engine (to install into, or one that already has it), remembered in the app's
    /// settings and set at start-up. Null or empty = <see cref="DefaultFolder"/>.
    /// </summary>
    public static string? ChosenFolder { get; set; }

    /// <summary>Where the one-click install puts it and where WhisperEngine.Locate looks first.</summary>
    public static string Folder => ChosenFolder is { Length: > 0 } f ? f : DefaultFolder;

    public static long TotalBytes(IEnumerable<Package> packages) => packages.Sum(p => p.Size);

    /// <summary>Progress: what is happening, and bytes done of the total.</summary>
    public readonly record struct Progress(string Step, long Done, long Total);

    /// <summary>
    /// Downloads, checks and unpacks <paramref name="packages"/> into <paramref name="folder"/>. Files already there and
    /// correct are kept; a partial download from an earlier try is resumed. Throws on a failed check (with the reason).
    /// </summary>
    public static async Task InstallAsync(IProgress<Progress>? progress, CancellationToken ct,
        IReadOnlyList<Package>? packages = null, string? folder = null, HttpClient? http = null)
    {
        packages ??= Packages;
        folder ??= Folder;
        var dl = Path.Combine(folder, "downloads");
        Directory.CreateDirectory(dl);
        bool ownClient = http == null;
        http ??= new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.None }) { Timeout = Timeout.InfiniteTimeSpan };
        if (ownClient) http.DefaultRequestHeaders.UserAgent.ParseAdd("BadCUT-video-editor");   // generic: nothing personal
        long total = TotalBytes(packages), before = 0;
        try
        {
            foreach (var p in packages)
            {
                string file = Path.Combine(dl, p.FileName), part = file + ".part";
                if (!(File.Exists(file) && await IsIntactAsync(file, p, ct)))
                {
                    if (File.Exists(file)) File.Delete(file);
                    await DownloadAsync(http, p, part, before, total, progress, ct);
                    File.Move(part, file, overwrite: true);
                }
                progress?.Report(new($"Checking {p.Name}…", before + p.Size, total));
                var target = Path.Combine(folder, p.Folder);
                Directory.CreateDirectory(target);
                if (p.Unzip)
                {
                    progress?.Report(new($"Unpacking {p.Name}…", before + p.Size, total));
                    ZipFile.ExtractToDirectory(file, target, overwriteFiles: true);
                }
                else
                {
                    string dest = Path.Combine(target, p.FileName);
                    if (!(File.Exists(dest) && new FileInfo(dest).Length == p.Size)) File.Copy(file, dest, overwrite: true);
                    File.Delete(file);                                       // the big one: don't keep it twice
                }
                before += p.Size;
            }
            progress?.Report(new("Done", total, total));
        }
        finally
        {
            if (ownClient) http.Dispose();
        }
    }

    private static async Task<bool> IsIntactAsync(string file, Package p, CancellationToken ct)
    {
        if (new FileInfo(file).Length != p.Size) return false;
        await using var s = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).Equals(p.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DownloadAsync(HttpClient http, Package p, string part, long before, long total, IProgress<Progress>? progress, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > p.Size) { File.Delete(part); have = 0; }
        if (have > 0)
        {
            // Resume: the bytes already here go into the checksum first.
            await using var old = File.OpenRead(part);
            var buf = new byte[1 << 20];
            int n;
            while ((n = await old.ReadAsync(buf, ct)) > 0) sha.AppendData(buf, 0, n);
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, p.Url);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (have > 0 && response.StatusCode == HttpStatusCode.OK)
        {
            // The server sent the whole file instead of the rest: start over.
            have = 0;
            sha.GetHashAndReset();
        }
        if (!response.IsSuccessStatusCode)
            throw new IOException($"Downloading {p.Name} failed: {(int)response.StatusCode} {response.ReasonPhrase} ({p.Url}).");
        await using (var src = await response.Content.ReadAsStreamAsync(ct))
        await using (var dst = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            var buf = new byte[1 << 16];
            long done = have, lastReport = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                sha.AppendData(buf, 0, n);
                done += n;
                if (done > p.Size) throw new IOException($"{p.Name}: the download is bigger than expected ({p.Url}). Not using it.");
                if (done - lastReport >= 256 * 1024 || done == p.Size)
                {
                    lastReport = done;
                    progress?.Report(new($"Downloading {p.Name}…", before + done, total));
                }
            }
        }
        string hash = Convert.ToHexString(sha.GetHashAndReset());
        if (new FileInfo(part).Length != p.Size || !hash.Equals(p.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(part);
            throw new IOException($"{p.Name}: the downloaded file doesn't match the expected checksum, so BadCUT won't use it. " +
                                  "Try again later; if it keeps happening, the file may have changed at its source.");
        }
    }
}
