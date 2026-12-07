using Avalonia;

namespace Launcher.App.Controls;

/// <summary>
/// Computes which part of a source image fills a target area without distortion
/// (uniform-to-fill), keeping a chosen focal point as close to the center as the image allows.
/// </summary>
public static class ArtworkCrop
{
    /// <param name="source">Size of the full source image.</param>
    /// <param name="target">Size of the area to fill.</param>
    /// <param name="focalPoint">Point of interest in normalized image coordinates (0..1).</param>
    /// <returns>The source rectangle to draw, or an empty rectangle when either size is unusable.</returns>
    public static Rect ComputeSourceRect(Size source, Size target, Point focalPoint)
    {
        if (!IsUsable(source) || !IsUsable(target))
        {
            return default;
        }

        var scale = Math.Max(target.Width / source.Width, target.Height / source.Height);
        var width = Math.Min(source.Width, target.Width / scale);
        var height = Math.Min(source.Height, target.Height / scale);
        var x = Math.Clamp((Normalize(focalPoint.X) * source.Width) - (width / 2), 0, source.Width - width);
        var y = Math.Clamp((Normalize(focalPoint.Y) * source.Height) - (height / 2), 0, source.Height - height);
        return new Rect(x, y, width, height);
    }

    private static bool IsUsable(Size size)
    {
        return double.IsFinite(size.Width) && double.IsFinite(size.Height) && size.Width > 0 && size.Height > 0;
    }

    private static double Normalize(double value)
    {
        return double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.5;
    }
}
