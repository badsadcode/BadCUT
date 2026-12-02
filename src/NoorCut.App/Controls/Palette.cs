using System.Windows;
using System.Windows.Media;

namespace NoorCut.App.Controls;

/// <summary>Frozen brushes/pens for custom-drawn controls, read from the active theme dictionary.</summary>
internal static class Palette
{
    public static Color C(string key) => Application.Current?.Resources[key] is Color c ? c : Colors.Magenta;
    public static SolidColorBrush B(string key) => Freeze(new SolidColorBrush(C(key)));
    public static SolidColorBrush B(Color c, double opacity = 1) => Freeze(new SolidColorBrush(Color.FromArgb((byte)(c.A * opacity), c.R, c.G, c.B)));
    public static Pen P(Brush b, double w) { var p = new Pen(b, w); p.Freeze(); return p; }
    public static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public static Color Parse(string? hex, Color fallback)
    {
        try { return hex == null ? fallback : (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }

    public static readonly Typeface Ui = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    public static readonly Typeface UiSemi = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    public static readonly Typeface Icons = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    public static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
}
