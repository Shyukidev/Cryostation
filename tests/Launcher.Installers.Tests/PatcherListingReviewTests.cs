using System.Security.AccessControl;
using System.Security.Principal;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;

namespace Launcher.Installers.Tests;

/// <summary>
/// The q76 security review of ADR 0015 phase 2 (L1, L3): the listing of <c>BepInEx\patchers</c>
/// skips an entry only when it is a file the plan holds, by file ID and at its own location
/// (ordinal), never by collision key; a case-sensitive <c>patchers</c> or folder in it refuses the
/// change; an entry that cannot be listed, inspected or opened refuses the change. A scripted file
/// system wraps the real one to report what this machine cannot produce on its own (two entries
/// with equal keys and different IDs, a case-sensitive flag, an access failure); the real cases run
/// where Windows allows them without administrator rights.
/// </summary>
public sealed class PatcherListingReviewTests
{
    private const string Preloader = "Sample.Preloader.dll";
    private const string PreloaderPath = "patchers/" + InstallerHarness.ModId + "/" + Preloader;

    private const string CaseSensitiveMessage =
        "BepInEx\\patchers or a folder in it treats letter case as significant, so other preloader patchers cannot be checked reliably; nothing was changed.";

    private const string UnreadableMessage =
        "An entry in BepInEx\\patchers could not be read safely, so other preloader patchers cannot be checked; nothing was changed.";

    private static string GamePath(InstallerHarness harness, string bepInExRelative) =>
        Path.Combine(harness.GameRoot, "BepInEx", bepInExRelative.Replace('/', Path.DirectorySeparatorChar));

    private static TestPackage Package(InstallerHarness harness, string version) =>
        PatcherPackagePhase2Tests.Package(
            harness,
            version,
            version == "1.0.0" ? BepInExInstallerLifecycleTests.Version1() : BepInExInstallerLifecycleTests.Version2());

    private static BepInExInstaller Installer(InstallerHarness harness, ListingScript script) =>
        new(new ScriptedFileSystem(harness.GameRoot, script), harness.Store, TestWorkspace.Verify(harness.Workspace), null);

    private static InstallationConflict Duplicate(string path, string? owner = null) =>
        new(path, InstallationConflictKind.DuplicatePatcherElsewhere, owner, null, InstallationPathBase.BepInEx);

    private static FileSystemObjectId IdOf(InstallerHarness harness, string bepInExRelative) =>
        FileSystemObjectId.Parse(harness.SnapshotGame()["BepInEx/" + bepInExRelative].Id);

    private static void AssertRefusedAndUnchanged(InstallerHarness harness, Func<InstallationResult> act, InstallationOutcome outcome, string? message, params InstallationConflict[] conflicts)
    {
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var result = act();
        Assert.Equal(outcome, result.Outcome);
        if (message is not null)
        {
            Assert.Equal(message, result.Message);
        }

        Assert.Equal(conflicts, result.Conflicts);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void TheScriptedFileSystemOnItsOwnChangesNoOutcome()
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers/Other"));
        File.WriteAllText(GamePath(harness, "patchers/Other/A.dll"), "a");
        var installer = Installer(harness, new ListingScript());

        var install = installer.Install(harness.Request(Package(harness, "1.0.0")), TestContext.Current.CancellationToken);
        var check = installer.CheckInstall(harness.Request(Package(harness, "2.0.0")), TestContext.Current.CancellationToken);
        var update = installer.Install(harness.Request(Package(harness, "2.0.0")), TestContext.Current.CancellationToken);

        Assert.True(install.Succeeded, install.Message);
        Assert.True(check.Succeeded, check.Message);
        Assert.True(update.Succeeded, update.Message);
        Assert.Equal(1, update.UnmanagedPatcherEntries);
        Assert.Equal($"{InstallerHarness.ModId} {Preloader} 2.0.0", File.ReadAllText(GamePath(harness, PreloaderPath)));
        BatchFixtures.AssertOwnershipMatchesTree(harness);
    }

