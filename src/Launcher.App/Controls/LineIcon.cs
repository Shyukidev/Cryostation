using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Launcher.App.Controls;

/// <summary>
/// Draws an icon geometry authored on a 24 x 24 grid, scaled uniformly and centered in the
/// control. Outline icons use a round-capped stroke; set <see cref="IsFilled"/> for solid glyphs.
/// The color follows the inherited text foreground, so icons match the surrounding label.
/// </summary>
public sealed class LineIcon : Control
{
    private const double GridSize = 24;

    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<LineIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<LineIcon>();

    public static readonly StyledProperty<bool> IsFilledProperty =
        AvaloniaProperty.Register<LineIcon, bool>(nameof(IsFilled));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<LineIcon, double>(nameof(StrokeThickness), 1.75);

    private Pen? _pen;

    static LineIcon()
    {
        AffectsRender<LineIcon>(DataProperty, ForegroundProperty, IsFilledProperty, StrokeThicknessProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<LineIcon>(false);
        FocusableProperty.OverrideDefaultValue<LineIcon>(false);
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public bool IsFilled
    {
        get => GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ForegroundProperty || change.Property == StrokeThicknessProperty)
        {
            _pen = null;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        return new Size(Math.Min(20, availableSize.Width), Math.Min(20, availableSize.Height));
    }

    public override void Render(DrawingContext context)
    {
        var data = Data;
        var brush = Foreground;
        var side = Math.Min(Bounds.Width, Bounds.Height);
        if (data is null || brush is null || side <= 0)
        {
            return;
        }

        var scale = side / GridSize;
        var offset = new Vector((Bounds.Width - side) / 2, (Bounds.Height - side) / 2);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset)))
        {
            if (IsFilled)
            {
                context.DrawGeometry(brush, null, data);
            }
            else
            {
                _pen ??= new Pen(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                context.DrawGeometry(null, _pen, data);
            }
        }
    }
}
