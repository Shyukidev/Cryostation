namespace Launcher.Core.Installations;

/// <summary>
/// The role of one mod in a batch transaction (ADR 0013). A repair batch has exactly one
/// <see cref="Repair"/> entry and nothing else; a switch batch has only <see cref="Remove"/>,
/// <see cref="Install"/> and <see cref="Change"/> entries.
/// </summary>
public enum ModBatchEntryRole
{
    /// <summary>Uninstalls a recorded mod with the strict rules (never the absent-file rule).</summary>
    Remove,

    /// <summary>Adds a mod that is not recorded.</summary>
    Install,

    /// <summary>Updates, downgrades or replaces the package of a recorded mod.</summary>
    Change,

    /// <summary>
    /// Repair path only (ADR 0006 amendment 2026-11-28, ADR 0013 O2): the repair uninstall with the
    /// absent-file rule plus the install of the same release, in one transaction.
    /// </summary>
    Repair
}

/// <summary>Limits of one batch transaction (ADR 0013, owner decision O4).</summary>
public static class ModBatchLimits
{
    public const int MaxEntries = 128;

    public const int MaxOperations = 8192;

    public const long MaxStagedBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Free space on the workspace volume beyond the staged bytes, checked before staging.</summary>
    public const long FreeSpaceReserveBytes = 256L * 1024 * 1024;
}

/// <summary>
/// One journaled mod of a batch transaction (<c>transaction_mods</c>): what the batch found
/// recorded (<c>From</c>) and what its commit must record (<c>To</c>). <see cref="ReleaseAbsent"/>
/// is true only for a <see cref="ModBatchEntryRole.Repair"/> entry.
/// </summary>
public sealed record BatchTransactionMod(
    string ModId,
    ModBatchEntryRole Role,
    string? FromVersion,
    string? FromPackageSha256,
    string? ToVersion,
    string? ToPackageSha256,
    bool ReleaseAbsent);

