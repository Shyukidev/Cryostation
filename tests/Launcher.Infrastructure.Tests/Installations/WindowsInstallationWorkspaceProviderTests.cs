using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;

namespace Launcher.Infrastructure.Tests.Installations;

public sealed class WindowsInstallationWorkspaceProviderTests : IDisposable
{
    private readonly TemporaryDirectory _temporary = new();

    public void Dispose() => _temporary.Dispose();

    [Fact]
    public void CreatesAHiddenWorkspaceRelativeToTheHeldDirectory()
    {
        var fileSystem = new WindowsInstallationFileSystem();
        using var root = fileSystem.OpenRoot(_temporary.Path);

        var path = WindowsInstallationWorkspaceProvider.EnsureWorkspace(root, _temporary.Path);

        Assert.Equal(Path.Combine(_temporary.Path, WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName), path);
        Assert.True(Directory.Exists(path));
        Assert.True((File.GetAttributes(path) & FileAttributes.Hidden) != 0);
    }

    [Fact]
    public void RejectsAWorkspaceReparsePointWithoutWritingThroughIt()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temporary.Path, "outside")).FullName;
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "unchanged");
        var linkedWorkspace = Path.Combine(_temporary.Path, WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName);
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(linkedWorkspace, outside));

        var fileSystem = new WindowsInstallationFileSystem();
        using var root = fileSystem.OpenRoot(_temporary.Path);
        var error = Assert.Throws<InstallationFileSystemException>(
            () => WindowsInstallationWorkspaceProvider.EnsureWorkspace(root, _temporary.Path));

        Assert.Equal(FileSystemErrorKind.ReparsePoint, error.Kind);
        Assert.Equal("unchanged", File.ReadAllText(sentinel));
        Assert.Equal(["sentinel.txt"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DoesNotChangeAttributesWhenTheWorkspaceIdentityDoesNotMatch()
    {
        var fileSystem = new WindowsInstallationFileSystem();
        using var root = fileSystem.OpenRoot(_temporary.Path);
        using var workspace = root.CreateDirectory(WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName);
        using var other = root.CreateDirectory("other");

        var error = Assert.Throws<InstallationFileSystemException>(
            () => root.SetHiddenDirectory(WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName, other.Id));

        Assert.Equal(FileSystemErrorKind.Other, error.Kind);
        Assert.False((File.GetAttributes(Path.Combine(_temporary.Path, WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName))
            & FileAttributes.Hidden) != 0);
    }

    // Security review 2026-12-07 (L2): a new workspace gets an explicit, protected DACL and the
    // current user as owner, instead of whatever the volume root lets every user inherit.
    [Fact]
    [SupportedOSPlatform("windows")]
    public void CreatesTheWorkspaceWithAProtectedPrivateAcl()
    {
        var fileSystem = new WindowsInstallationFileSystem();
        using var root = fileSystem.OpenRoot(_temporary.Path);

        var path = WindowsInstallationWorkspaceProvider.EnsureWorkspace(root, _temporary.Path);

        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        Assert.Equal(CurrentUser, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        Assert.All(rules, rule =>
        {
            Assert.False(rule.IsInherited);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights & FileSystemRights.FullControl);
            Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
        });
        Assert.Equal(
            new[] { CurrentUser.Value, "S-1-5-18", "S-1-5-32-544" }.Order(StringComparer.Ordinal),
            rules.Select(rule => rule.IdentityReference.Value).Order(StringComparer.Ordinal));

        // A file created inside inherits exactly these principals and nothing from the volume root.
        var inner = Path.Combine(path, "probe.txt");
        File.WriteAllText(inner, "x");
        var fileRules = new FileInfo(inner).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(rule => rule.IdentityReference.Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        Assert.Equal(new[] { CurrentUser.Value, "S-1-5-18", "S-1-5-32-544" }.Order(StringComparer.Ordinal), fileRules);
    }

    // A workspace created by an earlier build (inherited ACL, owned by this user) keeps working, and its
    // DACL and the DACLs of everything inside are made private (security review 2026-12-07 follow-up):
    // nothing another user could write to survives, and no journal or staging data is removed.
    [Fact]
    [SupportedOSPlatform("windows")]
    public void AcceptsAnExistingWorkspaceOwnedByTheCurrentUserAndRepairsItsAcl()
    {
        NonElevated.Require("folders an administrator creates are owned by the Administrators group, not the current user.");

        var workspacePath = Path.Combine(_temporary.Path, WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName);
        var workspace = Directory.CreateDirectory(workspacePath);
        AddAllowRule(workspace, AuthenticatedUsers, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        var journalDirectory = Directory.CreateDirectory(Path.Combine(workspacePath, "journal"));
        var journal = Path.Combine(journalDirectory.FullName, "transaction.json");
        File.WriteAllText(journal, "{\"recover\":true}");
        var staged = Path.Combine(workspacePath, "s1.stage");
        File.WriteAllText(staged, "payload");
        var stagedInfo = new FileInfo(staged);
        var stagedSecurity = stagedInfo.GetAccessControl();
        stagedSecurity.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.Write, AccessControlType.Allow));
        stagedInfo.SetAccessControl(stagedSecurity);
        Assert.Contains(AuthenticatedUsers.Value, Principals(new FileInfo(journal).GetAccessControl()));
        Assert.Contains(Everyone.Value, Principals(stagedInfo.GetAccessControl()));

        var fileSystem = new WindowsInstallationFileSystem();
        using var root = fileSystem.OpenRoot(_temporary.Path);
        var path = WindowsInstallationWorkspaceProvider.EnsureWorkspace(root, _temporary.Path);

        Assert.True((File.GetAttributes(path) & FileAttributes.Hidden) != 0);
        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        Assert.Equal(CurrentUser, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        Assert.All(rules, rule =>
        {
            Assert.False(rule.IsInherited);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights & FileSystemRights.FullControl);
            Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
        });
        Assert.Equal(PrivatePrincipals, rules.Select(rule => rule.IdentityReference.Value).Order(StringComparer.Ordinal));

        // Entries inside lose the inherited and explicit foreign entries and keep their content.
        Assert.Equal(PrivatePrincipals, Principals(journalDirectory.GetAccessControl()));
        Assert.Equal(PrivatePrincipals, Principals(new FileInfo(journal).GetAccessControl()));
        Assert.Equal(PrivatePrincipals, Principals(new FileInfo(staged).GetAccessControl()));
        Assert.Equal("{\"recover\":true}", File.ReadAllText(journal));
        Assert.Equal("payload", File.ReadAllText(staged));

        // A second call finds nothing left to repair and changes nothing.
        var again = WindowsInstallationWorkspaceProvider.EnsureWorkspace(root, _temporary.Path);
        Assert.Equal(path, again);
        Assert.Equal(PrivatePrincipals, Principals(new FileInfo(journal).GetAccessControl()));
    }

    // Security review 2026-12-07 (diff L1): a file's DACL is shared by all its hard links, so the repair
    // must not rewrite one whose other name is outside the workspace.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SupportedOSPlatform("windows")]
    public void RefusesAWorkspaceWithAHardLinkedFileWithoutChangingTheOtherName(bool openAcl)
    {
        NonElevated.Require("folders an administrator creates are owned by the Administrators group, so the ownership check refuses first.");

        var workspacePath = Path.Combine(_temporary.Path, WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName);
        var workspace = Directory.CreateDirectory(workspacePath);
        if (openAcl)
        {
            AddAllowRule(workspace, AuthenticatedUsers, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        }

        var outside = Path.Combine(_temporary.Path, "outside.txt");
        File.WriteAllText(outside, "someone else's file");
        var outsideInfo = new FileInfo(outside);
        var outsideSecurity = outsideInfo.GetAccessControl();
        outsideSecurity.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.Read, AccessControlType.Allow));
        outsideInfo.SetAccessControl(outsideSecurity);
        var before = outsideInfo.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        Assert.True(
            FileSystemLinks.TryCreateHardLink(Path.Combine(workspacePath, "s1.stage"), outside),
            "A hard link could not be created here.");

        var fileSystem = new WindowsInstallationFileSystem();
        using var root = fileSystem.OpenRoot(_temporary.Path);
        var exception = Assert.Throws<InstallationFileSystemException>(
            () => WindowsInstallationWorkspaceProvider.EnsureWorkspace(root, _temporary.Path));

        Assert.Equal(FileSystemErrorKind.UnsupportedLocation, exception.Kind);
        Assert.Contains("second hard link", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, new FileInfo(outside).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.Equal("someone else's file", File.ReadAllText(outside));
    }

    // An existing workspace owned by Administrators or SYSTEM (an elevated earlier build) cannot be
    // rewritten by a standard launcher, so it is refused when anybody else may change it.
    [Fact]
    [SupportedOSPlatform("windows")]
    public void RefusesAnAdministratorOwnedWorkspaceThatAnotherPrincipalCanChange()
    {
        var user = CurrentUser.Value;

        // A typical non-system volume root: Authenticated Users may modify what is created inside.
        var open = new RawSecurityDescriptor(
            "O:BAD:AI(A;OICIID;FA;;;BA)(A;OICIID;FA;;;SY)(A;OICIID;0x1301bf;;;AU)(A;OICIID;0x1200a9;;;BU)");
        Assert.Equal(
            WindowsInstallationWorkspaceProvider.ExistingWorkspace.ForeignWriteAccess,
            WindowsInstallationWorkspaceProvider.Assess(open.Owner, open.DiscretionaryAcl, CurrentUser));

        // Each write-like right alone, also inherit-only or for SYSTEM-owned folders, is enough.
        foreach (var right in new[] { "0x2", "0x4", "0x10000", "0x40000", "0x80000", "GA", "GW" })
        {
            var descriptor = new RawSecurityDescriptor($"O:SYD:P(A;OICI;FA;;;BA)(A;OICIIO;{right};;;S-1-5-21-1-2-3-1001)");
            Assert.Equal(
                WindowsInstallationWorkspaceProvider.ExistingWorkspace.ForeignWriteAccess,
                WindowsInstallationWorkspaceProvider.Assess(descriptor.Owner, descriptor.DiscretionaryAcl, CurrentUser));
        }

        // A NULL DACL grants everyone everything.
        Assert.Equal(
            WindowsInstallationWorkspaceProvider.ExistingWorkspace.ForeignWriteAccess,
            WindowsInstallationWorkspaceProvider.Assess(new SecurityIdentifier("S-1-5-32-544"), null, CurrentUser));

        // Read access for others, or write access only for the trusted principals, is used as it is.
        var readOnlyForOthers = new RawSecurityDescriptor(
            $"O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FA;;;{user})(A;OICI;0x1200a9;;;BU)(D;OICI;FA;;;WD)");
        Assert.Equal(
            WindowsInstallationWorkspaceProvider.ExistingWorkspace.Use,
            WindowsInstallationWorkspaceProvider.Assess(readOnlyForOthers.Owner, readOnlyForOthers.DiscretionaryAcl, CurrentUser));

        // The current user's own workspace is repaired whatever its DACL; another user's is refused.
        Assert.Equal(
            WindowsInstallationWorkspaceProvider.ExistingWorkspace.Repair,
            WindowsInstallationWorkspaceProvider.Assess(CurrentUser, open.DiscretionaryAcl, CurrentUser));
        Assert.Equal(
            WindowsInstallationWorkspaceProvider.ExistingWorkspace.ForeignOwner,
            WindowsInstallationWorkspaceProvider.Assess(OtherUser, readOnlyForOthers.DiscretionaryAcl, CurrentUser));
        Assert.Equal(
            WindowsInstallationWorkspaceProvider.ExistingWorkspace.ForeignOwner,
            WindowsInstallationWorkspaceProvider.Assess(null, readOnlyForOthers.DiscretionaryAcl, CurrentUser));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OnlyTheExactProtectedPrivateDaclCountsAsPrivate()
    {
        var exact = new RawSecurityDescriptor(WindowsInstallationWorkspaceProvider.PrivateSecurityDescriptor(CurrentUser), 0);
        Assert.True(WindowsInstallationWorkspaceProvider.IsPrivate(exact.DiscretionaryAcl, exact.ControlFlags, CurrentUser));

        var unprotected = new RawSecurityDescriptor($"D:(A;OICI;FA;;;{CurrentUser.Value})(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
        Assert.False(WindowsInstallationWorkspaceProvider.IsPrivate(unprotected.DiscretionaryAcl, unprotected.ControlFlags, CurrentUser));

        var extra = new RawSecurityDescriptor($"D:P(A;OICI;FA;;;{CurrentUser.Value})(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FR;;;BU)");
        Assert.False(WindowsInstallationWorkspaceProvider.IsPrivate(extra.DiscretionaryAcl, extra.ControlFlags, CurrentUser));
        Assert.True(WindowsInstallationWorkspaceProvider.GrantsForeignAccess(extra.DiscretionaryAcl, CurrentUser));
        Assert.False(WindowsInstallationWorkspaceProvider.GrantsForeignWrite(extra.DiscretionaryAcl, CurrentUser));
        Assert.False(WindowsInstallationWorkspaceProvider.IsPrivate(null, ControlFlags.DiscretionaryAclProtected, CurrentUser));
    }

    [SupportedOSPlatform("windows")]
    private static readonly SecurityIdentifier AuthenticatedUsers = new("S-1-5-11");

    [SupportedOSPlatform("windows")]
    private static readonly SecurityIdentifier Everyone = new("S-1-1-0");

    [SupportedOSPlatform("windows")]
    private static IOrderedEnumerable<string> PrivatePrincipals =>
        new[] { CurrentUser.Value, "S-1-5-18", "S-1-5-32-544" }.Order(StringComparer.Ordinal);

    [SupportedOSPlatform("windows")]
    private static IOrderedEnumerable<string> Principals(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(rule => rule.IdentityReference.Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

    [SupportedOSPlatform("windows")]
    private static void AddAllowRule(DirectoryInfo directory, SecurityIdentifier principal, FileSystemRights rights, InheritanceFlags inheritance)
    {
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(principal, rights, inheritance, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void RefusesAnExistingWorkspaceOwnedByAnotherUserWithoutChangingIt()
    {
        var workspacePath = Path.Combine(_temporary.Path, WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName);
        Directory.CreateDirectory(workspacePath);
        var fileSystem = new WindowsInstallationFileSystem();
        using var root = fileSystem.OpenRoot(_temporary.Path);

        // The workspace belongs to the account running the test; the provider is told that the
        // launcher runs as another account, so the real owner is a foreign one.
        var error = Assert.Throws<InstallationFileSystemException>(
            () => WindowsInstallationWorkspaceProvider.EnsureWorkspace(root, _temporary.Path, OtherUser));

        Assert.Equal(FileSystemErrorKind.ForeignOwner, error.Kind);
        Assert.Equal(InstallationWorkspaceMessages.ForeignOwner, InstallationWorkspaceMessages.DescribeForeignOwner(error));
        Assert.DoesNotContain(_temporary.Path, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False((File.GetAttributes(workspacePath) & FileAttributes.Hidden) != 0);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OnlyTheCurrentUserAdministratorsAndSystemAreTrustedOwners()
    {
        Assert.True(WindowsInstallationWorkspaceProvider.IsTrustedOwner(CurrentUser, CurrentUser));
        Assert.True(WindowsInstallationWorkspaceProvider.IsTrustedOwner(new SecurityIdentifier("S-1-5-32-544"), CurrentUser));
        Assert.True(WindowsInstallationWorkspaceProvider.IsTrustedOwner(new SecurityIdentifier("S-1-5-18"), CurrentUser));
        Assert.False(WindowsInstallationWorkspaceProvider.IsTrustedOwner(OtherUser, CurrentUser));
        Assert.False(WindowsInstallationWorkspaceProvider.IsTrustedOwner(new SecurityIdentifier("S-1-5-11"), CurrentUser));
        Assert.False(WindowsInstallationWorkspaceProvider.IsTrustedOwner(new SecurityIdentifier("S-1-5-32-545"), CurrentUser));
        Assert.Null(InstallationWorkspaceMessages.DescribeForeignOwner(
            new InstallationFileSystemException(FileSystemErrorKind.AccessDenied, "denied")));
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier CurrentUser
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User!;
        }
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier OtherUser { get; } = new("S-1-5-21-1000000001-1000000002-1000000003-1001");

    [Fact]
    public void RejectsTheVolumeRootAsAGameDirectoryBeforeCreatingAWorkspace()
    {
        var fileSystem = new WindowsInstallationFileSystem();
        var provider = new WindowsInstallationWorkspaceProvider(fileSystem);
        var volumeRoot = Path.GetPathRoot(_temporary.Path)!;
        var workspacePath = Path.Combine(volumeRoot, WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName);
        var workspaceExisted = Directory.Exists(workspacePath);

        Assert.Throws<InstallationFileSystemException>(() => provider.GetWorkspaceDirectory(volumeRoot));
        Assert.Equal(workspaceExisted, Directory.Exists(workspacePath));
    }
}
