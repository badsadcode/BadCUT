using BadCut.Core.Model;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>Pan/Crop rules and the keyframe lane's operations (pure model, no GPU).</summary>
public class PanCropTests
{
    private static readonly MediaAsset Hd = new() { Kind = MediaKind.Video, HasVideo = true, Width = 1920, Height = 1080 };
    private static readonly string[] Ids = [ParamIds.CropLeft, ParamIds.CropTop, ParamIds.CropRight, ParamIds.CropBottom];

    private static Clip NewClip() => new() { Kind = ClipKind.Media, Duration = Sec(4) };

    private static void Set(Clip c, double l, double t, double r, double b)
    {
        c.GetOrCreateParam(ParamIds.CropLeft).Value = l; c.GetOrCreateParam(ParamIds.CropTop).Value = t;
        c.GetOrCreateParam(ParamIds.CropRight).Value = r; c.GetOrCreateParam(ParamIds.CropBottom).Value = b;
    }

    [Fact]
    public void NoCrop_IsTheWholePicture()
    {
        var c = NewClip();
        Assert.False(Cropping.HasCrop(c));
        Assert.True(Cropping.At(c, 0).IsNone);
        Assert.Equal((1920, 1080), Cropping.PictureSize(c, Hd));
    }

    [Fact]
    public void StillCrop_SnapsToEvenPixels()
    {
        var c = NewClip();
        Set(c, 10.01, 3.3, 25, 0);
        var (x, y, w, h) = Cropping.Pixels(Cropping.At(c, 0), 1920, 1080);
        Assert.Equal((192, 36, 1248, 1044), (x, y, w, h));
        Assert.Equal((1248, 1044), Cropping.PictureSize(c, Hd));
        var eff = Cropping.Effective(c, Hd, 0);
        Assert.Equal(192 / 1920.0, eff.Left, 9);
    }

    [Fact]
    public void Crop_NeverLeavesNothing()
    {
        var r = Cropping.Clamp(new CropRect(0.7, 0.2, 0.7, 0.9));
        Assert.True(r.Width >= Cropping.MinSize - 1e-12 && r.Height >= Cropping.MinSize - 1e-12);
    }

    [Fact]
    public void AnimatedCrop_SizeIsTheStartingCrop_AndShapeChangesAreNoticed()
    {
        var c = NewClip();
        KeyframeOps.AddKeyframe(c, Ids, 0);
        KeyframeOps.SetValues(c, Sec(4), new Dictionary<string, double> { [ParamIds.CropLeft] = 20, [ParamIds.CropTop] = 20, [ParamIds.CropRight] = 20, [ParamIds.CropBottom] = 20 });
        Assert.True(Cropping.IsAnimated(c));
        Assert.Equal((1920, 1080), Cropping.PictureSize(c, Hd));
        Assert.False(Cropping.ChangesShape(c, Hd));                            // shrinks evenly: same shape
        Assert.Equal(0.1, Cropping.At(c, Sec(2)).Left, 9);                     // halfway

        KeyframeOps.SetValues(c, Sec(4), new Dictionary<string, double> { [ParamIds.CropLeft] = 40 });
        Assert.True(Cropping.ChangesShape(c, Hd));
    }

    [Fact]
    public void Lane_EditingWithoutKeyframes_ChangesTheConstant()
    {
        var c = NewClip();
        KeyframeOps.SetValues(c, Sec(2), new Dictionary<string, double> { [ParamIds.CropLeft] = 15 });
        Assert.False(c.Params[ParamIds.CropLeft].IsAnimated);
        Assert.Equal(15, c.Params[ParamIds.CropLeft].Value);
    }

    [Fact]
    public void Lane_FirstKeyframeLater_PinsTheStart_ThenEditsSetKeyframes()
    {
        var c = NewClip();
        Set(c, 10, 0, 0, 0);
        KeyframeOps.AddKeyframe(c, Ids, Sec(3));
        Assert.Equal([0, Sec(3)], KeyframeOps.Times(c, Ids));
        KeyframeOps.SetValues(c, Sec(3), new Dictionary<string, double> { [ParamIds.CropLeft] = 30, [ParamIds.CropTop] = 0, [ParamIds.CropRight] = 0, [ParamIds.CropBottom] = 0 });
        var v = c.Params[ParamIds.CropLeft];
        Assert.Equal(10, v.Evaluate(0));
        Assert.Equal(20, v.Evaluate(Sec(1.5)), 9);
        Assert.Equal(30, v.Evaluate(Sec(3)));
    }

