using System.Collections.Specialized;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Launcher.App.Controls;

/// <summary>
/// Displays an image that always fills its bounds without distortion, cropping around
/// <see cref="FocalPoint"/>. When <see cref="AspectRatio"/> is set, the control sizes itself
/// to that ratio, so the same artwork works for covers, heroes, banners and icons.
/// </summary>
/// <remarks>
/// Vector artwork, and any artwork with <see cref="Scrims"/>, is rasterized once on the CPU at
/// the exact physical size and reused until the source, crop, size, scale or scrims change.
/// Painting the scrims into that raster keeps each artwork slot a single cached draw instead
/// of a stack of translucent overlay borders that would be blended again on every frame.
/// </remarks>
public class ArtworkImage : Control
{
    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<ArtworkImage, IImage?>(nameof(Source));

    public static readonly StyledProperty<Point> FocalPointProperty =
        AvaloniaProperty.Register<ArtworkImage, Point>(nameof(FocalPoint), new Point(0.5, 0.5));

    public static readonly StyledProperty<double> AspectRatioProperty =
        AvaloniaProperty.Register<ArtworkImage, double>(nameof(AspectRatio), double.NaN);

    private RenderTargetBitmap? _raster;
    private RasterKey _rasterKey;
    private int _scrimVersion;

    static ArtworkImage()
    {
        AffectsRender<ArtworkImage>(SourceProperty, FocalPointProperty);
        AffectsMeasure<ArtworkImage>(AspectRatioProperty);
        ClipToBoundsProperty.OverrideDefaultValue<ArtworkImage>(true);
    }

    public ArtworkImage()
    {
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        Scrims = new AvaloniaList<ArtworkScrim> { ResetBehavior = ResetBehavior.Remove };
        Scrims.CollectionChanged += OnScrimsChanged;
    }

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>Point of interest in normalized image coordinates; (0.5, 0.5) is the center.</summary>
    public Point FocalPoint
    {
        get => GetValue(FocalPointProperty);
        set => SetValue(FocalPointProperty, value);
    }

    /// <summary>Width divided by height. Leave unset (NaN) to fill whatever space the layout provides.</summary>
    public double AspectRatio
    {
        get => GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
    }

    /// <summary>Scrims painted over the image, in order.</summary>
    public AvaloniaList<ArtworkScrim> Scrims { get; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var ratio = AspectRatio;
        if (!double.IsFinite(ratio) || ratio <= 0)
        {
            return default;
        }

        if (double.IsFinite(availableSize.Width))
        {
            return new Size(availableSize.Width, availableSize.Width / ratio);
        }

        return double.IsFinite(availableSize.Height)
            ? new Size(availableSize.Height * ratio, availableSize.Height)
            : default;
    }

    public override void Render(DrawingContext context)
    {
        var source = Source;
        if (source is null)
        {
            return;
        }

        var destination = new Rect(Bounds.Size);
        var crop = ArtworkCrop.ComputeSourceRect(source.Size, destination.Size, FocalPoint);
        if (crop.Width <= 0 || crop.Height <= 0)
        {
            return;
        }

        if (source is Bitmap && !HasVisibleScrims())
        {
            context.DrawImage(source, crop, destination);
            return;
        }

        DrawRaster(context, GetRaster(source, crop, destination.Size), destination);
    }

    /// <summary>Pixel size of a raster that covers <paramref name="size"/> at <paramref name="scaling"/>.</summary>
    internal static PixelSize GetRasterPixelSize(Size size, double scaling)
    {
        return new PixelSize(
            Math.Max(1, (int)Math.Ceiling(size.Width * scaling)),
            Math.Max(1, (int)Math.Ceiling(size.Height * scaling)));
    }

    /// <summary>Paints the cropped source and the scrims into a new raster of <paramref name="pixelSize"/>.</summary>
    /// <remarks>
    /// The raster is created at 96 DPI so that its <see cref="Bitmap.Size"/> equals its pixel size; content
    /// drawn in DIPs is scaled to the physical size by a transform instead. A raster created at the display
    /// DPI reports its size in DIPs, and Skia reads a bitmap source rectangle in pixels, so drawing it would
    /// show only its top-left part (80% at 125% scaling), cropping the artwork and cutting off bottom scrims.
    /// </remarks>
    internal static RenderTargetBitmap Rasterize(
        IImage source, Rect crop, Size size, PixelSize pixelSize, IEnumerable<ArtworkScrim> scrims)
    {
        var raster = new RenderTargetBitmap(pixelSize);
        var bounds = new Rect(size);
        var scale = Matrix.CreateScale(pixelSize.Width / size.Width, pixelSize.Height / size.Height);
        using (var rasterContext = raster.CreateDrawingContext())
        using (rasterContext.PushTransform(scale))
        using (rasterContext.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
        {
            rasterContext.DrawImage(source, crop, bounds);
            foreach (var scrim in scrims)
            {
                rasterContext.FillRectangle(scrim.Brush!, scrim.GetBounds(size));
            }
        }

        return raster;
    }

    /// <summary>Draws a raster from <see cref="Rasterize"/> so that it exactly fills <paramref name="destination"/>.</summary>
    internal static void DrawRaster(DrawingContext context, RenderTargetBitmap raster, Rect destination)
    {
        context.DrawImage(raster, new Rect(raster.Size), destination);
    }

    /// <summary>Whether a scrim is currently painted. Derived controls can hide scrims based on their state.</summary>
    protected virtual bool IsScrimVisible(ArtworkScrim scrim) => scrim.Brush is not null;

    /// <summary>Discards the cached raster after a change that affects which scrims are visible.</summary>
    protected void InvalidateScrims()
    {
        _scrimVersion++;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseRaster();
    }

    private bool HasVisibleScrims()
    {
        foreach (var scrim in Scrims)
        {
            if (IsScrimVisible(scrim))
            {
                return true;
            }
        }

        return false;
    }

    private RenderTargetBitmap GetRaster(IImage source, Rect crop, Size size)
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var pixelSize = GetRasterPixelSize(size, scaling);
        var key = new RasterKey(source, crop, size, pixelSize, scaling, _scrimVersion);
        if (_raster is not null && key.Equals(_rasterKey))
        {
            return _raster;
        }

        ReleaseRaster();
        var raster = Rasterize(source, crop, size, pixelSize, Scrims.Where(IsScrimVisible));
        _raster = raster;
        _rasterKey = key;
        return raster;
    }

    private void ReleaseRaster()
    {
        _raster?.Dispose();
        _raster = null;
        _rasterKey = default;
    }

    private void OnScrimsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (ArtworkScrim scrim in e.OldItems)
            {
                scrim.PropertyChanged -= OnScrimPropertyChanged;
            }
        }

        if (e.NewItems is not null)
        {
            foreach (ArtworkScrim scrim in e.NewItems)
            {
                scrim.PropertyChanged += OnScrimPropertyChanged;
            }
        }

        InvalidateScrims();
    }

    private void OnScrimPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e) => InvalidateScrims();

    private readonly record struct RasterKey(IImage? Source, Rect Crop, Size Size, PixelSize PixelSize, double Scaling, int ScrimVersion);
}