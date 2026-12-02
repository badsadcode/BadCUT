using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Imaging;
using BadCut.Core.Model;
using BadCut.Core.Time;

namespace BadCut.App.Services;

/// <summary>View-model for one tile in the media bin.</summary>
public sealed class MediaItem : INotifyPropertyChanged
{
    public MediaItem(MediaAsset asset) => Asset = asset;

    public MediaAsset Asset { get; }
    public string Name => Asset.Name;
    public string Icon => Asset.Kind switch { MediaKind.Audio => "\uE8D6", MediaKind.Image => "\uE91B", _ => "\uE714" };
    public string DurationText => Asset.Kind == MediaKind.Image ? "Still" : Timecode.Format(Asset.Duration, Asset.HasVideo ? Asset.FrameRate : new Rational(30, 1));
    public Visibility FavoriteVisibility => Asset.Favorite ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MissingVisibility => Asset.IsMissing ? Visibility.Visible : Visibility.Collapsed;
    public string Tooltip => $"{Asset.Name}\n{Asset.Summary}\nContainer: {Asset.Container}{(Asset.HasAudio && Asset.HasVideo ? $"  ·  Audio: {Asset.AudioCodec} {Asset.SampleRate / 1000.0:0.#} kHz {Asset.AudioChannels} ch" : "")}{(Asset.HasAlpha ? "\nHas alpha channel" : "")}{(Asset.Tags.Count > 0 ? "\nTags: " + string.Join(", ", Asset.Tags) : "")}\n{Asset.Path}";

    private BitmapSource? _thumb;
    public BitmapSource? Thumbnail
    {
        get => _thumb;
        set { if (_thumb != value) { _thumb = value; PropertyChanged?.Invoke(this, new(nameof(Thumbnail))); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
