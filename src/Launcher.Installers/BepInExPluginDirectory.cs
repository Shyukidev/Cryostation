using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;

namespace Launcher.Installers;

/// <summary>A precondition failed before any change; the message contains no local paths.</summary>
internal sealed class InstallationRejectedException(string message) : Exception(message);

/// <summary>
/// The held <c>BepInEx</c> and <c>BepInEx\plugins</c> handles of a Windows BepInEx 5 Unity
/// Mono game. Every component is opened relative to its parent without following links.
/// <c>BepInEx\plugins</c> must exist; <c>BepInEx\patchers</c> may be missing and is opened (or
/// created) through the held <see cref="BepInEx"/> handle by the plan that needs it (ADR 0015).
/// </summary>
internal sealed class BepInExPluginDirectory : IDisposable
{
    public const string RequirementId = "bepinex";

    private const long MaxLoaderBytes = 16L * 1024 * 1024;
    private static readonly string[] SupportedGames = ["inscryption", "skul"];
    private static readonly string[] BepInEx6Markers = ["BepInEx.Core.dll", "BepInEx.Unity.Mono.dll", "BepInEx.Unity.IL2CPP.dll"];

    /// <summary>
    /// ADR 0015, section 7 (O3): the oldest BepInEx 5 whose preloader patcher scan and resolver were
    /// read in source; a package with a <c>patchers</c> file needs at least this version.
    /// </summary>
    public static readonly SemanticVersion MinimumPatcherLoaderVersion = SemanticVersion.Parse("5.4.21");

    private BepInExPluginDirectory(ISecureDirectory bepInEx, ISecureDirectory plugins, SemanticVersion? loaderVersion)
    {
        BepInEx = bepInEx;
        Plugins = plugins;
        LoaderVersion = loaderVersion;
    }

    /// <summary>The held <c>BepInEx</c> folder, the root of every mod path (ADR 0015, section 5).</summary>
    public ISecureDirectory BepInEx { get; }

    public ISecureDirectory Plugins { get; }

    /// <summary>The detected BepInEx 5 version; <see langword="null"/> when the loader was not verified.</summary>
    public SemanticVersion? LoaderVersion { get; }

    public static void RequireSupportedGame(string gameId)
    {
        if (!SupportedGames.Contains(gameId, StringComparer.Ordinal))
        {
            throw new InstallationRejectedException("This game is not supported by the BepInEx 5 plugin installer.");
        }
    }

    internal static void RequireUnityMonoGame(ISecureDirectory root)
    {
        var player = root.Inspect("UnityPlayer.dll");
        var mono = root.Inspect("MonoBleedingEdge");
        if (player is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false }
            || mono is not { Kind: FileSystemEntryKind.Directory, IsReparsePoint: false })
        {
            throw new InstallationRejectedException("The game directory is not a Windows Unity Mono game.");
        }

