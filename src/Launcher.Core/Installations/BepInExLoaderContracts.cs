namespace Launcher.Core.Installations;

public enum BepInExLoaderState
{
    UnsupportedGame,
    Unavailable,
    NotInstalled,
    InstalledExternally,
    InstalledByCryostation,
    InstalledByCryostationIncompatible,
    Modified,
    Incompatible,
    RecoveryRequired
}

public sealed record BepInExLoaderStatus(BepInExLoaderState State, string? Version = null);

public sealed record BepInExLoaderOwnedFile(
    string Path,
    string Sha256,
    long SizeBytes,
    string ObjectId,
    BepInExLoaderOriginalFileBackup? OriginalBackup = null);

public sealed record BepInExLoaderOriginalFileBackup(
    long TransactionId,
    string WorkspaceName,
    string Sha256,
    long SizeBytes,
    string ObjectId);

public sealed record BepInExLoaderInstallation(
    string Version,
    string PackageSha256,
    IReadOnlyList<BepInExLoaderOwnedFile> Files);

/// <summary>Separate loader ownership records in the shared installation database.</summary>
public interface IBepInExLoaderStore
{
    const string TransactionOwnerId = "@cryostation:bepinex-loader";

    BepInExLoaderInstallation? LoadLoaderInstallation(string targetId);

    /// <summary>Atomically records or removes loader ownership and commits its journal entry.</summary>
    void CommitLoader(long transactionId, BepInExLoaderInstallation? installation);
}

public interface IBepInExLoaderService
{
    event EventHandler? StateChanged;

    bool SupportsGame(string gameId);

    Task<BepInExLoaderStatus> GetStatusAsync(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken);

    Task<InstallationResult> InstallAsync(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken);

    Task<InstallationResult> UninstallAsync(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken);
}
