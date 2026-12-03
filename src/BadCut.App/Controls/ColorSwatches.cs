using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BadCut.App.Controls;

/// <summary>A row of colour swatches (picked for the dark theme) plus "custom": for track colours.</summary>
public static class ColorSwatches
{
    public static readonly (string Hex, string Name)[] Colors =
    [
        ("#5B8CFF", "Blue"), ("#6C7BFF", "Indigo"), ("#8B6CFF", "Violet"), ("#C06CFF", "Purple"),
        ("#E06CB8", "Pink"), ("#E05B6C", "Red"), ("#E0884C", "Orange"), ("#E0B84C", "Yellow"),
        ("#A8C84C", "Lime"), ("#4CC870", "Green"), ("#3FBF9F", "Teal"), ("#4CB8E0", "Cyan"),
        ("#4C7FD9", "Steel"), ("#8A8F9C", "Grey"), ("#B08A6C", "Brown"), ("#D8D8E0", "White"),
    ];

    private static Brush BrushOf(string hex)
    {
        // "#RRGGBBAA" (FFmpeg / title order) → WPF's "#AARRGGBB".
        if (hex.Length == 9 && hex[0] == '#') hex = "#" + hex[7..9] + hex[1..7];
        try { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
        catch { return Brushes.Gray; }
    }

    /// <summary>A wrap panel of swatches; <paramref name="pick"/> gets the chosen "#RRGGBB" (current one outlined).</summary>
    public static WrapPanel Panel(string? current, Action<string> pick, Func<string?>? custom = null) => Panel(Colors, current, pick, custom);

    /// <summary>Colours for text: white, black, greys, warm and cool brights.</summary>
    public static readonly (string Hex, string Name)[] TextColors =
    [
        ("#FFFFFF", "White"), ("#D8D8E0", "Light grey"), ("#6B6B78", "Grey"), ("#000000", "Black"),
        ("#FFD27A", "Gold"), ("#FFB020", "Amber"), ("#FF5A5A", "Red"), ("#FF5AA0", "Pink"),
        ("#B07CFF", "Violet"), ("#5B8CFF", "Blue"), ("#4CB8E0", "Cyan"), ("#4CC870", "Green"), ("#E8E04C", "Yellow"),
    ];

    /// <summary>Box colours (with transparency, FFmpeg-style #RRGGBBAA).</summary>
    public static readonly (string Hex, string Name)[] BoxColors =
    [
        ("#000000B0", "Black, see-through"), ("#000000FF", "Black"), ("#FFFFFFD0", "White"), ("#1E1E28E0", "Graphite"),
        ("#8B6CFFD0", "Violet"), ("#E05B6CD0", "Red"), ("#3FBF9FD0", "Teal"), ("#E0B84CE0", "Yellow"),
    ];

    public static WrapPanel Panel((string Hex, string Name)[] colors, string? current, Action<string> pick, Func<string?>? custom = null)
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };
        foreach (var (hex, name) in colors)
        {
            bool on = string.Equals(hex, current, StringComparison.OrdinalIgnoreCase);
            var b = new Button
            {
                Width = 22, Height = 22, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(0), ToolTip = name,
                Background = BrushOf(hex), BorderBrush = on ? Brushes.White : Brushes.Transparent, BorderThickness = new Thickness(on ? 2 : 1),
                Template = SwatchTemplate,
            };
            b.Click += (_, _) => pick(hex);
            wrap.Children.Add(b);
        }
        if (custom != null)
        {
            var c = new Button { Content = "…", Width = 26, Height = 22, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(0), ToolTip = "Custom colour (hex)" };
            c.Click += (_, _) => { if (custom() is { } hex) pick(hex); };
            wrap.Children.Add(c);
        }
        return wrap;
    }

    /// <summary>"#RRGGBB" from user input ("e0884c", "#E0884C"), or null if it isn't a colour.</summary>
    public static string? Normalize(string? input, bool allowAlpha = false)
    {
        var s = input?.Trim().TrimStart('#') ?? "";
        return (s.Length == 6 || allowAlpha && s.Length == 8) && s.All(Uri.IsHexDigit) ? "#" + s.ToUpperInvariant() : null;
    }

    private static readonly ControlTemplate SwatchTemplate = MakeTemplate();

    private static ControlTemplate MakeTemplate()
    {
        var t = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        t.VisualTree = border;
        return t;
    }
}
