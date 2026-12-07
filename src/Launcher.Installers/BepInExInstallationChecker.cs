using Launcher.Core.Installations;
using Launcher.Core.Mods;

namespace Launcher.Installers;

/// <summary>
/// The read-only checks of <see cref="BepInExInstaller"/> for code that has no checked installation
/// workspace and must not create one: whether an installation, a batch of changes or a recovery can
/// proceed. Each opens no workspace, creates no transaction and changes nothing; the methods that
/// change a game folder are only on <see cref="BepInExInstaller"/>, which needs a
/// <see cref="VerifiedWorkspace"/>.
/// </summary>
public sealed class BepInExInstallationChecker
{
    private readonly BepInExInstaller _installer;

    public BepInExInstallationChecker(
        IInstallationFileSystem fileSystem,
        IInstallationStore store,
        IRequiredGameDetector? requiredGames = null,
        Func<string, long>? availableFreeSpace = null)
    {
        _installer = new BepInExInstaller(
            fileSystem,
            store,
            workspace: null,
            observer: null,
            requiredGames,
            availableFreeSpace,
            checksOnly: true);
    }

    /// <inheritdoc cref="BepInExInstaller.CheckInstall"/>
    public InstallationResult CheckInstall(ModInstallationRequest request, CancellationToken cancellationToken = default) =>
        _installer.CheckInstall(request, cancellationToken);

    /// <inheritdoc cref="BepInExInstaller.CheckBatch"/>
    public InstallationResult CheckBatch(ModBatchRequest request, CancellationToken cancellationToken = default) =>
        _installer.CheckBatch(request, cancellationToken);

    /// <inheritdoc cref="BepInExInstaller.CheckRecovery"/>
    public InstallationResult CheckRecovery(string gameId, string gameRootPath) =>
        _installer.CheckRecovery(gameId, gameRootPath);
}
