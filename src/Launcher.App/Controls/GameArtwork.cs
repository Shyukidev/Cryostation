using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Launcher.App.Artwork;

namespace Launcher.App.Controls;

/// <summary>
/// Shows a game's artwork for one <see cref="ArtworkSlot"/>. Resolution order: a licensed
/// bundled image for the slot, then the game's original placeholder composition, then the
/// neutral fallback. Only local avares:// assets are ever loaded.
/// </summary>
public sealed class GameArtwork : ArtworkImage
{
    public static readonly StyledProperty<ArtworkDescriptor?> ArtworkProperty =
        AvaloniaProperty.Register<GameArtwork, ArtworkDescriptor?>(nameof(Artwork));

    public static readonly StyledProperty<ArtworkSlot> SlotProperty =
        AvaloniaProperty.Register<GameArtwork, ArtworkSlot>(nameof(Slot));

    public static readonly DirectProperty<GameArtwork, ArtworkResolution> ResolutionProperty =
        AvaloniaProperty.RegisterDirect<GameArtwork, ArtworkResolution>(nameof(Resolution), artwork => artwork.Resolution);

    public static readonly DirectProperty<GameArtwork, bool> IsTitleEmbeddedProperty =
        AvaloniaProperty.RegisterDirect<GameArtwork, bool>(nameof(IsTitleEmbedded), artwork => artwork.IsTitleEmbedded);

    private static readonly ConcurrentDictionary<Uri, Bitmap?> BitmapCache = new();

    private ArtworkResolution _resolution;
    private bool _isTitleEmbedded;

    public ArtworkDescriptor? Artwork
    {
        get => GetValue(ArtworkProperty);
        set => SetValue(ArtworkProperty, value);
    }

    public ArtworkSlot Slot
    {
        get => GetValue(SlotProperty);
        set => SetValue(SlotProperty, value);
    }

    public ArtworkResolution Resolution
    {
        get => _resolution;
        private set => SetAndRaise(ResolutionProperty, ref _resolution, value);
    }

    /// <summary>True when the displayed image already contains the game's title or logo.</summary>
    public bool IsTitleEmbedded
    {
        get => _isTitleEmbedded;
        private set
        {
            if (SetAndRaise(IsTitleEmbeddedProperty, ref _isTitleEmbedded, value))
            {
                InvalidateScrims();
            }
        }
    }

    protected override bool IsScrimVisible(ArtworkScrim scrim)
    {
        return base.IsScrimVisible(scrim) && (scrim.ShowWithEmbeddedTitle || !IsTitleEmbedded);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ArtworkProperty || change.Property == SlotProperty)
        {
            Resolve();
        }
    }

    protected override void OnAttachedToLogicalTree(Avalonia.LogicalTree.LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        Resolve();
    }

    private void Resolve()
    {
        var descriptor = Artwork;
        if (descriptor is null)
        {
            Apply(null, new Point(0.5, 0.5), ArtworkResolution.None, embeddedTitle: false);
            return;
        }

        var licensed = descriptor.FindLicensed(Slot);
        if (licensed is not null && LoadBitmap(licensed.Asset) is { } bitmap)
        {
            Apply(bitmap, licensed.FocalPoint, ArtworkResolution.Licensed, licensed.HasEmbeddedTitle);
            return;
        }

        if (this.TryFindResource(descriptor.PlaceholderKey, out var placeholder) && placeholder is IImage placeholderImage)
        {
            Apply(placeholderImage, descriptor.PlaceholderFocus.For(Slot), ArtworkResolution.Placeholder, embeddedTitle: false);
            return;
        }

        if (this.TryFindResource(ArtworkDescriptor.NeutralPlaceholderKey, out var neutral) && neutral is IImage neutralImage)
        {
            Apply(neutralImage, new Point(0.5, 0.5), ArtworkResolution.Neutral, embeddedTitle: false);
            return;
        }

        Apply(null, new Point(0.5, 0.5), ArtworkResolution.None, embeddedTitle: false);
    }

    private void Apply(IImage? source, Point focalPoint, ArtworkResolution resolution, bool embeddedTitle)
    {
        SetCurrentValue(SourceProperty, source);
        SetCurrentValue(FocalPointProperty, focalPoint);
        Resolution = resolution;
        IsTitleEmbedded = embeddedTitle;
    }

    private static Bitmap? LoadBitmap(Uri asset)
    {
        return BitmapCache.GetOrAdd(asset, static uri =>
        {
            try
            {
                if (!AssetLoader.Exists(uri))
                {
                    return null;
                }

                using var stream = AssetLoader.Open(uri);
                return new Bitmap(stream);
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                // A missing or unreadable licensed asset falls back to the placeholder instead of failing the UI.
                return null;
            }
        });
    }
}
