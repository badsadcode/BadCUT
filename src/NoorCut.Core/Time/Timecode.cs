using System.Globalization;

namespace NoorCut.Core.Time;

/// <summary>Non-drop-frame HH:MM:SS:FF timecode (what the mockup shows) plus parsing.</summary>
public static class Timecode
{
    public static string Format(long flicks, Rational fps)
    {
        bool neg = flicks < 0;
        long frame = FrameRates.FlicksToFrame(Math.Abs(flicks), fps);
        long nominal = Math.Max(1, (long)Math.Round(fps.ToDouble()));
        long ff = frame % nominal;
        long totalSeconds = frame / nominal;
        string s = $"{totalSeconds / 3600:00}:{totalSeconds / 60 % 60:00}:{totalSeconds % 60:00}:{ff:00}";
        return neg ? "-" + s : s;
    }

    /// <summary>Accepts "HH:MM:SS:FF", "MM:SS:FF", "SS:FF" or plain seconds "12.5".</summary>
    public static bool TryParse(string text, Rational fps, out long flicks)
    {
        flicks = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (!text.Contains(':'))
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var sec))
            {
                flicks = FrameRates.SnapToFrame(Flicks.FromSeconds(sec), fps);
                return true;
            }
            return false;
        }
        var parts = text.Split(':');
        if (parts.Length > 4) return false;
        long[] v = new long[4];
        int offset = 4 - parts.Length;
        for (int i = 0; i < parts.Length; i++)
            if (!long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out v[offset + i]) || v[offset + i] < 0) return false;
        long nominal = Math.Max(1, (long)Math.Round(fps.ToDouble()));
        long frames = ((v[0] * 3600 + v[1] * 60 + v[2]) * nominal) + v[3];
        flicks = FrameRates.FrameToFlicks(frames, fps);
        return true;
    }
}
