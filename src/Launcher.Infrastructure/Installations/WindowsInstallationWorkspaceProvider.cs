using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Launcher.Core.Installations;

namespace Launcher.Infrastructure.Installations;

/// <summary>
/// The installation workspace of a game: <c>&lt;volume root&gt;\.cryostation</c>, outside every game
/// directory. Security review 2026-12-07 (L2): a volume root other than the system drive usually lets
/// every authenticated user create folders, and the workspace inherited that access. A new workspace is
/// therefore created with an explicit, protected DACL (the current user, SYSTEM and Administrators get
/// full control; nothing is inherited), and an existing one is used only when its owner is the current
/// user, Administrators or SYSTEM. Another user could otherwise prepare the folder, or change what the
/// launcher stages and journals in it. Security review 2026-12-07 (follow-up): an existing workspace of
/// the current user gets the same protected DACL, through a handle re-opened relative to the volume
/// root and checked against the held object's ID, and every entry inside that allows another principal
/// anything gets it too (nothing is deleted, so journals needed for recovery stay); an entry owned by
/// another user, or a file with a second hard link (its DACL is shared with the other names), refuses
/// the workspace. One owned by Administrators or SYSTEM is refused when its DACL lets another principal
/// change it (see <see cref="Assess"/>). The provider returns a <see cref="VerifiedWorkspace"/>, the only
/// kind of workspace the installers accept. One Windows account per launcher data folder is assumed
/// (docs/INSTALLATION_SECURITY.md, *Multi-user assumption*).
/// </summary>
public sealed class WindowsInstallationWorkspaceProvider(IInstallationFileSystem fileSystem)
    : IInstallationWorkspaceProvider
{
    public const string WorkspaceDirectoryName = ".cryostation";

    private const string AdministratorsSid = "S-1-5-32-544";
    private const string LocalSystemSid = "S-1-5-18";

    public VerifiedWorkspace GetWorkspaceDirectory(string gameRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameRootPath);
        if (!Path.IsPathFullyQualified(gameRootPath))
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The game directory must be fully qualified.");
        }

        var fullGameRoot = Path.GetFullPath(gameRootPath);
        var volumeRootPath = Path.GetPathRoot(fullGameRoot)
            ?? throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The game directory has no local volume root.");

        using var volumeRoot = fileSystem.OpenRoot(volumeRootPath);
        using var gameRoot = fileSystem.OpenRoot(fullGameRoot);
        if (gameRoot.Id == volumeRoot.Id)
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "A volume root cannot be used as a game directory.");
        }

        var workspacePath = Path.Combine(volumeRootPath, WorkspaceDirectoryName);
        using var workspace = OpenOrCreateWorkspace(volumeRoot, currentUser: null);
        if (workspace.Id == gameRoot.Id || gameRoot.AncestorIds.Contains(workspace.Id))
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The installation workspace overlaps the game directory.");
        }

        volumeRoot.SetHiddenDirectory(WorkspaceDirectoryName, workspace.Id);
        return new VerifiedWorkspace(workspacePath, workspace.Id);
    }

    /// <summary>
    /// Where the workspace of a game folder is, worked out from the path alone. Nothing is
    /// opened, created or changed, so read-only code can look for a workspace without making one.
    /// </summary>
    public static string LocateWorkspaceDirectory(string gameRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameRootPath);
        if (!Path.IsPathFullyQualified(gameRootPath)
            || Path.GetPathRoot(Path.GetFullPath(gameRootPath)) is not { Length: > 0 } volumeRootPath)
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The game directory has no local volume root.");
        }

        return Path.Combine(volumeRootPath, WorkspaceDirectoryName);
    }

    /// <summary>
    /// Opens or creates the workspace under <paramref name="volumeRoot"/>. <paramref name="currentUser"/>
    /// replaces the account the workspace must belong to; tests use it to stand for another user.
    /// </summary>
    internal static string EnsureWorkspace(ISecureDirectory volumeRoot, string volumeRootPath, SecurityIdentifier? currentUser = null)
    {
        using var workspace = OpenOrCreateWorkspace(volumeRoot, currentUser);
        var workspacePath = Path.Combine(volumeRootPath, WorkspaceDirectoryName);
        volumeRoot.SetHiddenDirectory(WorkspaceDirectoryName, workspace.Id);
        return workspacePath;
    }

    private static ISecureDirectory OpenOrCreateWorkspace(ISecureDirectory volumeRoot, SecurityIdentifier? currentUser)
    {
        if (!OperatingSystem.IsWindows() || volumeRoot is not WindowsSecureDirectory windowsRoot)
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The installation workspace requires the Windows installation file system.");
        }

        var user = currentUser ?? CurrentUser();
        ISecureDirectory workspace;
        try
        {
            workspace = windowsRoot.OpenDirectory(WorkspaceDirectoryName);
        }
        catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
        {
            try
            {
                // Created with its final security in one step; a new workspace needs no owner check.
                return windowsRoot.CreateDirectoryWithSecurity(WorkspaceDirectoryName, PrivateSecurityDescriptor(user));
            }
            catch (InstallationFileSystemException collision) when (collision.Kind == FileSystemErrorKind.AlreadyExists)
            {
                workspace = windowsRoot.OpenDirectory(WorkspaceDirectoryName);
            }
        }

        try
        {
            // The held handle denies delete sharing, so the directory checked here is the one returned.
            var security = windowsRoot.ReadEntrySecurity(WorkspaceDirectoryName, workspace.Id);
            switch (Assess(security.Owner, security.DiscretionaryAcl, user))
            {
                case ExistingWorkspace.ForeignOwner:
                    throw new InstallationFileSystemException(
                        FileSystemErrorKind.ForeignOwner,
                        "The installation workspace belongs to another user.");

                case ExistingWorkspace.ForeignWriteAccess:
                    throw new InstallationFileSystemException(
                        FileSystemErrorKind.ForeignOwner,
                        "The installation workspace can be changed by another user.");

                case ExistingWorkspace.Repair:
                    // Owned by this user (for example created by a build before the private DACL): the
                    // owner may always rewrite the DACL. The workspace itself is made private first, so that
                    // nobody else can open it to add entries while its contents are repaired.
                    if (!IsPrivate(security.DiscretionaryAcl, security.ControlFlags, user))
                    {
                        windowsRoot.WriteEntryDacl(WorkspaceDirectoryName, workspace.Id, PrivateSecurityDescriptor(user));
                    }

                    break;
            }

            var ownedByUser = security.Owner == user;
            RepairContents((WindowsSecureDirectory)workspace, user, ownedByUser, depth: 0, new EntryBudget());
            return workspace;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    /// <summary>Most nesting levels and entries an existing workspace may have; more is refused.</summary>
    internal const int MaxRepairDepth = 64;
    internal const int MaxRepairEntries = 100_000;

    // Rights that let a principal change what the launcher stages or journals: write data / add file,
    // append data / add subdirectory, write extended attributes, delete child, write attributes, delete,
    // WRITE_DAC, WRITE_OWNER, GENERIC_ALL and GENERIC_WRITE.
    private const int WriteRights =
        0x0002 | 0x0004 | 0x0010 | 0x0040 | 0x0100 | 0x0001_0000 | 0x0004_0000 | 0x0008_0000 | 0x1000_0000 | 0x4000_0000;

    /// <summary>What to do with an existing workspace, decided from its owner and DACL.</summary>
    internal enum ExistingWorkspace
    {
        /// <summary>Owned by the current user: its DACL is made private and its contents are repaired.</summary>
        Repair,

        /// <summary>Owned by Administrators or SYSTEM, and nobody else may change it: used as it is.</summary>
        Use,

        /// <summary>Owned by another user: refused.</summary>
        ForeignOwner,

        /// <summary>Owned by Administrators or SYSTEM, but another principal may change it: refused.</summary>
        ForeignWriteAccess
    }

    /// <summary>
    /// The decision for an existing workspace. A workspace owned by the current user is repaired (the
    /// owner can always rewrite its DACL). One owned by Administrators or SYSTEM (created by an elevated
    /// earlier build) cannot be rewritten by a standard process, so it is used only when its DACL lets
    /// no principal other than the current user, SYSTEM and Administrators change it.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static ExistingWorkspace Assess(SecurityIdentifier? owner, RawAcl? dacl, SecurityIdentifier currentUser)
    {
        if (owner is null || !IsTrustedOwner(owner, currentUser))
        {
            return ExistingWorkspace.ForeignOwner;
        }

        if (owner == currentUser)
        {
            return ExistingWorkspace.Repair;
        }

        return GrantsForeignWrite(dacl, currentUser) ? ExistingWorkspace.ForeignWriteAccess : ExistingWorkspace.Use;
    }

    /// <summary>
    /// Whether <paramref name="dacl"/> lets a principal other than the current user, SYSTEM and
    /// Administrators write, append, delete or change the security of the object or of what is later
    /// created in it (inherit-only entries count). A missing (NULL) DACL grants everyone everything; an
    /// allow entry of a type that cannot be read is assumed to grant write access.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool GrantsForeignWrite(RawAcl? dacl, SecurityIdentifier currentUser) =>
        ForeignAllowEntries(dacl, currentUser).Any(mask => mask is null || (mask.Value & WriteRights) != 0);

    /// <summary>Whether <paramref name="dacl"/> allows anything at all to another principal.</summary>
    [SupportedOSPlatform("windows")]
    internal static bool GrantsForeignAccess(RawAcl? dacl, SecurityIdentifier currentUser) =>
        ForeignAllowEntries(dacl, currentUser).Any();

    /// <summary>
    /// The access masks of the allow entries for other principals; <see langword="null"/> for an entry
    /// that cannot be read, and a single <see langword="null"/> for a NULL DACL.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static IEnumerable<int?> ForeignAllowEntries(RawAcl? dacl, SecurityIdentifier currentUser)
    {
        if (dacl is null)
        {
            yield return null;
            yield break;
        }

        foreach (GenericAce ace in dacl)
        {
            switch (ace)
            {
                case QualifiedAce { AceQualifier: AceQualifier.AccessAllowed } allowed:
                    if (!IsTrustedOwner(allowed.SecurityIdentifier, currentUser))
                    {
                        yield return allowed.AccessMask;
                    }

                    break;

                case QualifiedAce:
                    // Deny entries only take access away.
                    break;

                default:
                    // Custom or compound entries: not understood, so assumed to grant write access.
                    yield return null;
                    break;
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="dacl"/> is exactly the private DACL of <see cref="PrivateSecurityDescriptor"/>
    /// and protected, so the workspace needs no rewrite.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool IsPrivate(RawAcl? dacl, ControlFlags flags, SecurityIdentifier currentUser)
    {
        if (dacl is null || (flags & ControlFlags.DiscretionaryAclProtected) == 0)
        {
            return false;
        }

        var expected = new RawSecurityDescriptor(PrivateSecurityDescriptor(currentUser), 0).DiscretionaryAcl!;
        var actualBytes = new byte[dacl.BinaryLength];
        var expectedBytes = new byte[expected.BinaryLength];
        dacl.GetBinaryForm(actualBytes, 0);
        expected.GetBinaryForm(expectedBytes, 0);
        return actualBytes.AsSpan().SequenceEqual(expectedBytes);
    }

    /// <summary>
    /// Checks every entry below an existing workspace, without following reparse points. An entry owned
    /// by another user refuses the workspace. An entry whose DACL allows another principal anything (in a
    /// workspace of the current user) or lets one change it (in one of Administrators or SYSTEM) gets the
    /// private DACL, protected, so inherited entries from an earlier, open workspace DACL are removed.
    /// Nothing is moved or deleted: staging files and journals needed for recovery stay where they are.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void RepairContents(
        WindowsSecureDirectory directory,
        SecurityIdentifier user,
        bool ownedByUser,
        int depth,
        EntryBudget budget)
    {
        if (depth >= MaxRepairDepth)
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The installation workspace is nested too deeply to verify.");
        }

        var names = directory.ListNames(budget.Remaining);
        if (names.Count > budget.Remaining)
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The installation workspace contains too many entries to verify.");
        }

        budget.Remaining -= names.Count;
        foreach (var name in names)
        {
            if (directory.Inspect(name) is not { } entry)
            {
                continue;
            }

            // A file's security is shared by all its hard links: rewriting the DACL of a second name
            // would change the file wherever its other names are (security review 2026-12-07, diff L1).
            // The link count is read again through the handle the security is read with.
            var isFile = entry.Kind != FileSystemEntryKind.Directory;
            if (isFile && entry.LinkCount > 1)
            {
                throw HardLinkedEntry();
            }

            var security = directory.ReadEntrySecurity(name, entry.Id, requireSingleLink: isFile);
            if (security.Owner is null || !IsTrustedOwner(security.Owner, user))
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.ForeignOwner,
                    "An entry in the installation workspace belongs to another user.");
            }

            var isDirectory = entry.Kind == FileSystemEntryKind.Directory;
            var unsafeAcl = ownedByUser
                ? GrantsForeignAccess(security.DiscretionaryAcl, user)
                : GrantsForeignWrite(security.DiscretionaryAcl, user);
            if (unsafeAcl)
            {
                directory.WriteEntryDacl(
                    name,
                    entry.Id,
                    isDirectory ? PrivateSecurityDescriptor(user) : PrivateFileSecurityDescriptor(user),
                    requireSingleLink: isFile);
            }

            if (isDirectory && !entry.IsReparsePoint)
            {
                using var child = (WindowsSecureDirectory)directory.OpenDirectory(name);
                if (child.Id != entry.Id)
                {
                    throw new InstallationFileSystemException(
                        FileSystemErrorKind.Other,
                        "An entry in the installation workspace changed while it was verified.");
                }

                RepairContents(child, user, ownedByUser, depth + 1, budget);
            }
        }
    }

    private static InstallationFileSystemException HardLinkedEntry() => new(
        FileSystemErrorKind.UnsupportedLocation,
        "An entry in the installation workspace has a second hard link.");

    /// <summary>
    /// The owners a workspace may have: the current user, or Administrators or SYSTEM, which own what an
    /// elevated process creates when the token's default owner is the Administrators group and which can
    /// change any folder anyway.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool IsTrustedOwner(SecurityIdentifier owner, SecurityIdentifier currentUser) =>
        owner == currentUser
        || owner == new SecurityIdentifier(AdministratorsSid)
        || owner == new SecurityIdentifier(LocalSystemSid);

    /// <summary>
    /// Owner: the current user. Protected DACL (nothing inherited from the volume root): full control,
    /// inherited by every file and folder inside, for the current user, SYSTEM and Administrators.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static byte[] PrivateSecurityDescriptor(SecurityIdentifier user)
    {
        var sddl = $"O:{user.Value}D:P(A;OICI;FA;;;{user.Value})(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    /// <summary>The DACL of <see cref="PrivateSecurityDescriptor"/> for a file (no inheritance flags).</summary>
    [SupportedOSPlatform("windows")]
    internal static byte[] PrivateFileSecurityDescriptor(SecurityIdentifier user)
    {
        var sddl = $"O:{user.Value}D:P(A;;FA;;;{user.Value})(A;;FA;;;SY)(A;;FA;;;BA)";
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User
            ?? throw new InstallationFileSystemException(
                FileSystemErrorKind.AccessDenied,
                "The current Windows account has no user identity.");
    }

    /// <summary>How many more workspace entries may be verified.</summary>
    private sealed class EntryBudget
    {
        public int Remaining { get; set; } = MaxRepairEntries;
    }
}

/// <summary>
/// User-facing text for workspace failures. Kept apart from <see cref="WindowsInstallationWorkspaceProvider"/>
/// so that read-only checks, which must never reach the provider (it creates the folder), can describe a
/// failure without touching it.
/// </summary>
public static class InstallationWorkspaceMessages
{
    /// <summary>
    /// The message shown when the workspace on the game's drive, or an entry in it, belongs to another
    /// user, or when another user can change a workspace owned by Administrators or SYSTEM.
    /// </summary>
    public const string ForeignOwner =
        "The Cryostation workspace folder (.cryostation) on this game's drive belongs to another Windows user, "
        + "or another user can change it, so it was not used and no game files were changed. Sign in as the "
        + "user who owns it, or ask an administrator to remove the folder, then try again.";

    /// <summary>
    /// The user-facing text for a failure that means the workspace belongs to another user, or
    /// <see langword="null"/> for any other failure.
    /// </summary>
    public static string? DescribeForeignOwner(Exception exception) =>
        exception is InstallationFileSystemException { Kind: FileSystemErrorKind.ForeignOwner } ? ForeignOwner : null;
}
