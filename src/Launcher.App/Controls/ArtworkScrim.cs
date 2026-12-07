using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;

namespace Launcher.App.Controls;

/// <summary>
/// A tint or gradient painted over artwork so that overlaid text stays readable. Scrims are
/// declared on <see cref="ArtworkImage.Scrims"/> instead of as overlay borders, because they
/// are painted into the artwork's cached raster together with the image.
/// </summary>
public sealed class ArtworkScrim : AvaloniaObject
{
    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<ArtworkScrim, IBrush?>(nameof(Brush));

    public static readonly StyledProperty<double> HeightProperty =
        AvaloniaProperty.Register<ArtworkScrim, double>(nameof(Height), double.NaN);

    public static readonly StyledProperty<VerticalAlignment> VerticalAlignmentProperty =
        AvaloniaProperty.Register<ArtworkScrim, VerticalAlignment>(nameof(VerticalAlignment), VerticalAlignment.Top);

    public static readonly StyledProperty<bool> ShowWithEmbeddedTitleProperty =
        AvaloniaProperty.Register<ArtworkScrim, bool>(nameof(ShowWithEmbeddedTitle), true);

    public IBrush? Brush
    {
        get => GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    /// <summary>Height in device-independent pixels. Leave unset (NaN) to cover the whole image.</summary>
    public double Height
    {
        get => GetValue(HeightProperty);
        set => SetValue(HeightProperty, value);
    }

    /// <summary>Edge that a fixed-height scrim is attached to. Ignored when <see cref="Height"/> is unset.</summary>
    public VerticalAlignment VerticalAlignment
    {
        get => GetValue(VerticalAlignmentProperty);
        set => SetValue(VerticalAlignmentProperty, value);
    }

    /// <summary>
    /// False hides the scrim when the displayed image already contains the game's title, for
    /// scrims that only exist to support a text title drawn by the launcher.
    /// </summary>
    public bool ShowWithEmbeddedTitle
    {
        get => GetValue(ShowWithEmbeddedTitleProperty);
        set => SetValue(ShowWithEmbeddedTitleProperty, value);
    }

    /// <summary>Area covered by the scrim within artwork of the given size.</summary>
    public Rect GetBounds(Size size)
    {
        var height = Height;
        if (!double.IsFinite(height) || height < 0 || height >= size.Height)
        {
            return new Rect(size);
        }

        var top = VerticalAlignment switch
        {
            VerticalAlignment.Bottom => size.Height - height,
            VerticalAlignment.Center => (size.Height - height) / 2,
            _ => 0,
        };
        return new Rect(0, top, size.Width, height);
    }
}
