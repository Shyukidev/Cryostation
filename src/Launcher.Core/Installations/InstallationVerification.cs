namespace Launcher.Core.Installations;

/// <summary>What a verification compared with the ownership records.</summary>
public enum VerifiedItemKind
{
    /// <summary>A file the launcher placed in the game folder.</summary>
    File,

    /// <summary>A folder the launcher created for a mod.</summary>
    CreatedFolder,

    /// <summary>An original game file the launcher keeps outside the game folder until uninstall.</summary>
    OriginalBackup
}

public enum VerifiedItemState
{
    /// <summary>The recorded object with the recorded size and SHA-256.</summary>
    Intact,

    /// <summary>A regular file is there, but it is another file or has other content.</summary>
    Modified,

    /// <summary>Nothing is at the recorded place.</summary>
    Missing,

    /// <summary>Something is there that the launcher does not read or compare: a link, another kind of entry, a file in use.</summary>
    Unexpected
}

/// <summary>Why an item is not intact. It never carries text from the file system.</summary>
public enum VerificationDetail
{
    None,

    /// <summary>The size or the SHA-256 differs from the record.</summary>
    ContentChanged,

    /// <summary>Another file or folder is at the recorded place (the file identity differs).</summary>
    Replaced,

    /// <summary>The file has more than one hard link.</summary>
    HardLinked,

    /// <summary>The entry, or a folder above it, is a link or junction.</summary>
    Link,

    /// <summary>A folder where a file is recorded, or a file where a folder is recorded.</summary>
    WrongKind,

    /// <summary>Another program holds the file open.</summary>
    InUse,

    /// <summary>The entry could not be read for another reason.</summary>
    Unreadable
}

/// <param name="Path">
/// Relative to the place the records use: the plugin folder for a mod, the game folder for the
/// loader. Never an absolute path. It is shown to the user and never written to the log.
/// </param>
/// <param name="Base">
/// For a mod: <see cref="InstallationPathBase.Plugins"/> for a path in the plugin folder,
/// <see cref="InstallationPathBase.BepInEx"/> for a preloader patcher path (<c>patchers/...</c>,
/// relative to the <c>BepInEx</c> folder, ADR 0015).
/// </param>
public sealed record VerificationFinding(
    VerifiedItemKind Item,
    string Path,
    VerifiedItemState State,
    VerificationDetail Detail,
    InstallationPathBase Base = InstallationPathBase.Plugins);

/// <summary>How many recorded items of one kind are in each state.</summary>
public sealed record VerificationCounts(int Intact, int Modified, int Missing, int Unexpected)
{
    public static VerificationCounts None { get; } = new(0, 0, 0, 0);

    public int Total => Intact + Modified + Missing + Unexpected;

    public int NotIntact => Modified + Missing + Unexpected;
}

public enum VerificationStatus
{
    /// <summary>Every recorded file and folder is the recorded object with the recorded content.</summary>
    Intact,

    /// <summary>At least one recorded item is modified, missing or in an unexpected state.</summary>
    Damaged,

    /// <summary>The records hold nothing to verify for this folder.</summary>
    NotInstalled,

    /// <summary>Another operation is using this game; nothing was compared.</summary>
    Busy,

    /// <summary>An interrupted operation is recorded for this game; nothing was compared.</summary>
    RecoveryPending,

    /// <summary>The game folder is not the registered folder or cannot be opened safely (a link, for example).</summary>
    TargetRejected,

    /// <summary>The records or the folder could not be read.</summary>
    Unavailable,

    Cancelled
}

/// <summary>
/// The result of comparing what the ownership records list with what is in the game folder.
/// Producing it never changes a file, a folder or a record.
/// </summary>
/// <param name="Version">The recorded version, when something is recorded.</param>
/// <param name="PackageSha256">The recorded package hash of a mod; null for the loader and when nothing is recorded.</param>
/// <param name="Findings">Every item that is not intact, ordered by path. Empty for an intact result.</param>
public sealed record InstallationVerificationReport(
    VerificationStatus Status,
    string? Version,
    string? PackageSha256,
    VerificationCounts Files,
    VerificationCounts Folders,
    VerificationCounts OriginalBackups,
    IReadOnlyList<VerificationFinding> Findings)
{
    /// <summary>True when files and folders were compared, whatever the comparison found.</summary>
    public bool WasCompared => Status is VerificationStatus.Intact or VerificationStatus.Damaged;

    public int NotIntactCount => Files.NotIntact + Folders.NotIntact + OriginalBackups.NotIntact;

    public static InstallationVerificationReport WithoutComparison(VerificationStatus status) =>
        new(status, null, null, VerificationCounts.None, VerificationCounts.None, VerificationCounts.None, []);
}

public sealed record ModVerificationCommand(string GameId, string GameRootPath, string ModId);

/// <summary>
/// Read-only comparison of one installed mod, or of the Cryostation-managed loader, with the
/// ownership records. It never writes, moves or deletes anything in a game folder, never
/// recovers an interrupted operation and never contacts the network.
/// </summary>
public interface IInstallationVerificationService
{
    bool SupportsGame(string gameId);

    Task<InstallationVerificationReport> VerifyModAsync(ModVerificationCommand command, CancellationToken cancellationToken);

    Task<InstallationVerificationReport> VerifyLoaderAsync(string gameId, string gameRootPath, CancellationToken cancellationToken);
}