/// <summary>
/// The journaled shape of a batch (ADR 0013 section 3). The store checks it before it writes a
/// batch row and again before it commits one; the resolver checks it before it completes or rolls
/// a batch row back, so a row that does not fit is never acted on (it is recovery-required).
/// </summary>
public static class BatchJournalShape
{
    /// <summary>
    /// One to <see cref="ModBatchLimits.MaxEntries"/> distinct mods with stable IDs (never an owner
    /// ID such as the loader's); the repair rule only for a lone repair of the same release; the
    /// from-fields exactly for a recorded mod and the to-fields exactly for an installing one.
    /// </summary>
    public static bool AreValidMods(IReadOnlyList<BatchTransactionMod> mods)
    {
        ArgumentNullException.ThrowIfNull(mods);
        if (mods.Count is 0 or > ModBatchLimits.MaxEntries
            || mods.Any(mod => mod is null)
            || mods.Select(mod => mod.ModId).Distinct(StringComparer.Ordinal).Count() != mods.Count
            || (mods.Any(mod => mod.Role == ModBatchEntryRole.Repair) && mods.Count != 1))
        {
            return false;
        }

        foreach (var mod in mods)
        {
            if (!Enum.IsDefined(mod.Role))
            {
                return false;
            }

            var installs = mod.Role != ModBatchEntryRole.Remove;
            var recorded = mod.Role != ModBatchEntryRole.Install;
            if (!Catalog.StableId.IsValid(mod.ModId)
                || mod.ReleaseAbsent != (mod.Role == ModBatchEntryRole.Repair)
                || recorded != (IsVersion(mod.FromVersion) && IsSha256(mod.FromPackageSha256))
                || (!recorded && (mod.FromVersion is not null || mod.FromPackageSha256 is not null))
                || installs != (IsVersion(mod.ToVersion) && IsSha256(mod.ToPackageSha256))
                || (!installs && (mod.ToVersion is not null || mod.ToPackageSha256 is not null))
                || (mod.Role == ModBatchEntryRole.Repair
                    && (mod.FromVersion != mod.ToVersion || mod.FromPackageSha256 != mod.ToPackageSha256)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Every operation has its own sequence and a path, names one of <paramref name="mods"/>, and
    /// is one of the three batch kinds for a role that has it: a directory creation or a placement
    /// for an installing mod, a backup for a recorded one. A batch never restores a retained
    /// original, never retains a backup and never refers to another transaction's workspace.
    /// </summary>
    public static bool AreValidOperations(IReadOnlyList<BatchTransactionMod> mods, IReadOnlyList<InstallationOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(operations);
        if (!AreValidMods(mods)
            || operations.Any(operation => operation is null)
            || operations.Select(operation => operation.Sequence).Distinct().Count() != operations.Count)
        {
            return false;
        }

        var roles = mods.ToDictionary(mod => mod.ModId, mod => mod.Role, StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            if (operation.ModId is null
                || !roles.TryGetValue(operation.ModId, out var role)
                || string.IsNullOrEmpty(operation.Path)
                || operation.RetainBackup
                || operation.SourceTransactionId is not null
                || operation.SourceWorkspaceName is not null)
            {
                return false;
            }

            var fits = operation.Kind switch
            {
                InstallationOperationKind.CreateDirectory or InstallationOperationKind.PlaceFile => role != ModBatchEntryRole.Remove,
                InstallationOperationKind.BackupFile => role != ModBatchEntryRole.Install,
                _ => false
            };
            if (!fits)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsVersion(string? value) => value is not null && Catalog.SemanticVersion.TryParse(value, out _);

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}

/// <summary>The new ownership of one mod of a batch: none for a removal.</summary>
public sealed record BatchModCommit(string ModId, InstalledMod? Mod, IReadOnlyList<OwnedFile> Files);

/// <summary>The ownership state that a batch's commit applies atomically for every journaled mod.</summary>
public sealed record BatchCommit(IReadOnlyList<BatchModCommit> Mods, IReadOnlyList<CreatedDirectory> CreatedDirectories);

/// <summary>
/// One entry of an installer-level batch request. The expected identity, hash and size of a
/// package are the caller's; this request carries no installation authority by itself. Every
/// property has a private setter, so an entry can be made only through its factories and its
/// role cannot be changed afterwards; <see cref="ForRepair"/> is the only way to ask for the
/// repair rule.
/// </summary>
public sealed record ModBatchRequestEntry
{
    private ModBatchRequestEntry(ModBatchEntryRole role, string modId)
    {
        Role = role;
        ModId = modId;
    }

    public ModBatchEntryRole Role { get; private init; }

    public string ModId { get; private init; }

    /// <summary>The recorded version the caller confirmed (Remove, Change, Repair).</summary>
    public string? ExpectedVersion { get; private init; }

    /// <summary>The recorded package SHA-256 the caller confirmed (Remove, Change, Repair).</summary>
    public string? ExpectedPackageSha256 { get; private init; }

    /// <summary>The release to install (Install, Change, Repair).</summary>
    public string? Version { get; private init; }

    public string? PackagePath { get; private init; }

    public string? PackageSha256 { get; private init; }

    public long PackageSizeBytes { get; private init; }

    public IReadOnlyList<string> CatalogRequiredGameIds { get; private init; } = [];

    public bool Installs => Role != ModBatchEntryRole.Remove;

    public static ModBatchRequestEntry Remove(string modId, string installedVersion, string installedPackageSha256) =>
        new(ModBatchEntryRole.Remove, modId)
        {
            ExpectedVersion = installedVersion,
            ExpectedPackageSha256 = installedPackageSha256
        };

    public static ModBatchRequestEntry Install(
        string modId,
        string version,
        string packagePath,
        string packageSha256,
        long packageSizeBytes,
        IReadOnlyList<string>? catalogRequiredGameIds = null) =>
        new(ModBatchEntryRole.Install, modId)
        {
            Version = version,
            PackagePath = packagePath,
            PackageSha256 = packageSha256,
            PackageSizeBytes = packageSizeBytes,
            CatalogRequiredGameIds = catalogRequiredGameIds ?? []
        };

    public static ModBatchRequestEntry Change(
        string modId,
        string installedVersion,
        string installedPackageSha256,
        string version,
        string packagePath,
        string packageSha256,
        long packageSizeBytes,
        IReadOnlyList<string>? catalogRequiredGameIds = null) =>
        new(ModBatchEntryRole.Change, modId)
        {
            ExpectedVersion = installedVersion,
            ExpectedPackageSha256 = installedPackageSha256,
            Version = version,
            PackagePath = packagePath,
            PackageSha256 = packageSha256,
            PackageSizeBytes = packageSizeBytes,
            CatalogRequiredGameIds = catalogRequiredGameIds ?? []
        };

    /// <summary>
    /// The repair of one damaged mod: the installed release is uninstalled with the repair-only
    /// absent-file rule and installed again from the same package. Repair path only: internal, and
    /// visible only to the installation service that turns a Core repair entry into this one (and
    /// to the installer tests and crash host).
    /// </summary>
    internal static ModBatchRequestEntry ForRepair(
        string modId,
        string version,
        string packagePath,
        string packageSha256,
        long packageSizeBytes,
        IReadOnlyList<string>? catalogRequiredGameIds = null) =>
        new(ModBatchEntryRole.Repair, modId)
        {
            ExpectedVersion = version,
            ExpectedPackageSha256 = packageSha256,
            Version = version,
            PackagePath = packagePath,
            PackageSha256 = packageSha256,
            PackageSizeBytes = packageSizeBytes,
            CatalogRequiredGameIds = catalogRequiredGameIds ?? []
        };

    /// <summary>The single-mod request with the same package expectations, for the shared checks.</summary>
    public ModInstallationRequest ToInstallationRequest(string gameId, string gameRootPath) =>
        Installs
            ? new ModInstallationRequest(
                gameId,
                gameRootPath,
                PackagePath ?? string.Empty,
                ModId,
                Version ?? string.Empty,
                PackageSha256 ?? string.Empty,
                PackageSizeBytes,
                CatalogRequiredGameIds)
            : throw new InvalidOperationException("A removal installs no package.");
}

/// <summary>Several mod changes of one game as one journaled transaction under one target lock.</summary>
public sealed record ModBatchRequest(string GameId, string GameRootPath, IReadOnlyList<ModBatchRequestEntry> Entries);

/// <summary>
/// One entry of a Core batch command. As <see cref="ModBatchRequestEntry"/>, every property has
/// a private setter; <see cref="ForRepair"/> is the only way to ask for the repair rule and is
/// for the repair service only.
/// </summary>
public sealed record ModBatchCommandEntry
{
    private ModBatchCommandEntry(ModBatchEntryRole role, string modId)
    {
        Role = role;
        ModId = modId;
    }

    public ModBatchEntryRole Role { get; private init; }

    public string ModId { get; private init; }

    public string? ExpectedVersion { get; private init; }

    public string? ExpectedPackageSha256 { get; private init; }

    public string? Version { get; private init; }

    /// <summary>The completed download of the release to install (Install, Change, Repair).</summary>
    public Guid? DownloadId { get; private init; }

    /// <summary>
    /// Install and Change (q84): the package SHA-256 the user confirmed, from the batch check
    /// (<see cref="InstallationResult.CheckedPackages"/>). Applying the batch is refused unless the
    /// package it would install has exactly this hash; null is refused. A check does not need it.
    /// </summary>
    public string? AcknowledgedPackageSha256 { get; private init; }

    /// <summary>
    /// Install and Change (q84): true when the confirmation the user accepted showed the preloader
    /// patcher notice for this mod. Applying a package with <c>patchers</c> files is refused unless
    /// this is true.
    /// </summary>
    public bool AcknowledgedPreloaderPatchers { get; private init; }

    public static ModBatchCommandEntry Remove(string modId, string installedVersion, string installedPackageSha256) =>
        new(ModBatchEntryRole.Remove, modId)
        {
            ExpectedVersion = installedVersion,
            ExpectedPackageSha256 = installedPackageSha256
        };

    public static ModBatchCommandEntry Install(
        string modId,
        string version,
        Guid downloadId,
        string? acknowledgedPackageSha256 = null,
        bool acknowledgedPreloaderPatchers = false) =>
        new(ModBatchEntryRole.Install, modId)
        {
            Version = version,
            DownloadId = downloadId,
            AcknowledgedPackageSha256 = acknowledgedPackageSha256,
            AcknowledgedPreloaderPatchers = acknowledgedPreloaderPatchers
        };

    public static ModBatchCommandEntry Change(
        string modId,
        string installedVersion,
        string installedPackageSha256,
        string version,
        Guid downloadId,
        string? acknowledgedPackageSha256 = null,
        bool acknowledgedPreloaderPatchers = false) =>
        new(ModBatchEntryRole.Change, modId)
        {
            ExpectedVersion = installedVersion,
            ExpectedPackageSha256 = installedPackageSha256,
            Version = version,
            DownloadId = downloadId,
            AcknowledgedPackageSha256 = acknowledgedPackageSha256,
            AcknowledgedPreloaderPatchers = acknowledgedPreloaderPatchers
        };

    /// <summary>
    /// The repair of one damaged mod (ADR 0013, O2). For <c>ModRepairService</c> only: internal, so
    /// no other assembly (the App in particular) can ask for the repair rule; visible only to the
    /// Core and installer tests.
    /// </summary>
    internal static ModBatchCommandEntry ForRepair(string modId, string version, string packageSha256, Guid downloadId) =>
        new(ModBatchEntryRole.Repair, modId)
        {
            ExpectedVersion = version,
            ExpectedPackageSha256 = packageSha256,
            Version = version,
            DownloadId = downloadId
        };
}

/// <summary>A batch of mod changes for one game (ADR 0013).</summary>
public sealed record ModBatchCommand(string GameId, string GameRootPath, IReadOnlyList<ModBatchCommandEntry> Entries);
