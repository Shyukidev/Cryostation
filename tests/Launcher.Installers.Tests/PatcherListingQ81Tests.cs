using System.Security.AccessControl;
using System.Security.Principal;
using Launcher.Core.Installations;

namespace Launcher.Installers.Tests;

/// <summary>
/// The q81 re-review of the <c>BepInEx\patchers</c> listing (ADR 0015, section 8). L1: the advance
/// check of an update drops the conflicts at the mod's own paths, so a listing refusal that was
/// swallowed because of them must still refuse the check. L2: BepInEx 5 matches <c>*.dll</c> against
/// 8.3 short names too, so every file it may load counts for O5 and O6. And a missing
/// <c>patchers</c> is never created inside a case-sensitive <c>BepInEx</c>.
/// </summary>
public sealed class PatcherListingQ81Tests
{
    private const string Preloader = "Sample.Preloader.dll";
    private const string PreloaderPath = "patchers/" + InstallerHarness.ModId + "/" + Preloader;

    private const string CaseSensitiveMessage =
        "BepInEx\\patchers or a folder in it treats letter case as significant, so other preloader patchers cannot be checked reliably; nothing was changed.";

    private const string UnreadableMessage =
        "An entry in BepInEx\\patchers could not be read safely, so other preloader patchers cannot be checked; nothing was changed.";

    private const string CaseSensitiveBepInExMessage =
        "The BepInEx folder treats letter case as significant, so preloader patchers placed in it could not be checked reliably; nothing was changed.";

    private const string BepInExCaseQueryMessage =
        "The BepInEx folder could not be checked for how it treats letter case, so a folder for preloader patchers cannot be created safely; nothing was changed.";

    private static string GamePath(InstallerHarness harness, string bepInExRelative) =>
        Path.Combine(harness.GameRoot, "BepInEx", bepInExRelative.Replace('/', Path.DirectorySeparatorChar));

    private static TestPackage Package(InstallerHarness harness, string version) =>
        PatcherPackagePhase2Tests.Package(
            harness,
            version,
            version == "1.0.0" ? BepInExInstallerLifecycleTests.Version1() : BepInExInstallerLifecycleTests.Version2());

    private static BepInExInstaller Installer(InstallerHarness harness, ListingScript script) =>
        new(new ScriptedFileSystem(harness.GameRoot, script), harness.Store, TestWorkspace.Verify(harness.Workspace), null);

    private static void AssertRejectedAndUnchanged(InstallerHarness harness, Func<InstallationResult> act, string message)
    {
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var result = act();
        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(message, result.Message);
        Assert.Empty(result.Conflicts);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    /// <summary>
    /// Turns on per-directory case sensitivity for an empty folder and proves it with a probe file.
    /// <c>fsutil</c> exits with 0 even when it refuses (a folder that is not empty), so its exit code
    /// alone is not trusted here.
    /// </summary>
    private static bool TryEnableCaseSensitivityProven(string emptyDirectory)
    {
        Assert.Empty(Directory.EnumerateFileSystemEntries(emptyDirectory));
        if (!FileSystemLinks.TryEnableCaseSensitivity(emptyDirectory))
        {
            return false;
        }

        var probe = Path.Combine(emptyDirectory, "probe");
        File.WriteAllText(probe, "probe");
        try
        {
            return !File.Exists(Path.Combine(emptyDirectory, "PROBE"));
        }
        finally
        {
            File.Delete(probe);
        }
    }

    /// <summary>
    /// Installs 1.0.0 and adds <c>patchers\Other\A.dll</c>. Version 2.0.0 keeps <c>Sample.dll</c>,
    /// <c>readme.txt</c> and the preloader at their paths, so the advance check meets them as
    /// unmanaged files at the mod's own paths: conflicts it drops afterwards.
    /// </summary>
    private static void InstallVersion1WithOtherFolder(InstallerHarness harness)
    {
        var installed = harness.Install(Package(harness, "1.0.0"));
        Assert.True(installed.Succeeded, installed.Message);
        Directory.CreateDirectory(GamePath(harness, "patchers/Other"));
        File.WriteAllText(GamePath(harness, "patchers/Other/A.dll"), "a");
    }

    /// <summary>The fixture alone: the update's advance check passes and counts the other patcher.</summary>
    [Fact]
    public void WithoutARefusalTheAdvanceCheckOfTheUpdateProceeds()
    {
        using var harness = new InstallerHarness();
        InstallVersion1WithOtherFolder(harness);

        var check = Installer(harness, new ListingScript()).CheckInstall(harness.Request(Package(harness, "2.0.0")), TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, check.Outcome);
        Assert.Equal(1, check.UnmanagedPatcherEntries);
    }

    /// <summary>L1 with a scripted refusal: the advance check and the update itself both refuse.</summary>
    [Theory]
    [InlineData("case-sensitive")]
    [InlineData("unlistable")]
    public void AListingRefusalBesideTheModsOwnFilesRefusesTheAdvanceCheck(string refusal)
    {
        using var harness = new InstallerHarness();
        InstallVersion1WithOtherFolder(harness);
        var script = new ListingScript();
        if (refusal == "case-sensitive")
        {
            script.CaseSensitive.Add("BepInEx/patchers/Other");
        }
        else
        {
            script.Failures.Add(("list", "BepInEx/patchers/Other"), new InstallationFileSystemException(FileSystemErrorKind.AccessDenied, "Injected failure."));
        }

        var installer = Installer(harness, script);
        var package = Package(harness, "2.0.0");
        var message = refusal == "case-sensitive" ? CaseSensitiveMessage : UnreadableMessage;

        AssertRejectedAndUnchanged(harness, () => installer.CheckInstall(harness.Request(package), TestContext.Current.CancellationToken), message);
        AssertRejectedAndUnchanged(harness, () => installer.Install(harness.Request(package), TestContext.Current.CancellationToken), message);
        Assert.Equal($"{InstallerHarness.ModId} {Preloader} 1.0.0", File.ReadAllText(GamePath(harness, PreloaderPath)));
    }

    /// <summary>L1 on a real case-sensitive <c>patchers\Other</c>, where Windows allows one without administrator rights.</summary>
    [Fact]
    public void ARealCaseSensitiveFolderInPatchersRefusesTheAdvanceCheckOfAnUpdate()
    {
        using var harness = new InstallerHarness();
        Assert.True(harness.Install(Package(harness, "1.0.0")).Succeeded);
        var other = Directory.CreateDirectory(GamePath(harness, "patchers/Other")).FullName;
        Assert.SkipUnless(
            TryEnableCaseSensitivityProven(other),
            "Per-directory case sensitivity cannot be turned on here without installing a Windows feature.");
        File.WriteAllText(Path.Combine(other, "A.dll"), "a");
        var package = Package(harness, "2.0.0");

        AssertRejectedAndUnchanged(harness, () => harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken), CaseSensitiveMessage);
        AssertRejectedAndUnchanged(harness, () => harness.Install(package), CaseSensitiveMessage);
    }

