using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Launcher.App.Artwork;
using Launcher.App.Controls;
using Launcher.App.Library;

namespace Launcher.App.Tests;

public sealed class ArtworkTests
{
    private static readonly Uri LicensedFixture = new("avares://Launcher.App.Tests/Assets/solid-licensed.png");
    private static readonly Color FixtureColor = Color.FromRgb(64, 128, 192);

    [Theory]
    [InlineData(0.5, 0.5, 0, 25)]
    [InlineData(0.5, 0.0, 0, 0)]
    [InlineData(0.5, 1.0, 0, 50)]
    [InlineData(0.5, -3.0, 0, 0)]
    public void CropKeepsTheTargetRatioAndFollowsTheFocalPoint(double focalX, double focalY, double expectedX, double expectedY)
    {
        var crop = ArtworkCrop.ComputeSourceRect(new Size(100, 100), new Size(200, 100), new Point(focalX, focalY));

        Assert.Equal(new Rect(expectedX, expectedY, 100, 50), crop);
    }

    [Fact]
    public void CropCentersOnTheFocalPointUntilTheImageEdge()
    {
        var source = new Size(300, 100);
        var target = new Size(100, 100);

        Assert.Equal(new Rect(190, 0, 100, 100), ArtworkCrop.ComputeSourceRect(source, target, new Point(0.8, 0.5)));
        Assert.Equal(new Rect(200, 0, 100, 100), ArtworkCrop.ComputeSourceRect(source, target, new Point(1, 0.5)));
        Assert.Equal(new Rect(100, 0, 100, 100), ArtworkCrop.ComputeSourceRect(source, target, new Point(double.NaN, 0.5)));
    }

    [Theory]
    [InlineData(0, 100, 50, 50)]
    [InlineData(100, 100, 0, 50)]
    [InlineData(100, 100, double.NaN, 50)]
    [InlineData(100, 100, 50, double.PositiveInfinity)]
    public void CropIsEmptyForUnusableSizes(double sourceWidth, double sourceHeight, double targetWidth, double targetHeight)
    {
        var crop = ArtworkCrop.ComputeSourceRect(
            new Size(sourceWidth, sourceHeight), new Size(targetWidth, targetHeight), new Point(0.5, 0.5));

        Assert.Equal(default, crop);
    }

    // ArtworkScrim is an AvaloniaObject, so it must be created on the headless UI thread.
    [AvaloniaTheory]
    [InlineData(double.NaN, VerticalAlignment.Top, 0, 400)]
    [InlineData(120, VerticalAlignment.Top, 0, 120)]
    [InlineData(120, VerticalAlignment.Stretch, 0, 120)]
    [InlineData(120, VerticalAlignment.Bottom, 280, 120)]
    [InlineData(100, VerticalAlignment.Center, 150, 100)]
    [InlineData(400, VerticalAlignment.Bottom, 0, 400)]
    [InlineData(-5, VerticalAlignment.Bottom, 0, 400)]
    public void ScrimBoundsFollowHeightAndAlignment(double height, VerticalAlignment alignment, double expectedTop, double expectedHeight)
    {
        var scrim = new ArtworkScrim { Height = height, VerticalAlignment = alignment };

        Assert.Equal(new Rect(0, expectedTop, 1000, expectedHeight), scrim.GetBounds(new Size(1000, 400)));
    }

    [Fact]
    public void FocusAndLicensedLookupAreResolvedPerSlot()
    {
        var focus = new ArtworkFocus(new Point(0.1, 0.1), new Point(0.2, 0.2), new Point(0.3, 0.3), new Point(0.4, 0.4));
        var license = CreateLicense();
        var hero = new LicensedArtwork(ArtworkSlot.Hero, LicensedFixture, new Point(0.5, 0.5), false, license);
        var descriptor = new ArtworkDescriptor("Artwork.Inscryption", focus, [hero]);

        Assert.Equal(new Point(0.1, 0.1), focus.For(ArtworkSlot.Cover));
        Assert.Equal(new Point(0.2, 0.2), focus.For(ArtworkSlot.Hero));
        Assert.Equal(new Point(0.3, 0.3), focus.For(ArtworkSlot.Banner));
        Assert.Equal(new Point(0.4, 0.4), focus.For(ArtworkSlot.Icon));
        Assert.Same(hero, descriptor.FindLicensed(ArtworkSlot.Hero));
        Assert.Null(descriptor.FindLicensed(ArtworkSlot.Cover));
    }

    [Theory]
    [InlineData("https://example.com/cover.png")]
    [InlineData("file:///C:/Games/cover.png")]
    public void LicensedArtworkMustBeABundledAsset(string uri)
    {
        Assert.Throws<ArgumentException>(() =>
            new LicensedArtwork(ArtworkSlot.Cover, new Uri(uri), new Point(0.5, 0.5), false, CreateLicense()));
    }