    /// <summary>
    /// L1 (b): on a case-sensitive <c>patchers</c>, a leftover <c>SAMPLE-MOD\Sample.Preloader.dll</c>
    /// and the mod's own <c>sample-mod\Sample.Preloader.dll</c> have equal collision keys but are two
    /// files. The leftover is elsewhere unless it is the very file the plan holds, at that path.
    /// </summary>
    [Theory]
    [InlineData("install, another file at an equal key")]
    [InlineData("update, another file at an equal key")]
    [InlineData("update, the held file's ID at another-case path")]
    [InlineData("update, the held file's ID at a long-s path")]
    [InlineData("advance check, the recorded file's ID at another-case path")]
    public void AnEntryWithAnEqualKeyIsElsewhereUnlessItIsTheHeldFileAtItsOwnPath(string scenario)
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers"));
        var folder = scenario.Contains("long-s", StringComparison.Ordinal) ? "ſample-mod" : "SAMPLE-MOD";
        FileSystemObjectId leftoverId;
        if (scenario.StartsWith("install", StringComparison.Ordinal))
        {
            leftoverId = new FileSystemObjectId(IdOf(harness, "patchers").VolumeSerialNumber, 0xDEAD_BEEF);
        }
        else
        {
            Assert.True(harness.Install(Package(harness, "1.0.0")).Succeeded);
            var ownId = IdOf(harness, PreloaderPath);
            leftoverId = scenario.Contains("another file", StringComparison.Ordinal)
                ? new FileSystemObjectId(ownId.VolumeSerialNumber, 0xDEAD_BEEF)
                : ownId;
        }

        var script = new ListingScript();
        script.AddPhantomFile("BepInEx/patchers", folder, Preloader, leftoverId);
        var installer = Installer(harness, script);
        var package = Package(harness, scenario.StartsWith("install", StringComparison.Ordinal) ? "1.0.0" : "2.0.0");
        var expected = Duplicate($"patchers/{folder}/{Preloader}");

