namespace BadCut.Core.Model;

/// <summary>Describes one clip parameter the inspector can show, keyframe and export.</summary>
public sealed record ParamDescriptor(string Id, string Group, string Label, double Default, double Min, double Max, string Unit = "", double Step = 0.01)
{
    /// <summary>False for settings that can't change over a clip (they use their value at the clip's start).</summary>
    public bool Animatable { get; init; } = true;
}

/// <summary>Built-in clip parameters. Ids are stable — they are persisted in project files.</summary>
public static class ParamIds
{
    public const string PositionX = "transform.x";
    public const string PositionY = "transform.y";
    public const string Scale = "transform.scale";
    public const string Rotation = "transform.rotation";
    /// <summary>Stretch: width and height as % of the picture's own (on top of Scale; one value per clip).</summary>
    public const string StretchX = "transform.stretchx";
    public const string StretchY = "transform.stretchy";
    public const string Opacity = "composite.opacity";
    public const string Exposure = "color.exposure";
    public const string Contrast = "color.contrast";
    public const string Saturation = "color.saturation";
    public const string Temperature = "color.temperature";
    public const string Tint = "color.tint";
    public const string CropLeft = "crop.left";
    public const string CropTop = "crop.top";
    public const string CropRight = "crop.right";
    public const string CropBottom = "crop.bottom";
    /// <summary>Typewriter: how much of a title's text is shown, 0–100 % (titles only).</summary>
    public const string TitleReveal = "title.reveal";
    public const string Volume = "audio.volume";
    public const string Pan = "audio.pan";

    public static readonly IReadOnlyList<ParamDescriptor> Video =
    [
        new(PositionX, "Transform", "Position X", 0, -4000, 4000, "px", 1),
        new(PositionY, "Transform", "Position Y", 0, -4000, 4000, "px", 1),
        new(Scale, "Transform", "Scale", 100, 1, 800, "%", 0.5),
        new(StretchX, "Transform", "Width", 100, 5, 500, "%", 0.5) { Animatable = false },
        new(StretchY, "Transform", "Height", 100, 5, 500, "%", 0.5) { Animatable = false },
        new(Rotation, "Transform", "Rotation", 0, -360, 360, "°", 0.5),
        new(Opacity, "Transform", "Opacity", 100, 0, 100, "%", 0.5),
        new(Exposure, "Color Grading", "Exposure", 0, -3, 3, "EV", 0.01),
        new(Contrast, "Color Grading", "Contrast", 1, 0, 2, "", 0.01),
        new(Saturation, "Color Grading", "Saturation", 1, 0, 3, "", 0.01),
        new(Temperature, "Color Grading", "Temperature", 0, -100, 100, "", 1),
        new(Tint, "Color Grading", "Tint", 0, -100, 100, "", 1),
        .. ColorWheels.Descriptors,
    ];

    /// <summary>Pan/Crop: how much is cut off each edge, in % of the picture (media clips only).</summary>
    public static readonly IReadOnlyList<ParamDescriptor> Crop =
    [
        new(CropLeft, "Pan/Crop", "Crop left", 0, 0, 99, "%", 0.1),
        new(CropTop, "Pan/Crop", "Crop top", 0, 0, 99, "%", 0.1),
        new(CropRight, "Pan/Crop", "Crop right", 0, 0, 99, "%", 0.1),
        new(CropBottom, "Pan/Crop", "Crop bottom", 0, 0, 99, "%", 0.1),
    ];

    public static readonly IReadOnlyList<ParamDescriptor> Audio =
    [
        new(Volume, "Audio", "Clip gain", 0, -60, 12, "dB", 0.1),
        new(Pan, "Audio", "Pan", 0, -1, 1, "", 0.01),
    ];

    public static readonly IReadOnlyList<ParamDescriptor> Title =
    [
        new(TitleReveal, "Title", "Typed (%)", 100, 0, 100, "%", 1),
    ];

    public static ParamDescriptor? Find(string id) =>
        Video.FirstOrDefault(p => p.Id == id) ?? Crop.FirstOrDefault(p => p.Id == id) ?? Audio.FirstOrDefault(p => p.Id == id) ?? Title.FirstOrDefault(p => p.Id == id) ?? Effects.Describe(id) ?? Masks.Describe(id);

    public static double DefaultOf(string id) => Find(id)?.Default ?? 0;
}
