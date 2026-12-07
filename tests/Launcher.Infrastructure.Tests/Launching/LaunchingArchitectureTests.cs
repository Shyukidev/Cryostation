using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Launcher.Catalog;
using Launcher.Core;
using Launcher.Core.Installations;
using Launcher.Core.Launching;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Installations;
using Launcher.Infrastructure.Launching;
using Launcher.Infrastructure.Mods;
using Launcher.Installers;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// Enforces that launching and mod installation stay independent, and that launch code never
/// uses a shell, a command string, or process control. The mod update, dependency, and eligibility
/// layer is a third independent module: it reads catalog data and an installed-mods contract and
/// depends on neither installation nor launching, and launching stays mod-agnostic. Every type in
/// the scanned namespaces, including compiler-generated ones, is inspected through its signatures and IL.
/// </summary>
public sealed class LaunchingArchitectureTests
{
    private static readonly string[] LaunchingNamespaces = ["Launcher.Core.Launching", "Launcher.Infrastructure.Launching"];
    private static readonly string[] InstallationNamespaces = ["Launcher.Core.Installations", "Launcher.Infrastructure.Installations"];
    private static readonly string[] ModNamespaces = ["Launcher.Core.Mods", "Launcher.Infrastructure.Mods"];

    private static readonly string[] ForbiddenForLaunching =
    [
        "Launcher.Core.Installations",
        "Launcher.Infrastructure.Installations",
        "Launcher.Installers",
        "Launcher.Core.Catalog",
        "Launcher.Infrastructure.Catalog",
        "Launcher.Catalog",
        "Launcher.Core.Downloads",
        "Launcher.Infrastructure.Downloads",
        "Launcher.Core.Mods",
        "Launcher.Infrastructure.Mods",
        "Launcher.Core.Profiles",
        "Launcher.Infrastructure.Profiles"
    ];

    private static readonly string[] ProfileNamespaces = ["Launcher.Core.Profiles", "Launcher.Infrastructure.Profiles"];

    private static readonly HashSet<string> AllowedNativeEntryPoints = new(StringComparer.Ordinal)
    {
        "CreateFileW",
        "GetFileInformationByHandleEx",
        "GetFinalPathNameByHandleW",
        "GetFileType",
        "GetDriveTypeW",
        "OpenProcess",
        "QueryFullProcessImageNameW",
        "WaitForSingleObject",
        // ADR 0012, O7: the publisher check of steam.exe, through the held handle, without network.
        "WinVerifyTrust",
        "WTHelperProvDataFromStateData",
        "WTHelperGetProvSignerFromChain"
    };

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(code => code.Value);

    [Fact]
    public void LaunchingDoesNotDependOnInstallationCatalogOrDownloads()
    {
        var violations = ScanNamespaces(LaunchingNamespaces)
            .SelectMany(scan => scan.Types.Where(type => IsInAny(type, ForbiddenForLaunching)).Select(type => $"{scan.Owner} -> {type}"))
            .ToList();

        Assert.Empty(violations);
    }

    [Fact]
    public void InstallationDoesNotDependOnLaunching()
    {
        var violations = ScanNamespaces(InstallationNamespaces)
            .SelectMany(scan => scan.Types.Where(type => IsInAny(type, LaunchingNamespaces)).Select(type => $"{scan.Owner} -> {type}"))
            .Concat(typeof(BepInExLoaderInstaller).Assembly.GetTypes()
                .SelectMany(type => Scan(type).Types.Where(dependency => IsInAny(dependency, LaunchingNamespaces))
                    .Select(dependency => $"{type} -> {dependency}")))
            .ToList();

        Assert.Empty(violations);
    }

    [Fact]
    public void ModEvaluationDoesNotDependOnInstallationOrLaunching()
    {
        string[] forbidden = [.. InstallationNamespaces, .. LaunchingNamespaces, "Launcher.Installers"];

        var violations = ScanNamespaces(ModNamespaces)
            .SelectMany(scan => scan.Types.Where(type => IsInAny(type, forbidden)).Select(type => $"{scan.Owner} -> {type}"))
            .ToList();

        Assert.Empty(violations);
    }

    [Fact]
    public void TheScannerSeesTheModDependencies()
    {
        var mods = ScanNamespaces(ModNamespaces).ToList();

        Assert.Contains(mods, scan => scan.Owner == typeof(ModEligibilityEvaluator) && scan.Types.Contains(typeof(IRequiredGameDetector)));
        Assert.Contains(mods, scan => scan.Owner == typeof(DevelopmentInstalledModsSource) && scan.Types.Contains(typeof(InstalledStateDocumentReader)));
        Assert.Contains(mods, scan => scan.Owner == typeof(EmptyInstalledModsSource) && scan.Types.Contains(typeof(InstalledModsSnapshot)));
    }

    [Fact]
    public void TheScannerSeesKnownDependencies()
    {
        var launching = ScanNamespaces(LaunchingNamespaces).ToList();
        var installation = ScanNamespaces(InstallationNamespaces).ToList();

        Assert.True(launching.Count > 10);
        Assert.Contains(launching, scan => scan.Owner == typeof(GameLaunchService) && scan.Types.Contains(typeof(IGameInstallationService)));
        Assert.Contains(launching, scan => scan.Types.Contains(typeof(ProcessStartInfo)));
        Assert.Contains(launching, scan => scan.Members.Contains(typeof(ProcessStartInfo).GetProperty(nameof(ProcessStartInfo.ArgumentList))!.GetMethod!));
        Assert.Contains(
            installation,
            scan => scan.Owner.Namespace == "Launcher.Infrastructure.Installations" && scan.Types.Any(type => type.Namespace == "Launcher.Core.Installations"));
        Assert.Contains(installation, scan => scan.Owner == typeof(WindowsInstallationFileSystem));
    }