        AssertRefusedAndUnchanged(
            harness,
            () => scenario.StartsWith("advance", StringComparison.Ordinal)
                ? installer.CheckInstall(harness.Request(package), TestContext.Current.CancellationToken)
                : installer.Install(harness.Request(package), TestContext.Current.CancellationToken),
            InstallationOutcome.Conflict,
            null,
            expected);
    }

    /// <summary>L1 (a): a case-sensitive <c>patchers</c>, or any folder listed below it, refuses the change.</summary>
    [Theory]
    [InlineData("BepInEx/patchers")]
    [InlineData("BepInEx/patchers/Other")]
    [InlineData("BepInEx/patchers/Other/Deeper")]
    public void ACaseSensitiveListedFolderRefusesTheChange(string folder)
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers/Other/Deeper"));
        File.WriteAllText(GamePath(harness, "patchers/Other/Deeper/A.dll"), "a");
        var script = new ListingScript();
        script.CaseSensitive.Add(folder);
        var installer = Installer(harness, script);
        var package = Package(harness, "1.0.0");

        AssertRefusedAndUnchanged(
            harness,
            () => installer.Install(harness.Request(package), TestContext.Current.CancellationToken),
            InstallationOutcome.Rejected,
            CaseSensitiveMessage);
        AssertRefusedAndUnchanged(
            harness,
            () => installer.CheckInstall(harness.Request(package), TestContext.Current.CancellationToken),
            InstallationOutcome.Rejected,
            CaseSensitiveMessage);
    }

    /// <summary>L3: every failure to list, inspect or open an entry below <c>patchers</c> is caught and refuses the change.</summary>
    [Theory]
    [InlineData("inspect", FileSystemErrorKind.AccessDenied)]
    [InlineData("inspect", FileSystemErrorKind.InUse)]
    [InlineData("inspect", FileSystemErrorKind.InvalidName)]
    [InlineData("open", FileSystemErrorKind.AccessDenied)]
    [InlineData("open", FileSystemErrorKind.InUse)]
    [InlineData("list", FileSystemErrorKind.AccessDenied)]
    [InlineData("list", FileSystemErrorKind.Other)]
    [InlineData("case query", FileSystemErrorKind.Other)]
    public void AnEntryThatCannotBeReadRefusesTheChange(string step, FileSystemErrorKind kind)
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers/Other"));
        File.WriteAllText(GamePath(harness, "patchers/Other/A.dll"), "a");
        var script = new ListingScript();
        var failure = new InstallationFileSystemException(kind, "Injected failure.");
        switch (step)
        {
            case "inspect":
                script.Failures.Add(("inspect", "BepInEx/patchers/Other"), failure);
                break;
            case "open":
                script.Failures.Add(("open", "BepInEx/patchers/Other"), failure);
                break;
            case "list":
                script.Failures.Add(("list", "BepInEx/patchers/Other"), failure);
                break;
            default:
                script.Failures.Add(("case", "BepInEx/patchers/Other"), failure);
                break;
        }

        var installer = Installer(harness, script);
        var package = Package(harness, "1.0.0");

        AssertRefusedAndUnchanged(
            harness,
            () => installer.Install(harness.Request(package), TestContext.Current.CancellationToken),
            InstallationOutcome.Rejected,
            UnreadableMessage);
        AssertRefusedAndUnchanged(
            harness,
            () => installer.CheckInstall(harness.Request(package), TestContext.Current.CancellationToken),
            InstallationOutcome.Rejected,
            UnreadableMessage);
        Assert.False(Directory.Exists(GamePath(harness, "patchers/" + InstallerHarness.ModId)));
    }

    /// <summary>L1 (a) on a real case-sensitive folder, where Windows allows one without administrator rights.</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("leftover in another case")]
    public void ARealCaseSensitivePatchersFolderIsRefused(string content)
    {
        using var harness = new InstallerHarness();
        var patchers = Directory.CreateDirectory(GamePath(harness, "patchers")).FullName;
        Assert.SkipUnless(
            FileSystemLinks.TryEnableCaseSensitivity(patchers),
            "Per-directory case sensitivity cannot be turned on here without installing a Windows feature.");
        if (content != "empty")
        {
            Directory.CreateDirectory(GamePath(harness, "patchers/SAMPLE-MOD"));
            File.WriteAllText(GamePath(harness, "patchers/SAMPLE-MOD/" + Preloader), "an older manual copy");
        }

        var before = BepInExInstallerTransactionTests.Capture(harness);
        var result = harness.Install(Package(harness, "1.0.0"));

        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
        Assert.False(result.Succeeded);
        if (content == "empty")
        {
            Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
            Assert.Equal(CaseSensitiveMessage, result.Message);
        }
        else
        {
            // Refused either way: by the unrecorded mod folder (if the name lookup matched it) or by the
            // case-sensitive listing. Never a second copy beside the leftover.
            Assert.True(
                result.Outcome == InstallationOutcome.Rejected
                    || result.Conflicts.Contains(new InstallationConflict(
                        "patchers/" + InstallerHarness.ModId, InstallationConflictKind.UnmanagedPatcherFolder, null, null, InstallationPathBase.BepInEx)),
                $"{result.Outcome}: {result.Message}");
            Assert.Equal(["SAMPLE-MOD"], Directory.EnumerateDirectories(patchers).Select(Path.GetFileName));
        }
    }

    /// <summary>L3 on a real folder that the current user may not list (a deny entry the owner can add and remove).</summary>
    [Fact]
    public void AFolderInPatchersThatCannotBeListedRefusesTheChange()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Access control lists are a Windows feature.");
            return;
        }

        using var harness = new InstallerHarness();
        var locked = Directory.CreateDirectory(GamePath(harness, "patchers/Locked"));
        File.WriteAllText(Path.Combine(locked.FullName, "Hidden.dll"), "not readable");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = locked.GetAccessControl();
        security.AddAccessRule(deny);
        locked.SetAccessControl(security);
        InstallationResult result;
        InstallationResult check;
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => locked.EnumerateFiles().ToList());
            var package = Package(harness, "1.0.0");
            check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
            result = harness.Install(package);
        }
        finally
        {
            var restored = locked.GetAccessControl();
            restored.RemoveAccessRuleSpecific(deny);
            locked.SetAccessControl(restored);
        }

        Assert.Equal(InstallationOutcome.Rejected, check.Outcome);
        Assert.Equal(UnreadableMessage, check.Message);
        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(UnreadableMessage, result.Message);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }
}

