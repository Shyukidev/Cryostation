using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Launcher.App.Tests;

/// <summary>
/// Tests of the opt-in visual baseline comparer. The synthetic and rendered-control tests always run
/// and write nothing; the stored-baseline perturbation test runs only with
/// <c>CRYOSTATION_VISUAL_COMPARE=1</c>, because the baseline lives in the git-excluded <c>.claude</c> folder.
/// </summary>
public sealed class VisualBaselineTests
{
    private static PixelImage Gradient(int width = 64, int height = 48)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = ((y * width) + x) * 4;
                rgba[i] = (byte)(x * 4);
                rgba[i + 1] = (byte)(y * 5);
                rgba[i + 2] = (byte)((x * y) % 256);
                rgba[i + 3] = 255;
            }
        }

        return new PixelImage(width, height, rgba);
    }

    [Fact]
    public void IdenticalImagesHaveNoFailingRegions()
    {
        var image = Gradient();

        var result = VisualComparer.Compare(image, image.Clone(), ShotTolerance.Exact);

        Assert.True(result.Passed);
        Assert.Empty(result.Failing);
        Assert.Equal(64 * 48, result.Regions.Single().ComparedPixels);
    }

    [Fact]
    public void OnePixelChangeIsReportedWithItsBounds()
    {
        var baseline = Gradient();
        var actual = baseline.Clone();
        var (r, g, b, _) = actual.GetPixel(10, 20);
        actual.SetPixel(10, 20, (byte)(r ^ 1), g, b);

        var result = VisualComparer.Compare(baseline, actual, ShotTolerance.Exact);

        var failing = Assert.Single(result.Failing);
        Assert.Equal("frame", failing.Name);
        Assert.Equal(1, failing.ChangedPixels);
        Assert.Equal(new PixelBox(10, 20, 1, 1), failing.ChangedBounds);
        Assert.Contains("frame", result.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void OnePixelShiftIsDetected()
    {
        var baseline = Gradient();
        var shifted = new byte[baseline.Rgba.Length];
        for (var y = 0; y < baseline.Height; y++)
        {
            for (var x = 0; x < baseline.Width; x++)
            {
                var source = ((y * baseline.Width) + Math.Max(0, x - 1)) * 4;
                Array.Copy(baseline.Rgba, source, shifted, ((y * baseline.Width) + x) * 4, 4);
            }
        }

        var result = VisualComparer.Compare(baseline, new PixelImage(baseline.Width, baseline.Height, shifted), ShotTolerance.Exact);

        Assert.False(result.Passed);
    }

    [Fact]
    public void IgnoredRegionsAreNotCompared()
    {
        var baseline = Gradient();
        var actual = baseline.Clone();
        actual.SetPixel(5, 5, 0, 0, 0);
        var tolerance = ShotTolerance.Exact with { Ignore = [new IgnoreRegion("clock", new PixelBox(0, 0, 8, 8))] };

        var result = VisualComparer.Compare(baseline, actual, tolerance);

        Assert.True(result.Passed);
        Assert.Equal((64 * 48) - 64, result.Regions.Single().ComparedPixels);
    }

    [Fact]
    public void RegionToleranceAcceptsOnlyItsThresholdAndOnlyInsideTheRegion()
    {
        var baseline = Gradient();
        var noisy = baseline.Clone();
        var (r, g, b, _) = noisy.GetPixel(30, 30);
        noisy.SetPixel(30, 30, (byte)(r ^ 1), g, b);
        var tolerance = ShotTolerance.Exact with { Regions = [new ToleranceRegion("lsb", new PixelBox(20, 20, 20, 20), 1, 0.0)] };

        Assert.True(VisualComparer.Compare(baseline, noisy, tolerance).Passed);

        var real = baseline.Clone();
        real.SetPixel(30, 30, (byte)(r < 128 ? r + 2 : r - 2), g, b);
        Assert.Equal("lsb", Assert.Single(VisualComparer.Compare(baseline, real, tolerance).Failing).Name);

        var outside = baseline.Clone();
        var (r2, g2, b2, _) = outside.GetPixel(2, 2);
        outside.SetPixel(2, 2, (byte)(r2 ^ 1), g2, b2);
        Assert.Equal("frame", Assert.Single(VisualComparer.Compare(baseline, outside, tolerance).Failing).Name);
    }

    [Fact]
    public void SizeMismatchFails()
    {
        var result = VisualComparer.Compare(Gradient(), Gradient(32, 48), ShotTolerance.Exact);

        Assert.False(result.Passed);
        Assert.Contains("size", result.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigurationMergesShotEntriesAndRejectsUnknownKeys()
    {
        const string json = """
            {
              "version": 1,
              "default": { "channel_threshold": 0, "max_changed_fraction": 0.0 },
              "regions": [],
              "ignore": [ { "name": "clock", "rect": [0, 0, 4, 4] } ],
              "shots": { "a": { "regions": [ { "name": "lsb", "rect": [1, 2, 3, 4], "channel_threshold": 1 } ] } }
            }
            """;
        var config = BaselineConfig.Parse(json);

        var a = config.ForShot("a");
        Assert.Equal(new PixelBox(1, 2, 3, 4), Assert.Single(a.Regions).Box);
        Assert.Single(a.Ignore);
        Assert.Empty(config.ForShot("b").Regions);

        Assert.Throws<InvalidDataException>(() => BaselineConfig.Parse("""{ "defualt": {} }"""));
        Assert.Throws<InvalidDataException>(() => BaselineConfig.Parse("""{ "shots": { "a": { "mask": [] } } }"""));
        Assert.Throws<InvalidDataException>(() => BaselineConfig.Parse("""{ "regions": [ { "rect": [0, 0, 0, 4] } ] }"""));
    }

    [AvaloniaFact]
    public void RenderedControlPerturbationIsDetected()
    {
        var label = new TextBlock { Text = "CRYOSTATION", Classes = { "overline" }, Margin = new Thickness(20, 20, 0, 0) };
        var root = new Border { Child = new StackPanel { Children = { label }, HorizontalAlignment = HorizontalAlignment.Left } };
        root.Bind(Border.BackgroundProperty, root.GetResourceObservable("Brush.Canvas"));
        var window = new Window { Width = 240, Height = 80, Content = root };
        window.Show();
        try
        {
            var first = Render(window);
            var again = Render(window);
            Assert.True(VisualComparer.Compare(first, again, ShotTolerance.Exact).Passed, "A static control must render identically twice.");

            label.Margin = new Thickness(21, 20, 0, 0);
            var moved = Render(window);
            var result = VisualComparer.Compare(first, moved, ShotTolerance.Exact);

            var failing = Assert.Single(result.Failing);
            var bounds = failing.ChangedBounds!.Value;
            Assert.InRange(bounds.X, 18, 40);
            Assert.InRange(bounds.Y, 15, 40);

            var masked = ShotTolerance.Exact with { Ignore = [new IgnoreRegion("label", new PixelBox(0, 0, 240, 80))] };
            Assert.True(VisualComparer.Compare(first, moved, masked).Passed);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void StoredBaselineDetectsADeliberatePerturbation()
    {
        Assert.SkipUnless(VisualBaseline.IsEnabled, $"Set {VisualBaseline.CompareVariable}=1 to check the stored visual baseline.");
        var config = VisualBaseline.LoadConfig();

        var library = VisualBaseline.LoadBaseline("shell-library-1280x800");
        Assert.True(VisualComparer.Compare(library, library.Clone(), config.ForShot("shell-library-1280x800")).Passed);
        var perturbed = library.Clone();
        var (r, g, b, _) = perturbed.GetPixel(640, 400);
        perturbed.SetPixel(640, 400, (byte)(r < 128 ? r + 2 : r - 2), g, b);
        var failing = Assert.Single(VisualComparer.Compare(library, perturbed, config.ForShot("shell-library-1280x800")).Failing);
        Assert.Equal(new PixelBox(640, 400, 1, 1), failing.ChangedBounds);

        // Inside the proven one-LSB region of the overview, a 1-step change passes and a 2-step change fails.
        const string overview = "shell-overview-760x540";
        var image = VisualBaseline.LoadBaseline(overview);
        var lsb = image.Clone();
        var (or, og, ob, _) = lsb.GetPixel(400, 300);
        lsb.SetPixel(400, 300, (byte)(or < 255 ? or + 1 : or - 1), og, ob);
        Assert.True(VisualComparer.Compare(image, lsb, config.ForShot(overview)).Passed);
        var real = image.Clone();
        real.SetPixel(400, 300, (byte)(or < 128 ? or + 2 : or - 2), og, ob);
        Assert.Equal("overview-backdrop-lsb", Assert.Single(VisualComparer.Compare(image, real, config.ForShot(overview)).Failing).Name);
    }

    private static PixelImage Render(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        return PixelImage.FromFrame(RenderedFrame.Capture(window));
    }
}