    [Fact]
    public void Lane_MoveDeleteJumpAndInterpolation()
    {
        var c = NewClip();
        KeyframeOps.AddKeyframe(c, Ids, Sec(1));
        KeyframeOps.AddKeyframe(c, Ids, Sec(3));
        Assert.Equal(Sec(2), KeyframeOps.MoveKeyframe(c, Ids, Sec(1), Sec(2)));
        Assert.Equal(Sec(2), KeyframeOps.MoveKeyframe(c, Ids, Sec(2), Sec(3)));   // never onto another keyframe
        Assert.Equal(Sec(4), KeyframeOps.MoveKeyframe(c, Ids, Sec(3), Sec(9)));   // clamped to the clip
        Assert.Equal(Sec(2), KeyframeOps.Next(c, Ids, Sec(1)));
        Assert.Equal(0, KeyframeOps.Previous(c, Ids, Sec(1)));
        KeyframeOps.SetInterpolation(c, Ids, Sec(2), Interpolation.Smooth);
        Assert.All(Ids, id => Assert.Equal(Interpolation.Smooth, c.Params[id].Keyframes.First(k => k.Time == Sec(2)).Interp));
        Assert.True(KeyframeOps.DeleteKeyframe(c, Ids, Sec(2)));
        Assert.Equal([0, Sec(4)], KeyframeOps.Times(c, Ids));
        KeyframeOps.ClearKeyframes(c, Ids, Sec(1));
        Assert.False(Cropping.IsAnimated(c));
    }

    [Fact]
    public void CubeLut_ReadsTheCommonFormat_AndExplainsWhatItCant()
    {
        var lut = CubeLut.Parse(["# comment", "TITLE \"Warm\"", "LUT_3D_SIZE 2", "DOMAIN_MIN 0 0 0", "DOMAIN_MAX 1 1 1",
            "0 0 0", "1 0 0", "0 1 0", "1 1 0", "0 0 1", "1 0 1", "0 1 1", "1 1 1"]);
        Assert.Equal((2, "Warm", 24), (lut.Size, lut.Title, lut.Data.Length));
        Assert.Equal(1f, lut.Data[3]);                                       // entry 1 = red, red changes fastest
        Assert.Throws<InvalidDataException>(() => CubeLut.Parse(["LUT_1D_SIZE 4", "0 0 0"]));
        Assert.Throws<InvalidDataException>(() => CubeLut.Parse(["LUT_3D_SIZE 2", "0 0 0"]));
    }

    [Fact]
    public void TitleAnimations_WriteKeyframesAndFades()
    {
        var settings = new ProjectSettings();
        var c = new Clip { Kind = ClipKind.Title, Duration = Sec(4), Title = new TitleSettings { Text = "Hi there" } };
        TitleAnimations.Apply(c, settings, TitleIn.SlideUp, TitleOut.PopOut, 0.5, 0.8);
        Assert.Equal(Sec(0.5), c.FadeIn);
        var y = c.Params[ParamIds.PositionY];
        Assert.True(y.Evaluate(0) > 50 && Math.Abs(y.Evaluate(Sec(2))) < 1e-9, "slides up into place");
        var sc = c.Params[ParamIds.Scale];
        Assert.Equal(100, sc.Evaluate(Sec(2)), 6);
        Assert.Equal(60, sc.Evaluate(Sec(4)), 6);

        TitleAnimations.Apply(c, settings, TitleIn.Typewriter, TitleOut.None, 2, 0.5);    // replaces the earlier one
        Assert.Equal(0, c.FadeIn);
        Assert.False(c.Params[ParamIds.PositionY].IsAnimated);
        Assert.Equal(0, TitleAnimations.VisibleAt(c, 0));
        Assert.Equal(4, TitleAnimations.VisibleAt(c, Sec(1)));                       // half of 8 letters (the space counts)
        Assert.Equal(8, TitleAnimations.VisibleAt(c, Sec(3)));
    }

