using System.Globalization;
using System.Text;
using BadCut.Core.Model;
using BadCut.Core.Time;

namespace BadCut.Timeline;

/// <summary>A word with its timeline time (from speech recognition).</summary>
public readonly record struct CaptionWord(string Text, long Start, long End);

/// <summary>One caption: text shown from Start to End (timeline flicks).</summary>
public sealed record Caption(string Text, long Start, long End);

/// <summary>How words are grouped into captions.</summary>
public sealed record CaptionLayout
{
    /// <summary>Most characters on screen at once (one line ≈ 42 for 16:9; ~26 reads better on vertical video).</summary>
    public int MaxChars { get; init; } = 42;
    /// <summary>Longest a caption stays up.</summary>
    public double MaxSeconds { get; init; } = 5;
    /// <summary>A pause this long starts a new caption.</summary>
    public double PauseSeconds { get; init; } = 0.6;
    /// <summary>Shortest a caption stays up (stretched into the gap after it if needed).</summary>
    public double MinSeconds { get; init; } = 0.8;
}

/// <summary>
/// Captions: grouping recognised words into readable captions, SRT in and out, and captions as Title clips on a
/// "Captions" track. Captions ARE title clips, so the GPU preview, export, trimming, moving and the Inspector's text
/// box all work on them already; SRT export reads them back from that track.
/// </summary>
public static class Captions
{
    public const string TrackName = "Captions";

    /// <summary>Words into captions: break at sentence ends, pauses, the length limit and the time limit.</summary>
    public static List<Caption> Group(IReadOnlyList<CaptionWord> words, CaptionLayout layout)
    {
        var groups = new List<List<CaptionWord>>();
        var current = new List<CaptionWord>();
        long maxDur = Flicks.FromSeconds(layout.MaxSeconds), pause = Flicks.FromSeconds(layout.PauseSeconds);

        void Flush()
        {
            if (current.Count == 0) return;
            groups.Add([.. current]);
            current.Clear();
        }

        foreach (var raw in words)
        {
            var w = raw with { Text = raw.Text.Trim() };
            if (w.Text.Length == 0) continue;
            if (current.Count > 0)
            {
                string joined = Join(current.Select(x => x.Text).Append(w.Text));
                bool tooLong = joined.Length > layout.MaxChars;
                bool tooSlow = w.End - current[0].Start > maxDur;
                bool gap = w.Start - current[^1].End >= pause;
                bool sentenceEnded = EndsSentence(current[^1].Text) && Join(current.Select(x => x.Text)).Length >= layout.MaxChars / 3;
                if (tooLong && !gap && !sentenceEnded && SplitPoint(current, layout) is int cut)
                {
                    // Too long: end this caption at its last comma or full stop rather than mid-phrase, and carry the
                    // words after it into the next one (so a sentence's tail doesn't open the next caption).
                    var tail = current.Skip(cut + 1).ToList();
                    current.RemoveRange(cut + 1, current.Count - cut - 1);
                    Flush();
                    current.AddRange(tail);
                    if (Join(current.Select(x => x.Text).Append(w.Text)).Length > layout.MaxChars) Flush();
                }
                else if (tooLong || tooSlow || gap || sentenceEnded) Flush();
            }
            current.Add(w);
        }
        Flush();
        Balance(groups, layout, pause);
        var result = groups.Select(g => new Caption(Join(g.Select(w => w.Text)), g[0].Start, g[^1].End)).Where(c => c.Text.Length > 0).ToList();

        // Minimum reading time: stretch into the following gap, never over the next caption.
        long min = Flicks.FromSeconds(layout.MinSeconds);
        for (int i = 0; i < result.Count; i++)
        {
            var c = result[i];
            if (c.End - c.Start >= min) continue;
            long limit = i + 1 < result.Count ? result[i + 1].Start : long.MaxValue;
            result[i] = c with { End = Math.Min(c.Start + min, Math.Max(c.End, limit)) };
        }
        return result;
    }

