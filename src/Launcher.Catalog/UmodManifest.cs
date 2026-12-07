using Launcher.Core.Catalog;

namespace Launcher.Catalog;

public enum UmodInstallerType
{
    BepInExPlugin,
    FileOverlay
}

public enum FileOverlayRoot
{
    GameRoot,
    ManagedProfile
}

/// <summary>The declared adapter. <see cref="Root"/> is set only for <see cref="UmodInstallerType.FileOverlay"/>.</summary>
public sealed record UmodInstaller(UmodInstallerType Type, FileOverlayRoot? Root);

public sealed record UmodGameTarget(string GameId, VersionConstraint VersionConstraint);

public sealed record UmodRequirement(string Id, VersionConstraint VersionConstraint);

/// <summary>
/// The root that a <c>bepinex-plugin</c> file's destination is relative to (UMOD v2, ADR 0015).
/// Every v1 file and every v2 file without a <c>root</c> uses <see cref="Plugins"/>.
/// </summary>
public enum UmodFileRoot
{
    /// <summary><c>BepInEx\plugins</c>.</summary>
    Plugins,

    /// <summary>
    /// <c>BepInEx\patchers</c>, for BepInEx preloader patcher DLLs. The destination's first component
    /// is the manifest's mod ID and its last component ends in <c>.dll</c>.
    /// </summary>
    Patchers
}

/// <summary>
/// A declared payload file: <see cref="Source"/> is its archive entry name and
/// <see cref="Destination"/> is relative to the adapter's allowed root, which <see cref="Root"/> selects.
/// </summary>
public sealed record UmodFile(
    string Source,
    string Destination,
    long SizeBytes,
    string Sha256,
    UmodFileRoot Root = UmodFileRoot.Plugins);

/// <summary>
/// A validated UMOD v1 or v2 manifest. It is declarative data, never instructions to execute.
/// <see cref="RequiredGameIds"/> lists games that must be installed; it is empty when the manifest omits it.
/// </summary>
public sealed record UmodManifest(
    int SchemaVersion,
    string ModId,
    SemanticVersion Version,
    UmodInstaller Installer,
    IReadOnlyList<UmodGameTarget> Games,
    IReadOnlyList<ModDependency> Dependencies,
    IReadOnlyList<UmodRequirement> Requirements,
    IReadOnlyList<UmodFile> Files,
    IReadOnlyList<string>? RequiredGameIds = null)
{
    public IReadOnlyList<string> RequiredGameIds { get; } = RequiredGameIds ?? [];
}
