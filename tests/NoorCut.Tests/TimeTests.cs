using NoorCut.Core.Time;

namespace NoorCut.Tests;

public class TimeTests
{
    [Theory]
    [InlineData(24000, 1001)]
    [InlineData(30000, 1001)]
    [InlineData(60000, 1001)]
    [InlineData(24, 1)]
    [InlineData(25, 1)]
    [InlineData(50, 1)]
    [InlineData(60, 1)]
    [InlineData(120, 1)]
    public void FrameDurations_AreExactInFlicks(long num, long den)
    {
        var fps = new Rational(num, den);
        long d = FrameRates.FrameDuration(fps);
        // Exactness: d * fps == 1 second, no remainder.
        Assert.Equal(Flicks.PerSecond * den, d * num);
        // One hour of frames lands exactly — no drift.
        long frames = (long)Math.Round(3600 * fps.ToDouble());
        Assert.Equal(frames * d, FrameRates.FrameToFlicks(frames, fps));
    }

    [Fact]
    public void FrameRoundTrip_IsStableForAnHourAt2997()
    {
        var fps = FrameRates.Fps29_97;
        for (long f = 0; f < 107892; f += 997)
            Assert.Equal(f, FrameRates.FlicksToFrame(FrameRates.FrameToFlicks(f, fps), fps));
    }

    [Fact]
    public void FlicksToFrame_UsesFloorSemantics()
    {
        var fps = FrameRates.Fps60;
        long f1 = FrameRates.FrameToFlicks(1, fps);
        Assert.Equal(0, FrameRates.FlicksToFrame(f1 - 1, fps));
        Assert.Equal(1, FrameRates.FlicksToFrame(f1, fps));
    }

    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    [InlineData(96000)]
    public void SampleRates_AreExact(int rate)
    {
        Assert.Equal(Flicks.PerSecond, Flicks.FromSamples(rate, rate));
        Assert.Equal(0, Flicks.PerSecond % rate);
        Assert.Equal(rate * 10L, Flicks.ToSamplesFloor(Flicks.PerSecond * 10, rate));
    }

    [Fact]
    public void Timebase_Conversion_RoundTrips()
    {
        var tb = new Rational(1, 90000);
        for (long pts = 0; pts < 90000 * 5; pts += 3003)
            Assert.Equal(pts, Flicks.ToTimebase(Flicks.FromTimebase(pts, tb), tb));
    }

    [Fact]
    public void Rational_ParseAndFormat()
    {
        Assert.Equal(new Rational(30000, 1001), Rational.Parse("30000/1001"));
        Assert.Equal(new Rational(30000, 1001), Rational.Parse("29.97"));
        Assert.Equal(new Rational(60, 1), Rational.Parse("60"));
        Assert.Equal("30000/1001", new Rational(60000, 2002).ToString());
        Assert.True(new Rational(1, 3) < new Rational(1, 2));
    }

    [Fact]
    public void Timecode_FormatsAndParses()
    {
        var fps = FrameRates.Fps60;
        long t = FrameRates.FrameToFlicks(42 * 60 + 17, fps);
        Assert.Equal("00:00:42:17", Timecode.Format(t, fps));
        Assert.True(Timecode.TryParse("00:00:42:17", fps, out var back));
        Assert.Equal(t, back);
        Assert.True(Timecode.TryParse("1.5", fps, out var sec));
        Assert.Equal(Flicks.PerSecond * 3 / 2, sec);
    }
}
