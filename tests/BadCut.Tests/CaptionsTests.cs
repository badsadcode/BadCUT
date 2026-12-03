using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Media;
using BadCut.Playback;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>Auto-captions: grouping words, SRT, captions as title clips, the speech audio, and whisper itself.</summary>
[Collection("media")]
public class CaptionsTests(MediaFixture fx)
{
    private static List<CaptionWord> Words(params (string W, double A, double B)[] w) => w.Select(x => new CaptionWord(x.W, Sec(x.A), Sec(x.B))).ToList();

    [Fact]
    public void Grouping_BreaksAtSentencesPausesAndLength()
    {
        var w = Words(("Welcome", 0.5, 1.0), ("to", 1.0, 1.2), ("BadCUT.", 1.2, 1.8), ("Bad", 1.9, 2.1), ("ideas,", 2.1, 2.5), ("serious", 2.6, 3.0),
            ("engineering.", 3.0, 3.8), ("After", 5.0, 5.3), ("a", 5.3, 5.4), ("pause", 5.4, 5.9));
        var c = Captions.Group(w, new CaptionLayout());
        Assert.Equal(["Welcome to BadCUT.", "Bad ideas, serious engineering.", "After a pause"], c.Select(x => x.Text));
        Assert.Equal(Sec(0.5), c[0].Start);
        Assert.Equal(Sec(3.8), c[1].End);

        var shortLayout = Captions.Group(w, new CaptionLayout { MaxChars = 14 });
        Assert.All(shortLayout, x => Assert.True(x.Text.Length <= 14 || !x.Text.Contains(' '), x.Text));
    }

    [Fact]
    public void Grouping_CutsLongSentencesAtPunctuation_NotMidPhrase()
    {
        // "The engine responds to every command, cut and transition in real time." doesn't fit 42 characters.
        var text = "The engine responds to every command, cut and transition in real time. Initiating full interface.".Split(' ');
        var w = text.Select((t, i) => new CaptionWord(t, Sec(i * 0.3), Sec(i * 0.3 + 0.28))).ToList();
        var c = Captions.Group(w, new CaptionLayout()).Select(x => x.Text).ToList();
        Assert.Equal(["The engine responds to every command,", "cut and transition in real time.", "Initiating full interface."], c);
    }

    [Fact]
    public void Grouping_SplitsAPhraseIntoEvenHalves_WhenThereIsNoPunctuation()
    {
        var text = "where bad ideas receive suspiciously serious engineering.".Split(' ');
        var w = text.Select((t, i) => new CaptionWord(t, Sec(i * 0.3), Sec(i * 0.3 + 0.28))).ToList();
        Assert.Equal(["where bad ideas receive", "suspiciously serious engineering."], Captions.Group(w, new CaptionLayout()).Select(x => x.Text));
    }

    [Fact]
    public void Grouping_GivesShortCaptionsReadingTime_WithoutOverlapping()
    {
        var c = Captions.Group(Words(("Hi.", 1.0, 1.2), ("Next", 1.5, 1.7), ("one.", 1.7, 2.0)), new CaptionLayout { PauseSeconds = 0.2 });
        Assert.Equal(2, c.Count);
        Assert.Equal(Sec(1.5), c[0].End);                       // stretched toward 0.8 s, but stops where the next begins
        Assert.Equal(Sec(2.3), c[1].End);                       // nothing after: the full 0.8 s from its start (1.5 s)
    }

    [Fact]
    public void Spellings_FixWhatTheRecogniserSplitOrLowercased()
    {
        var w = Words(("Welcome", 0, 1), ("to", 1, 2), ("Bad", 2, 3), ("Cut", 3, 4), ("by", 4, 5), ("bad", 5, 6), ("ideas", 6, 7), ("works,", 7, 8), ("nerah.", 8, 9));
        var fixedWords = Captions.ApplySpellings(w, "BadCUT, Nerah, Bad Ideas Works");
        Assert.Equal(["Welcome", "to", "BadCUT", "by", "Bad", "Ideas", "Works,", "Nerah."], fixedWords.Select(x => x.Text));
        Assert.Equal((Sec(2), Sec(4)), (fixedWords[2].Start, fixedWords[2].End));       // the merged word spans both
        Assert.Equal(w.Count, Captions.ApplySpellings(w, "  ").Count);
    }

