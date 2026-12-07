using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Platform;

namespace Launcher.App.Tests;

/// <summary>A copy of the last frame a headless top level rendered, with simple pixel access.</summary>
internal sealed class RenderedFrame
{
    private readonly byte[] _pixels;
    private readonly int _stride;
    private readonly bool _isBgra;

    private RenderedFrame(PixelSize size, byte[] pixels, int stride, bool isBgra)
    {
        Size = size;
        _pixels = pixels;
        _stride = stride;
        _isBgra = isBgra;
    }

    public PixelSize Size { get; }

    public static RenderedFrame Capture(TopLevel topLevel)
    {
        using var bitmap = topLevel.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("The top level did not render a frame.");
        using var buffer = bitmap.Lock();
        var isBgra = buffer.Format == PixelFormat.Bgra8888;
        if (!isBgra && buffer.Format != PixelFormat.Rgba8888)
        {
            throw new NotSupportedException($"Unexpected frame format {buffer.Format}.");
        }

        var pixels = new byte[buffer.RowBytes * buffer.Size.Height];
        Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        return new RenderedFrame(buffer.Size, pixels, buffer.RowBytes, isBgra);
    }

    public Color this[int x, int y]
    {
        get
        {
            var index = (y * _stride) + (x * 4);
            var (red, blue) = _isBgra
                ? (_pixels[index + 2], _pixels[index])
                : (_pixels[index], _pixels[index + 2]);
            return Color.FromArgb(_pixels[index + 3], red, _pixels[index + 1], blue);
        }
    }

    /// <summary>Pixels in the area that are not fully opaque.</summary>
    public int CountNonOpaque(PixelRect area)
    {
        var count = 0;
        ForEach(area, color => count += color.A < 255 ? 1 : 0);
        return count;
    }

    /// <summary>Number of distinct colors in the area; a blank or failed draw has very few.</summary>
    public int CountDistinctColors(PixelRect area)
    {
        var colors = new HashSet<uint>();
        ForEach(area, color => colors.Add(color.ToUInt32()));
        return colors.Count;
    }

    /// <summary>The control's bounds in frame pixels, clipped to the frame.</summary>
    public PixelRect BoundsOf(Visual visual, TopLevel topLevel)
    {
        var origin = visual.TranslatePoint(default, topLevel)
            ?? throw new InvalidOperationException("The visual is not part of the top level.");
        var rect = PixelRect.FromRect(new Rect(origin, visual.Bounds.Size), topLevel.RenderScaling);
        return rect.Intersect(new PixelRect(Size));
    }

    private void ForEach(PixelRect area, Action<Color> action)
    {
        for (var y = area.Y; y < area.Bottom; y++)
        {
            for (var x = area.X; x < area.Right; x++)
            {
                action(this[x, y]);
            }
        }
    }
}
