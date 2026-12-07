using Avalonia;

namespace Launcher.App.Artwork;

/// <summary>The places where game artwork appears. Each has a recommended aspect ratio.</summary>
public enum ArtworkSlot
{
    /// <summary>Portrait library cover, 2:3 (for example 600 x 900).</summary>
    Cover,

    /// <summary>Wide header on the game overview, 2.5:1 (for example 2000 x 800).</summary>
    Hero,

    /// <summary>Landscape tile on the browse page, about 2.14:1 (for example 1500 x 700).</summary>
    Banner,

    /// <summary>Square thumbnail used in lists and the sidebar, 1:1 (for example 256 x 256).</summary>
    Icon
}

/// <summary>How a <see cref="Controls.GameArtwork"/> resolved its image.</summary>
public enum ArtworkResolution
{
    None,
    Licensed,
    Placeholder,
    Neutral
}

/// <summary>Normalized focal points (0..1) for each slot, used to crop one image for every slot.</summary>
public sealed record ArtworkFocus(Point Cover, Point Hero, Point Banner, Point Icon)
{
    public static ArtworkFocus Centered { get; } = new(
        new Point(0.5, 0.5), new Point(0.5, 0.5), new Point(0.5, 0.5), new Point(0.5, 0.5));

    public Point For(ArtworkSlot slot)
    {
        return slot switch
        {
            ArtworkSlot.Cover => Cover,
            ArtworkSlot.Hero => Hero,
            ArtworkSlot.Banner => Banner,
            ArtworkSlot.Icon => Icon,
            _ => new Point(0.5, 0.5)
        };
    }
}

/// <summary>
/// Proof that a bundled image may be redistributed with the launcher. Licensed artwork is never
/// shown without one; see docs/ARTWORK.md.
/// </summary>
public sealed record ArtworkLicense
{
    public ArtworkLicense(string owner, string terms, string source, string attribution, DateOnly approvedOn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(terms);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(attribution);
        if (approvedOn == default)
        {
            throw new ArgumentException("An approval date is required.", nameof(approvedOn));
        }

        Owner = owner;
        Terms = terms;
        Source = source;
        Attribution = attribution;
        ApprovedOn = approvedOn;
    }

    /// <summary>Rights holder, for example the publisher or the artist.</summary>
    public string Owner { get; }

    /// <summary>License name or a short description of the permission granted.</summary>
    public string Terms { get; }

    /// <summary>Where the permission is documented (URL or document reference).</summary>
    public string Source { get; }

    /// <summary>Credit line to display, or an empty string when none is required.</summary>
    public string Attribution { get; }

    public DateOnly ApprovedOn { get; }
}

/// <summary>A bundled, rights-cleared image for one artwork slot.</summary>
public sealed record LicensedArtwork
{
    public LicensedArtwork(ArtworkSlot slot, Uri asset, Point focalPoint, bool hasEmbeddedTitle, ArtworkLicense license)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(license);
        if (!asset.IsAbsoluteUri || asset.Scheme != "avares")
        {
            throw new ArgumentException("Licensed artwork must be a bundled avares:// asset; remote images are not supported.", nameof(asset));
        }

        Slot = slot;
        Asset = asset;
        FocalPoint = focalPoint;
        HasEmbeddedTitle = hasEmbeddedTitle;
        License = license;
    }

    public ArtworkSlot Slot { get; }
    public Uri Asset { get; }
    public Point FocalPoint { get; }

    /// <summary>True when the image already contains the game's logo or title.</summary>
    public bool HasEmbeddedTitle { get; }

    public ArtworkLicense License { get; }
}

/// <summary>
/// Everything needed to draw a game's artwork: optional licensed images per slot and the key of
/// the original placeholder composition used when no licensed image exists.
/// </summary>
public sealed record ArtworkDescriptor
{
    public const string NeutralPlaceholderKey = "Artwork.Neutral";

    public ArtworkDescriptor(string placeholderKey, ArtworkFocus placeholderFocus, IReadOnlyList<LicensedArtwork>? licensed = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(placeholderKey);
        ArgumentNullException.ThrowIfNull(placeholderFocus);
        PlaceholderKey = placeholderKey;
        PlaceholderFocus = placeholderFocus;
        Licensed = licensed ?? [];
    }

    public static ArtworkDescriptor Neutral { get; } = new(NeutralPlaceholderKey, ArtworkFocus.Centered);

    /// <summary>Resource key of an original placeholder <see cref="Avalonia.Media.IImage"/>.</summary>
    public string PlaceholderKey { get; }

    public ArtworkFocus PlaceholderFocus { get; }

    public IReadOnlyList<LicensedArtwork> Licensed { get; }

    public LicensedArtwork? FindLicensed(ArtworkSlot slot)
    {
        return Licensed.FirstOrDefault(artwork => artwork.Slot == slot);
    }
}