    /// <summary>
    /// Where a caption was cut only because it was full (no punctuation, no pause, and the next one carries on the same
    /// phrase), move the cut so the two read as even halves: "where bad ideas receive" / "suspiciously serious
    /// engineering." rather than a full line and a stub.
    /// </summary>
    private static void Balance(List<List<CaptionWord>> groups, CaptionLayout layout, long pause)
    {
        for (int i = 0; i + 1 < groups.Count; i++)
        {
            var a = groups[i];
            var b = groups[i + 1];
            if (a.Count == 0 || b.Count == 0 || IsBreak(a[^1].Text) || b[0].Start - a[^1].End >= pause) continue;
            var all = a.Concat(b).ToList();
            int bestCut = a.Count;
            int bestScore = Score(a.Count);
            for (int cut = 1; cut < all.Count; cut++)
            {
                if (cut == a.Count) continue;
                // Prefer cutting after punctuation inside the pair; otherwise the most even split that fits.
                int score = Score(cut) - (IsBreak(all[cut - 1].Text) ? layout.MaxChars : 0);
                if (score < bestScore) { bestScore = score; bestCut = cut; }
            }
            if (bestCut == a.Count) continue;
            groups[i] = all.Take(bestCut).ToList();
            groups[i + 1] = all.Skip(bestCut).ToList();

            int Score(int cut)
            {
                int l1 = Join(all.Take(cut).Select(w => w.Text)).Length, l2 = Join(all.Skip(cut).Select(w => w.Text)).Length;
                return l1 > layout.MaxChars || l2 > layout.MaxChars ? int.MaxValue / 2 : Math.Max(l1, l2);
            }
        }
    }

    private static bool IsBreak(string word) => word.Length > 0 && ".?!…,;:".Contains(word[^1]);

    /// <summary>The last word (index) ending in punctuation that leaves a reasonable first part, or null.</summary>
    private static int? SplitPoint(List<CaptionWord> words, CaptionLayout layout)
    {
        for (int i = words.Count - 2; i >= 0; i--)
        {
            string t = words[i].Text;
            if (t.Length > 0 && ".?!…,;:".Contains(t[^1]) && Join(words.Take(i + 1).Select(x => x.Text)).Length >= layout.MaxChars / 3) return i;
        }
        return null;
    }

    private static bool EndsSentence(string word) => word.Length > 0 && ".?!…".Contains(word[^1]);

    /// <summary>Joins words with spaces, without a space before punctuation that whisper may emit as its own token.</summary>
    private static string Join(IEnumerable<string> words)
    {
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            if (sb.Length > 0 && !(w.Length > 0 && ",.?!:;…%)".Contains(w[0]))) sb.Append(' ');
            sb.Append(w);
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// "Spell these right": the recogniser hears "Bad Cut" for BadCUT and "Nera" for Nerah's lowercase forms. For each
    /// comma-separated term, consecutive words that spell it (letters only, any case) become the term, keeping any
    /// punctuation after the last of them. Multi-word terms ("Bad Ideas Works") get their capitals back the same way.
    /// </summary>
    public static List<CaptionWord> ApplySpellings(IReadOnlyList<CaptionWord> words, string? terms)
    {
        var list = words.ToList();
        if (string.IsNullOrWhiteSpace(terms)) return list;
        static string Key(string s) => new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        foreach (var term in terms.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).OrderByDescending(t => t.Length))
        {
            string key = Key(term);
            if (key.Length == 0) continue;
            int termWords = term.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            for (int i = 0; i < list.Count; i++)
                for (int n = Math.Min(4, list.Count - i); n >= 1; n--)
                {
                    var run = list.Skip(i).Take(n).ToList();
                    if (Key(string.Concat(run.Select(w => w.Text))) != key) continue;
                    string last = run[^1].Text;
                    int p = last.Length;
                    while (p > 0 && !char.IsLetterOrDigit(last[p - 1])) p--;
                    string trailing = last[p..];
                    if (termWords > 1 && n == termWords)
                    {
                        // Same number of words: keep them as words (their own timings), just spelled like the term.
                        var parts = term.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        for (int k = 0; k < n; k++) list[i + k] = list[i + k] with { Text = parts[k] + (k == n - 1 ? trailing : "") };
                    }
                    else
                    {
                        list[i] = new CaptionWord(term + trailing, run[0].Start, run[^1].End);
                        list.RemoveRange(i + 1, n - 1);
                    }
                    break;
                }
        }
        return list;
    }

    // ------------------------------------------------------------------ SRT

