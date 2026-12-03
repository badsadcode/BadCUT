using System.Globalization;
using System.Text;
using BadCut.Core.Model;

namespace BadCut.Export;

/// <summary>Builds an FFmpeg drawtext filter for a title clip (text is passed via a UTF-8 file, never escaped inline).</summary>
public static class TitleRenderer
{
    public static string DrawText(TitleSettings t, string workDir, double scale)
    {
        Directory.CreateDirectory(workDir);
        string textFile = Path.Combine(workDir, $"title_{Guid.NewGuid():N}.txt");
        File.WriteAllText(textFile, t.Text.Replace("\r\n", "\n"), new UTF8Encoding(false));
        string size = (t.FontSize * scale).ToString("0.##", CultureInfo.InvariantCulture);
        var sb = new StringBuilder("drawtext=");
        string? fontFile = t.FontFile is { } ff && File.Exists(ff) ? ff : ResolveFontFile(t.FontFamily, t.Bold);
        sb.Append(fontFile != null ? $"fontfile='{EscapePath(fontFile)}'" : $"font='{t.FontFamily.Replace("'", "")}'");
        sb.Append($":textfile='{EscapePath(textFile)}':fontsize={size}:fontcolor={Col(t.Color)}");
        sb.Append($":x=(w-text_w)/2:y=(h-text_h)*{t.VerticalAnchor.ToString("0.###", CultureInfo.InvariantCulture)}:line_spacing={(int)(t.FontSize * scale * 0.2)}");
        if (t.OutlineWidth > 0) sb.Append($":borderw={(int)Math.Max(1, t.OutlineWidth * scale)}:bordercolor={Col(t.OutlineColor)}");
        if (t.Shadow) sb.Append($":shadowx={(int)Math.Max(1, 3 * scale)}:shadowy={(int)Math.Max(1, 3 * scale)}:shadowcolor=black@0.6");
        if (!string.IsNullOrEmpty(t.BackgroundColor)) sb.Append($":box=1:boxcolor={Col(t.BackgroundColor)}:boxborderw={(int)(24 * scale)}");
        return sb.ToString();
    }

    private static string Col(string hex) => hex.StartsWith('#') ? "0x" + hex[1..] : hex;

    /// <summary>Filtergraph-safe path: forward slashes, escaped drive colon (two-level escaping).</summary>
    public static string EscapePath(string path) => path.Replace('\\', '/').Replace(":", "\\:").Replace("'", "");

    private static readonly Dictionary<string, (string Regular, string Bold)> WindowsFonts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Segoe UI"] = ("segoeui.ttf", "segoeuib.ttf"),
        ["Arial"] = ("arial.ttf", "arialbd.ttf"),
        ["Impact"] = ("impact.ttf", "impact.ttf"),
        ["Consolas"] = ("consola.ttf", "consolab.ttf"),
        ["Georgia"] = ("georgia.ttf", "georgiab.ttf"),
        ["Bahnschrift"] = ("bahnschrift.ttf", "bahnschrift.ttf"),
        ["Times New Roman"] = ("times.ttf", "timesbd.ttf"),
        ["Verdana"] = ("verdana.ttf", "verdanab.ttf"),
    };

    public static string? ResolveFontFile(string family, bool bold)
    {
        if (!OperatingSystem.IsWindows()) return null; // fontconfig resolves by family name
        string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (WindowsFonts.TryGetValue(family, out var f))
        {
            string path = Path.Combine(fonts, bold ? f.Bold : f.Regular);
            if (File.Exists(path)) return path;
        }
        string? installed = FromRegistry(family, bold) ?? (bold ? FromRegistry(family, false) : null);
        if (installed != null) return installed;
        string fallback = Path.Combine(fonts, bold ? "segoeuib.ttf" : "segoeui.ttf");
        return File.Exists(fallback) ? fallback : null;
    }

    /// <summary>
    /// Windows' installed-fonts list (machine-wide and per-user): value names like "Bahnschrift (TrueType)" or
    /// "Arial Bold (TrueType)", data a file name in the Fonts folder or a full path (per-user installs).
    /// </summary>
    private static string? FromRegistry(string family, bool bold)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string want = family + (bold ? " Bold" : "");
        string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        foreach (var root in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
        {
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
            if (key == null) continue;
            foreach (var name in key.GetValueNames())
            {
                int paren = name.LastIndexOf(" (", StringComparison.Ordinal);
                string face = paren > 0 ? name[..paren] : name;
                // "Cambria & Cambria Math" lists two families in one file.
                if (!face.Split(" & ").Any(f => string.Equals(f.Trim(), want, StringComparison.OrdinalIgnoreCase))) continue;
                if (key.GetValue(name) is not string file) continue;
                string path = Path.IsPathRooted(file) ? file : Path.Combine(fonts, file);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }
}
