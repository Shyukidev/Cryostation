using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// A scratch folder for tests that write and then run scripts or executables. The shared user
/// %TEMP% grants other accounts (for example a sandbox group) inherited Modify rights, so a script
/// placed there can be swapped before powershell.exe runs it as the owner. This folder is created
/// under %LOCALAPPDATA% with a unique name and an explicit, protected DACL: the current user as
/// owner, FullControl (inherited by children) for the current user, SYSTEM and Administrators only,
/// nothing inherited. The DACL and the absence of links on the path are verified before the folder
/// is handed out; disposal deletes the tree without following links.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PrivateScratchDirectory : IDisposable
{
    public const string NamePrefix = "cryostation-test-";
    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";

    public PrivateScratchDirectory()
    {
        var parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(parent) || !System.IO.Path.IsPathFullyQualified(parent))
        {
            throw new InvalidOperationException("The local application data folder is not available.");
        }

        Path = System.IO.Path.Combine(System.IO.Path.GetFullPath(parent), NamePrefix + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(Path) || File.Exists(Path))
        {
            throw new IOException($"The scratch folder {Path} already exists.");
        }

        var owner = CurrentUser;
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in AllowedSids)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        security.CreateDirectory(Path);
        try
        {
            var problems = DescribeProblems(Path);
            if (problems.Count > 0)
            {
                throw new InvalidOperationException($"The scratch folder {Path} is not private: {string.Join("; ", problems)}");
            }
        }
        catch
        {
            DeleteTree(new DirectoryInfo(Path));
            throw;
        }
    }

    /// <summary>The verified private folder (fully qualified, no link on the way to it).</summary>
    public string Path { get; }

    private static SecurityIdentifier CurrentUser
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User ?? throw new InvalidOperationException("The current user has no SID.");
        }
    }

    /// <summary>The only SIDs the folder's DACL may name: the current user, SYSTEM, Administrators.</summary>
    public static IReadOnlyList<string> AllowedSids => [CurrentUser.Value, SystemSid, AdministratorsSid];

    /// <summary>
    /// Every reason <paramref name="path"/> is not a private scratch folder: a link on the folder or
    /// on any folder above it, another owner, an unprotected DACL, an inherited, deny or foreign
    /// rule, or a missing FullControl rule for one of the three allowed SIDs. Empty when private.
    /// </summary>
    public static IReadOnlyList<string> DescribeProblems(string path)
    {
        var problems = new List<string>();
        for (var probe = new DirectoryInfo(path); probe is not null; probe = probe.Parent)
        {
            if (probe.Attributes == (FileAttributes)(-1) || !probe.Attributes.HasFlag(FileAttributes.Directory))
            {
                problems.Add($"{probe.FullName} is not a folder");
            }
            else if (probe.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                problems.Add($"{probe.FullName} is a junction or symbolic link");
            }
        }

        if (problems.Count > 0)
        {
            return problems;
        }

        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var allowed = AllowedSids;
        var owner = security.GetOwner(typeof(SecurityIdentifier))?.Value;
        if (!string.Equals(owner, allowed[0], StringComparison.Ordinal))
        {
            problems.Add($"the owner is {owner ?? "unknown"}");
        }

        if (!security.AreAccessRulesProtected)
        {
            problems.Add("the DACL is not protected");
        }

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        foreach (var rule in rules)
        {
            var sid = rule.IdentityReference.Value;
            if (rule.IsInherited)
            {
                problems.Add($"an inherited rule for {sid}");
            }

            if (rule.AccessControlType != AccessControlType.Allow)
            {
                problems.Add($"a deny rule for {sid}");
            }

            if (!allowed.Contains(sid, StringComparer.Ordinal))
            {
                problems.Add($"a rule for another account, {sid}");
            }
        }

        foreach (var sid in allowed)
        {
            var full = rules.Any(rule =>
                string.Equals(rule.IdentityReference.Value, sid, StringComparison.Ordinal)
                && rule.AccessControlType == AccessControlType.Allow
                && !rule.IsInherited
                && (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl
                && rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)
                && rule.PropagationFlags == PropagationFlags.None);
            if (!full)
            {
                problems.Add($"no inheritable FullControl rule for {sid}");
            }
        }

        return problems;
    }

    public void Dispose() => DeleteTree(new DirectoryInfo(Path));

    // Deletes the tree without following links: a junction or symbolic link is removed itself,
    // never entered.
    private static void DeleteTree(DirectoryInfo directory)
    {
        if (directory.Attributes == (FileAttributes)(-1))
        {
            return;
        }

        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            directory.Delete();
            return;
        }

        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo child)
            {
                DeleteTree(child);
            }
            else
            {
                // A file link is deleted itself; only a plain file has its read-only flag cleared.
                if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                }

                entry.Delete();
            }
        }

        directory.Delete();
    }
}