    /// <summary>
    /// ADR 0014: the PCSX2 launch is part of launching and follows its rules. The planner takes its
    /// arguments only from the launcher-owned builder, the service plans through the PCSX2 planner
    /// contract, and the launch table depends on nothing a catalog, package, mod or installer owns.
    /// </summary>
    [Fact]
    public void ThePcsx2LaunchStaysInsideTheLaunchingRules()
    {
        var launching = ScanNamespaces(LaunchingNamespaces).ToList();
        var planner = Assert.Single(launching, scan => scan.Owner == typeof(WindowsPcsx2LaunchPlanner));

        Assert.Contains(typeof(Pcsx2LaunchArguments).GetMethod(nameof(Pcsx2LaunchArguments.Build))!, planner.Members);
        Assert.Contains(typeof(DiscImagePathRules).GetMethod(nameof(DiscImagePathRules.Check))!, planner.Members);
        Assert.Contains(launching, scan => scan.Owner == typeof(GameLaunchService) && scan.Types.Contains(typeof(IPcsx2LaunchPlanner)));
        Assert.Contains(launching, scan => scan.Owner == typeof(Pcsx2LaunchArguments));
        Assert.Contains(launching, scan => scan.Owner == typeof(DiscImagePathRules));

        var table = Scan(typeof(EmulatedGames));
        Assert.Contains(typeof(LaunchMethod), table.Types);
        Assert.DoesNotContain(table.Types, type => IsInAny(type, ForbiddenForLaunching));
    }

