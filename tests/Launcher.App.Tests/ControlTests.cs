using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Controls.Shapes;
using Avalonia.VisualTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

public sealed class ControlTests
{
    [Theory]
    [InlineData(1000, 320, 24, 2, 3)]
    [InlineData(1400, 320, 24, 2, 5)]
    [InlineData(600, 320, 24, 2, 2)]
    [InlineData(300, 320, 24, 2, 2)]
    [InlineData(300, 320, 24, 0, 1)]
    [InlineData(double.NaN, 320, 24, 2, 2)]
    [InlineData(double.PositiveInfinity, 320, 24, 3, 3)]
    [InlineData(1000, 0, 24, 2, 2)]
    public void AdaptiveGridAddsColumnsSoNoItemExceedsTheMaximumWidth(
        double width, double maxItemWidth, double spacing, int minColumns, int expected)
    {
        Assert.Equal(expected, AdaptiveGrid.ComputeColumns(width, maxItemWidth, spacing, minColumns));
    }

    [AvaloniaFact]
    public void AdaptiveGridArrangesEqualColumnsAndRows()
    {
        var grid = new AdaptiveGrid { MaxItemWidth = 320, MinColumns = 2, ColumnSpacing = 24, RowSpacing = 32 };
        var items = Enumerable.Range(0, 3).Select(_ => new Border { Height = 10 }).ToArray();
        grid.Children.AddRange(items);

        grid.Measure(new Size(600, double.PositiveInfinity));
        grid.Arrange(new Rect(grid.DesiredSize));

        Assert.Equal(new Size(600, 52), grid.DesiredSize);
        Assert.Equal(new Rect(0, 0, 288, 10), items[0].Bounds);
        Assert.Equal(new Rect(312, 0, 288, 10), items[1].Bounds);
        Assert.Equal(new Rect(0, 42, 288, 10), items[2].Bounds);
    }

    [AvaloniaFact]
    public void EveryIconIsAGeometryOnTheSharedGrid()
    {
        var icons = Application.Current!.Resources.MergedDictionaries
            .Select(provider => provider is ResourceInclude include ? include.Loaded : provider as IResourceDictionary)
            .OfType<IResourceDictionary>()
            .SelectMany(dictionary => dictionary.Keys.OfType<string>()
                .Where(key => key.StartsWith("Icon.", StringComparison.Ordinal))
                .Select(key => (Key: key, Value: dictionary[key])))
            .ToList();

        Assert.True(icons.Count >= 20, $"Expected the icon set, found {icons.Count} icons.");
        Assert.All(icons, icon =>
        {
            var geometry = Assert.IsAssignableFrom<Geometry>(icon.Value);
            var bounds = geometry.Bounds;
            Assert.True(bounds.Width > 0 || bounds.Height > 0, $"{icon.Key} is empty.");
            Assert.True(bounds.X >= 0 && bounds.Y >= 0 && bounds.Right <= 24 && bounds.Bottom <= 24,
                $"{icon.Key} leaves the 24 x 24 grid: {bounds}.");
        });
    }

    [AvaloniaTheory]
    [InlineData(500)]
    [InlineData(600)]
    [InlineData(700)]
    public void DisplayFontResolvesToTheBundledExo2(int weight)
    {
        Assert.True(Application.Current!.TryGetResource("Font.Display", null, out var resource));
        var family = Assert.IsType<FontFamily>(resource);

        Assert.True(FontManager.Current.TryGetGlyphTypeface(
            new Typeface(family, FontStyle.Normal, (FontWeight)weight), out var glyphs));
        // Static TTFs report their legacy per-weight family name ("Exo 2 SemiBold"); a Segoe fallback would not match.
        Assert.StartsWith("Exo 2", glyphs.FamilyName, StringComparison.Ordinal);
        Assert.Equal((FontWeight)weight, glyphs.Weight);
    }

    [AvaloniaFact]
    public void CrystalBladeOutlineIsAPointedHexagonWithAClampedBevel()
    {
        var outline = CrystalBlade.CreateOutline(new Size(200, 40), 14);

        Assert.Equal(new Rect(0, 0, 200, 40), outline.Bounds);
        Assert.True(outline.FillContains(new Point(100, 20)));
        Assert.True(outline.FillContains(new Point(1, 20)));
        Assert.False(outline.FillContains(new Point(2, 2)));
        Assert.False(outline.FillContains(new Point(198, 38)));

        var clamped = CrystalBlade.CreateOutline(new Size(30, 20), 100);
        Assert.Equal(new Rect(0, 0, 30, 20), clamped.Bounds);
        Assert.True(clamped.FillContains(new Point(15, 10)));
    }

    [AvaloniaFact]
    public void EveryNavigationPageHasAnIcon()
    {
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new PreviewGameLibrarySource());

        Assert.All(viewModel.Pages, page => Assert.IsAssignableFrom<Geometry>(
            NavigationIconConverter.Instance.Convert(page.Id, typeof(Geometry), null, CultureInfo.InvariantCulture)));
        Assert.Null(NavigationIconConverter.Instance.Convert("unknown", typeof(Geometry), null, CultureInfo.InvariantCulture));
    }

    // A badge narrower than its label must end in an ellipsis inside its padding, not cut the text.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void StatusBadgeTrimsALongLabelInsideItsBounds(bool pill)
    {
        var badge = new StatusBadge
        {
            Text = "Unverifiable compatibility with this game version",
            Tone = StatusTone.Warning,
            Width = 180,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        if (pill)
        {
            badge.Classes.Add("pill");
        }

        var window = new Window { Width = 400, Height = 100, Content = badge };
        window.Show();
        try
        {
            var text = badge.GetVisualDescendants().OfType<TextBlock>().Single();
            var dot = badge.GetVisualDescendants().OfType<Ellipse>().Single();
            var textRight = text.TranslatePoint(new Point(text.Bounds.Width, 0), badge)!.Value.X;

            Assert.True(textRight <= badge.Bounds.Width - badge.Padding.Right + 0.5,
                $"The label ends at {textRight:0.#} px, past the {badge.Bounds.Width - badge.Padding.Right:0.#} px content edge.");
            Assert.Contains(text.TextLayout.TextLines, line => line.HasCollapsed);
            Assert.True(dot.IsEffectivelyVisible && dot.Bounds.Width == 7);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(StatusTone.Neutral, "Brush.Neutral.Subtle")]
    [InlineData(StatusTone.Info, "Brush.Info.Subtle")]
    [InlineData(StatusTone.Success, "Brush.Success.Subtle")]
    [InlineData(StatusTone.Warning, "Brush.Warning.Subtle")]
    [InlineData(StatusTone.Danger, "Brush.Danger.Subtle")]
    [InlineData(StatusTone.Accent, "Brush.Accent.Subtle")]
    public void StatusBadgePillUsesTheSubtleBrushOfItsTone(StatusTone tone, string brushKey)
    {
        var badge = new StatusBadge { Text = tone.ToString(), Tone = tone, Classes = { "pill" } };
        var window = new Window { Width = 200, Height = 60, Content = badge };
        window.Show();
        try
        {
            Assert.True(window.TryFindResource(brushKey, out var expected));
            var surface = badge.GetVisualDescendants().OfType<Border>().First();

            Assert.Same(expected, badge.Background);
            Assert.Same(expected, surface.Background);
        }
        finally
        {
            window.Close();
        }
    }
}
