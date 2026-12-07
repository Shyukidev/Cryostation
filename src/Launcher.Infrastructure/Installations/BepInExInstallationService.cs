using Launcher.Catalog;
using Launcher.Core;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Installers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Installations;

public sealed class BepInExInstallationService(
    Func<IInstallationStore> storeFactory,
    IInstallationFileSystem fileSystem,
    IInstallationWorkspaceProvider workspaceProvider,
    IGameInstallationService gameInstallations,
    IRequiredGameDetector requiredGames,
    ICatalogService catalogService,
    IDownloadQueue downloadQueue,
    UmodPackageInspector packageInspector,
    ModEligibilityEvaluator eligibilityEvaluator,
    SqliteInstalledModsSource installedMods,
    ILogger<BepInExInstallationService> logger) : IModInstallationService
{
    private static readonly HashSet<string> SupportedGameIds = new(StringComparer.Ordinal)
    {
        "inscryption",
        "skul"
    };

    public event EventHandler? InstalledStateChanged;

    public bool SupportsGame(string gameId) =>
        !string.IsNullOrWhiteSpace(gameId) && SupportedGameIds.Contains(gameId);

    public async Task<InstallationResult> InstallAsync(
        ModInstallCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        InstallationResult result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prepared = await PrepareInstallAsync(command, treatModAsAbsent: false, cancellationToken);
            if (prepared.Refusal is { } refusal)
            {
                return refusal;
            }

            if (Unacknowledged(command.AcknowledgedPackageSha256, command.AcknowledgedPreloaderPatchers, prepared.PackageSha256, prepared.PatcherFiles) is { } unacknowledged)
            {
                return unacknowledged;
            }

            var workspace = workspaceProvider.GetWorkspaceDirectory(prepared.Target!.RootPath);
            var installer = new BepInExInstaller(fileSystem, storeFactory(), workspace, requiredGames: requiredGames);
            result = await Task.Run(() => installer.Install(prepared.Request!, cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (TryDescribeFailure(exception, cancellationToken, packageWasRead: true) is { } failure)
        {
            return failure;
        }

        NotifyInstalledStateChanged(result);
        return result;
    }

    /// <summary>
    /// Everything <see cref="InstallAsync"/> checks before the installer changes anything, with
    /// the mod itself treated as not installed, and nothing else: no workspace is requested (the
    /// provider would create it), no transaction is created, nothing is written. A profile switch
    /// calls it before its first step; a repair no longer does (ADR 0013 phase 2: it checks the
    /// whole batch with <see cref="CheckBatchAsync"/>).
    /// </summary>
    public async Task<InstallationResult> CheckInstallAsync(
        ModInstallCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prepared = await PrepareInstallAsync(command, treatModAsAbsent: true, cancellationToken);
            if (prepared.Refusal is { } refusal)
            {
                return refusal;
            }

            // The check needs no workspace and creates none.
            var installer = new BepInExInstallationChecker(fileSystem, storeFactory(), requiredGames);
            var check = await Task.Run(() => installer.CheckInstall(prepared.Request!, cancellationToken), cancellationToken);
            // Only a check that passed names the package it read: the confirmation binds to it.
            return check.Succeeded ? check with { CheckedPackageSha256 = prepared.PackageSha256 } : check;
        }
        catch (Exception exception) when (TryDescribeFailure(exception, cancellationToken, packageWasRead: true) is { } failure)
        {
            return failure;
        }
    }

    public async Task<InstallationResult> UninstallAsync(
        ModUninstallCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        InstallationResult result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ValidateTarget(command.GameId, command.GameRootPath);
            var workspace = workspaceProvider.GetWorkspaceDirectory(target.RootPath);
            var installer = new BepInExInstaller(fileSystem, storeFactory(), workspace);
            // Always the strict request: the repair's absent-file rule is reachable only through a batch.
            var request = new ModUninstallationRequest(command.GameId, target.RootPath, command.ModId)
            {
                ExpectedInstalled = command.ExpectedInstalled
            };
            result = await Task.Run(() => installer.Uninstall(request, cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (TryDescribeFailure(exception, cancellationToken, packageWasRead: false) is { } failure)
        {
            return failure;
        }

        NotifyInstalledStateChanged(result);
        return result;
    }

    /// <summary>
    /// Several changes of one game's mods as one journaled transaction under one target lock
    /// (ADR 0013): every installing entry is prepared with one catalog result, its completed
    /// download and its manifest, eligibility is judged against the batch's resulting set of mods,
    /// and the installer is called once.
    /// </summary>
    public async Task<InstallationResult> ApplyBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        InstallationResult result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prepared = await PrepareBatchAsync(command, bindToAcknowledgement: true, cancellationToken);
            if (prepared.Refusal is { } refusal)
            {
                return refusal;
            }

            var workspace = workspaceProvider.GetWorkspaceDirectory(prepared.Request!.GameRootPath);
            var installer = new BepInExInstaller(fileSystem, storeFactory(), workspace, requiredGames: requiredGames);
            // The token reaches the installer, which honours it only until every file is staged (O8).
            result = await Task.Run(() => installer.ApplyBatch(prepared.Request, cancellationToken), CancellationToken.None);
        }
        catch (Exception exception) when (TryDescribeFailure(exception, cancellationToken, packageWasRead: true) is { } failure)
        {
            return failure;
        }

        NotifyInstalledStateChanged(result);
        return result;
    }

    /// <summary>
    /// Everything <see cref="ApplyBatchAsync"/> checks before the installer changes anything, and
    /// nothing else: no workspace is requested (the provider would create it), no transaction is
    /// created, an interrupted operation is reported and not recovered.
    /// </summary>
    public async Task<InstallationResult> CheckBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prepared = await PrepareBatchAsync(command, bindToAcknowledgement: false, cancellationToken);
            if (prepared.Refusal is { } refusal)
            {
                return refusal;
            }

            // The check needs no workspace and creates none.
            var installer = new BepInExInstallationChecker(fileSystem, storeFactory(), requiredGames);
            var check = await Task.Run(() => installer.CheckBatch(prepared.Request!, cancellationToken), cancellationToken);
            // Only a check that passed names the packages it read: the confirmation binds to them (q84).
            return check.Succeeded
                ? check with
                {
                    CheckedPackages = prepared.Checked,
                    PreloaderPatcherFiles = prepared.Checked.Sum(package => package.PreloaderPatcherFiles)
                }
                : check;
        }
        catch (Exception exception) when (TryDescribeFailure(exception, cancellationToken, packageWasRead: true) is { } failure)
        {
            return failure;
        }
    }

    /// <summary>
    /// Read-only (ADR 0013, O7): whether an unfinished transaction is recorded for the registered
    /// folder of the game. No workspace is requested, nothing is recovered or written.
    /// </summary>
    public async Task<InstallationRecoveryState> CheckRecoveryAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ValidateTarget(gameId, gameRootPath);
            var installer = new BepInExInstallationChecker(fileSystem, storeFactory());
            var result = await Task.Run(() => installer.CheckRecovery(gameId, target.RootPath), cancellationToken);
            return result.Outcome switch
            {
                InstallationOutcome.Succeeded => InstallationRecoveryState.NothingRecorded,
                InstallationOutcome.RecoveryRequired => InstallationRecoveryState.InterruptedChangeRecorded,
                InstallationOutcome.Busy => InstallationRecoveryState.Busy,
                InstallationOutcome.Rejected
                    or InstallationOutcome.Conflict
                    or InstallationOutcome.Cancelled
                    or InstallationOutcome.RolledBack
                    or InstallationOutcome.PlanChanged => InstallationRecoveryState.Unavailable,
                _ => throw new InvalidOperationException("Unknown installation outcome.")
            };
        }
        catch (Exception exception) when (TryDescribeFailure(exception, cancellationToken, packageWasRead: false) is not null)
        {
            return InstallationRecoveryState.Unavailable;
        }
    }

    /// <summary>
    /// "Recover now" (ADR 0013, O7): the installer's existing recovery of every unfinished
    /// transaction of the registered folder, the same recovery the next install, uninstall or
    /// batch runs first. Nothing else is changed.
    /// </summary>
    public async Task<InstallationResult> RecoverAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
    {
        InstallationResult result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ValidateTarget(gameId, gameRootPath);
            var workspace = workspaceProvider.GetWorkspaceDirectory(target.RootPath);
            var installer = new BepInExInstaller(fileSystem, storeFactory(), workspace);
            // Once started, the recovery runs to its end: every step of it is journaled and idempotent.
            result = await Task.Run(() => installer.Recover(gameId, target.RootPath), CancellationToken.None);
        }
        catch (Exception exception) when (TryDescribeFailure(exception, cancellationToken, packageWasRead: false) is { } failure)
        {
            return failure;
        }

        // A completed transaction changed the records; a rolled-back one may have changed files.
        NotifyInstalledStateChanged(result);
        return result;
    }

    /// <summary>
    /// The checks of a batch before the installer is called (ADR 0013 section 8): the registered
    /// folder; for installing entries one current signed catalog result for the whole batch, the
    /// release listed for the game (for a repair with exactly the confirmed package SHA-256), the
    /// completed download of exactly that release and its manifest; readable records; and each
    /// installing entry's eligibility over the batch's resulting set of mods and the union of the
    /// catalog's and the manifest's required games. A batch that only removes needs no catalog.
    /// Each package is hashed first and its manifest read through the same handle, so nothing is
    /// decided from bytes that differ from the signed release (q84, L-a).
    /// </summary>
    /// <param name="bindToAcknowledgement">
    /// True for <see cref="ApplyBatchAsync"/>: every Install and Change entry must acknowledge the
    /// hash of the package it applies and, when that package has <c>patchers</c> files, the
    /// preloader patcher notice, as <see cref="InstallAsync"/> requires (q84). A repair entry stays
    /// pinned to the installed release's hash and needs no acknowledgement. False for the check,
    /// which reports the hashes instead.
    /// </param>
    private async Task<PreparedBatch> PrepareBatchAsync(
        ModBatchCommand command,
        bool bindToAcknowledgement,
        CancellationToken cancellationToken)
    {
        if (command.Entries is null || command.Entries.Count == 0 || command.Entries.Any(entry => entry is null))
        {
            return PreparedBatch.Refused("A batch needs at least one change.");
        }

        var target = ValidateTarget(command.GameId, command.GameRootPath);
        var installing = command.Entries.Where(entry => entry.Role != ModBatchEntryRole.Remove).ToList();
        CatalogSnapshot? catalog = null;
        if (installing.Count > 0)
        {
            // One catalog result for the whole batch.
            var catalogResult = await catalogService.LoadAsync(refresh: false, cancellationToken);
            if (!catalogResult.Trust.GrantsInstallAuthority() || catalogResult.Snapshot is not { } snapshot)
            {
                return PreparedBatch.Refused("A current signed catalog is required before installing a mod.");
            }

            catalog = snapshot;
        }

        var installedSnapshot = installedMods.GetSnapshot();
        if (!installedSnapshot.IsAvailable || installedSnapshot.IsDevelopmentPreview)
        {
            return PreparedBatch.Refused("Installation records are unavailable; no game files were changed.");
        }

        // The mods of the game after the batch: every mod the batch does not touch, and every
        // installing entry at its new release.
        var resulting = installedSnapshot.ForGame(command.GameId)
            .Where(installed => command.Entries.All(entry => !string.Equals(entry.ModId, installed.ModId, StringComparison.Ordinal)))
            .ToList();
        foreach (var entry in installing)
        {
            if (!SemanticVersion.TryParse(entry.Version, out var version))
            {
                return PreparedBatch.Refused("This release is not listed for the selected game in the signed catalog.");
            }

            resulting.Add(new InstalledModInfo(command.GameId, entry.ModId, version));
        }

        var downloads = downloadQueue.GetItems();
        var entries = new List<ModBatchRequestEntry>();
        var checkedPackages = new List<InstallationCheckedPackage>();
        foreach (var entry in command.Entries)
        {
            if (entry.Role == ModBatchEntryRole.Remove)
            {
                entries.Add(ModBatchRequestEntry.Remove(entry.ModId, entry.ExpectedVersion ?? string.Empty, entry.ExpectedPackageSha256 ?? string.Empty));
                continue;
            }

            var mod = catalog!.Mods.FirstOrDefault(candidate => candidate.Id == entry.ModId);
            var release = mod?.Releases.FirstOrDefault(candidate => candidate.Version.ToString() == entry.Version);
            if (mod is null || release is null || !mod.SupportedGameIds.Contains(command.GameId, StringComparer.Ordinal))
            {
                return PreparedBatch.Refused("This release is not listed for the selected game in the signed catalog.");
            }

            if (entry.Role == ModBatchEntryRole.Repair
                && !string.Equals(release.PackageSha256, entry.ExpectedPackageSha256, StringComparison.Ordinal))
            {
                // The same version number with other bytes is not the release that was installed.
                return PreparedBatch.Refused("The signed catalog lists another package for the installed release; nothing was changed.");
            }

            var download = downloads.FirstOrDefault(item => item.Id == entry.DownloadId);
            if (download is not { State: DownloadState.Completed, PackagePath: { } packagePath }
                || download.Request != PackageDownloadRequest.FromRelease(mod.Id, release))
            {
                return PreparedBatch.Refused("Download and verify this signed release before installing it.");
            }

            // Hashed and inspected through one handle that shares only reading, as for a single
            // installation: the manifest read here belongs to exactly the bytes whose hash is
            // compared with the signed release and with the confirmation.
            UmodManifest manifest;
            string packageSha256;
            using (var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                packageSha256 = Convert.ToHexStringLower(
                    await System.Security.Cryptography.SHA256.HashDataAsync(package, cancellationToken));
                if (!string.Equals(packageSha256, release.PackageSha256, StringComparison.Ordinal))
                {
                    return PreparedBatch.Refused("The downloaded package does not match the signed release; no game files were changed.");
                }

                package.Position = 0;
                manifest = packageInspector.Inspect(package, mod.Id, release.Version.ToString(), cancellationToken);
            }

            var others = resulting
                .Where(installed => !string.Equals(installed.ModId, entry.ModId, StringComparison.Ordinal))
                .ToList();
            if (eligibilityEvaluator.Evaluate(catalog, mod, release, command.GameId, others, manifest.RequiredGameIds).IsBlocked)
            {
                return PreparedBatch.Refused("This release is not eligible for installation on the selected game.");
            }

            var patcherFiles = manifest.Files.Count(file => file.Root == UmodFileRoot.Patchers);
            if (bindToAcknowledgement
                && entry.Role is ModBatchEntryRole.Install or ModBatchEntryRole.Change
                && Unacknowledged(entry.AcknowledgedPackageSha256, entry.AcknowledgedPreloaderPatchers, packageSha256, patcherFiles) is { } unacknowledged)
            {
                return new PreparedBatch(null, unacknowledged);
            }

            checkedPackages.Add(new InstallationCheckedPackage(mod.Id, packageSha256, patcherFiles));

            var releaseVersion = release.Version.ToString();
            entries.Add(entry.Role switch
            {
                ModBatchEntryRole.Install => ModBatchRequestEntry.Install(
                    mod.Id, releaseVersion, packagePath, release.PackageSha256, release.PackageSizeBytes, release.RequiredGameIds),
                ModBatchEntryRole.Change => ModBatchRequestEntry.Change(
                    mod.Id,
                    entry.ExpectedVersion ?? string.Empty,
                    entry.ExpectedPackageSha256 ?? string.Empty,
                    releaseVersion,
                    packagePath,
                    release.PackageSha256,
                    release.PackageSizeBytes,
                    release.RequiredGameIds),
                // Only a repair entry, which only the repair service creates, asks for the absent-file rule.
                ModBatchEntryRole.Repair => ModBatchRequestEntry.ForRepair(
                    mod.Id, releaseVersion, packagePath, release.PackageSha256, release.PackageSizeBytes, release.RequiredGameIds),
                _ => throw new RequestRejectedException("A batch entry has an unknown role.")
            });
        }

        target = ValidateTarget(command.GameId, target.RootPath);
        return new PreparedBatch(new ModBatchRequest(command.GameId, target.RootPath, entries), null)
        {
            Checked = checkedPackages
        };
    }

    /// <summary>
    /// The checks an installation makes before the installer is called: the registered folder,
    /// a current signed catalog that lists the release for the game, the completed download of
    /// exactly that release, the package's manifest, readable records and eligibility over the
    /// union of the catalog's and the manifest's required games.
    /// </summary>
    /// <param name="treatModAsAbsent">
    /// True for <see cref="CheckInstallAsync"/>, the advance check a profile switch makes before
    /// its first step: eligibility is judged without the mod itself among the installed mods, as
    /// it will be once the switch has removed the installed release. A repair no longer comes here;
    /// its batch is prepared by <see cref="PrepareBatchAsync"/>.
    /// </param>
    private async Task<PreparedInstall> PrepareInstallAsync(
        ModInstallCommand command,
        bool treatModAsAbsent,
        CancellationToken cancellationToken)
    {
        var target = ValidateTarget(command.GameId, command.GameRootPath);
        var catalogResult = await catalogService.LoadAsync(refresh: false, cancellationToken);
        if (!catalogResult.Trust.GrantsInstallAuthority() || catalogResult.Snapshot is not { } catalog)
        {
            return PreparedInstall.Refused("A current signed catalog is required before installing a mod.");
        }

        var mod = catalog.Mods.FirstOrDefault(candidate => candidate.Id == command.ModId);
        var release = mod?.Releases.FirstOrDefault(candidate => candidate.Version.ToString() == command.Version);
        if (mod is null || release is null || !mod.SupportedGameIds.Contains(command.GameId, StringComparer.Ordinal))
        {
            return PreparedInstall.Refused("This release is not listed for the selected game in the signed catalog.");
        }

        var download = downloadQueue.GetItems().FirstOrDefault(item => item.Id == command.DownloadId);
        var expectedDownload = PackageDownloadRequest.FromRelease(mod.Id, release);
        if (download is not { State: DownloadState.Completed, PackagePath: { } packagePath }
            || download.Request != expectedDownload)
        {
            return PreparedInstall.Refused("Download and verify this signed release before installing it.");
        }

        // Hashed and inspected through one handle that shares only reading, so the manifest read
        // here belongs to exactly the bytes whose hash is compared with the signed release and with
        // the confirmation. The installer verifies the bytes it applies against the same hash.
        UmodManifest manifest;
        string packageSha256;
        using (var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            packageSha256 = Convert.ToHexStringLower(
                await System.Security.Cryptography.SHA256.HashDataAsync(package, cancellationToken));
            if (!string.Equals(packageSha256, release.PackageSha256, StringComparison.Ordinal))
            {
                return PreparedInstall.Refused("The downloaded package does not match the signed release; no game files were changed.");
            }

            package.Position = 0;
            manifest = packageInspector.Inspect(package, mod.Id, release.Version.ToString(), cancellationToken);
        }

        // Like the batch path: development preview data (--dev-installed-state) is not the ownership
        // store and never decides an installation (security review 2026-12-07, I2).
        var installedSnapshot = installedMods.GetSnapshot();
        if (!installedSnapshot.IsAvailable || installedSnapshot.IsDevelopmentPreview)
        {
            return PreparedInstall.Refused("Installation records are unavailable; no game files were changed.");
        }

        var installedForGame = installedSnapshot.ForGame(command.GameId);
        if (treatModAsAbsent)
        {
            installedForGame = installedForGame
                .Where(installed => !string.Equals(installed.ModId, command.ModId, StringComparison.Ordinal))
                .ToList();
        }

        var eligibility = eligibilityEvaluator.Evaluate(
            catalog,
            mod,
            release,
            command.GameId,
            installedForGame,
            manifest.RequiredGameIds);
        if (eligibility.IsBlocked)
        {
            return PreparedInstall.Refused("This release is not eligible for installation on the selected game.");
        }

        target = ValidateTarget(command.GameId, target.RootPath);
        var request = new ModInstallationRequest(
            command.GameId,
            target.RootPath,
            packagePath,
            mod.Id,
            release.Version.ToString(),
            release.PackageSha256,
            release.PackageSizeBytes,
            release.RequiredGameIds)
        {
            RequireNotInstalled = command.RequireNotInstalled,
            ExpectedInstalled = command.ExpectedInstalled
        };
        return new PreparedInstall(
            target,
            request,
            null,
            packageSha256,
            manifest.Files.Count(file => file.Root == UmodFileRoot.Patchers));
    }

    /// <summary>
    /// The refusal of an installation that is not bound to what the user confirmed (q78, info item
    /// a; for a batch's Install and Change entries q84): the package must be the one the advance
    /// check read, and a package with preloader patcher files needs a confirmation that showed the
    /// preloader patcher notice. Null when both hold. The messages are fixed and name no path.
    /// </summary>
    private static InstallationResult? Unacknowledged(
        string? acknowledgedPackageSha256,
        bool acknowledgedPreloaderPatchers,
        string? packageSha256,
        int patcherFiles)
    {
        if (acknowledgedPackageSha256 is not { } acknowledged
            || packageSha256 is null
            || !string.Equals(acknowledged, packageSha256, StringComparison.Ordinal))
        {
            return Rejected("The package is not the one that was checked and confirmed, so nothing was changed. Check the installation again.");
        }

        if (patcherFiles > 0 && !acknowledgedPreloaderPatchers)
        {
            return Rejected("This package includes a preloader patcher that was not confirmed, so nothing was changed. Check the installation again.");
        }

        return null;
    }

    /// <summary>
    /// Raised after the operation's own result is final and outside its error handling, so a
    /// failing listener can neither turn a completed change into a refusal nor reach the caller.
    /// </summary>
    private void NotifyInstalledStateChanged(InstallationResult result)
    {
        if (!result.Succeeded)
        {
            return;
        }

        try
        {
            InstalledStateChanged?.Invoke(this, EventArgs.Empty);
        }
#pragma warning disable CA1031 // The change is done; a listener's failure is logged by type and does not alter the result.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.LogError("An installed-state listener failed with {ExceptionType}", exception.GetType().FullName);
        }
    }

    /// <summary>The result for a failure the operations report instead of throwing; null for anything else.</summary>
    private InstallationResult? TryDescribeFailure(Exception exception, CancellationToken cancellationToken, bool packageWasRead)
    {
        switch (exception)
        {
            case OperationCanceledException when cancellationToken.IsCancellationRequested:
                return new InstallationResult(InstallationOutcome.Cancelled, "The operation was cancelled before it changed the game.");
            case InstallationStoreMissingException:
                return Rejected("Installation records are missing; refusing to change the game.");
            case RequestRejectedException rejected:
                return Rejected(rejected.Message);
            case PackageValidationException when packageWasRead:
                return Rejected("The downloaded package failed validation; no game files were changed.");
            default:
                if (!IsStorageOrPathFailure(exception))
                {
                    return null;
                }

                LogFailure(exception);
                return Rejected(InstallationWorkspaceMessages.DescribeForeignOwner(exception)
                ?? "The installation location or records could not be accessed safely; no game files were changed.");
        }
    }

    private GameInstallation ValidateTarget(string gameId, string gameRootPath)
    {
        if (!SupportedGameIds.Contains(gameId))
        {
            throw new RequestRejectedException("This installer does not support the selected game.");
        }

        var target = gameInstallations.GetSnapshot().Installations.FirstOrDefault(
            installation => installation.GameId == gameId && installation.IsAvailable);
        if (target is null)
        {
            throw new RequestRejectedException("The selected game installation is not available.");
        }

        using var suppliedRoot = fileSystem.OpenRoot(gameRootPath);
        using var registeredRoot = fileSystem.OpenRoot(target.RootPath);
        if (suppliedRoot.Id != registeredRoot.Id)
        {
            throw new RequestRejectedException("The selected game installation changed; nothing was changed.");
        }

        return target;
    }

    private void LogFailure(Exception exception) =>
        logger.LogError("Mod installation operation failed with {ExceptionType}", exception.GetType().FullName);

    private static bool IsStorageOrPathFailure(Exception exception) =>
        exception is InstallationFileSystemException or SqliteException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or InvalidOperationException;

    private static InstallationResult Rejected(string message) =>
        new(InstallationOutcome.Rejected, message);

    private sealed class RequestRejectedException(string message) : Exception(message)
    {
    }

    /// <summary>A checked batch: the installer request and the packages it read, or the refusal.</summary>
    private sealed record PreparedBatch(ModBatchRequest? Request, InstallationResult? Refusal)
    {
        public IReadOnlyList<InstallationCheckedPackage> Checked { get; init; } = [];

        public static PreparedBatch Refused(string message) => new(null, Rejected(message));
    }

    /// <summary>A checked installation: the folder and the installer request, or the refusal.</summary>
    private sealed record PreparedInstall(
        GameInstallation? Target,
        ModInstallationRequest? Request,
        InstallationResult? Refusal,
        string? PackageSha256 = null,
        int PatcherFiles = 0)
    {
        public static PreparedInstall Refused(string message) => new(null, null, Rejected(message));
    }
}
