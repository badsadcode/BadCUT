using BadCut.Core.Model;
using BadCut.Export;

namespace BadCut.Tests;

/// <summary>Titles use the font that was picked: its stored file, or Windows' installed-fonts list (not Segoe UI by default).</summary>
public class FontTests
{
    private static readonly string Fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);

    [Theory]
    [InlineData("Calibri", false, "calibri.ttf")]
    [InlineData("Calibri", true, "calibrib.ttf")]
    [InlineData("Comic Sans MS", false, "comic.ttf")]
    [InlineData("Cambria Math", false, "cambria.ttc")]                        // listed as "Cambria & Cambria Math"
    public void InstalledFonts_ResolveToTheirOwnFiles(string family, bool bold, string file)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(Fonts, file))) return;   // not on this Windows
        Assert.Equal(file, Path.GetFileName(TitleRenderer.ResolveFontFile(family, bold)), ignoreCase: true);
    }

    [Fact]
    public void AStoredFontFile_IsWhatTheExportUses()
    {
        string calibri = Path.Combine(Fonts, "calibri.ttf");
        if (!File.Exists(calibri)) return;
        var t = new TitleSettings { Text = "x", FontFamily = "Some Name Windows Doesn't Know", FontFile = calibri };
        string filter = TitleRenderer.DrawText(t, Path.Combine(Path.GetTempPath(), "BadCUT", "fonttest"), 1);
        Assert.Contains(TitleRenderer.EscapePath(calibri), filter);
    }
}
