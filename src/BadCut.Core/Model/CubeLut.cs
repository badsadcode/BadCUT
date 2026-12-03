using System.Collections.Concurrent;
using System.Globalization;

namespace BadCut.Core.Model;

/// <summary>
/// A 3D colour lookup table from a .cube file (Adobe/Resolve format, what most "LUT packs" ship): N×N×N RGB entries,
/// red changing fastest, with an optional input domain. Loaded once per file (and again if the file changes).
/// </summary>
public sealed class CubeLut
{
    public int Size { get; private init; }
    /// <summary>R, G, B for each entry, red fastest, then green, then blue (Size³ × 3 floats).</summary>
    public float[] Data { get; private init; } = [];
    public float[] DomainMin { get; private init; } = [0, 0, 0];
    public float[] DomainMax { get; private init; } = [1, 1, 1];
    public string Title { get; private init; } = "";

    private static readonly ConcurrentDictionary<string, (DateTime Stamp, CubeLut Lut)> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Loads (cached) a .cube file; throws with a readable reason when it isn't a 3D cube LUT.</summary>
    public static CubeLut Load(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        if (Cache.TryGetValue(path, out var hit) && hit.Stamp == stamp) return hit.Lut;
        var lut = Parse(File.ReadLines(path), Path.GetFileNameWithoutExtension(path));
        Cache[path] = (stamp, lut);
        return lut;
    }

    public static CubeLut Parse(IEnumerable<string> lines, string name = "")
    {
        int size = 0;
        float[] min = [0, 0, 0], max = [1, 1, 1];
        string title = name;
        var data = new List<float>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            switch (parts[0].ToUpperInvariant())
            {
                case "TITLE": title = line[5..].Trim().Trim('"'); continue;
                case "LUT_3D_SIZE": size = int.Parse(parts[1], CultureInfo.InvariantCulture); continue;
                case "LUT_1D_SIZE": throw new InvalidDataException("This is a 1D LUT; BadCUT reads 3D .cube LUTs (the common kind).");
                case "DOMAIN_MIN": min = parts.Skip(1).Take(3).Select(F).ToArray(); continue;
                case "DOMAIN_MAX": max = parts.Skip(1).Take(3).Select(F).ToArray(); continue;
                case "LUT_3D_INPUT_RANGE": continue;
            }
            if (parts.Length >= 3 && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                data.Add(F(parts[0])); data.Add(F(parts[1])); data.Add(F(parts[2]));
            }
        }
        if (size < 2 || size > 256) throw new InvalidDataException("No LUT_3D_SIZE (or an unusual one) in this .cube file.");
        if (data.Count != size * size * size * 3) throw new InvalidDataException($"The .cube file should have {size * size * size} entries but has {data.Count / 3}.");
        return new CubeLut { Size = size, Data = data.ToArray(), DomainMin = min, DomainMax = max, Title = title };
    }

    private static float F(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
}