/// <summary>What the scripted file system reports beyond the real one, by path below the game root.</summary>
internal sealed class ListingScript
{
    /// <summary>Folders (paths below the game root) that report themselves case-sensitive.</summary>
    public HashSet<string> CaseSensitive { get; } = new(StringComparer.Ordinal);

    /// <summary>Failures by step (<c>inspect</c>, <c>open</c>, <c>list</c>, <c>case</c>) and entry path.</summary>
    public Dictionary<(string Step, string Path), InstallationFileSystemException> Failures { get; } = [];

    /// <summary>Entries that exist only in the listing, by folder path and ordinal name.</summary>
    public Dictionary<string, Dictionary<string, PhantomEntry>> Phantoms { get; } = new(StringComparer.Ordinal);

    public void AddPhantomFile(string folder, string subfolder, string file, FileSystemObjectId fileId)
    {
        var child = new PhantomEntry(
            new FileSystemEntry(FileSystemEntryKind.Directory, new FileSystemObjectId(fileId.VolumeSerialNumber, 0xFEED_F00D), 0, 1, false),
            new Dictionary<string, PhantomEntry>(StringComparer.Ordinal)
            {
                [file] = new(new FileSystemEntry(FileSystemEntryKind.File, fileId, 5, 1, false), null)
            });
        if (!Phantoms.TryGetValue(folder, out var entries))
        {
            Phantoms[folder] = entries = new Dictionary<string, PhantomEntry>(StringComparer.Ordinal);
        }

        entries.Add(subfolder, child);
    }

    public void ThrowIfScripted(string step, string? path)
    {
        if (path is not null && Failures.TryGetValue((step, path), out var failure))
        {
            throw failure;
        }
    }
}

internal sealed record PhantomEntry(FileSystemEntry Entry, Dictionary<string, PhantomEntry>? Children);

/// <summary>
/// The real file system, with the script applied below one game root. Every directory and file it
/// returns is wrapped, and unwrapped again where the real implementation needs its own handle.
/// </summary>
internal sealed class ScriptedFileSystem(string gameRoot, ListingScript script) : IInstallationFileSystem
{
    private readonly WindowsInstallationFileSystem _inner = new();

