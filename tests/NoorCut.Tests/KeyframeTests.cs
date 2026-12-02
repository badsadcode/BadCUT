using NoorCut.Core.Model;
using NoorCut.Core.Time;

namespace NoorCut.Tests;

public class KeyframeTests
{
    private static long S(double s) => Flicks.FromSeconds(s);

    [Fact]
    public void Constant_WhenNoKeyframes() => Assert.Equal(5, new AnimatedValue(5).Evaluate(S(3)));

    [Fact]
    public void Linear_Hold_Smooth_Bezier()
    {
        var v = new AnimatedValue();
        v.SetKeyframe(S(0), 0, Interpolation.Linear);
        v.SetKeyframe(S(1), 10, Interpolation.Hold);
        v.SetKeyframe(S(2), 20, Interpolation.Smooth);
        v.SetKeyframe(S(3), 30, Interpolation.Bezier);
        v.SetKeyframe(S(4), 40);

        Assert.Equal(5, v.Evaluate(S(0.5)), 6);
        Assert.Equal(10, v.Evaluate(S(1.7)), 6);       // hold
        Assert.Equal(25, v.Evaluate(S(2.5)), 6);       // smoothstep midpoint = linear midpoint
        Assert.True(v.Evaluate(S(2.25)) < 22.5);        // smooth eases in
        Assert.InRange(v.Evaluate(S(3.5)), 30, 40);
        Assert.Equal(0, v.Evaluate(S(-1)));            // clamps before
        Assert.Equal(40, v.Evaluate(S(10)));           // clamps after
    }

    [Fact]
    public void SetKeyframe_KeepsSortedAndReplaces()
    {
        var v = new AnimatedValue();
        v.SetKeyframe(S(2), 2);
        v.SetKeyframe(S(1), 1);
        v.SetKeyframe(S(2), 3);
        Assert.Equal([S(1), S(2)], v.Keyframes.Select(k => k.Time));
        Assert.Equal(3, v.Keyframes[1].Value);
    }

    [Fact]
    public void Bezier_LinearHandles_MatchLinear()
    {
        for (double u = 0; u <= 1; u += 0.1)
            Assert.Equal(u, AnimatedValue.CubicBezierEase(u, 1 / 3.0, 1 / 3.0, 2 / 3.0, 2 / 3.0), 4);
    }
}