    [Fact]
    public void TitleStyle_CopiesTheLookButKeepsTheWords()
    {
        var look = new TitleSettings { Text = "", FontFamily = "Georgia", Color = "#FFE9A8", Color2 = "#C8902A", GlowColor = "#FF5AA0", Italic = true, Align = TextAlign.Left, BoxRadius = 12 };
        var json = System.Text.Json.JsonSerializer.Serialize(look);
        var back = System.Text.Json.JsonSerializer.Deserialize<TitleSettings>(json)!;
        var t = new TitleSettings { Text = "Keep me" };
        t.CopyLookFrom(back);
        Assert.Equal("Keep me", t.Text);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(look.WithText("Keep me")), System.Text.Json.JsonSerializer.Serialize(t));
    }

    [Fact]
    public void GalleryPresets_AllWork()
    {
        Assert.Equal(Presets.All.Count, Presets.All.Select(p => p.Id).Distinct().Count());
        foreach (var p in Presets.All)
        {
            if (p.Kind == PresetKind.Generator)
            {
                var c = p.Create!();
                Assert.True(c.Duration > 0, p.Id);
                Assert.True(c.Kind == ClipKind.Title ? c.Title != null : c.SolidColor != null, p.Id);
            }
            else
            {
                var c = new Clip { Kind = ClipKind.Media, Duration = Sec(2) };
                p.Apply!(c);
                foreach (var (id, v) in c.Params)
                {
                    var d = ParamIds.Find(id);
                    Assert.NotNull(d);
                    Assert.InRange(v.Value, d!.Min, d.Max);                     // presets stay inside the Inspector's ranges
                }
                if (p.EffectType != null) Assert.NotEmpty(c.Effects);                           // audio presets may stack two (EQ + compressor)
            }
        }
        var looked = new Clip { Kind = ClipKind.Media, Duration = Sec(2) };
        Presets.Find("look/black---white")!.Apply!(looked);
        Assert.Equal(0, looked.Param(ParamIds.Saturation, 0));
        Presets.Find("look/warm")!.Apply!(looked);                             // a look replaces the earlier one
        Assert.Equal(1.1, looked.Param(ParamIds.Saturation, 0), 6);
        Assert.False(looked.Params.ContainsKey(ParamIds.Contrast));
    }

    [Fact]
    public void ColourWheels_NeutralIsIdentity_AndPucksShiftColourNotBrightness()
    {
        var neutral = ColorWheels.Compute(_ => 0);
        Assert.True(neutral.IsNeutral);
        for (int v = 0; v < 256; v++) Assert.Equal(v, ColorWheels.Apply(neutral, 1, v));
        var (r, g, b) = ColorWheels.Push(1, 0);                                  // pointing at red
        Assert.True(r > 0 && g < 0 && b < 0);
        Assert.Equal(0, r + g + b, 9);                                            // a push, not a brightness change
        var lifted = ColorWheels.Compute(id => id == ColorWheels.Master(ColorWheels.Wheel.Lift) ? 0.5 : 0);
        Assert.True(ColorWheels.Apply(lifted, 0, 0) > 20 && ColorWheels.Apply(lifted, 0, 255) == 255);   // shadows up, white stays
    }

    [Fact]
    public void TrackEffects_MergeWithoutTouchingTheClip_AndSurviveSaving()
    {
        var p = Project.CreateDefault("fx");
        var v1 = p.ActiveSequence.Tracks.First(t => t.Kind == TrackKind.Video);
        var c = new Clip { Kind = ClipKind.Media, Start = Sec(10), Duration = Sec(5) };
        Effects.Add(c, Effects.Sharpen);
        v1.Clips.Add(c);
        Assert.Same(c, TrackEffects.Apply(v1, c));                               // no track effects: the clip itself
        var glow = Effects.Add(TrackEffects.Host(v1), Effects.Glow);
        TrackEffects.Host(v1).GetOrCreateParam(glow.ParamId("amount")).SetKeyframe(Sec(12), 0.9, Interpolation.Linear);

        var seen = TrackEffects.Apply(v1, c);
        Assert.Equal(c.Id, seen.Id);
        Assert.Equal([Effects.Sharpen, Effects.Glow], seen.Effects.Select(e => e.Type));   // the clip's own first
        Assert.Single(c.Effects);                                                // the clip itself is untouched
        Assert.Equal(Sec(2), seen.Params[glow.ParamId("amount")].Keyframes[0].Time);    // timeline 12 s = 2 s into the clip
        var title = new Clip { Kind = ClipKind.Title, Start = 0, Duration = Sec(2), Title = new TitleSettings() };
        Assert.Same(title, TrackEffects.Apply(v1, title));                       // titles don't run effects

        var back = BadCut.Core.Serialization.ProjectJson.Deserialize(BadCut.Core.Serialization.ProjectJson.Serialize(p));
        var host = back.ActiveSequence.Tracks.First(t => t.Kind == TrackKind.Video).FxHost;
        Assert.NotNull(host);
        Assert.Equal(Effects.Glow, Assert.Single(host!.Effects).Type);
    }
}
