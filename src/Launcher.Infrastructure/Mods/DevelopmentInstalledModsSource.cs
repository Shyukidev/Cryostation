using System.Security;
using Launcher.Catalog;
using Launcher.Core.Mods;

namespace Launcher.Infrastructure.Mods;

/// <summary>
/// The outcome of loading a development installed-state file. <see cref="Problem"/> never
/// contains a path, because the caller logs it; the source is empty when a problem exists.
/// </summary>
public sealed record DevelopmentInstalledModsLoadResult(IInstalledModsSource Source, string? Problem);

/// <summary>
/// A development-only, read-only preview of installed mods, loaded once from the file that
/// <c>--dev-installed-state</c> names. It exists so that the update and installed-mod views can be
/// reviewed without ownership records. It never grants installation authority, disables
/// game-changing UI actions, and its snapshot is always marked as a development preview.
/// </summary>
public sealed class DevelopmentInstalledModsSource : IInstalledModsSource
{
    private readonly InstalledModsSnapshot _snapshot;

    public DevelopmentInstalledModsSource(IEnumerable<InstalledModInfo> mods)
    {
        ArgumentNullException.ThrowIfNull(mods);
        _snapshot = new InstalledModsSnapshot([.. mods], IsDevelopmentPreview: true);
    }

    public InstalledModsSnapshot GetSnapshot() => _snapshot;

    /// <summary>
    /// Reads a bounded, regular file. An invalid, unreadable, oversized, or linked file yields a
    /// problem and an empty production-style source instead of partial data.
    /// </summary>
    public static DevelopmentInstalledModsLoadResult Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return Failed("The installed-state file does not exist or is not a regular file.");
            }

            byte[] bytes;
            using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > InstalledStateLimits.MaxDocumentBytes)
                {
                    return Failed("The installed-state file exceeds its size limit.");
                }

                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }

            return new DevelopmentInstalledModsLoadResult(
                new DevelopmentInstalledModsSource(InstalledStateDocumentReader.Read(bytes)),
                null);
        }
        catch (DocumentValidationException exception)
        {
            return Failed($"The installed-state file is invalid: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or NotSupportedException or SecurityException or ArgumentException)
        {
            return Failed("The installed-state file could not be read.");
        }
    }

    private static DevelopmentInstalledModsLoadResult Failed(string problem) =>
        new(new EmptyInstalledModsSource(), problem);
}