    /// <summary>
    /// Launch code opens files only by handle to check them (ADR 0007, 0012, 0014): it never reads,
    /// writes, copies, moves or deletes file content. In particular a disc image is never hashed,
    /// parsed or sniffed, and nothing under PCSX2's folders is read or written.
    /// </summary>
    [Fact]
    public void LaunchCodeNeverReadsOrChangesFileContent()
    {
        string[] fileOperations = ["Read", "Open", "Write", "Append", "Create", "Copy", "Move", "Replace", "Delete", "Encrypt", "Decrypt"];
        var forbidden = new HashSet<MemberInfo>();
        forbidden.UnionWith(typeof(File).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => fileOperations.Any(operation => method.Name.StartsWith(operation, StringComparison.Ordinal))));
        forbidden.UnionWith(typeof(FileInfo).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => fileOperations.Any(operation => method.Name.StartsWith(operation, StringComparison.Ordinal))));
        forbidden.UnionWith(typeof(RandomAccess).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.Name.StartsWith("Read", StringComparison.Ordinal) || method.Name.StartsWith("Write", StringComparison.Ordinal)));
        forbidden.UnionWith(typeof(FileStream).GetConstructors());
        forbidden.UnionWith(typeof(StreamReader).GetConstructors());
        forbidden.UnionWith(typeof(StreamWriter).GetConstructors());
        Assert.Contains(typeof(File).GetMethod(nameof(File.ReadAllBytes), [typeof(string)])!, forbidden);
        Assert.Contains(typeof(File).GetMethod(nameof(File.OpenRead), [typeof(string)])!, forbidden);
        Assert.True(forbidden.Count > 60);

        var violations = ScanNamespaces(LaunchingNamespaces)
            .SelectMany(scan => scan.Members.Where(forbidden.Contains).Select(member => $"{scan.Owner} -> {member.DeclaringType}.{member.Name}"))
            .ToList();

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void LaunchCodeNeverUsesAShellACommandStringOrProcessControl()
    {
        var forbidden = new HashSet<MemberInfo>
        {
            typeof(ProcessStartInfo).GetProperty(nameof(ProcessStartInfo.Arguments))!.SetMethod!,
            typeof(ProcessStartInfo).GetProperty(nameof(ProcessStartInfo.Verb))!.SetMethod!,
            typeof(Process).GetMethod(nameof(Process.CloseMainWindow))!
        };
        forbidden.UnionWith(typeof(Process).GetMethods().Where(method => method.Name == nameof(Process.Kill)));
        forbidden.UnionWith(typeof(Process).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(
            method => method.Name == nameof(Process.Start) && method.GetParameters().FirstOrDefault()?.ParameterType == typeof(string)));
        Assert.True(forbidden.Count >= 7);

        var violations = ScanNamespaces(LaunchingNamespaces)
            .SelectMany(scan => scan.Members.Where(forbidden.Contains).Select(member => $"{scan.Owner} -> {member.DeclaringType}.{member.Name}"))
            .ToList();

        Assert.Empty(violations);
    }

    [Fact]
    public void LaunchCodeCallsOnlyTheReviewedNativeFunctions()
    {
        var entryPoints = LaunchingNamespaces
            .SelectMany(TypesIn)
            .SelectMany(type => type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(method => method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
            .Select(method => method.GetCustomAttribute<DllImportAttribute>() is { } import ? import.EntryPoint ?? method.Name : method.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(entryPoints);
        Assert.Subset(AllowedNativeEntryPoints, entryPoints);
    }

    /// <summary>
    /// Crash reports and the diagnostics export are local files only: the diagnostics code has no
    /// network, process, launching, installation, catalog or download dependency, and its native
    /// calls only open and describe files.
    /// </summary>
    [Fact]
    public void DiagnosticsCodeIsLocalFileCodeOnly()
    {
        string[] diagnostics = ["Launcher.Infrastructure.Diagnostics"];
        string[] forbidden =
        [
            "System.Net",
            "Launcher.Infrastructure.Http",
            "Launcher.Core.Installations",
            "Launcher.Infrastructure.Installations",
            "Launcher.Installers",
            "Launcher.Infrastructure.Catalog",
            "Launcher.Catalog",
            "Launcher.Core.Downloads",
            "Launcher.Infrastructure.Downloads",
            .. LaunchingNamespaces
        ];
        // Launcher.Core.Catalog is absent on purpose: the installed-mods contract uses its SemanticVersion.
        var scans = ScanNamespaces(diagnostics).ToList();

        var violations = scans
            .SelectMany(scan => scan.Types
                .Where(type => IsInAny(type, forbidden) || type == typeof(Process) || type == typeof(ProcessStartInfo))
                .Select(type => $"{scan.Owner} -> {type}"))
            .ToList();
        var entryPoints = TypesIn(diagnostics[0])
            .SelectMany(type => type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(method => method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
            .Select(method => method.GetCustomAttribute<DllImportAttribute>() is { } import ? import.EntryPoint ?? method.Name : method.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        // The scanner really sees the exporter: it reads the installed-mods contract and writes a zip.
        Assert.Contains(scans, scan => scan.Owner == typeof(Launcher.Infrastructure.Diagnostics.DiagnosticsExporter)
            && scan.Types.Contains(typeof(InstalledModsSnapshot))
            && scan.Types.Contains(typeof(System.IO.Compression.ZipArchive)));
        Assert.Equal(
            ["CreateFileW", "GetFileInformationByHandleEx", "GetFinalPathNameByHandleW"],
            entryPoints.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// "Verify files" is read-only, and so is the check whether a repair can be offered, which
    /// the button runs for a damaged mod. Starting from the verifier, the verification service
    /// and <see cref="ModRepairService.CheckAsync"/>, every method they can reach inside the
    /// launcher's own assemblies is followed through its IL. None of them may create, write, move
    /// or delete a file or folder, change an installation record, recover a transaction, create
    /// a workspace, ask the loader or installation service, queue a download or contact the
    /// catalog source, and the calls they make on the contracts are exactly the reviewed
    /// read-only ones (plus the per-target lock).
    /// </summary>
    [Fact]
    public void VerificationCodeOnlyReadsFilesAndRecords()
    {
        Type[] roots = [typeof(BepInExInstallationVerifier), typeof(BepInExVerificationService)];
        var reached = ReachableFrom(roots, [typeof(ModRepairService).GetMethod(nameof(ModRepairService.CheckAsync))!]);
        var launcherMethods = reached.Where(method => IsLauncherAssembly(method.DeclaringType!.Assembly)).ToList();

        // Every member of the installation contracts that is called anywhere on the way.
        Type[] contracts =
        [
            typeof(IInstallationFileSystem), typeof(ISecureDirectory), typeof(ISecureRootDirectory), typeof(ISecureFile),
            typeof(IInstallationStore), typeof(IBepInExLoaderStore), typeof(IInstallationWorkspaceProvider),
            typeof(IModInstallationService), typeof(IBepInExLoaderService), typeof(IModRepairService),
            typeof(IManagedModRemovalService), typeof(Launcher.Core.Catalog.ICatalogService),
            typeof(Launcher.Core.Downloads.IDownloadQueue)
        ];
        var contractCalls = launcherMethods
            .Where(method => contracts.Contains(method.DeclaringType))
            .Select(method => $"{method.DeclaringType!.Name}.{method.Name}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        // Files are opened through the read-only open (no DELETE or write access), never the
        // open that the installer uses to move a file. The catalog is the one already loaded;
        // LoadAsync, which can contact the source, is not here. The download list is only read.
        Assert.Equal(
            [
                "IBepInExLoaderStore.LoadLoaderInstallation",
                "ICatalogService.get_LoadedResult",
                "IDownloadQueue.GetItems",
                "IInstallationFileSystem.OpenRoot",
                "IInstallationStore.AcquireTargetLock",
                "IInstallationStore.LoadTarget",
                "IInstallationStore.LoadUnfinishedTransactions",
                "ISecureDirectory.Inspect",
                "ISecureDirectory.OpenDirectory",
                "ISecureDirectory.OpenFileForRead",
                "ISecureDirectory.get_Id",
                "ISecureFile.Describe",
                "ISecureFile.Read"
            ],
            contractCalls);

        // Nothing that changes a game folder or a record, and no other way to the file system or the network.
        Type[] forbiddenTypes =
        [
            typeof(File), typeof(Directory), typeof(FileStream), typeof(FileInfo), typeof(DirectoryInfo), typeof(StreamWriter),
            typeof(Process), typeof(ProcessStartInfo),
            typeof(BepInExInstaller), typeof(BepInExLoaderInstaller), typeof(WindowsInstallationFileSystem),
            typeof(SqliteInstallationStore), typeof(WindowsInstallationWorkspaceProvider)
        ];
        string[] forbiddenNamespaces =
        [
            "System.Net", "Launcher.Infrastructure.Http", "Launcher.Infrastructure.Downloads",
            "Launcher.Infrastructure.Catalog", .. LaunchingNamespaces
        ];
        string[] forbiddenInstallerTypes = ["TargetSession", "TransactionResolver", "BepInExDoorstopConfiguration"];
        var violations = reached
            .Where(method => method.DeclaringType is { } type
                && (forbiddenTypes.Contains(type)
                    || IsInAny(type, forbiddenNamespaces)
                    || (type.Namespace == "Launcher.Installers" && forbiddenInstallerTypes.Contains(type.Name))))
            .Select(method => $"{method.DeclaringType}.{method.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));

        // The walk really followed the verifier into its helpers and down to the reads.
        Assert.Contains(launcherMethods, method => method.DeclaringType == typeof(BepInExInstallationVerifier) && method.Name == "CheckFile");
        Assert.Contains(launcherMethods, method => method.DeclaringType?.Name == "DirectoryHandles" && method.Name == "Open");
        Assert.Contains(launcherMethods, method => method.DeclaringType?.Name == "InstallationPlanner" && method.Name == "Hash");
        Assert.Contains(launcherMethods, method => method.DeclaringType == typeof(BepInExVerificationService) && method.Name == "FindRegisteredRoot");
        Assert.Contains(launcherMethods, method => method.DeclaringType == typeof(ModRepairService) && method.Name == "PlanFor");
        Assert.DoesNotContain(launcherMethods, method => method.DeclaringType == typeof(ModRepairService) && method.Name == nameof(ModRepairService.RepairAsync));
        Assert.DoesNotContain(launcherMethods, method => method.DeclaringType?.Name == "InstallationPlanner" && method.Name.StartsWith("Plan", StringComparison.Ordinal));
        Assert.True(launcherMethods.Count > 30, $"Only {launcherMethods.Count} launcher methods were reached.");
    }

    /// <summary>
    /// The advance check of an installation, which a repair runs immediately before its
    /// uninstall, performs the installation's checks and nothing else. Followed through the IL
    /// from the service method and the installer method, it reads the game folder, the records,
    /// the package and the catalog; it never creates a transaction or a workspace, never moves,
    /// writes or deletes, never recovers and never queues a download.
    /// </summary>
    [Fact]
    public void TheAdvanceCheckOfAnInstallationOnlyReads()
    {
        var reached = ReachableFrom(
            [],
            [
                typeof(BepInExInstaller).GetMethod(nameof(BepInExInstaller.CheckInstall))!,
                typeof(BepInExInstallationService).GetMethod(nameof(BepInExInstallationService.CheckInstallAsync))!
            ]);
        var launcherMethods = reached.Where(method => IsLauncherAssembly(method.DeclaringType!.Assembly)).ToList();
        Type[] contracts =
        [
            typeof(IInstallationFileSystem), typeof(ISecureDirectory), typeof(ISecureRootDirectory), typeof(ISecureFile),
            typeof(IInstallationStore), typeof(IBepInExLoaderStore), typeof(IInstallationWorkspaceProvider),
            typeof(IModInstallationService), typeof(IBepInExLoaderService), typeof(IModRepairService),
            typeof(IManagedModRemovalService), typeof(Launcher.Core.Catalog.ICatalogService),
            typeof(Launcher.Core.Downloads.IDownloadQueue)
        ];

        var contractCalls = launcherMethods
            .Where(method => contracts.Contains(method.DeclaringType))
            .Select(method => $"{method.DeclaringType!.Name}.{method.Name}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        // The same reads as the installation's own checks, the per-target lock, the catalog as
        // the installation loads it, and the download list. No workspace provider (it creates the
        // folder), no transaction, no commit, no move, no deletion.
        Assert.Equal(
            [
                "ICatalogService.LoadAsync",
                "IDownloadQueue.GetItems",
                "IInstallationFileSystem.OpenRoot",
                "IInstallationStore.AcquireTargetLock",
                "IInstallationStore.LoadTarget",
                "IInstallationStore.LoadUnfinishedTransactions",
                "ISecureDirectory.Inspect",
                "ISecureDirectory.IsCaseSensitive",
                "ISecureDirectory.ListNames",
                "ISecureDirectory.OpenDirectory",
                "ISecureDirectory.OpenFile",
                "ISecureDirectory.get_Id",
                "ISecureFile.Describe",
                "ISecureFile.Read"
            ],
            contractCalls);

        // The package is opened for reading with FileStream, as the installation does; nothing
        // else touches the disk directly, and none of the installer's changing code is reached.
        Type[] forbiddenTypes =
        [
            typeof(File), typeof(Directory), typeof(FileInfo), typeof(DirectoryInfo), typeof(StreamWriter),
            typeof(Process), typeof(ProcessStartInfo), typeof(BepInExLoaderInstaller)
        ];
        string[] changingInstallerMethods =
        [
            nameof(BepInExInstaller.Install), nameof(BepInExInstaller.Uninstall), nameof(BepInExInstaller.Recover),
            "Execute", "Apply", "Stage", "RecoverUnfinished", "ResolveFailure"
        ];
        var violations = reached
            .Where(method => method.DeclaringType is { } type
                && (forbiddenTypes.Contains(type)
                    || IsInAny(type, ["System.Net", "Launcher.Infrastructure.Http", "Launcher.Infrastructure.Downloads", .. LaunchingNamespaces])
                    || (type == typeof(BepInExInstaller) && changingInstallerMethods.Contains(method.Name))
                    || (type.Namespace == "Launcher.Installers" && type.Name == "TargetSession")
                    || (type.Namespace == "Launcher.Installers" && type.Name == "TransactionResolver" && !method.IsConstructor)
                    || (type == typeof(WindowsInstallationWorkspaceProvider) && method.Name != nameof(WindowsInstallationWorkspaceProvider.LocateWorkspaceDirectory))))
            .Select(method => $"{method.DeclaringType}.{method.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));

        // The walk really went through the service into the installer and its checks.
        Assert.Contains(launcherMethods, method => method.DeclaringType == typeof(BepInExInstallationService) && method.Name == "PrepareInstallAsync");
        Assert.Contains(launcherMethods, method => method.DeclaringType == typeof(BepInExInstaller) && method.Name == "VerifyPackage");
        Assert.Contains(launcherMethods, method => method.DeclaringType == typeof(BepInExInstaller) && method.Name == "ValidatePolicy");
        Assert.Contains(launcherMethods, method => method.DeclaringType?.Name == "InstallationPlanner" && method.Name == "PlanInstall");
        Assert.Contains(launcherMethods, method => method.DeclaringType?.Name == "BepInExPluginDirectory" && method.Name == "Open");
    }

    /// <summary>
    /// The walk used above would notice a write: started from the uninstall, it reaches the moves,
    /// the deletions and the journal writes that the verifier must never reach.
    /// </summary>
    [Fact]
    public void TheReachabilityWalkSeesTheWritesOfAnUninstall()
    {
        var uninstall = typeof(BepInExInstaller).GetMethod(nameof(BepInExInstaller.Uninstall))!;

        var calls = ReachableFrom([], [uninstall])
            .Select(method => $"{method.DeclaringType?.Name}.{method.Name}")
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("ISecureFile.MoveTo", calls);
        Assert.Contains("ISecureFile.Delete", calls);
        Assert.Contains("ISecureDirectory.RemoveEmptyDirectory", calls);
        Assert.Contains("IInstallationStore.CreateTransaction", calls);
        Assert.Contains("IInstallationStore.Commit", calls);
    }

    /// <summary>
    /// ADR 0013: the advance check of a batch changes nothing. Followed through its IL, it never
    /// writes, moves, creates or deletes a file or folder, never writes the journal or the records,
    /// opens no target session (no workspace) and never recovers; the batch itself reaches all of
    /// them, which shows that the walk would see them.
    /// </summary>
    [Fact]
    public void TheBatchAdvanceCheckChangesNothingAndTheBatchItselfIsSeenToWrite()
    {
        string[] writes =
        [
            "ISecureFile.MoveTo", "ISecureFile.Delete", "ISecureFile.Write", "ISecureDirectory.CreateFile",
            "ISecureDirectory.CreateDirectory", "ISecureDirectory.CreateDirectoryForMove", "ISecureDirectory.RemoveEmptyDirectory",
            "IInstallationStore.CreateTransaction", "IInstallationStore.CreateBatchTransaction", "IInstallationStore.SetTransactionState",
            "IInstallationStore.SetOperation", "IInstallationStore.Commit", "IInstallationStore.CommitBatch",
            "IInstallationStore.RemoveCreatedDirectory"
        ];
        HashSet<string> Calls(string name) => ReachableFrom([], [typeof(BepInExInstaller).GetMethod(name)!])
            .Select(method => $"{method.DeclaringType?.Name}.{method.Name}")
            .ToHashSet(StringComparer.Ordinal);

        var check = Calls(nameof(BepInExInstaller.CheckBatch));
        var apply = Calls(nameof(BepInExInstaller.ApplyBatch));

        Assert.DoesNotContain(writes, check.Contains);
        Assert.DoesNotContain(check, call => call.StartsWith("TargetSession.", StringComparison.Ordinal)
            || call.StartsWith("TransactionResolver.", StringComparison.Ordinal)
            || call == "BepInExInstaller.RecoverUnfinished");
        Assert.Contains("InstallationPlanner.PlanBatch", check);
        Assert.Contains("BepInExInstaller.VerifyPackage", check);
        Assert.Contains("IInstallationStore.AcquireTargetLock", check);
        Assert.Contains("IInstallationStore.LoadUnfinishedTransactions", check);

        Assert.Equal(writes.Except(["IInstallationStore.CreateTransaction", "IInstallationStore.Commit"]).Order(StringComparer.Ordinal),
            writes.Where(apply.Contains).Except(["IInstallationStore.CreateTransaction", "IInstallationStore.Commit"]).Order(StringComparer.Ordinal));
        Assert.Contains("BepInExInstaller.RecoverUnfinished", apply);
    }

    /// <summary>
    /// ADR 0013, O7: reading whether an interrupted change is recorded changes nothing. Followed
    /// through its IL, the installer's read never writes, opens no target session and never
    /// recovers, and the service's read never asks the workspace provider (which creates the
    /// folder); "Recover now" and the batch are seen to do so, which shows that the walk would.
    /// The service's advance check of a batch, which the repair runs, asks no workspace either.
    /// </summary>
    [Fact]
    public void TheRecoveryStateAndTheBatchCheckAreReadWithoutChangingAnything()
    {
        string[] writes =
        [
            "ISecureFile.MoveTo", "ISecureFile.Delete", "ISecureFile.Write", "ISecureDirectory.CreateFile",
            "ISecureDirectory.CreateDirectory", "ISecureDirectory.CreateDirectoryForMove", "ISecureDirectory.RemoveEmptyDirectory",
            "IInstallationStore.CreateTransaction", "IInstallationStore.CreateBatchTransaction", "IInstallationStore.SetTransactionState",
            "IInstallationStore.SetOperation", "IInstallationStore.Commit", "IInstallationStore.CommitBatch",
            "IInstallationStore.RemoveCreatedDirectory"
        ];
        HashSet<string> Calls(Type type, string name) => ReachableFrom([], [type.GetMethod(name)!])
            .Select(method => $"{method.DeclaringType?.Name}.{method.Name}")
            .ToHashSet(StringComparer.Ordinal);

        var check = Calls(typeof(BepInExInstaller), nameof(BepInExInstaller.CheckRecovery));
        Assert.DoesNotContain(writes, check.Contains);
        Assert.DoesNotContain(check, call => call.StartsWith("TargetSession.", StringComparison.Ordinal)
            || call.StartsWith("TransactionResolver.", StringComparison.Ordinal)
            || call == "BepInExInstaller.RecoverUnfinished");
        Assert.Contains("IInstallationStore.AcquireTargetLock", check);
        Assert.Contains("IInstallationStore.LoadUnfinishedTransactions", check);
        Assert.Contains("BepInExInstaller.RecoverUnfinished", Calls(typeof(BepInExInstaller), nameof(BepInExInstaller.Recover)));

        const string workspace = "IInstallationWorkspaceProvider.GetWorkspaceDirectory";
        var serviceCheck = Calls(typeof(BepInExInstallationService), nameof(BepInExInstallationService.CheckRecoveryAsync));
        Assert.Contains("BepInExInstaller.CheckRecovery", serviceCheck);
        Assert.DoesNotContain(workspace, serviceCheck);
        Assert.DoesNotContain("BepInExInstaller.Recover", serviceCheck);
        var serviceBatchCheck = Calls(typeof(BepInExInstallationService), nameof(BepInExInstallationService.CheckBatchAsync));
        Assert.Contains("BepInExInstaller.CheckBatch", serviceBatchCheck);
        Assert.DoesNotContain(workspace, serviceBatchCheck);
        Assert.DoesNotContain("BepInExInstaller.ApplyBatch", serviceBatchCheck);

        var serviceRecover = Calls(typeof(BepInExInstallationService), nameof(BepInExInstallationService.RecoverAsync));
        Assert.Contains(workspace, serviceRecover);
        Assert.Contains("BepInExInstaller.Recover", serviceRecover);
        Assert.Contains(workspace, Calls(typeof(BepInExInstallationService), nameof(BepInExInstallationService.ApplyBatchAsync)));
    }

    /// <summary>
    /// The repair-path exception (an absent owned file does not stop the removal of the damaged
    /// release) can be asked for only by the repair service, through the repair entry of a batch
    /// (ADR 0013, phase 2). The sequential repair path is gone (O5): a single-mod uninstall cannot
    /// carry the rule at all, and a normal uninstall, an update and "Remove all mods" never mention it.
    /// </summary>
    [Fact]
    public void OnlyTheRepairPathCanAskForTheAbsentFileRule()
    {
        var command = typeof(ModUninstallCommand);
        var request = typeof(ModUninstallationRequest);
        var assemblies = new[] { command.Assembly, typeof(BepInExInstaller).Assembly, typeof(BepInExInstallationService).Assembly };
        var scans = assemblies.SelectMany(assembly => assembly.GetTypes()).Select(Scan).ToList();

        List<string> Referrers(MethodBase member) => scans
            .Where(scan => scan.Members.Contains(member))
            .Select(scan => TopLevel(scan.Owner).Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        // The single-mod uninstall has no way to ask for the rule any more.
        const BindingFlags anyMember = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var type in new[] { command, request })
        {
            Assert.Null(type.GetMethod("ForRepair", anyMember));
            Assert.Null(type.GetProperty("ReleaseAbsentFiles", anyMember));
        }

        // "Remove all mods" and the loader never mention it.
        var strict = scans.Where(scan => TopLevel(scan.Owner) == typeof(ManagedModRemovalService)
            || TopLevel(scan.Owner) == typeof(BepInExLoaderInstaller)
            || TopLevel(scan.Owner) == typeof(BepInExLoaderInstallationService)).ToList();
        Assert.NotEmpty(strict);
        Assert.All(strict, scan => Assert.DoesNotContain(
            scan.Members.OfType<MethodBase>(),
            member => member.Name is "ForRepair" or "get_ReleaseAbsentFiles" or "set_ReleaseAbsentFiles"));
        Assert.Contains(strict, scan => scan.Members.Contains(command.GetConstructor([typeof(string), typeof(string), typeof(string)])!));

        // Inside the planner, the absence proof is used by the uninstall plan only; an update is planned without it.
        var planner = typeof(BepInExInstaller).Assembly.GetType("Launcher.Installers.InstallationPlanner", throwOnError: true)!;
        const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var proof = planner.GetMethod("IsProvablyAbsent", all)!;
        var users = planner.GetMethods(all)
            .Where(method =>
            {
                var scan = new TypeScan(planner);
                ScanBody(planner, method, scan);
                return scan.Members.Contains(proof);
            })
            .Select(method => method.Name)
            .ToList();
        // Used when an uninstall (or a batch's removal or repair) is collected, and once more
        // immediately before the commit.
        Assert.Equal(["CollectUninstall", "FindNoLongerAbsent"], users.Order(StringComparer.Ordinal));
        Assert.Equal([nameof(BepInExInstaller)], Referrers(planner.GetMethod("FindNoLongerAbsent", all)!));
        // No lambda or local function of the planner hides another use.
        Assert.DoesNotContain(
            planner.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).Select(Scan),
            scan => scan.Members.Contains(proof));
        // Only the private collection takes the rule as a parameter; the single uninstall plan has none.
        Assert.Equal(
            ["CollectUninstall"],
            planner.GetMethods(all)
                .Where(method => method.GetParameters().Any(parameter => parameter.Name == "releaseAbsentFiles"))
                .Select(method => method.Name)
                .Order(StringComparer.Ordinal));
        Assert.False(planner.GetMethod("CollectUninstall", all)!.GetParameters().Single(parameter => parameter.Name == "releaseAbsentFiles").HasDefaultValue);
        Assert.True(planner.GetMethod("CollectUninstall", all)!.IsPrivate);
        Assert.Equal([nameof(BepInExInstaller)], Referrers(planner.GetMethod("PlanUninstall", all)!));
        // Inside the planner the collection is reached only from the single uninstall and the batch plan.
        var collect = planner.GetMethod("CollectUninstall", all)!;
        Assert.Equal(
            ["PlanBatch", "PlanUninstall"],
            planner.GetMethods(all)
                .Where(method =>
                {
                    var scan = new TypeScan(planner);
                    ScanBody(planner, method, scan);
                    return scan.Members.Contains(collect);
                })
                .Select(method => method.Name)
                .Order(StringComparer.Ordinal));
        Assert.DoesNotContain(
            planner.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).Select(Scan),
            scan => scan.Members.Contains(collect));
        Assert.Equal([nameof(BepInExInstaller)], Referrers(planner.GetMethod("PlanBatch", all)!));

        // ADR 0013: a batch asks for the rule only through a repair entry, whose role is set by its
        // factory alone. Phase 2: the repair service creates the Core entry, and the installation
        // service turns it into the installer's entry; nothing else creates either.
        var repairEntryCreators = new Dictionary<Type, string>
        {
            [typeof(ModBatchCommandEntry)] = nameof(ModRepairService),
            [typeof(ModBatchRequestEntry)] = nameof(BepInExInstallationService)
        };
        foreach (var (entryType, creator) in repairEntryCreators)
        {
            Assert.All(entryType.GetProperties(), property => Assert.True(property.SetMethod is null || property.SetMethod.IsPrivate, $"{entryType.Name}.{property.Name}"));
            Assert.All(entryType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(constructor => !constructor.GetParameters().Any(parameter => parameter.ParameterType == entryType)),
                constructor => Assert.True(constructor.IsPrivate));
            // Internal (security review L2): only the assemblies named below can call it at all.
            var forRepair = entryType.GetMethod("ForRepair", anyMember)!;
            Assert.True(forRepair.IsAssembly, $"{entryType.Name}.ForRepair must be internal.");
            Assert.Equal([creator], Referrers(forRepair).Where(name => name != entryType.Name));
            Assert.Equal([entryType.Name], Referrers(entryType.GetProperty("Role")!.SetMethod!));
        }

        Assert.All(strict, scan => Assert.DoesNotContain(
            scan.Members.OfType<MethodBase>(),
            member => member.DeclaringType == typeof(ModBatchCommandEntry) || member.DeclaringType == typeof(ModBatchRequestEntry)));

        // Core's internals are visible to the installation service, the test assemblies (which also build
        // launch plans and checked workspaces, security review 2026-12-07) and the installer crash host
        // only; never to the App, launching or the installers.
        Assert.Equal(
            ["Launcher.Core.Tests", "Launcher.Infrastructure", "Launcher.Infrastructure.Tests", "Launcher.Installers.CrashHost", "Launcher.Installers.Tests"],
            command.Assembly.GetCustomAttributes<System.Runtime.CompilerServices.InternalsVisibleToAttribute>()
                .Select(attribute => attribute.AssemblyName)
                .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The repair service is orchestration only: it has no file-system, store or installer
    /// dependency of its own, so every change is made by the existing batch transaction (ADR 0013,
    /// phase 2). It never calls the single-mod install or uninstall.
    /// </summary>
    [Fact]
    public void RepairIsOrchestrationOverTheBatchTransaction()
    {
        var scans = typeof(ModRepairService).Assembly.GetTypes()
            .Where(type => TopLevel(type) == typeof(ModRepairService))
            .Select(Scan)
            .ToList();
        Type[] forbidden =
        [
            typeof(IInstallationFileSystem), typeof(ISecureDirectory), typeof(ISecureRootDirectory), typeof(ISecureFile),
            typeof(IInstallationStore), typeof(IBepInExLoaderStore), typeof(IInstallationWorkspaceProvider),
            typeof(File), typeof(Directory), typeof(FileStream), typeof(FileInfo), typeof(DirectoryInfo), typeof(Path)
        ];

        var violations = scans
            .SelectMany(scan => scan.Types
                .Where(type => forbidden.Contains(type) || IsInAny(type, ["System.Net", "System.IO.Compression"]))
                .Select(type => $"{scan.Owner} -> {type}"))
            .ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));

        // What it does call: verify, the batch's advance check and the batch itself.
        var members = scans.SelectMany(scan => scan.Members).OfType<MethodBase>().ToHashSet();
        Assert.Contains(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.CheckBatchAsync))!, members);
        Assert.Contains(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.ApplyBatchAsync))!, members);
        Assert.Contains(typeof(IInstallationVerificationService).GetMethod(nameof(IInstallationVerificationService.VerifyModAsync))!, members);
        // The two-step path is gone (O5).
        Assert.DoesNotContain(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.UninstallAsync))!, members);
        Assert.DoesNotContain(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.InstallAsync))!, members);
        Assert.DoesNotContain(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.CheckInstallAsync))!, members);
        // The loader is only asked for its state, never changed.
        Assert.DoesNotContain(typeof(IBepInExLoaderService).GetMethod(nameof(IBepInExLoaderService.InstallAsync))!, members);
        Assert.DoesNotContain(typeof(IBepInExLoaderService).GetMethod(nameof(IBepInExLoaderService.UninstallAsync))!, members);
    }

    /// <summary>Named profiles (ADR 0011) know nothing of launching, and launching knows nothing of profiles.</summary>
    [Fact]
    public void ProfilesAndLaunchingDoNotReferenceEachOther()
    {
        var scans = ScanNamespaces(ProfileNamespaces).ToList();
        Assert.Contains(scans, scan => scan.Owner == typeof(Launcher.Core.Profiles.ProfileSwitchService));
        Assert.Contains(scans, scan => scan.Owner == typeof(Launcher.Infrastructure.Profiles.SqliteModProfileStore));
        var violations = scans
            .SelectMany(scan => scan.Types.Where(type => IsInAny(type, LaunchingNamespaces)).Select(type => $"{scan.Owner} -> {type}"))
            .Concat(ScanNamespaces(LaunchingNamespaces)
                .SelectMany(scan => scan.Types.Where(type => IsInAny(type, ProfileNamespaces)).Select(type => $"{scan.Owner} -> {type}")))
            .ToList();

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    /// <summary>
    /// The switch service is orchestration only: no file-system, store, installer or loader
    /// dependency of its own. Every change is one batch transaction of the installation service
    /// (ADR 0013, phase 3), made of Remove, Install and Change entries only: never the single-mod
    /// install or uninstall, and never the repair-only entry.
    /// </summary>
    [Fact]
    public void ProfileSwitchIsOneBatchTransactionOfTheInstallationService()
    {
        var owner = typeof(Launcher.Core.Profiles.ProfileSwitchService);
        var scans = owner.Assembly.GetTypes().Where(type => TopLevel(type) == owner).Select(Scan).ToList();
        Type[] forbidden =
        [
            typeof(IInstallationFileSystem), typeof(ISecureDirectory), typeof(ISecureRootDirectory), typeof(ISecureFile),
            typeof(IInstallationStore), typeof(IBepInExLoaderStore), typeof(IInstallationWorkspaceProvider), typeof(IBepInExLoaderService),
            typeof(File), typeof(Directory), typeof(FileStream), typeof(FileInfo), typeof(DirectoryInfo), typeof(Path)
        ];

        var violations = scans
            .SelectMany(scan => scan.Types
                .Where(type => forbidden.Contains(type) || IsInAny(type, ["System.Net", "System.IO.Compression", "Launcher.Installers"]))
                .Select(type => $"{scan.Owner} -> {type}"))
            .ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));

        var members = scans.SelectMany(scan => scan.Members).OfType<MethodBase>().ToHashSet();
        Assert.Contains(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.ApplyBatchAsync))!, members);
        Assert.Contains(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.CheckBatchAsync))!, members);
        Assert.Contains(typeof(IInstallationVerificationService).GetMethod(nameof(IInstallationVerificationService.VerifyModAsync))!, members);
        Assert.Contains(typeof(ModBatchCommandEntry).GetMethod(nameof(ModBatchCommandEntry.Remove))!, members);
        Assert.Contains(typeof(ModBatchCommandEntry).GetMethod(nameof(ModBatchCommandEntry.Install))!, members);
        Assert.Contains(typeof(ModBatchCommandEntry).GetMethod(nameof(ModBatchCommandEntry.Change))!, members);
        // No step is made on its own, and the repair-only rule is never asked for.
        Assert.DoesNotContain(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.UninstallAsync))!, members);
        Assert.DoesNotContain(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.InstallAsync))!, members);
        Assert.DoesNotContain(typeof(IModInstallationService).GetMethod(nameof(IModInstallationService.CheckInstallAsync))!, members);
        Assert.DoesNotContain(members, member => member.DeclaringType == typeof(ModUninstallCommand) || member.DeclaringType == typeof(ModInstallCommand));
        Assert.DoesNotContain(members, member => member.Name is "ForRepair" or "set_ReleaseAbsentFiles");
    }

    private static bool IsLauncherAssembly(Assembly assembly) =>
        assembly.GetName().Name is { } name && name.StartsWith("Launcher.", StringComparison.Ordinal);

    private static Type TopLevel(Type type)
    {
        while (type.DeclaringType is { } outer)
        {
            type = outer;
        }

        return type;
    }

    /// <summary>
    /// Every method reachable from the roots: calls, constructors and method references in the IL
    /// are followed into the launcher's own assemblies, including lambdas, iterators and async
    /// state machines. Interface and framework methods are end points of the walk; they are part
    /// of the result, so a caller can check which ones are used.
    /// </summary>
    private static HashSet<MethodBase> ReachableFrom(IEnumerable<Type> rootTypes, IEnumerable<MethodBase>? rootMethods = null)
    {
        const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var reached = new HashSet<MethodBase>();
        var pending = new Queue<MethodBase>();

        void Add(MethodBase method)
        {
            if (reached.Add(method))
            {
                pending.Enqueue(method);
            }
        }

        void AddAll(Type type)
        {
            foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
            {
                Add(method);
            }
        }

        foreach (var type in rootTypes)
        {
            AddAll(type);
        }

        foreach (var method in rootMethods ?? [])
        {
            Add(method);
        }

        while (pending.TryDequeue(out var method))
        {
            if (method.DeclaringType is not { } declaring
                || !IsLauncherAssembly(declaring.Assembly)
                || declaring.IsInterface
                || method.IsAbstract)
            {
                continue;
            }

            var scan = new TypeScan(declaring);
            ScanBody(declaring, method, scan);
            foreach (var member in scan.Members.OfType<MethodBase>())
            {
                Add(member);
            }

            // Closures and state machines are entered through a constructor or a builder, not a call.
            foreach (var generated in scan.Types.Where(type => type.IsNested
                && IsLauncherAssembly(type.Assembly)
                && type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false)))
            {
                AddAll(generated.IsGenericType && !generated.IsGenericTypeDefinition ? generated.GetGenericTypeDefinition() : generated);
            }
        }

        return reached;
    }

    private static bool IsInAny(Type type, IEnumerable<string> namespaces) =>
        type.Namespace is { } name && namespaces.Any(
            candidate => name == candidate || name.StartsWith(candidate + ".", StringComparison.Ordinal));

    private static IEnumerable<Type> TypesIn(string @namespace)
    {
        var assembly = @namespace.StartsWith("Launcher.Core.", StringComparison.Ordinal)
            ? typeof(GameLaunchProfile).Assembly
            : typeof(GameLaunchService).Assembly;
        return assembly.GetTypes().Where(type => type.Namespace == @namespace);
    }

    private static IEnumerable<TypeScan> ScanNamespaces(IEnumerable<string> namespaces) =>
        namespaces.SelectMany(TypesIn).Select(Scan);

    private static TypeScan Scan(Type type)
    {
        var scan = new TypeScan(type);
        scan.AddType(type.BaseType);
        foreach (var contract in type.GetInterfaces())
        {
            scan.AddType(contract);
        }

        scan.AddAttributes(type.CustomAttributes);
        const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var field in type.GetFields(all))
        {
            scan.AddType(field.FieldType);
            scan.AddAttributes(field.CustomAttributes);
        }

        foreach (var property in type.GetProperties(all))
        {
            scan.AddType(property.PropertyType);
            scan.AddAttributes(property.CustomAttributes);
        }

        foreach (var @event in type.GetEvents(all))
        {
            scan.AddType(@event.EventHandlerType);
        }

        foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
        {
            scan.AddSignature(method);
            scan.AddAttributes(method.CustomAttributes);
            ScanBody(type, method, scan);
        }

        return scan;
    }

    private static void ScanBody(Type type, MethodBase method, TypeScan scan)
    {
        var body = method.GetMethodBody();
        if (body is null)
        {
            return;
        }

        foreach (var local in body.LocalVariables)
        {
            scan.AddType(local.LocalType);
        }

        var typeArguments = type.IsGenericType ? type.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var il = body.GetILAsByteArray() ?? [];
        var offset = 0;
        while (offset < il.Length)
        {
            var value = il[offset] == 0xFE ? (short)(0xFE00 | il[offset + 1]) : il[offset];
            var code = OpCodesByValue[value];
            offset += code.Size;
            switch (code.OperandType)
            {
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok:
                    scan.AddMember(method.Module.ResolveMember(BitConverter.ToInt32(il, offset), typeArguments, methodArguments));
                    offset += 4;
                    break;
                case OperandType.InlineSwitch:
                    offset += 4 + (4 * BitConverter.ToInt32(il, offset));
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    offset += 8;
                    break;
                case OperandType.InlineVar:
                    offset += 2;
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    offset += 1;
                    break;
                case OperandType.InlineNone:
                    break;
                default:
                    offset += 4;
                    break;
            }
        }
    }

    private sealed class TypeScan(Type owner)
    {
        public Type Owner { get; } = owner;

        public HashSet<Type> Types { get; } = [];

        public HashSet<MemberInfo> Members { get; } = [];

        public void AddType(Type? type)
        {
            if (type is null || !Types.Add(type))
            {
                return;
            }

            if (type.HasElementType)
            {
                AddType(type.GetElementType());
            }

            if (type.IsGenericType)
            {
                AddType(type.GetGenericTypeDefinition());
                foreach (var argument in type.GetGenericArguments())
                {
                    AddType(argument);
                }
            }
        }

        public void AddSignature(MethodBase method)
        {
            AddType(method.DeclaringType);
            if (method is MethodInfo info)
            {
                AddType(info.ReturnType);
                if (info.IsGenericMethod)
                {
                    foreach (var argument in info.GetGenericArguments())
                    {
                        AddType(argument);
                    }
                }
            }

            foreach (var parameter in method.GetParameters())
            {
                AddType(parameter.ParameterType);
            }
        }

        public void AddAttributes(IEnumerable<CustomAttributeData> attributes)
        {
            foreach (var attribute in attributes)
            {
                AddType(attribute.AttributeType);
            }
        }

        public void AddMember(MemberInfo? member)
        {
            if (member is null)
            {
                return;
            }

            switch (member)
            {
                case Type type:
                    AddType(type);
                    break;
                case MethodBase method:
                    Members.Add(method.IsGenericMethod && method is MethodInfo generic ? generic.GetGenericMethodDefinition() : method);
                    Members.Add(method);
                    AddSignature(method);
                    break;
                case FieldInfo field:
                    Members.Add(field);
                    AddType(field.DeclaringType);
                    AddType(field.FieldType);
                    break;
            }
        }
    }
}