    [Fact]
    public void LicensedArtworkRequiresCompleteLicenseDetails()
    {
        Assert.Throws<ArgumentException>(() => new ArtworkLicense(" ", "terms", "source", string.Empty, new DateOnly(2026, 1, 1)));
        Assert.Throws<ArgumentException>(() => new ArtworkLicense("owner", "terms", "source", string.Empty, default));
        Assert.Throws<ArgumentException>(() => new ArtworkLicense("owner", "terms", " ", string.Empty, new DateOnly(2026, 1, 1)));
    }

    [AvaloniaFact]
    public void EveryPreviewGameResolvesItsPlaceholderForEverySlot()
    {
        foreach (var game in new PreviewGameLibrarySource().GetGames())
        {
            foreach (var slot in Enum.GetValues<ArtworkSlot>())
            {
                var artwork = Host(new GameArtwork { Artwork = game.Artwork, Slot = slot }, out var window);
                try
                {
                    Assert.Equal(ArtworkResolution.Placeholder, artwork.Resolution);
                    Assert.True(Application.Current!.TryGetResource(game.Artwork.PlaceholderKey, null, out var placeholder));
                    Assert.Same(placeholder, artwork.Source);
                    Assert.Equal(game.Artwork.PlaceholderFocus.For(slot), artwork.FocalPoint);
                    Assert.False(artwork.IsTitleEmbedded);
                }
                finally
                {
                    window.Close();
                }
            }
        }
    }

    [AvaloniaFact]
    public void MissingArtworkFallsBackInOrder()
    {
        var missingPlaceholder = Host(
            new GameArtwork { Artwork = new ArtworkDescriptor("Artwork.DoesNotExist", ArtworkFocus.Centered) }, out var first);
        var missingLicensed = Host(new GameArtwork
        {
            Artwork = new ArtworkDescriptor("Artwork.Skul", ArtworkFocus.Centered,
                [new LicensedArtwork(ArtworkSlot.Cover, new Uri("avares://Launcher.App.Tests/Assets/missing.png"),
                    new Point(0.5, 0.5), true, CreateLicense())])
        }, out var second);
        var none = Host(new GameArtwork(), out var third);
        try
        {
            Assert.Equal(ArtworkResolution.Neutral, missingPlaceholder.Resolution);
            Assert.NotNull(missingPlaceholder.Source);
            Assert.Equal(ArtworkResolution.Placeholder, missingLicensed.Resolution);
            Assert.False(missingLicensed.IsTitleEmbedded);
            Assert.Equal(ArtworkResolution.None, none.Resolution);
            Assert.Null(none.Source);
        }
        finally
        {
            first.Close();
            second.Close();
            third.Close();
        }
    }