    public ISecureRootDirectory OpenRoot(string fullPath)
    {
        var inner = _inner.OpenRoot(fullPath);
        var isGame = string.Equals(Path.GetFullPath(fullPath).TrimEnd('\\'), Path.GetFullPath(gameRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        return new ScriptedDirectory(inner, isGame ? string.Empty : null, script);
    }

    internal static ISecureDirectory Unwrap(ISecureDirectory directory) =>
        directory is ScriptedDirectory scripted ? scripted.Inner : directory;
}

internal sealed class ScriptedDirectory(ISecureDirectory inner, string? path, ListingScript script) : ISecureRootDirectory
{
    public ISecureDirectory Inner => inner;

    public FileSystemObjectId Id => inner.Id;

    public IReadOnlyList<FileSystemObjectId> AncestorIds => inner is ISecureRootDirectory root ? root.AncestorIds : [];

    private string? Child(string name) => path is null ? null : path.Length == 0 ? name : path + "/" + name;

    private Dictionary<string, PhantomEntry>? Phantoms =>
        path is not null && script.Phantoms.TryGetValue(path, out var entries) ? entries : null;

    public FileSystemEntry? Inspect(string name)
    {
        script.ThrowIfScripted("inspect", Child(name));
        return Phantoms is { } phantoms && phantoms.TryGetValue(name, out var phantom) ? phantom.Entry : inner.Inspect(name);
    }

    public void SetHiddenDirectory(string name, FileSystemObjectId expectedId) => inner.SetHiddenDirectory(name, expectedId);

    public ISecureDirectory OpenDirectory(string name)
    {
        script.ThrowIfScripted("open", Child(name));
        if (Phantoms is { } phantoms && phantoms.TryGetValue(name, out var phantom))
        {
            return new PhantomDirectory(phantom);
        }

        return new ScriptedDirectory(inner.OpenDirectory(name), Child(name), script);
    }

    public ISecureDirectory CreateDirectory(string name) => new ScriptedDirectory(inner.CreateDirectory(name), Child(name), script);

    public ISecureDirectory CreateDirectoryForMove(string name) => new ScriptedDirectory(inner.CreateDirectoryForMove(name), Child(name), script);

    public void MoveTo(ISecureDirectory destination, string name) => inner.MoveTo(ScriptedFileSystem.Unwrap(destination), name);

    public ISecureFile OpenFile(string name) => new ScriptedFile(inner.OpenFile(name));

    public ISecureFile OpenFileForRead(string name) => new ScriptedFile(inner.OpenFileForRead(name));

    public ISecureFile CreateFile(string name) => new ScriptedFile(inner.CreateFile(name));

    public ISecureFile OpenOrCreateGuardFile(string name) => new ScriptedFile(inner.OpenOrCreateGuardFile(name));

    public ISecureFile OpenGuardFile(string name) => new ScriptedFile(inner.OpenGuardFile(name));

    public ISecureFile OpenOrCreateExclusiveFile(string name) => new ScriptedFile(inner.OpenOrCreateExclusiveFile(name));

    public DirectoryRemovalResult RemoveEmptyDirectory(string name, FileSystemObjectId expectedId) => inner.RemoveEmptyDirectory(name, expectedId);

    public IReadOnlyList<string> ListNames(int maxEntries)
    {
        script.ThrowIfScripted("list", path);
        return [.. inner.ListNames(maxEntries), .. Phantoms?.Keys ?? Enumerable.Empty<string>()];
    }

    public bool IsCaseSensitive()
    {
        script.ThrowIfScripted("case", path);
        return (path is not null && script.CaseSensitive.Contains(path)) || inner.IsCaseSensitive();
    }

    public void Dispose() => inner.Dispose();
}

internal sealed class ScriptedFile(ISecureFile inner) : ISecureFile
{
    public FileSystemEntry Describe() => inner.Describe();

    public int Read(Span<byte> buffer, long fileOffset) => inner.Read(buffer, fileOffset);

    public void Write(ReadOnlySpan<byte> buffer, long fileOffset) => inner.Write(buffer, fileOffset);

    public void Flush() => inner.Flush();

    public void MoveTo(ISecureDirectory destination, string name) => inner.MoveTo(ScriptedFileSystem.Unwrap(destination), name);

    public void Delete() => inner.Delete();

    public void Dispose() => inner.Dispose();
}

/// <summary>A folder that exists only in the listing: it can be listed and inspected, nothing else.</summary>
internal sealed class PhantomDirectory(PhantomEntry entry) : ISecureDirectory
{
    private Dictionary<string, PhantomEntry> Children => entry.Children ?? [];

    public FileSystemObjectId Id => entry.Entry.Id;

    public FileSystemEntry? Inspect(string name) => Children.TryGetValue(name, out var child) ? child.Entry : null;

    public IReadOnlyList<string> ListNames(int maxEntries) => [.. Children.Keys.Take(maxEntries + 1)];

    public bool IsCaseSensitive() => false;

    public ISecureDirectory OpenDirectory(string name) =>
        Children.TryGetValue(name, out var child) && child.Children is not null
            ? new PhantomDirectory(child)
            : throw new InstallationFileSystemException(FileSystemErrorKind.WrongKind, "Not a folder.");

    public void SetHiddenDirectory(string name, FileSystemObjectId expectedId) => throw new NotSupportedException();

    public ISecureDirectory CreateDirectory(string name) => throw new NotSupportedException();

    public ISecureDirectory CreateDirectoryForMove(string name) => throw new NotSupportedException();

    public void MoveTo(ISecureDirectory destination, string name) => throw new NotSupportedException();

    public ISecureFile OpenFile(string name) => throw new NotSupportedException();

    public ISecureFile OpenFileForRead(string name) => throw new NotSupportedException();

    public ISecureFile CreateFile(string name) => throw new NotSupportedException();

    public ISecureFile OpenOrCreateGuardFile(string name) => throw new NotSupportedException();

    public ISecureFile OpenGuardFile(string name) => throw new NotSupportedException();

    public ISecureFile OpenOrCreateExclusiveFile(string name) => throw new NotSupportedException();

    public DirectoryRemovalResult RemoveEmptyDirectory(string name, FileSystemObjectId expectedId) => throw new NotSupportedException();

    public void Dispose()
    {
    }
}