        if (root.Inspect("GameAssembly.dll") is not null)
        {
            throw new InstallationRejectedException("IL2CPP games are not supported by the BepInEx 5 plugin installer.");
        }
    }

    internal static SemanticVersion? DetectLoaderVersion(ISecureDirectory root)
    {
        var entry = root.Inspect("BepInEx");
        if (entry is null)
        {
            return null;
        }

        if (entry is not { Kind: FileSystemEntryKind.Directory, IsReparsePoint: false })
        {
            throw new InstallationRejectedException("The BepInEx location is not a safe directory.");
        }

        using var bepInEx = root.OpenDirectory("BepInEx");
        var coreEntry = bepInEx.Inspect("core");
        if (coreEntry is null)
        {
            return null;
        }

        if (coreEntry is not { Kind: FileSystemEntryKind.Directory, IsReparsePoint: false })
        {
            throw new InstallationRejectedException("The BepInEx core location is not a safe directory.");
        }

        using var core = bepInEx.OpenDirectory("core");
        if (BepInEx6Markers.Any(marker => core.Inspect(marker) is not null))
        {
            throw new InstallationRejectedException("BepInEx 6 is not supported; the installer requires BepInEx 5.");
        }

        if (core.Inspect("BepInEx.dll") is null)
        {
            return null;
        }

        return ReadLoaderVersion(bepInEx);
    }

    /// <summary>
    /// Opens the plugin directory. With <paramref name="verifyLoader"/>, also requires a Unity
    /// Mono game and a BepInEx 5 loader, which installation needs but uninstallation does not.
    /// </summary>
    public static BepInExPluginDirectory Open(ISecureDirectory root, bool verifyLoader)
    {
        SemanticVersion? loaderVersion = null;
        if (verifyLoader)
        {
            RequireUnityMonoGame(root);
        }

        var bepInEx = OpenRequiredDirectory(root, "BepInEx", "BepInEx is not installed in this game directory.");
        try
        {
            if (verifyLoader)
            {
                loaderVersion = ReadLoaderVersion(bepInEx);
            }

            var plugins = OpenRequiredDirectory(bepInEx, "plugins", "The BepInEx plugins directory does not exist.");
            return new BepInExPluginDirectory(bepInEx, plugins, loaderVersion);
        }
        catch
        {
            bepInEx.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Plugins.Dispose();
        BepInEx.Dispose();
    }

    private static SemanticVersion ReadLoaderVersion(ISecureDirectory bepInEx)
    {
        using var core = OpenRequiredDirectory(bepInEx, "core", "The BepInEx core directory does not exist.");
        if (BepInEx6Markers.Any(marker => core.Inspect(marker) is not null))
        {
            throw new InstallationRejectedException("BepInEx 6 is not supported; the installer requires BepInEx 5.");
        }

        byte[] image;
        try
        {
            using var loader = core.OpenFile("BepInEx.dll");
            var length = loader.Describe().Length;
            if (length is <= 0 or > MaxLoaderBytes)
            {
                throw new InstallationRejectedException("The BepInEx loader assembly is not valid.");
            }

            image = new byte[length];
            var read = 0;
            while (read < image.Length)
            {
                var count = loader.Read(image.AsSpan(read), read);
                if (count == 0)
                {
                    throw new InstallationRejectedException("The BepInEx loader assembly is not valid.");
                }

                read += count;
            }
        }
        catch (InstallationFileSystemException exception)
        {
            throw new InstallationRejectedException(exception.Kind switch
            {
                FileSystemErrorKind.NotFound => "The BepInEx loader assembly does not exist.",
                FileSystemErrorKind.ReparsePoint => "The BepInEx loader assembly is a link, which is not supported.",
                _ => "The BepInEx loader assembly could not be read."
            });
        }

        try
        {
            using var reader = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
            if (!reader.HasMetadata)
            {
                throw new InstallationRejectedException("The BepInEx loader is not a managed assembly.");
            }

            var metadata = reader.GetMetadataReader();
            if (!metadata.IsAssembly)
            {
                throw new InstallationRejectedException("The BepInEx loader is not a managed assembly.");
            }

            var definition = metadata.GetAssemblyDefinition();
            if (!string.Equals(metadata.GetString(definition.Name), "BepInEx", StringComparison.Ordinal))
            {
                throw new InstallationRejectedException("The BepInEx loader assembly has an unexpected name.");
            }

            var version = definition.Version;
            if (version.Major != 5)
            {
                throw new InstallationRejectedException("Only BepInEx 5 is supported.");
            }

            return SemanticVersion.Parse(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{version.Major}.{Math.Max(version.Minor, 0)}.{Math.Max(version.Build, 0)}"));
        }
        catch (BadImageFormatException)
        {
            throw new InstallationRejectedException("The BepInEx loader is not a valid assembly.");
        }
    }

    private static ISecureDirectory OpenRequiredDirectory(ISecureDirectory parent, string name, string missingMessage)
    {
        try
        {
            return parent.OpenDirectory(name);
        }
        catch (InstallationFileSystemException exception)
        {
            throw new InstallationRejectedException(exception.Kind switch
            {
                FileSystemErrorKind.NotFound => missingMessage,
                FileSystemErrorKind.ReparsePoint => $"The '{name}' directory is a link or junction, which is not supported.",
                FileSystemErrorKind.WrongKind => $"'{name}' is not a directory.",
                FileSystemErrorKind.InUse => $"The '{name}' directory is in use.",
                _ => $"The '{name}' directory could not be opened."
            });
        }
    }
}
