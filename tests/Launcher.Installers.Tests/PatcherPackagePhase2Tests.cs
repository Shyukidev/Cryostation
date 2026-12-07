using System.Text.Json.Nodes;
using Launcher.Catalog;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;

namespace Launcher.Installers.Tests;

/// <summary>
/// ADR 0015 phase 2 at the installer boundary: <c>patchers</c> files are placed below
/// <c>BepInEx\patchers\&lt;modId&gt;</c>, recorded with the <c>bepinex</c> base, and handled by
/// update, uninstall, verify, repair, batches, rollback and recovery exactly like plugin files.
/// The O4 to O6 rules (unrecorded mod folder, same-name preloader elsewhere, unmanaged count) and
/// the loader floor (O3) are checked here; crash-host cases P1 to P5 are at the end.
/// </summary>
public sealed class PatcherPackagePhase2Tests
{
    private const string Preloader = "Sample.Preloader.dll";
    private const string ModFolder = "patchers/" + InstallerHarness.ModId;
    private const string PreloaderPath = ModFolder + "/" + Preloader;

    private static readonly InstallationCheckpointKind[] Boundaries =
    [
        InstallationCheckpointKind.Staged,
        InstallationCheckpointKind.OperationStarted,
        InstallationCheckpointKind.DirectoryStagedBeforeIdentity,
        InstallationCheckpointKind.DirectoryMovedBeforeReopen,
        InstallationCheckpointKind.OperationApplied,
        InstallationCheckpointKind.OperationRecorded,
        InstallationCheckpointKind.BeforeCommit,
        InstallationCheckpointKind.Committed
    ];

    /// <summary>A v2 package with the given plugin files and one preloader with the given name.</summary>
    internal static TestPackage Package(
        InstallerHarness harness,
        string version,
        Dictionary<string, byte[]> plugins,
        string modId = InstallerHarness.ModId,
        string name = Preloader)
    {
        var preloader = InstallerHarness.Content($"{modId} {name} {version}");
        var source = "patchers/" + name;
        return harness.Package(
            version,
            plugins,
            manifest =>
            {
                manifest["schemaVersion"] = 2;
                manifest["files"]!.AsArray().Add(new JsonObject
                {
                    ["source"] = source,
                    ["root"] = "patchers",
                    ["destination"] = $"{modId}/{name}",
                    ["sizeBytes"] = preloader.Length,
                    ["sha256"] = InstallerHarness.Sha256(preloader)
                });
            },
            modId,
            new Dictionary<string, byte[]> { [source] = preloader });
    }

    private static string GamePath(InstallerHarness harness, string bepInExRelative) =>
        Path.Combine(harness.GameRoot, "BepInEx", bepInExRelative.Replace('/', Path.DirectorySeparatorChar));

    private static void SetLoader(InstallerHarness harness, Version version) =>
        File.WriteAllBytes(GamePath(harness, "core/BepInEx.dll"), InstallerHarness.CreateAssembly("BepInEx", version));

    private static InstallationConflict Patcher(string path, InstallationConflictKind kind, string? owner = null) =>
        new(path, kind, owner, null, InstallationPathBase.BepInEx);

    private static List<string> Directories(InstallerHarness harness) =>
        harness.Store.LoadTarget(harness.TargetId).Directories
            .Select(directory => $"{directory.Base} {directory.Path}").Order(StringComparer.Ordinal).ToList();

    private static List<string> Files(InstallerHarness harness) =>
        harness.Store.LoadTarget(harness.TargetId).Files
            .Select(file => $"{file.Base} {file.Path} {file.ModId}").Order(StringComparer.Ordinal).ToList();