    [Fact]
    public void Srt_RoundTrips()
    {
        var caps = new List<Caption> { new("Hello there.", Sec(1.25), Sec(3)), new("Line one\nline two", Sec(3661.5), Sec(3663)) };
        string srt = Captions.ToSrt(caps);
        Assert.StartsWith("1\r\n00:00:01,250 --> 00:00:03,000\r\nHello there.\r\n\r\n2\r\n01:01:01,500 --> 01:01:03,000\r\nLine one\r\nline two", srt);
        var back = Captions.ParseSrt(srt);
        Assert.Equal(caps.Select(c => (c.Text, c.Start, c.End)), back.Select(c => (c.Text, c.Start, c.End)));
        var vtt = Captions.ParseSrt("WEBVTT\n\n00:01.000 --> 00:02.500\nShort form\n");
        Assert.Equal((Sec(1), Sec(2.5)), (vtt[0].Start, vtt[0].End));
    }

    [Fact]
    public void Captions_BecomeTitleClipsOnTop_AndReplaceOldOnesInTheRange()
    {
        var p = Project.CreateDefault();
        var s = p.ActiveSequence;
        Captions.Place(p, s, [new("old", Sec(1), Sec(2)), new("kept", Sec(10), Sec(11))], 0, Sec(20));
        var made = Captions.Place(p, s, [new("A", Sec(0.51), Sec(1.2)), new("B", Sec(1.1), Sec(2))], 0, Sec(5));
        var track = s.Tracks[0];
        Assert.Equal(Captions.TrackName, track.Name);
        Assert.Equal(["A", "B", "kept"], track.Clips.Select(c => c.Title!.Text));
        Assert.All(made, c => Assert.Equal(c.Start, FrameRates.SnapToFrame(c.Start, p.Settings.FrameRate)));
        Assert.True(made[1].Start >= made[0].End);                 // never overlapping
        Assert.Equal(["A", "B", "kept"], Captions.FromTrack(s).Select(c => c.Text));
        Assert.Single(s.Tracks, t => t.Name == Captions.TrackName);
    }

    [Fact]
    public void WhisperJson_BecomesTimelineWords()
    {
        string json = """{"result":{"language":"pl"},"transcription":[{"offsets":{"from":0,"to":580},"text":""},{"offsets":{"from":580,"to":1700},"text":" Dzień"},{"offsets":{"from":1700,"to":2220},"text":" dobry"},{"offsets":{"from":2300,"to":2400},"text":" [BLANK_AUDIO]"}]}""";
        var (words, lang) = SpeechToText.ParseJson(json, Sec(10));
        Assert.Equal("pl", lang);
        Assert.Equal([("Dzień", Sec(10.58), Sec(11.7)), ("dobry", Sec(11.7), Sec(12.22))], words.Select(w => (w.Text, w.Start, w.End)));
    }

