using BadCut.Core.Model;
using BadCut.Playback;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>Auto-ducking maths: where the voice is, and the dip written onto music clips.</summary>
public class AutoDuckTests
{
    private static readonly DuckSettings S = new();      // -12 dB, -40 dB threshold, 0.3 s down, 0.8 s up, 0.8 s hold

    /// <summary>Levels per 20 ms window: loud (-20 dB) inside the given second ranges, silence elsewhere.</summary>
    private static float[] Levels(double seconds, params (double A, double B)[] loud)
    {
        var l = new float[(int)(seconds * 50)];
        for (int i = 0; i < l.Length; i++)
        {
            double t = i / 50.0;
            l[i] = loud.Any(r => t >= r.A && t < r.B) ? -20f : -70f;
        }
        return l;
    }

    [Fact]
    public void ShortPausesAreBridged_ClicksIgnored()
    {
        var r = AutoDuck.SpeechRegions(Levels(12, (1, 2), (2.3, 3), (5, 5.06), (8, 9)), S);
        Assert.Equal([(Sec(1), Sec(3)), (Sec(8), Sec(9))], r);
    }

    [Fact]
    public void QuietVoice_IsNotSpeech_UntilSensitivityAllowsIt()
    {
        var quiet = Enumerable.Repeat(-45f, 100).ToArray();
        Assert.Empty(AutoDuck.SpeechRegions(quiet, S));
        Assert.Single(AutoDuck.SpeechRegions(quiet, S with { ThresholdDb = -50 }));
    }

    [Fact]
    public void MusicClip_DipsBeforeTheVoice_AndComesBackAfter()
    {
        var env = AutoDuck.Envelope([(Sec(2), Sec(4))], S);
        var c = new Clip { Start = 0, Duration = Sec(10) };
        c.GetOrCreateParam(ParamIds.Volume).Value = -3;
        Assert.True(AutoDuck.ApplyToClip(c, env));
        var v = c.Params[ParamIds.Volume];
        Assert.Equal(-3, v.Evaluate(Sec(1)), 6);
        Assert.Equal(-9, v.Evaluate(Sec(1.85)), 6);        // halfway down (ramp 1.7 → 2.0)
        Assert.Equal(-15, v.Evaluate(Sec(2)), 6);           // fully down when the first word starts
        Assert.Equal(-15, v.Evaluate(Sec(3.9)), 6);
        Assert.Equal(-9, v.Evaluate(Sec(4.4)), 6);          // halfway back (ramp 4.0 → 4.8)
        Assert.Equal(-3, v.Evaluate(Sec(6)), 6);
        Assert.InRange(v.Keyframes.Count, 4, 6);
    }

    [Fact]
    public void ClipStartingInsideADip_StartsDucked()
    {
        var env = AutoDuck.Envelope([(Sec(2), Sec(4))], S);
        var c = new Clip { Start = Sec(3), Duration = Sec(5) };
        AutoDuck.ApplyToClip(c, env);
        var v = c.Params[ParamIds.Volume];
        Assert.Equal(-12, v.Evaluate(0), 6);
        Assert.Equal(0, v.Evaluate(Sec(3)), 6);
    }

    [Fact]
    public void DuckingAgain_ReplacesTheEarlierDip()
    {
        var c = new Clip { Start = 0, Duration = Sec(10) };
        c.GetOrCreateParam(ParamIds.Volume).Value = -2;
        AutoDuck.ApplyToClip(c, AutoDuck.Envelope([(Sec(2), Sec(4))], S));
        AutoDuck.ApplyToClip(c, AutoDuck.Envelope([(Sec(6), Sec(7))], S with { DuckDb = -6 }));
        var v = c.Params[ParamIds.Volume];
        Assert.Equal(-2, v.Evaluate(Sec(3)), 6);            // old dip gone, level kept
        Assert.Equal(-8, v.Evaluate(Sec(6.5)), 6);
    }

    [Fact]
    public void ClipWithNoVoiceOverIt_IsLeftFlat()
    {
        var c = new Clip { Start = Sec(20), Duration = Sec(5) };
        Assert.False(AutoDuck.ApplyToClip(c, AutoDuck.Envelope([(Sec(2), Sec(4))], S)));
        Assert.False(c.Params[ParamIds.Volume].IsAnimated);
    }
}