    private static void AssertRefusedAndUnchanged(
        InstallerHarness harness,
        Func<InstallationResult> act,
        InstallationOutcome outcome,
        params InstallationConflict[] conflicts)
    {
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var result = act();
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(conflicts, result.Conflicts);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    // Install and uninstall ..............................................................

    [Fact]
    public void AMissingPatchersFolderIsCreatedRecordedAndRemovedAgainByTheUninstall()
    {
        using var harness = new InstallerHarness();
        var empty = harness.SnapshotGame();
        Assert.False(Directory.Exists(GamePath(harness, "patchers")));
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());

        var result = harness.Install(package);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(0, result.UnmanagedPatcherEntries);
        Assert.Equal($"{InstallerHarness.ModId} {Preloader} 1.0.0", File.ReadAllText(GamePath(harness, PreloaderPath)));
        Assert.Contains($"BepInEx {PreloaderPath} {InstallerHarness.ModId}", Files(harness));
        Assert.Equal(
            ["BepInEx patchers", $"BepInEx {ModFolder}", "Plugins SampleMod", "Plugins SampleMod/config"],
            Directories(harness));
        BatchFixtures.AssertOwnershipMatchesTree(harness);

        Assert.True(harness.Uninstall().Succeeded);
        Assert.Equal(empty, harness.SnapshotGame());
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Files);
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Directories);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void AnExistingPatchersFolderIsUsedButNeitherRecordedNorRemoved()
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers"));
        var empty = harness.SnapshotGame();

        Assert.True(harness.Install(Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
        Assert.DoesNotContain("BepInEx patchers", Directories(harness));
        Assert.Contains($"BepInEx {ModFolder}", Directories(harness));

        Assert.True(harness.Uninstall().Succeeded);
        // The same folder (same file ID) is still there, empty.
        Assert.Equal(empty, harness.SnapshotGame());
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void ACreatedFolderThatHoldsSomethingElseIsLeftInPlaceAndStaysRecordedAsCreated()
    {
        using var harness = new InstallerHarness();
        var empty = harness.SnapshotGame();
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        Assert.True(harness.Install(package).Succeeded);
        File.WriteAllText(GamePath(harness, ModFolder + "/notes.txt"), "the user's own file");

        Assert.True(harness.Uninstall().Succeeded);

        // The unchanged removal rule: a created folder that is not empty is kept, with its record.
        Assert.False(File.Exists(GamePath(harness, PreloaderPath)));
        Assert.Equal("the user's own file", File.ReadAllText(GamePath(harness, ModFolder + "/notes.txt")));
        Assert.Equal(["BepInEx patchers", $"BepInEx {ModFolder}"], Directories(harness));
        harness.AssertWorkspaceClean();

        // So the recorded folder (same file ID) is used again, and goes once it is empty.
        Assert.True(harness.Install(package).Succeeded);
        File.Delete(GamePath(harness, ModFolder + "/notes.txt"));
        Assert.True(harness.Uninstall().Succeeded);
        Assert.Equal(empty, harness.SnapshotGame());
        Assert.Empty(Directories(harness));
    }

    [Theory]
    [InlineData("junction")]
    [InlineData("file")]
    public void APatchersEntryThatIsNotAPlainFolderIsAConflictAndNothingChanges(string kind)
    {
        using var harness = new InstallerHarness();
        var outside = Directory.CreateDirectory(Path.Combine(harness.Root, "outside")).FullName;
        InstallationConflictKind expected;
        if (kind == "junction")
        {
            Assert.SkipUnless(
                FileSystemLinks.TryCreateDirectoryLink(GamePath(harness, "patchers"), outside),
                "Directory links cannot be created on this machine.");
            expected = InstallationConflictKind.ReparsePoint;
        }
        else
        {
            File.WriteAllText(GamePath(harness, "patchers"), "a file where the folder belongs");
            expected = InstallationConflictKind.UnexpectedFile;
        }

        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        var outsideBefore = InstallerHarness.Snapshot(outside);
        AssertRefusedAndUnchanged(harness, () => harness.Install(package), InstallationOutcome.Conflict, Patcher("patchers", expected));
        Assert.Equal(outsideBefore, InstallerHarness.Snapshot(outside));
    }

    [Fact]
    public void ARecordedModFolderThatWasReplacedByAnotherFolderIsRefused()
    {
        using var harness = new InstallerHarness();
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        Assert.True(harness.Install(package).Succeeded);
        File.WriteAllText(GamePath(harness, ModFolder + "/notes.txt"), "the user's own file");
        Assert.True(harness.Uninstall().Succeeded);
        Assert.Contains($"BepInEx {ModFolder}", Directories(harness));
        // Another folder of the same name, put there later: the record names the old folder's file ID.
        Directory.Delete(GamePath(harness, ModFolder), recursive: true);
        Directory.CreateDirectory(GamePath(harness, ModFolder));

        AssertRefusedAndUnchanged(
            harness,
            () => harness.Install(package),
            InstallationOutcome.Conflict,
            Patcher(ModFolder, InstallationConflictKind.UnmanagedPatcherFolder));
    }

    [Theory]
    [InlineData(InstallerHarness.ModId)]
    [InlineData("SAMPLE-MOD")]
    public void AnUnrecordedFolderForTheModInPatchersIsRefused(string folder)
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers/" + folder));
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());

        AssertRefusedAndUnchanged(
            harness,
            () => harness.Install(package),
            InstallationOutcome.Conflict,
            Patcher(ModFolder, InstallationConflictKind.UnmanagedPatcherFolder));
        Assert.Equal(InstallationOutcome.Conflict, harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken).Outcome);
    }

    [Theory]
    [InlineData("patchers/Other/Sample.Preloader.dll")]
    [InlineData("patchers/sample.preloader.DLL")]
    [InlineData("patchers/a/b/c/Sample.Preloader.dll")]
    public void APreloaderWithTheSameNameElsewhereInPatchersIsRefused(string elsewhere)
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(Path.GetDirectoryName(GamePath(harness, elsewhere))!);
        File.WriteAllText(GamePath(harness, elsewhere), "an older manual copy");
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());

        AssertRefusedAndUnchanged(
            harness,
            () => harness.Install(package),
            InstallationOutcome.Conflict,
            Patcher(elsewhere, InstallationConflictKind.DuplicatePatcherElsewhere));
    }

    [Fact]
    public void AnotherInstalledModWithASameNamedPreloaderIsAlsoADuplicate()
    {
        using var harness = new InstallerHarness();
        Assert.True(harness.Install(Package(harness, "1.0.0", [], "alpha")).Succeeded);
        var beta = Package(harness, "1.0.0", [], "beta");

        AssertRefusedAndUnchanged(
            harness,
            () => harness.Install(beta),
            InstallationOutcome.Conflict,
            Patcher("patchers/alpha/" + Preloader, InstallationConflictKind.DuplicatePatcherElsewhere, "alpha"));
    }

    [Fact]
    public void OtherUnmanagedPatchersAreCountedButDoNotBlock()
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers/Other"));
        File.WriteAllText(GamePath(harness, "patchers/Other/A.dll"), "a");
        File.WriteAllText(GamePath(harness, "patchers/B.DLL"), "b");
        File.WriteAllText(GamePath(harness, "patchers/readme.txt"), "not a patcher");
        var outside = Directory.CreateDirectory(Path.Combine(harness.Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "Hidden.dll"), "never listed");
        var linked = FileSystemLinks.TryCreateDirectoryLink(GamePath(harness, "patchers/link"), outside);
        var expected = linked ? 3 : 2;
        // An installed mod's own patcher is managed and never counted.
        Assert.True(harness.Install(Package(harness, "1.0.0", [], "alpha", "Alpha.Preloader.dll")).Succeeded);
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());

        var check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
        var result = harness.Install(package);

        Assert.True(check.Succeeded, check.Message);
        Assert.Equal(expected, check.UnmanagedPatcherEntries);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(expected, result.UnmanagedPatcherEntries);
        Assert.Equal("a", File.ReadAllText(GamePath(harness, "patchers/Other/A.dll")));
        Assert.Equal("never listed", File.ReadAllText(Path.Combine(outside, "Hidden.dll")));
    }

    [Fact]
    public void AnEntryInPatchersThatCannotBeOpenedRefusesTheChangeAndIsNeverFollowed()
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(GamePath(harness, "patchers/Other"));
        var going = GamePath(harness, "patchers/Other/Going.dll");
        File.WriteAllText(going, "deletion pending");
        const string goingPath = "BepInEx/patchers/Other/Going.dll";
        var before = InstallerHarness.Snapshot(harness.GameRoot, goingPath);
        var records = harness.Store.LoadTarget(harness.TargetId);
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        InstallationResult check;
        InstallationResult result;

        // Its deletion is pending while another handle keeps it open: the name stays, but cannot be opened.
        using (new FileStream(going, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            new FileStream(going, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose).Dispose();
            check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
            result = harness.Install(package);
        }

        // ADR 0015 section 8 after the q76 review (L3): the check could not be complete, so nothing is changed.
        const string message = "An entry in BepInEx\\patchers could not be read safely, so other preloader patchers cannot be checked; nothing was changed.";
        Assert.Equal(InstallationOutcome.Rejected, check.Outcome);
        Assert.Equal(message, check.Message);
        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(message, result.Message);
        Assert.Equal(before, InstallerHarness.Snapshot(harness.GameRoot, goingPath));
        Assert.Equivalent(records, harness.Store.LoadTarget(harness.TargetId), strict: true);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void APluginsFolderNamedPatchersIsAPluginPathAndDoesNotCollide()
    {
        using var harness = new InstallerHarness();
        var plugin = InstallerHarness.Content("a plugin in a folder named patchers");
        var package = Package(harness, "1.0.0", new() { ["patchers/" + InstallerHarness.ModId + "/" + Preloader] = plugin });

        var result = harness.Install(package);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(
            [$"BepInEx {PreloaderPath} {InstallerHarness.ModId}", $"Plugins {PreloaderPath} {InstallerHarness.ModId}"],
            Files(harness));
        Assert.Equal(plugin, File.ReadAllBytes(harness.PluginPath(PreloaderPath)));
        Assert.Equal($"{InstallerHarness.ModId} {Preloader} 1.0.0", File.ReadAllText(GamePath(harness, PreloaderPath)));
        BatchFixtures.AssertOwnershipMatchesTree(harness);
        Assert.True(harness.Uninstall().Succeeded);
        Assert.Empty(Files(harness));
    }

    [Theory]
    [InlineData("5.4.20", false)]
    [InlineData("5.4.21", true)]
    [InlineData("5.4.23.6", true)]
    public void APatcherPackageNeedsBepInEx5421OrNewer(string loader, bool accepted)
    {
        using var harness = new InstallerHarness();
        SetLoader(harness, Version.Parse(loader));
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());

        if (accepted)
        {
            Assert.True(harness.Install(package).Succeeded);
            return;
        }

        var before = BepInExInstallerTransactionTests.Capture(harness);
        var check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
        var result = harness.Install(package);
        Assert.Equal(InstallationOutcome.Rejected, check.Outcome);
        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal("This mod needs BepInEx 5.4.21 or newer for its preloader patcher.", result.Message);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);

        // The floor applies only to packages with a patchers file.
        Assert.True(harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
    }

    // Update ..............................................................................

    [Fact]
    public void AnUpdateMovesAFileBetweenTheRootsInBothDirections()
    {
        using var harness = new InstallerHarness();
        var empty = harness.SnapshotGame();
        Assert.True(harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);

        Assert.True(harness.Install(Package(harness, "2.0.0", BepInExInstallerLifecycleTests.Version2())).Succeeded);
        Assert.Contains($"BepInEx {PreloaderPath} {InstallerHarness.ModId}", Files(harness));
        BatchFixtures.AssertOwnershipMatchesTree(harness);

        var plain = new Dictionary<string, byte[]>(BepInExInstallerLifecycleTests.Version2())
        {
            ["SampleMod/" + Preloader] = InstallerHarness.Content("now a plugin")
        };
        Assert.True(harness.Install(harness.Package("3.0.0", plain)).Succeeded);

        Assert.DoesNotContain(Files(harness), file => file.StartsWith("BepInEx ", StringComparison.Ordinal));
        Assert.DoesNotContain(Directories(harness), directory => directory.StartsWith("BepInEx ", StringComparison.Ordinal));
        Assert.False(Directory.Exists(GamePath(harness, "patchers")));
        Assert.Equal("now a plugin", File.ReadAllText(harness.PluginPath("SampleMod/" + Preloader)));
        BatchFixtures.AssertOwnershipMatchesTree(harness);
        Assert.True(harness.Uninstall().Succeeded);
        Assert.Equal(empty, harness.SnapshotGame());
    }

    [Fact]
    public void AnUpdateOfAPatcherModUsesItsOwnRecordedFolder()
    {
        using var harness = new InstallerHarness();
        Assert.True(harness.Install(Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
        var folder = harness.SnapshotGame()["BepInEx/" + ModFolder].Id;

        var update = Package(harness, "2.0.0", BepInExInstallerLifecycleTests.Version2());
        Assert.True(harness.Installer().CheckInstall(harness.Request(update), TestContext.Current.CancellationToken).Succeeded);
        Assert.True(harness.Install(update).Succeeded);

        Assert.Equal($"{InstallerHarness.ModId} {Preloader} 2.0.0", File.ReadAllText(GamePath(harness, PreloaderPath)));
        Assert.Equal(folder, harness.SnapshotGame()["BepInEx/" + ModFolder].Id);
        BatchFixtures.AssertOwnershipMatchesTree(harness);
    }

    // Strict conflicts ....................................................................

    [Theory]
    [InlineData("modified")]
    [InlineData("missing")]
    [InlineData("hard-linked")]
    public void AnUninstallRefusesAPatcherFileThatIsNotTheInstalledOne(string scenario)
    {
        using var harness = new InstallerHarness();
        Assert.True(harness.Install(Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
        var outside = Directory.CreateDirectory(Path.Combine(harness.Root, "outside")).FullName;
        InstallationConflictKind expected;
        switch (scenario)
        {
            case "modified":
                File.WriteAllText(GamePath(harness, PreloaderPath), "edited");
                expected = InstallationConflictKind.ModifiedOwnedFile;
                break;
            case "missing":
                File.Delete(GamePath(harness, PreloaderPath));
                expected = InstallationConflictKind.MissingOwnedFile;
                break;
            default:
                Assert.SkipUnless(
                    FileSystemLinks.TryCreateHardLink(Path.Combine(outside, "second-name.dll"), GamePath(harness, PreloaderPath)),
                    "Hard links cannot be created on this machine.");
                expected = InstallationConflictKind.HardLinkedFile;
                break;
        }

        AssertRefusedAndUnchanged(
            harness,
            () => harness.Uninstall(),
            InstallationOutcome.Conflict,
            Patcher(PreloaderPath, expected, InstallerHarness.ModId));
    }

    // Planner (L2) ........................................................................

    [Fact]
    public void ThePlannerPlacesAPatchersFileBelowBepInExAndNeverBelowPlugins()
    {
        using var harness = new InstallerHarness();
        var package = Package(harness, "1.0.0", new() { ["SampleMod/Sample.dll"] = InstallerHarness.Content("plugin") });
        UmodManifest manifest;
        using (var stream = File.OpenRead(package.Path))
        {
            manifest = new UmodPackageInspector().Inspect(stream, InstallerHarness.ModId, "1.0.0", CancellationToken.None);
        }

        using var root = new WindowsInstallationFileSystem().OpenRoot(harness.GameRoot);
        using var layout = BepInExPluginDirectory.Open(root, verifyLoader: false);
        using var plan = InstallationPlanner.PlanInstall(
            layout, harness.Store.LoadTarget(harness.TargetId), InstallerHarness.ModId, manifest, CancellationToken.None);

        Assert.Empty(plan.Conflicts);
        Assert.Equal(
            [
                "BepInEx CreateDirectory patchers",
                $"BepInEx CreateDirectory {ModFolder}",
                $"BepInEx PlaceFile {PreloaderPath}",
                "Plugins CreateDirectory SampleMod",
                "Plugins PlaceFile SampleMod/Sample.dll"
            ],
            plan.Operations.Select(operation => $"{operation.Base} {operation.Kind} {operation.Path}").Order(StringComparer.Ordinal));
        Assert.DoesNotContain(plan.Operations, operation => operation.Base == InstallationPathBase.Plugins && operation.Path.Contains(Preloader, StringComparison.Ordinal));

        // A root the installer does not know is refused, never mapped to plugins.
        var unknown = manifest with { Files = [.. manifest.Files.Select(file => file with { Root = (UmodFileRoot)7 })] };
        Assert.Throws<InstallationRejectedException>(() => InstallationPlanner.PlanInstall(
            layout, harness.Store.LoadTarget(harness.TargetId), InstallerHarness.ModId, unknown, CancellationToken.None).Dispose());
    }

    // Verify and repair ...................................................................

    private static InstallationVerificationReport Verify(InstallerHarness harness, string modId = InstallerHarness.ModId) =>
        new BepInExInstallationVerifier(new WindowsInstallationFileSystem(), harness.Store, harness.Store)
            .VerifyMod(InstallerHarness.GameId, harness.GameRoot, modId, TestContext.Current.CancellationToken);

    private static InstallationResult Repair(InstallerHarness harness, TestPackage package) =>
        BatchFixtures.Apply(harness, [BatchFixtures.Repair(package)]);

    [Fact]
    public void VerifyFindsAMissingPatcherFileAndRepairPutsItBack()
    {
        using var harness = new InstallerHarness();
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        Assert.True(harness.Install(package).Succeeded);
        var installed = BatchFixtures.Content(harness.SnapshotGame());
        Assert.Equal(VerificationStatus.Intact, Verify(harness).Status);

        File.Delete(GamePath(harness, PreloaderPath));
        Directory.Delete(GamePath(harness, ModFolder));
        var report = Verify(harness);

        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Contains(report.Findings, finding =>
            finding is { Item: VerifiedItemKind.File, Path: PreloaderPath, State: VerifiedItemState.Missing, Base: InstallationPathBase.BepInEx });
        Assert.Contains(report.Findings, finding =>
            finding is { Item: VerifiedItemKind.CreatedFolder, Path: ModFolder, State: VerifiedItemState.Missing, Base: InstallationPathBase.BepInEx });

        var result = Repair(harness, package);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(installed, BatchFixtures.Content(harness.SnapshotGame()));
        Assert.Equal(VerificationStatus.Intact, Verify(harness).Status);
        BatchFixtures.AssertOwnershipMatchesTree(harness);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void VerifyReportsAModifiedPatcherFileWithItsBase()
    {
        using var harness = new InstallerHarness();
        Assert.True(harness.Install(Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
        File.WriteAllText(GamePath(harness, PreloaderPath), "edited");

        var finding = Assert.Single(Verify(harness).Findings, finding => finding.State != VerifiedItemState.Intact);

        Assert.Equal(
            new VerificationFinding(VerifiedItemKind.File, PreloaderPath, VerifiedItemState.Modified, VerificationDetail.ContentChanged, InstallationPathBase.BepInEx),
            finding);
    }

    [Theory]
    [InlineData("junction-above")]
    [InlineData("file-above")]
    [InlineData("directory-in-place")]
    [InlineData("other-case")]
    [InlineData("delete-pending")]
    [InlineData("modified-sibling")]
    [InlineData("hard-linked-sibling")]
    public void RepairRefusesAPatcherFileThatIsNotProvablyAbsent(string scenario)
    {
        using var harness = new InstallerHarness();
        var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        Assert.True(harness.Install(package).Succeeded);
        var outside = Directory.CreateDirectory(Path.Combine(harness.Root, "outside")).FullName;
        var readme = "SampleMod/readme.txt";
        List<InstallationConflict> expected;
        FileStream? pending = null;
        switch (scenario)
        {
            case "junction-above":
                File.Delete(GamePath(harness, PreloaderPath));
                Directory.Delete(GamePath(harness, ModFolder));
                Assert.SkipUnless(
                    FileSystemLinks.TryCreateDirectoryLink(GamePath(harness, ModFolder), outside),
                    "Directory links cannot be created on this machine.");
                expected =
                [
                    Patcher(PreloaderPath, InstallationConflictKind.ReparsePoint, InstallerHarness.ModId),
                    Patcher(ModFolder, InstallationConflictKind.ReparsePoint)
                ];
                break;
            case "file-above":
                File.Delete(GamePath(harness, PreloaderPath));
                Directory.Delete(GamePath(harness, ModFolder));
                File.WriteAllText(GamePath(harness, ModFolder), "a file where the folder was");
                expected =
                [
                    Patcher(PreloaderPath, InstallationConflictKind.MissingOwnedFile, InstallerHarness.ModId),
                    Patcher(ModFolder, InstallationConflictKind.UnexpectedFile)
                ];
                break;
            case "directory-in-place":
                File.Delete(GamePath(harness, PreloaderPath));
                Directory.CreateDirectory(GamePath(harness, PreloaderPath));
                expected = [Patcher(PreloaderPath, InstallationConflictKind.UnexpectedDirectory, InstallerHarness.ModId)];
                break;
            case "other-case":
                File.Delete(GamePath(harness, PreloaderPath));
                File.WriteAllText(GamePath(harness, ModFolder + "/SAMPLE.PRELOADER.DLL"), "put there by the user");
                // Since the q76 review (L1) the listing skips only the held file at its own path: the
                // user's file is not the mod's, so it is also a same-name preloader.
                expected =
                [
                    Patcher(PreloaderPath, InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId),
                    Patcher(ModFolder + "/SAMPLE.PRELOADER.DLL", InstallationConflictKind.DuplicatePatcherElsewhere)
                ];
                break;
            case "delete-pending":
                pending = new FileStream(GamePath(harness, PreloaderPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                new FileStream(
                    GamePath(harness, PreloaderPath),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    1,
                    FileOptions.DeleteOnClose).Dispose();
                expected = [Patcher(PreloaderPath, InstallationConflictKind.InUse, InstallerHarness.ModId)];
                break;
            case "modified-sibling":
                File.Delete(GamePath(harness, PreloaderPath));
                File.WriteAllText(harness.PluginPath(readme), "edited by the user");
                expected = [new InstallationConflict(readme, InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId)];
                break;
            default:
                File.Delete(GamePath(harness, PreloaderPath));
                Assert.SkipUnless(
                    FileSystemLinks.TryCreateHardLink(Path.Combine(outside, "second-name.txt"), harness.PluginPath(readme)),
                    "Hard links cannot be created on this machine.");
                expected = [new InstallationConflict(readme, InstallationConflictKind.HardLinkedFile, InstallerHarness.ModId)];
                break;
        }

        using (pending)
        {
            var game = pending is null ? harness.SnapshotGame() : null;
            var outsideBefore = InstallerHarness.Snapshot(outside);
            var records = harness.Store.LoadTarget(harness.TargetId);

            var result = Repair(harness, package);

            Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
            Assert.Equal(expected.Select(item => item with { EntryModId = InstallerHarness.ModId }), result.Conflicts);
            if (game is not null)
            {
                Assert.Equal(game, harness.SnapshotGame());
            }

            Assert.Equal(outsideBefore, InstallerHarness.Snapshot(outside));
            Assert.Equivalent(records, harness.Store.LoadTarget(harness.TargetId), strict: true);
            harness.AssertWorkspaceClean();
        }
    }

    // Batches .............................................................................

    [Fact]
    public void ASwitchRemovesOnePatcherModAndAddsAnotherWithTheSamePreloaderName()
    {
        using var harness = new InstallerHarness();
        var alpha = Package(harness, "1.0.0", [], "alpha");
        Assert.True(harness.Install(alpha).Succeeded);
        var beta = Package(harness, "1.0.0", new() { ["Beta/B.dll"] = BatchFixtures.BetaV1 }, "beta");
        List<ModBatchRequestEntry> entries = [BatchFixtures.Remove(alpha), BatchFixtures.Add(beta)];

        var check = BatchFixtures.Check(harness, entries);
        var result = BatchFixtures.Apply(harness, entries);

        Assert.True(check.Succeeded, check.Message);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(["beta 1.0.0"], BatchFixtures.Mods(harness));
        Assert.False(Directory.Exists(GamePath(harness, "patchers/alpha")));
        Assert.Equal("beta Sample.Preloader.dll 1.0.0", File.ReadAllText(GamePath(harness, "patchers/beta/" + Preloader)));
        Assert.Equal(["BepInEx patchers", "BepInEx patchers/beta", "Plugins Beta"], Directories(harness));
        BatchFixtures.AssertOwnershipMatchesTree(harness);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void TwoAddedModsWithTheSamePreloaderNameAreRefused()
    {
        using var harness = new InstallerHarness();
        var alpha = Package(harness, "1.0.0", [], "alpha");
        var beta = Package(harness, "1.0.0", [], "beta");
        List<ModBatchRequestEntry> entries = [BatchFixtures.Add(alpha), BatchFixtures.Add(beta)];

        var before = BepInExInstallerTransactionTests.Capture(harness);
        var result = BatchFixtures.Apply(harness, entries);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Contains(result.Conflicts, conflict =>
            conflict is { Kind: InstallationConflictKind.DuplicatePatcherElsewhere, Base: InstallationPathBase.BepInEx });
        Assert.Equal(InstallationOutcome.Conflict, BatchFixtures.Check(harness, entries).Outcome);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void RemoveAllModsRemovesPatcherModsAndTheirFolders()
    {
        using var harness = new InstallerHarness();
        var empty = harness.SnapshotGame();
        var alpha = Package(harness, "1.0.0", [], "alpha", "Alpha.Preloader.dll");
        var beta = Package(harness, "1.0.0", new() { ["Beta/B.dll"] = BatchFixtures.BetaV1 }, "beta", "Beta.Preloader.dll");
        Assert.True(harness.Install(alpha).Succeeded);
        Assert.True(harness.Install(beta).Succeeded);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Remove(alpha), BatchFixtures.Remove(beta)]);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(empty, harness.SnapshotGame());
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Directories);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void AFailureInsideAPatcherInstallRollsBackToTheExactPreviousState()
    {
        List<InstallationCheckpoint> points;
        using (var probe = new InstallerHarness())
        {
            var recorder = new RecordingObserver();
            Assert.True(probe.Install(Package(probe, "1.0.0", BepInExInstallerLifecycleTests.Version1()), recorder).Succeeded);
            points = recorder.Seen.Where(point => point.Kind is InstallationCheckpointKind.OperationApplied or InstallationCheckpointKind.OperationRecorded).ToList();
        }

        Assert.NotEmpty(points);
        foreach (var point in points)
        {
            using var harness = new InstallerHarness();
            var package = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
            var before = BepInExInstallerTransactionTests.Capture(harness);
            var failing = new CheckpointAction(point.Kind, _ => throw new IOException("Injected failure."), point.Sequence);

            var result = harness.Install(package, failing);

            Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
            BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
        }
    }

    // Crash host P1 to P5 ..................................................................

    public enum CrashCase
    {
        /// <summary>An install that creates <c>patchers</c> and <c>patchers/&lt;modId&gt;</c>.</summary>
        P1,

        /// <summary>An uninstall that removes both folders.</summary>
        P2,

        /// <summary>An update that moves a file from <c>patchers</c> to plugins.</summary>
        P3,

        /// <summary>A repair batch with a missing patcher file.</summary>
        P4,

        /// <summary>A switch batch that adds a patcher mod and removes a plugin mod.</summary>
        P5
    }

    /// <summary>Sets up the case and returns the installed package that its entries refer to.</summary>
    private static TestPackage? PrepareCrash(InstallerHarness harness, CrashCase crash)
    {
        switch (crash)
        {
            case CrashCase.P2 or CrashCase.P3 or CrashCase.P4:
                var installed = Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
                Assert.True(harness.Install(installed).Succeeded);
                if (crash == CrashCase.P4)
                {
                    File.Delete(GamePath(harness, PreloaderPath));
                }

                return installed;
            case CrashCase.P5:
                return BatchFixtures.Installed(harness, "alpha", "1.0.0", new() { ["Alpha/A.dll"] = BatchFixtures.AlphaV1 });
            default:
                return null;
        }
    }

    private static Dictionary<string, byte[]> MovedToPlugins() => new(BepInExInstallerLifecycleTests.Version2())
    {
        ["SampleMod/" + Preloader] = InstallerHarness.Content("now a plugin")
    };

    private static List<ModBatchRequestEntry> CrashEntries(InstallerHarness harness, CrashCase crash, TestPackage installed) => crash switch
    {
        // The installed package itself: a repair puts back exactly the installed release.
        CrashCase.P4 => [BatchFixtures.Repair(installed)],
        _ =>
        [
            BatchFixtures.Remove(installed),
            BatchFixtures.Add(Package(harness, "1.0.0", new() { ["Beta/B.dll"] = BatchFixtures.BetaV1 }, "beta"))
        ]
    };

    private static InstallationResult RunCrash(
        InstallerHarness harness, CrashCase crash, TestPackage? installed, IInstallationCheckpointObserver observer) => crash switch
    {
        CrashCase.P1 => harness.Install(Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1()), observer),
        CrashCase.P2 => harness.Uninstall(observer: observer),
        CrashCase.P3 => harness.Install(harness.Package("2.0.0", MovedToPlugins()), observer),
        _ => BatchFixtures.Apply(harness, CrashEntries(harness, crash, installed!), observer)
    };

    private static List<string> CrashArguments(InstallerHarness harness, CrashCase crash, TestPackage? installed) => crash switch
    {
        CrashCase.P1 => CrashHost.Install(harness, Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1())),
        CrashCase.P2 => CrashHost.Uninstall(harness),
        CrashCase.P3 => CrashHost.Install(harness, harness.Package("2.0.0", MovedToPlugins())),
        _ => BatchFixtures.Arguments(harness, CrashEntries(harness, crash, installed!))
    };

    [Theory]
    [InlineData(CrashCase.P1)]
    [InlineData(CrashCase.P2, Traits = new[] { "Category", "Slow" })]
    [InlineData(CrashCase.P3, Traits = new[] { "Category", "Slow" })]
    [InlineData(CrashCase.P4, Traits = new[] { "Category", "Slow" })]
    [InlineData(CrashCase.P5, Traits = new[] { "Category", "Slow" })]
    public async Task AKilledPatcherTransactionAtEveryBoundaryIsRecoveredByANewProcess(CrashCase crash)
    {
        List<InstallationCheckpoint> points;
        SortedDictionary<string, (string Kind, string? Sha256)> completed;
        List<string> completedMods;
        List<string> completedFiles;
        using (var probe = new InstallerHarness())
        {
            var installed = PrepareCrash(probe, crash);
            var recorder = new RecordingObserver();
            var run = RunCrash(probe, crash, installed, recorder);
            Assert.True(run.Succeeded, run.Message);
            points = recorder.Seen.Where(point => Boundaries.Contains(point.Kind)).ToList();
            completed = BatchFixtures.Content(probe.SnapshotGame());
            completedMods = BatchFixtures.Mods(probe);
            completedFiles = Files(probe);
        }

        Assert.Contains(points, point => point.Kind == InstallationCheckpointKind.Committed);
        foreach (var point in points)
        {
            using var harness = new InstallerHarness();
            var installed = PrepareCrash(harness, crash);
            var before = BepInExInstallerTransactionTests.Capture(harness);
            try
            {
                await CrashHost.KillAtAsync(CrashArguments(harness, crash, installed), CrashHost.Spec(point), CrashHost.Blocked(point));

                Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
                if (point.Kind == InstallationCheckpointKind.Committed)
                {
                    Assert.Equal(completed, BatchFixtures.Content(harness.SnapshotGame()));
                    Assert.Equal(completedMods, BatchFixtures.Mods(harness));
                    Assert.Equal(completedFiles, Files(harness));
                    harness.AssertWorkspaceClean();
                }
                else if (point.Kind == InstallationCheckpointKind.DirectoryStagedBeforeIdentity)
                {
                    Assert.Equal(before.Tree, harness.SnapshotGame());
                    Assert.Equal(before.State.Files, harness.Store.LoadTarget(harness.TargetId).Files);
                    Assert.Empty(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
                }
                else
                {
                    BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
                }

                // Before the repair commits, P4's patcher file is still absent while recorded, as prepared.
                if (crash != CrashCase.P4 || point.Kind == InstallationCheckpointKind.Committed)
                {
                    BatchFixtures.AssertOwnershipMatchesTree(harness);
                }
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException($"[{crash} {point.Kind} {point.Sequence}] {exception.Message}");
            }
        }
    }
}