    [Fact]
    public async Task SpeechAudio_Is16kMono_AtTheRightPitch()
    {
        if (fx.Tools == null || !Decode.NativeFfmpeg.TryInitialize()) return;
        var p = Project.CreateDefault();
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Wav));               // 220 Hz sine, 8 s
        var s = p.ActiveSequence;
        EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1());
        string wav = Path.Combine(fx.Dir, "out", "speech16k.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
        long n = SpeechToText.WriteVoiceWav(p, s.Id, [s.A1().Id], Sec(1), Sec(6), wav);
        Assert.Equal(5 * 16000, n);
        var bytes = File.ReadAllBytes(wav);
        Assert.Equal(44 + n * 2, bytes.Length);
        var x = Enumerable.Range(0, (int)n).Select(i => BitConverter.ToInt16(bytes, 44 + i * 2) / 32768.0).ToArray();
        int crossings = Enumerable.Range(1, x.Length - 1).Count(i => x[i - 1] < 0 && x[i] >= 0);
        Assert.InRange(crossings, 5 * 220 - 3, 5 * 220 + 3);                       // still 220 Hz
        double rms = Math.Sqrt(x.Average(v => v * v));
        Assert.InRange(rms, 0.05, 0.5);
    }

    [Fact]
    public async Task ManyCaptions_Export()
    {
        if (fx.Tools == null) return;
        var p = Project.CreateDefault("Many captions");
        p.Settings.Width = 640; p.Settings.Height = 360;
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Cfr60));
        var s = p.ActiveSequence;
        EditOps.PlaceMedia(p, s, p.Media[0], 0, s.V1(), s.A1());
        var caps = Enumerable.Range(0, 120).Select(i => new Caption($"Caption number {i + 1}", Sec(i * 0.05), Sec(i * 0.05 + 0.05))).ToList();
        Captions.Place(p, s, caps, 0, s.Duration);
        var prof = Export.ExportPresets.Get("YouTube 1080p");
        prof.Width = 640; prof.Height = 360; prof.PreferHardware = false; prof.Preset = "ultrafast";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var job = new Export.ExportJob(p, s.Id, prof, Path.Combine(fx.Dir, "out", "many_captions.mp4"), 0, s.Duration) { AllowOverwrite = true };
        var r = await Export.ExportRunner.RunAsync(fx.Tools, job, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Console.WriteLine($"[captions export] {Captions.FromTrack(s).Count} captions, {Core.Time.Flicks.ToSeconds(s.Duration):0.0} s: {sw.Elapsed.TotalSeconds:0.0} s, ok={r.Success} {r.Error}");
        Assert.True(r.Success, r.Error);
    }

    [Fact]
    public async Task Whisper_HearsNerah()
    {
        // Needs the speech engine and the sample footage (developer machine); skipped elsewhere.
        var engine = WhisperEngine.Locate(out _);
        string clip = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Samples", "Media", "Character_speaking_in_video_studio_ecc70cd8_1080p.mp4"));
        if (engine == null || fx.Tools == null || !File.Exists(clip) || !Decode.NativeFfmpeg.TryInitialize()) return;
        var p = Project.CreateDefault();
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, clip));
        var s = p.ActiveSequence;
        EditOps.PlaceMedia(p, s, p.Media[0], Sec(2), null, s.A1());
        string wav = Path.Combine(fx.Dir, "out", "nerah16k.wav");                   // a path with "ë" and an emoji, on purpose
        Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
        SpeechToText.WriteVoiceWav(p, s.Id, [s.A1().Id], 0, s.Duration, wav);
        var (words, lang) = await SpeechToText.TranscribeAsync(engine, wav, "auto", "BadCUT, Nerah", 0);
        Console.WriteLine($"[whisper] {lang}: {string.Join(' ', words.Select(w => w.Text))}");
        Assert.Equal("en", lang);
        var welcome = Assert.Single(words, w => w.Text.StartsWith("Welcome", StringComparison.OrdinalIgnoreCase));
        // Spoken at 0.58 s into the clip = 2.58 s here. Whisper starts a sentence after silence up to ~0.5 s early
        // (measured: 2.09 s); fine for captions, and a later refinement can snap starts to the voice onset.
        Assert.InRange(welcome.Start, Sec(1.9), Sec(2.8));
        var caps = Captions.Group(Captions.ApplySpellings(words, "BadCUT, Nerah, Bad Ideas Works"), new CaptionLayout());
        foreach (var c in caps) Console.WriteLine($"[caption] {Core.Time.Flicks.ToSeconds(c.Start),5:0.00}–{Core.Time.Flicks.ToSeconds(c.End),5:0.00}  {c.Text}");
        Assert.InRange(caps.Count, 1, 8);
    }
}
