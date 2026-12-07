using Avalonia;
using Avalonia.Controls;

namespace Launcher.App.Controls;

/// <summary>
/// Lays children out in equal-width columns. The column count grows with the available width so
/// no item becomes wider than <see cref="MaxItemWidth"/>, and never drops below
/// <see cref="MinColumns"/>. Each row is as tall as its tallest item.
/// </summary>
public sealed class AdaptiveGrid : Panel
{
    public static readonly StyledProperty<double> MaxItemWidthProperty =
        AvaloniaProperty.Register<AdaptiveGrid, double>(nameof(MaxItemWidth), 320);

    public static readonly StyledProperty<int> MinColumnsProperty =
        AvaloniaProperty.Register<AdaptiveGrid, int>(nameof(MinColumns), 1);

    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<AdaptiveGrid, double>(nameof(ColumnSpacing));

    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<AdaptiveGrid, double>(nameof(RowSpacing));

    static AdaptiveGrid()
    {
        AffectsMeasure<AdaptiveGrid>(MaxItemWidthProperty, MinColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);
    }

    public double MaxItemWidth
    {
        get => GetValue(MaxItemWidthProperty);
        set => SetValue(MaxItemWidthProperty, value);
    }

    public int MinColumns
    {
        get => GetValue(MinColumnsProperty);
        set => SetValue(MinColumnsProperty, value);
    }

    public double ColumnSpacing
    {
        get => GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    /// <summary>Number of columns for a given width. Exposed for tests.</summary>
    public static int ComputeColumns(double width, double maxItemWidth, double spacing, int minColumns)
    {
        var minimum = Math.Max(1, minColumns);
        if (!double.IsFinite(width) || width <= 0 || !double.IsFinite(maxItemWidth) || maxItemWidth <= 0)
        {
            return minimum;
        }

        var columns = (int)Math.Ceiling((width + spacing) / (maxItemWidth + spacing));
        return Math.Max(minimum, columns);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var visible = Children.Where(child => child.IsVisible).ToList();
        var width = double.IsFinite(availableSize.Width)
            ? availableSize.Width
            : MaxItemWidth * Math.Max(1, MinColumns) + ColumnSpacing * (Math.Max(1, MinColumns) - 1);
        var columns = ComputeColumns(width, MaxItemWidth, ColumnSpacing, MinColumns);
        var itemWidth = Math.Max(0, (width - ColumnSpacing * (columns - 1)) / columns);

        double height = 0;
        for (var start = 0; start < visible.Count; start += columns)
        {
            double rowHeight = 0;
            foreach (var child in visible.Skip(start).Take(columns))
            {
                child.Measure(new Size(itemWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            }

            height += rowHeight + (start > 0 ? RowSpacing : 0);
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visible = Children.Where(child => child.IsVisible).ToList();
        var columns = ComputeColumns(finalSize.Width, MaxItemWidth, ColumnSpacing, MinColumns);
        var itemWidth = Math.Max(0, (finalSize.Width - ColumnSpacing * (columns - 1)) / columns);

        double y = 0;
        for (var start = 0; start < visible.Count; start += columns)
        {
            var row = visible.Skip(start).Take(columns).ToList();
            var rowHeight = row.Max(child => child.DesiredSize.Height);
            for (var index = 0; index < row.Count; index++)
            {
                row[index].Arrange(new Rect(index * (itemWidth + ColumnSpacing), y, itemWidth, rowHeight));
            }

            y += rowHeight + RowSpacing;
        }

        return finalSize;
    }
}
