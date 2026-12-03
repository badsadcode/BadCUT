namespace BadCut.Core.Model;

/// <summary>A drawn title: straight-alpha BGRA at the frame size, and where the text sits (frame pixels).</summary>
public sealed record TitleImage(byte[] Bgra, int Width, int Height, double X, double Y, double W, double H);

/// <summary>Draws title clips (text, fill, outline, shadow, glow, box) into frame-sized images.</summary>
public interface ITitleRasterizer
{
    /// <summary>The title at <paramref name="width"/>×<paramref name="height"/>; sizes in the settings are for a 1080-line frame.</summary>
    TitleImage Render(TitleSettings title, int width, int height);
}

/// <summary>
/// The title renderer in use. The app plugs in the Windows text engine (BadCut.Text); the GPU preview and the export
/// both draw titles through it, so they show the same picture. When none is set, the exporter falls back to FFmpeg's
/// drawtext (fewer options).
/// </summary>
public static class TitleRasterizer
{
    public static ITitleRasterizer? Current { get; set; }
}

public enum TextAlign { Left, Center, Right }
