using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Launcher.App.Controls;

/// <summary>Maps a navigation page id to its icon geometry from the icon resource dictionary.</summary>
public sealed class NavigationIconConverter : IValueConverter
{
    public static NavigationIconConverter Instance { get; } = new();

    private static readonly Dictionary<string, string> IconKeys = new(StringComparer.Ordinal)
    {
        ["library"] = "Icon.Library",
        ["browse"] = "Icon.Browse",
        ["downloads"] = "Icon.Download",
        ["installed"] = "Icon.Installed",
        ["settings"] = "Icon.Settings"
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string id
            && IconKeys.TryGetValue(id, out var key)
            && Application.Current is { } application
            && application.TryGetResource(key, application.ActualThemeVariant, out var resource)
            && resource is Geometry geometry)
        {
            return geometry;
        }

        return null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
