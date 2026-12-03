using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;

namespace BadCut.App.Controls;

/// <summary>
/// Every font installed on this PC, each shown in its own typeface with a sample, so you see the shape while you pick.
/// Virtualised (hundreds of fonts open instantly); type to jump to a name.
/// </summary>
public static class FontPicker
{
    public sealed record Choice(string Name, FontFamily Family)
    {
        public override string ToString() => Name;
    }

    private static List<Choice>? _all;

    /// <summary>The installed font families, sorted, by their English (or first) name.</summary>
    public static IReadOnlyList<Choice> All => _all ??= Fonts.SystemFontFamilies
        .Select(f => new Choice(NameOf(f), f))
        .Where(c => c.Name.Length > 0)
        .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
        .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    private static string NameOf(FontFamily f) =>
        f.FamilyNames.TryGetValue(XmlLanguage.GetLanguage("en-us"), out var en) ? en : f.FamilyNames.Values.FirstOrDefault() ?? f.Source;

    public static ComboBox Create(string current)
    {
        var box = new ComboBox
        {
            ItemsSource = All, IsTextSearchEnabled = true, MaxDropDownHeight = 420,
            ItemTemplate = Template(), ToolTip = "Every font installed on this PC, shown in its own shape. Type to jump.",
        };
        TextSearch.SetTextPath(box, "Name");
        box.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        VirtualizingPanel.SetIsVirtualizing(box, true);
        VirtualizingPanel.SetVirtualizationMode(box, VirtualizationMode.Recycling);
        box.SelectedItem = All.FirstOrDefault(c => string.Equals(c.Name, current, StringComparison.OrdinalIgnoreCase));
        return box;
    }

    /// <summary>Name in the UI font, then a sample in the font itself.</summary>
    private static DataTemplate Template()
    {
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.MarginProperty, new Thickness(0, 2, 0, 2));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding("Name"));
        name.SetValue(TextBlock.FontSizeProperty, 11.0);
        name.SetValue(TextBlock.OpacityProperty, 0.7);
        var sample = new FrameworkElementFactory(typeof(TextBlock));
        sample.SetValue(TextBlock.TextProperty, "Nerah & BadCUT 123");
        sample.SetBinding(TextBlock.FontFamilyProperty, new Binding("Family"));
        sample.SetValue(TextBlock.FontSizeProperty, 17.0);
        panel.AppendChild(name);
        panel.AppendChild(sample);
        return new DataTemplate { VisualTree = panel };
    }

    /// <summary>
    /// The font file Windows uses for this family (bold or regular), so the export draws exactly this font. Null when
    /// Windows can't say (the export then looks the family up itself).
    /// </summary>
    public static string? FileFor(string family, bool bold)
    {
        try
        {
            var face = new Typeface(new FontFamily(family), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            if (!face.TryGetGlyphTypeface(out var glyphs)) return null;
            string path = glyphs.FontUri.LocalPath;
            return File.Exists(path) ? path : null;
        }
        catch { return null; }
    }
}
