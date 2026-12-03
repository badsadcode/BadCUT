using System.IO.Compression;

namespace BadCut.Export;

/// <summary>A minimal 8-bit greyscale PNG writer (for masks the export graph reads, e.g. the Vignette effect's).</summary>
public static class PngWriter
{
    public static void WriteGray(string path, int width, int height, Func<int, int, byte> pixel)
    {
        using var f = File.Create(path);
        f.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BE(ihdr, 0, width); BE(ihdr, 4, height);
        ihdr[8] = 8; ihdr[9] = 0;                                   // 8-bit, greyscale
        Chunk(f, "IHDR", ihdr);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[width + 1];                          // filter byte 0 (none) + pixels
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++) row[x + 1] = pixel(x, y);
                z.Write(row);
            }
        }
        Chunk(f, "IDAT", raw.ToArray());
        Chunk(f, "IEND", []);
    }

    /// <summary>8-bit RGBA PNG from straight-alpha BGRA pixels (title images for the export graph).</summary>
    public static void WriteBgra(string path, int width, int height, byte[] bgra)
    {
        using var f = File.Create(path);
        f.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BE(ihdr, 0, width); BE(ihdr, 4, height);
        ihdr[8] = 8; ihdr[9] = 6;                                   // 8-bit, RGBA
        Chunk(f, "IHDR", ihdr);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[width * 4 + 1];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 4;
                    row[1 + x * 4] = bgra[i + 2]; row[2 + x * 4] = bgra[i + 1]; row[3 + x * 4] = bgra[i]; row[4 + x * 4] = bgra[i + 3];
                }
                z.Write(row);
            }
        }
        Chunk(f, "IDAT", raw.ToArray());
        Chunk(f, "IEND", []);
    }

    private static void Chunk(Stream f, string type, byte[] data)
    {
        var len = new byte[4];
        BE(len, 0, data.Length);
        f.Write(len);
        var td = new byte[4 + data.Length];
        for (int i = 0; i < 4; i++) td[i] = (byte)type[i];
        data.CopyTo(td, 4);
        f.Write(td);
        var crc = new byte[4];
        BE(crc, 0, (int)Crc32(td));
        f.Write(crc);
    }

    private static void BE(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (var b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
