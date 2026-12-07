using System.Globalization;

namespace Launcher.Infrastructure.Logging;

/// <summary>
/// Describes an exception without its message: file-system messages contain full paths,
/// which include the user's profile name and must not be logged.
/// </summary>
internal static class ExceptionSummary
{
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return string.Create(CultureInfo.InvariantCulture, $"{exception.GetType().Name} (0x{exception.HResult:X8})");
    }
}