    public static string ToSrt(IEnumerable<Caption> captions, long offset = 0)
    {
        var sb = new StringBuilder();
        int n = 1;
        foreach (var c in captions.Where(c => c.End > c.Start).OrderBy(c => c.Start))
        {
            sb.Append(n++).Append("\r\n")
              .Append(SrtTime(c.Start - offset)).Append(" --> ").Append(SrtTime(c.End - offset)).Append("\r\n")
              .Append(c.Text.Replace("\r\n", "\n").Replace("\n", "\r\n")).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    private static string SrtTime(long t)
    {
        long ms = Math.Max(0, (long)Math.Round(Flicks.ToSeconds(t) * 1000));
        return $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}";
    }

    /// <summary>Reads SRT (also tolerates WebVTT-style '.' millisecond separators and missing index lines).</summary>
    public static List<Caption> ParseSrt(string srt)
    {
        var result = new List<Caption>();
        var blocks = srt.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var block in blocks)
        {
            var lines = block.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
            int timeLine = lines.FindIndex(l => l.Contains("-->"));
            if (timeLine < 0) continue;
            var parts = lines[timeLine].Split("-->");
            if (parts.Length != 2 || !TryParseTime(parts[0], out var a) || !TryParseTime(parts[1].Trim().Split(' ')[0], out var b) || b <= a) continue;
            string text = string.Join("\n", lines.Skip(timeLine + 1));
            if (text.Length > 0) result.Add(new Caption(text, a, b));
        }
        return result;
    }

    private static bool TryParseTime(string s, out long t)
    {
        t = 0;
        s = s.Trim().Replace(',', '.');
        var hms = s.Split(':');
        if (hms.Length is < 2 or > 3) return false;
        double sec = 0;
        foreach (var p in hms.SkipLast(1))
        {
            if (!int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return false;
            sec = sec * 60 + v * 60;
        }
        if (!double.TryParse(hms[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var last)) return false;
        sec += last;
        t = Flicks.FromSeconds(sec);
        return true;
    }

    // ------------------------------------------------------------------ captions as title clips

    /// <summary>The caption look: lower third, readable box, sized for the frame (smaller text on vertical video).</summary>
    public static TitleSettings Style(ProjectSettings s, string text)
    {
        bool vertical = s.Height > s.Width;
        return new TitleSettings
        {
            Text = text, FontFamily = "Segoe UI", Bold = true, Color = "#FFFFFF",
            FontSize = vertical ? 64 : 52, OutlineWidth = 0, Shadow = false,
            VerticalAnchor = vertical ? 0.72 : 0.86, BackgroundColor = "#000000B0",
        };
    }

    /// <summary>The Captions track (created on top if missing).</summary>
    public static Track CaptionTrack(Sequence seq)
    {
        var t = seq.Tracks.FirstOrDefault(x => x.Kind == TrackKind.Video && x.Name == TrackName);
        if (t != null) return t;
        t = new Track { Name = TrackName, Kind = TrackKind.Video, Color = "#E0B84C", Height = 40 };
        seq.Tracks.Insert(0, t);                                            // top: captions sit over everything
        return t;
    }

    /// <summary>
    /// Puts captions on the Captions track as Title clips (snapped to frames, never overlapping), replacing the
    /// track's clips inside [from, to). Returns the clips made.
    /// </summary>
    public static List<Clip> Place(Project p, Sequence seq, IReadOnlyList<Caption> captions, long from, long to, TitleSettings? style = null)
    {
        var track = CaptionTrack(seq);
        track.Clips.RemoveAll(c => c.Start < to && c.End > from);
        var fps = p.Settings.FrameRate;
        long fd = p.FrameDuration;
        var made = new List<Clip>();
        long lastEnd = long.MinValue;
        foreach (var cap in captions.OrderBy(c => c.Start))
        {
            long a = Math.Max(FrameRates.SnapToFrame(cap.Start, fps), lastEnd == long.MinValue ? 0 : lastEnd);
            long b = Math.Max(a + fd, FrameRates.SnapToFrame(cap.End, fps));
            if (a < from || a >= to) continue;
            var st = (style ?? Style(p.Settings, "")).Clone();
            st.Text = cap.Text;
            var clip = new Clip { Kind = ClipKind.Title, Name = cap.Text.Length > 40 ? cap.Text[..40] + "…" : cap.Text, Start = a, Duration = b - a, Title = st };
            track.Clips.Add(clip);
            made.Add(clip);
            lastEnd = b;
        }
        track.SortClips();
        return made;
    }

    /// <summary>The captions on the Captions track (for SRT export).</summary>
    public static List<Caption> FromTrack(Sequence seq) =>
        seq.Tracks.FirstOrDefault(x => x.Kind == TrackKind.Video && x.Name == TrackName) is { } t
            ? t.Clips.Where(c => c.Kind == ClipKind.Title && c.Title != null).OrderBy(c => c.Start).Select(c => new Caption(c.Title!.Text, c.Start, c.End)).ToList()
            : [];
}