    /// <summary>L1 on a real folder in <c>patchers</c> that the current user may not list (a deny entry the owner can add and remove).</summary>
    [Fact]
    public void ARealUnlistableFolderInPatchersRefusesTheAdvanceCheckOfAnUpdate()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Access control lists are a Windows feature.");
            return;
        }

        using var harness = new InstallerHarness();
        InstallVersion1WithOtherFolder(harness);
        var locked = new DirectoryInfo(GamePath(harness, "patchers/Other"));
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = locked.GetAccessControl();
        security.AddAccessRule(deny);
        locked.SetAccessControl(security);
        InstallationResult check;
        InstallationResult update;
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => locked.EnumerateFiles().ToList());
            var package = Package(harness, "2.0.0");
            check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
            update = harness.Install(package);
        }
        finally
        {
            var restored = locked.GetAccessControl();
            restored.RemoveAccessRuleSpecific(deny);
            locked.SetAccessControl(restored);
        }

        Assert.Equal(InstallationOutcome.Rejected, check.Outcome);
        Assert.Equal(UnreadableMessage, check.Message);
        Assert.Equal(InstallationOutcome.Rejected, update.Outcome);
        Assert.Equal(UnreadableMessage, update.Message);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    /// <summary>L2: which names BepInEx 5 may load from <c>patchers</c> through <c>*.dll</c>, short names included.</summary>
    [Theory]
    [InlineData("A.dll", true)]
    [InlineData("A.DLL", true)]
    [InlineData("A.dllx", true)]
    [InlineData("A.Dll_old", true)]
    [InlineData("A.dll2", true)]
    [InlineData("A.d ll", true)]
    [InlineData("A. dll", true)]
    [InlineData("A.ｄll", true)]
    [InlineData("A.b.dll", true)]
    [InlineData(".dll", true)]
    [InlineData("A.dl", false)]
    [InlineData("A.d", false)]
    [InlineData("A.dll.txt", false)]
    [InlineData("A.dlk", false)]
    [InlineData("A.xdll", false)]
    [InlineData("A.d_ll", false)]
    [InlineData("A.txt", false)]
    [InlineData("Adll", false)]
    [InlineData("A.", false)]
    public void ANameCountsWhenItsShortExtensionCouldBeDll(string name, bool loadable)
    {
        Assert.Equal(loadable, InstallationPlanner.IsLoadablePatcherName(name));
    }

    [Theory]
    [InlineData("Sample.Preloader.dll", "Sample.Preloader.dll")]
    [InlineData("Sample.Preloader.dll_old", "Sample.Preloader.dll")]
    [InlineData("SAMPLE.PRELOADER.DLLX", "SAMPLE.PRELOADER.dll")]
    [InlineData("Sample.Preloader.dll.txt", "Sample.Preloader.dll.txt")]
    [InlineData("Sample.Preloader", "Sample.Preloader")]
    public void APatcherNameIsComparedByItsStemAndDll(string name, string key)
    {
        Assert.Equal(key, InstallationPlanner.PatcherNameKey(name));
    }

    /// <summary>L2, O5: a renamed copy of the planned patcher that BepInEx would still load is a duplicate.</summary>
    [Theory]
    [InlineData("Sample.Preloader.dllx")]
    [InlineData("SAMPLE.PRELOADER.Dll_old")]
    [InlineData("Sample.Preloader.d ll")]
    public void ALoadableRenamedCopyOfThePlannedPatcherIsADuplicate(string name)
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers/Other"));
        File.WriteAllText(GamePath(harness, "patchers/Other/" + name), "an older manual copy");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var package = Package(harness, "1.0.0");
        var expected = new InstallationConflict(
            "patchers/Other/" + name, InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx);

        var check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
        var install = harness.Install(package);

        Assert.Equal(InstallationOutcome.Conflict, check.Outcome);
        Assert.Equal([expected], check.Conflicts);
        Assert.Equal(InstallationOutcome.Conflict, install.Outcome);
        Assert.Equal([expected], install.Conflicts);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    /// <summary>L2, O6: other files BepInEx may load are counted; names it never loads are not, and nothing blocks.</summary>
    [Fact]
    public void EveryLoadableUnmanagedFileIsCounted()
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers/Other"));
        foreach (var name in new[] { "A.dll", "B.dllx", "C.DLL_old", "D.d ll", "E.ｄll", "F.dl", "G.dll.txt", "H.txt", "I" })
        {
            File.WriteAllText(GamePath(harness, "patchers/Other/" + name), name);
        }

        var package = Package(harness, "1.0.0");
        var check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
        var install = harness.Install(package);

        Assert.True(check.Succeeded, check.Message);
        Assert.Equal(5, check.UnmanagedPatcherEntries);
        Assert.True(install.Succeeded, install.Message);
        Assert.Equal(5, install.UnmanagedPatcherEntries);
        Assert.Equal(9, Directory.EnumerateFiles(GamePath(harness, "patchers/Other")).Count());
    }

    /// <summary>A missing <c>patchers</c> is not created inside a case-sensitive <c>BepInEx</c> (scripted flag and failed query).</summary>
    [Theory]
    [InlineData("case-sensitive")]
    [InlineData("query fails")]
    public void AMissingPatchersFolderIsNotCreatedInACaseSensitiveBepInEx(string state)
    {
        using var harness = new InstallerHarness();
        Assert.False(Directory.Exists(GamePath(harness, "patchers")));
        var script = new ListingScript();
        if (state == "case-sensitive")
        {
            script.CaseSensitive.Add("BepInEx");
        }
        else
        {
            script.Failures.Add(("case", "BepInEx"), new InstallationFileSystemException(FileSystemErrorKind.Other, "Injected failure."));
        }

        var installer = Installer(harness, script);
        var package = Package(harness, "1.0.0");
        var message = state == "case-sensitive" ? CaseSensitiveBepInExMessage : BepInExCaseQueryMessage;

        AssertRejectedAndUnchanged(harness, () => installer.CheckInstall(harness.Request(package), TestContext.Current.CancellationToken), message);
        AssertRejectedAndUnchanged(harness, () => installer.Install(harness.Request(package), TestContext.Current.CancellationToken), message);
        Assert.False(Directory.Exists(GamePath(harness, "patchers")));
    }

    /// <summary>The same on a real case-sensitive <c>BepInEx</c> folder; a plugin-only mod is unaffected.</summary>
    [Fact]
    public void ARealCaseSensitiveBepInExFolderGetsNoPatchersFolder()
    {
        using var harness = new InstallerHarness();
        var bepInEx = Path.Combine(harness.GameRoot, "BepInEx");
        var aside = Path.Combine(harness.GameRoot, "BepInEx.aside");
        Directory.Move(bepInEx, aside);
        Directory.CreateDirectory(bepInEx);
        var enabled = TryEnableCaseSensitivityProven(bepInEx);
        foreach (var child in Directory.EnumerateDirectories(aside).ToList())
        {
            Directory.Move(child, Path.Combine(bepInEx, Path.GetFileName(child)));
        }

        Directory.Delete(aside);
        Assert.SkipUnless(enabled, "Per-directory case sensitivity cannot be turned on here without installing a Windows feature.");
        var package = Package(harness, "1.0.0");

        AssertRejectedAndUnchanged(harness, () => harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken), CaseSensitiveBepInExMessage);
        AssertRejectedAndUnchanged(harness, () => harness.Install(package), CaseSensitiveBepInExMessage);
        Assert.False(Directory.Exists(GamePath(harness, "patchers")));

        var pluginOnly = harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1()));
        Assert.True(pluginOnly.Succeeded, pluginOnly.Message);
        Assert.False(Directory.Exists(GamePath(harness, "patchers")));
    }

    /// <summary>An existing case-insensitive <c>patchers</c> inside a case-sensitive <c>BepInEx</c> is listed as before.</summary>
    [Fact]
    public void AnExistingCaseInsensitivePatchersFolderIsUsedInsideACaseSensitiveBepInEx()
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers"));
        var script = new ListingScript();
        script.CaseSensitive.Add("BepInEx");

        var result = Installer(harness, script).Install(harness.Request(Package(harness, "1.0.0")), TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(File.Exists(GamePath(harness, PreloaderPath)));
    }
}