    [AvaloniaFact]
    public void LicensedArtworkIsPreferredAndReportsItsEmbeddedTitle()
    {
        var artwork = Host(new GameArtwork
        {
            Slot = ArtworkSlot.Hero,
            Artwork = new ArtworkDescriptor("Artwork.Inscryption", ArtworkFocus.Centered,
                [new LicensedArtwork(ArtworkSlot.Hero, LicensedFixture, new Point(0.25, 0.75), true, CreateLicense())])
        }, out var window);
        try
        {
            Assert.Equal(ArtworkResolution.Licensed, artwork.Resolution);
            Assert.IsType<Bitmap>(artwork.Source);
            Assert.Equal(new Point(0.25, 0.75), artwork.FocalPoint);
            Assert.True(artwork.IsTitleEmbedded);

            artwork.Slot = ArtworkSlot.Cover;

            Assert.Equal(ArtworkResolution.Placeholder, artwork.Resolution);
            Assert.False(artwork.IsTitleEmbedded);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ArtworkSizesItselfFromTheAspectRatio()
    {
        var image = new ArtworkImage { AspectRatio = 2.5 };

        image.Measure(new Size(500, double.PositiveInfinity));
        Assert.Equal(new Size(500, 200), image.DesiredSize);

        image.Measure(new Size(double.PositiveInfinity, 100));
        Assert.Equal(new Size(250, 100), image.DesiredSize);

        image.AspectRatio = double.NaN;
        image.Measure(new Size(500, 500));
        Assert.Equal(default, image.DesiredSize);
    }

    [AvaloniaFact]
    public void ScrimsArePaintedIntoOpaqueArtwork()
    {
        var image = new ArtworkImage { Source = CreateSolidBitmap(FixtureColor) };
        image.Scrims.Add(new ArtworkScrim
        {
            Brush = new SolidColorBrush(Colors.Black, 0.5),
            Height = 50,
            VerticalAlignment = VerticalAlignment.Bottom
        });
        var window = new Window { Width = 200, Height = 100, Content = image };
        window.Show();
        try
        {
            var frame = RenderedFrame.Capture(window);

            Assert.Equal(0, frame.CountNonOpaque(frame.BoundsOf(image, window)));
            AssertClose(FixtureColor, frame[100, 20]);
            AssertClose(Color.FromRgb(32, 64, 96), frame[100, 80]);

            image.Scrims.Clear();
            frame = RenderedFrame.Capture(window);

            AssertClose(FixtureColor, frame[100, 80]);
        }
        finally
        {
            window.Close();
        }
    }

    [Theory]
    [InlineData(100, 80, 1.0, 100, 80)]
    [InlineData(100, 80, 1.25, 125, 100)]
    [InlineData(100.2, 80, 1.25, 126, 100)]
    [InlineData(0, 0, 1.5, 1, 1)]
    public void RasterCoversEveryPhysicalPixel(double width, double height, double scaling, int expectedWidth, int expectedHeight)
    {
        Assert.Equal(new PixelSize(expectedWidth, expectedHeight), ArtworkImage.GetRasterPixelSize(new Size(width, height), scaling));
    }

    // Headless windows always render at 100%, so this draws a raster made for a 125% display at
    // one raster pixel per frame pixel. The whole crop and the whole scrim must be visible.
    [AvaloniaFact]
    public void ScaledRasterShowsTheWholeCropAndScrim()
    {
        var bandColor = Color.FromRgb(200, 40, 90);
        var source = CreateBandedBitmap(new PixelSize(200, 160), FixtureColor, bandColor, bandStart: 170);
        var size = new Size(100, 80);
        var crop = ArtworkCrop.ComputeSourceRect(source.Size, size, new Point(0.5, 0.5));
        var scrim = new ArtworkScrim { Brush = Brushes.Black, Height = 8, VerticalAlignment = VerticalAlignment.Bottom };
        using var raster = ArtworkImage.Rasterize(source, crop, size, ArtworkImage.GetRasterPixelSize(size, 1.25), [scrim]);
        var window = new Window { Width = 125, Height = 100, Content = new RasterHost(raster) };
        window.Show();
        try
        {
            var frame = RenderedFrame.Capture(window);

            AssertClose(FixtureColor, frame[10, 10]);
            AssertClose(bandColor, frame[120, 40]);
            AssertClose(FixtureColor, frame[60, 84]);
            AssertClose(Colors.Black, frame[60, 96]);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TitleScrimsAreSkippedWhenTheArtworkContainsTheTitle()
    {
        var artwork = new GameArtwork
        {
            Slot = ArtworkSlot.Cover,
            Artwork = new ArtworkDescriptor("Artwork.Inscryption", ArtworkFocus.Centered,
                [new LicensedArtwork(ArtworkSlot.Cover, LicensedFixture, new Point(0.5, 0.5), true, CreateLicense())])
        };
        var titleScrim = new ArtworkScrim { Brush = new SolidColorBrush(Colors.Black, 0.5), ShowWithEmbeddedTitle = false };
        artwork.Scrims.Add(titleScrim);
        var window = new Window { Width = 200, Height = 100, Content = artwork };
        window.Show();
        try
        {
            Assert.True(artwork.IsTitleEmbedded);
            AssertClose(FixtureColor, RenderedFrame.Capture(window)[100, 50]);

            titleScrim.ShowWithEmbeddedTitle = true;

            AssertClose(Color.FromRgb(32, 64, 96), RenderedFrame.Capture(window)[100, 50]);
        }
        finally
        {
            window.Close();
        }
    }

    private static GameArtwork Host(GameArtwork artwork, out Window window)
    {
        window = new Window { Width = 300, Height = 300, Content = artwork };
        window.Show();
        return artwork;
    }

    private static ArtworkLicense CreateLicense()
    {
        return new ArtworkLicense("Test owner", "Test fixture", "tests/Launcher.App.Tests/Assets", string.Empty,
            new DateOnly(2026, 1, 1));
    }

    private static WriteableBitmap CreateBandedBitmap(PixelSize size, Color color, Color bandColor, int bandStart)
    {
        var bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var buffer = bitmap.Lock();
        var row = new byte[buffer.RowBytes];
        for (var x = 0; x < buffer.Size.Width; x++)
        {
            var pixel = x < bandStart ? color : bandColor;
            row[(x * 4) + 0] = pixel.B;
            row[(x * 4) + 1] = pixel.G;
            row[(x * 4) + 2] = pixel.R;
            row[(x * 4) + 3] = 255;
        }

        for (var y = 0; y < buffer.Size.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(row, 0, buffer.Address + (y * buffer.RowBytes), row.Length);
        }

        return bitmap;
    }

    private static WriteableBitmap CreateSolidBitmap(Color color)
    {
        return CreateBandedBitmap(new PixelSize(16, 8), color, color, bandStart: 16);
    }

    private static void AssertClose(Color expected, Color actual)
    {
        const int tolerance = 2;
        Assert.True(
            actual.A == 255
            && Math.Abs(expected.R - actual.R) <= tolerance
            && Math.Abs(expected.G - actual.G) <= tolerance
            && Math.Abs(expected.B - actual.B) <= tolerance,
            $"Expected {expected} but the rendered pixel was {actual}.");
    }

    private sealed class RasterHost(RenderTargetBitmap raster) : Control
    {
        public override void Render(DrawingContext context)
        {
            ArtworkImage.DrawRaster(context, raster, new Rect(Bounds.Size));
        }
    }
}
