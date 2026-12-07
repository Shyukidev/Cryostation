using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Launcher.App.Controls;

/// <summary>
/// Draws the faceted "crystal blade" that marks the selected sidebar item: an elongated hexagon
/// with pointed ends, a translucent fill, a lit rim and a soft outer glow. Purely decorative;
/// it never takes input or focus. The glow extends <see cref="GlowRadius"/> beyond the bounds,
/// so give the control a matching margin inside clipping parents.
/// </summary>
public sealed class CrystalBlade : Control
{
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<CrystalBlade, IBrush?>(nameof(Fill));

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<CrystalBlade, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<CrystalBlade, double>(nameof(StrokeThickness), 1.2);

    public static readonly StyledProperty<double> BevelProperty =
        AvaloniaProperty.Register<CrystalBlade, double>(nameof(Bevel), 12);

    public static readonly StyledProperty<Color> GlowColorProperty =
        AvaloniaProperty.Register<CrystalBlade, Color>(nameof(GlowColor), Colors.Transparent);

    public static readonly StyledProperty<double> GlowRadiusProperty =
        AvaloniaProperty.Register<CrystalBlade, double>(nameof(GlowRadius), 6);

    // Glow passes from widest and faintest to narrowest and brightest.
    private static readonly (double Width, double Alpha)[] GlowPasses = [(1.0, 0.10), (0.6, 0.16), (0.3, 0.26)];

    private Geometry? _outline;
    private Size _outlineSize;
    private Pen? _rimPen;
    private Pen[]? _glowPens;

    static CrystalBlade()
    {
        AffectsRender<CrystalBlade>(
            FillProperty, StrokeProperty, StrokeThicknessProperty, BevelProperty, GlowColorProperty, GlowRadiusProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<CrystalBlade>(false);
        FocusableProperty.OverrideDefaultValue<CrystalBlade>(false);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    /// <summary>Horizontal length of each pointed end, clamped to half the height and width.</summary>
    public double Bevel
    {
        get => GetValue(BevelProperty);
        set => SetValue(BevelProperty, value);
    }

    public Color GlowColor
    {
        get => GetValue(GlowColorProperty);
        set => SetValue(GlowColorProperty, value);
    }

    public double GlowRadius
    {
        get => GetValue(GlowRadiusProperty);
        set => SetValue(GlowRadiusProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StrokeProperty || change.Property == StrokeThicknessProperty)
        {
            _rimPen = null;
        }
        else if (change.Property == GlowColorProperty || change.Property == GlowRadiusProperty)
        {
            _glowPens = null;
        }
        else if (change.Property == BevelProperty)
        {
            _outline = null;
        }
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        if (_outline is null || _outlineSize != size)
        {
            _outline = CreateOutline(size, Bevel);
            _outlineSize = size;
        }

        if (GlowColor.A > 0 && GlowRadius > 0)
        {
            _glowPens ??= CreateGlowPens(GlowColor, GlowRadius);
            foreach (var pen in _glowPens)
            {
                context.DrawGeometry(null, pen, _outline);
            }
        }

        var stroke = Stroke;
        if (stroke is not null && StrokeThickness > 0)
        {
            _rimPen ??= new Pen(stroke, StrokeThickness, lineJoin: PenLineJoin.Miter);
        }

        context.DrawGeometry(Fill, stroke is null ? null : _rimPen, _outline);
    }

    internal static Geometry CreateOutline(Size size, double bevel)
    {
        var w = size.Width;
        var h = size.Height;
        var b = Math.Clamp(bevel, 0, Math.Min(h / 2, w / 2));
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(b, 0), isFilled: true);
            ctx.LineTo(new Point(w - b, 0));
            ctx.LineTo(new Point(w, h / 2));
            ctx.LineTo(new Point(w - b, h));
            ctx.LineTo(new Point(b, h));
            ctx.LineTo(new Point(0, h / 2));
            ctx.EndFigure(isClosed: true);
        }

        return geometry;
    }

    private static Pen[] CreateGlowPens(Color color, double radius)
    {
        var pens = new Pen[GlowPasses.Length];
        for (var i = 0; i < GlowPasses.Length; i++)
        {
            var (width, alpha) = GlowPasses[i];
            var tint = Color.FromArgb((byte)Math.Round(color.A * alpha), color.R, color.G, color.B);
            pens[i] = new Pen(new SolidColorBrush(tint), radius * 2 * width, lineJoin: PenLineJoin.Round);
        }

        return pens;
    }
}
