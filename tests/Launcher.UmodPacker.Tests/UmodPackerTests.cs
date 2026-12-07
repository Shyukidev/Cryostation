using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Launcher.Catalog;

namespace Launcher.UmodPacker.Tests;

/// <summary>
/// Runs the packer's <c>pack</c> command in-process on synthetic DLL-named files in a temporary folder and
/// re-reads every result with the launcher's own <see cref="UmodPackageInspector"/>.
/// </summary>
public sealed class UmodPackerTests : IDisposable
{
    private const string ModId = "example-coop";
    private const string Version = "1.2.3";

    private const string RootPrefix = "cryostation-packer-tests-";

    private readonly string _root = Path.Combine(Path.GetTempPath(), RootPrefix + Guid.NewGuid().ToString("N"));
    private readonly string _input;
    private readonly string _outputDirectory;
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    // q100 L4: a test host killed between DefineTemporaryDrive and its finally block leaves a drive letter that points
    // into a deleted test folder. Once per test run, before the first test, such letters are removed.
    static UmodPackerTests()
    {
        PackerTestLinks.RemoveStaleTemporaryDrives(StaleDrivePrefix);
    }

    private static string StaleDrivePrefix => @"\??\" + Path.Combine(Path.GetTempPath(), RootPrefix);

    public UmodPackerTests()
    {
        _input = Path.Combine(_root, "input");
        _outputDirectory = Path.Combine(_root, "out");
        Directory.CreateDirectory(_input);
        Directory.CreateDirectory(_outputDirectory);
    }

    public void Dispose()
    {
        _output.Dispose();
        _error.Dispose();
        RemoveLinks(new DirectoryInfo(_root));
        Directory.Delete(_root, recursive: true);
    }

    // A recursive delete cannot remove a junction without administrator rights, so links are removed
    // first, one by one, without following them.
    private static void RemoveLinks(DirectoryInfo directory)
    {
        foreach (var child in directory.EnumerateDirectories())
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                child.Delete();
            }
            else
            {
                RemoveLinks(child);
            }
        }
    }

    private string OutputPath => Path.Combine(_outputDirectory, "example.umod");

    [Fact]
    public void V1PackageRoundTripsThroughTheInspector()
    {
        var plugin = WriteInput("Example.dll", 3000, seed: 1);
        var notice = WriteInput("LICENSE.txt", 200, seed: 2);
        // A relative path is resolved against the spec's folder.
        var spec = WriteSpec(Spec(
            File(Path.GetFileName(notice), "ExampleCoop/LICENSE"),
            File(plugin, "ExampleCoop/Example.dll", "plugins")));

        Assert.Equal(Program.Success, Pack(spec));

        var manifest = Inspect(OutputPath);
        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal(ModId, manifest.ModId);
        Assert.Equal(
            ["plugins/ExampleCoop/Example.dll", "plugins/ExampleCoop/LICENSE"],
            manifest.Files.Select(file => file.Source));
        Assert.All(manifest.Files, file => Assert.Equal(UmodFileRoot.Plugins, file.Root));
        Assert.Equal(Sha256(plugin), manifest.Files[0].Sha256);
        Assert.Equal(3000, manifest.Files[0].SizeBytes);
        Assert.Equal(Sha256(notice), manifest.Files[1].Sha256);

        var manifestText = ReadManifestText(OutputPath);
        Assert.DoesNotContain("\"root\"", manifestText, StringComparison.Ordinal);
        Assert.Contains("\"schemaVersion\": 1", manifestText, StringComparison.Ordinal);
        AssertNoLocalPaths(OutputPath);
        AssertArchiveShape(OutputPath, ["umod.json", "plugins/ExampleCoop/Example.dll", "plugins/ExampleCoop/LICENSE"]);
        AssertPrintedDigest(OutputPath);
        Assert.Equal([OutputPath], Directory.GetFiles(_outputDirectory));

        // The resolved inputs are printed relative to the spec's folder, ordered by entry name.
        var printed = _output.ToString();
        Assert.Contains("input: plugins/ExampleCoop/Example.dll <- Example.dll", printed, StringComparison.Ordinal);
        Assert.Contains("input: plugins/ExampleCoop/LICENSE <- LICENSE.txt", printed, StringComparison.Ordinal);
        Assert.All(
            printed.Split('\n').Where(line => line.StartsWith("input:", StringComparison.Ordinal)),
            line => Assert.DoesNotContain(_root, line, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void V2PackageWithAPatcherRoundTripsThroughTheInspector()
    {
        var plugin = WriteInput("ExampleCoop.dll", 4000, seed: 3);
        var patcher = WriteInput("ExampleCoop.Preloader.dll", 1500, seed: 4);
        var spec = WriteSpec(Spec(
            File(plugin, "ExampleCoop/ExampleCoop.dll"),
            File(patcher, ModId + "/ExampleCoop.Preloader.dll", "patchers")));

        Assert.Equal(Program.Success, Pack(spec));

        var manifest = Inspect(OutputPath);
        Assert.Equal(2, manifest.SchemaVersion);
        var patcherFile = Assert.Single(manifest.Files, file => file.Root == UmodFileRoot.Patchers);
        Assert.Equal("patchers/" + ModId + "/ExampleCoop.Preloader.dll", patcherFile.Source);
        Assert.Equal(ModId + "/ExampleCoop.Preloader.dll", patcherFile.Destination);
        Assert.Equal(Sha256(patcher), patcherFile.Sha256);
        var pluginFile = Assert.Single(manifest.Files, file => file.Root == UmodFileRoot.Plugins);
        Assert.Equal("ExampleCoop/ExampleCoop.dll", pluginFile.Destination);
        var requirement = Assert.Single(manifest.Requirements);
        Assert.Equal("bepinex", requirement.Id);

        var manifestText = ReadManifestText(OutputPath);
        Assert.Contains("\"schemaVersion\": 2", manifestText, StringComparison.Ordinal);
        Assert.Contains("\"versionConstraint\": \">=5.4.21 <6.0.0\"", manifestText, StringComparison.Ordinal);
        AssertNoLocalPaths(OutputPath);
        AssertArchiveShape(
            OutputPath,
            ["umod.json", "patchers/" + ModId + "/ExampleCoop.Preloader.dll", "plugins/ExampleCoop/ExampleCoop.dll"]);
        AssertPrintedDigest(OutputPath);
        Assert.Contains("1 under patchers", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void PackingTwiceGivesIdenticalBytesWhateverTheSpecOrder()
    {
        var plugin = WriteInput("ExampleCoop.dll", 5000, seed: 5);
        var patcher = WriteInput("ExampleCoop.Preloader.dll", 700, seed: 6);
        var forward = WriteSpec(Spec(
            File(plugin, "ExampleCoop/ExampleCoop.dll"),
            File(patcher, ModId + "/ExampleCoop.Preloader.dll", "patchers")), "forward.json");
        var reversed = WriteSpec(Spec(
            File(patcher, ModId + "/ExampleCoop.Preloader.dll", "patchers"),
            File(plugin, "ExampleCoop/ExampleCoop.dll")), "reversed.json");
        var second = Path.Combine(_outputDirectory, "second.umod");

        Assert.Equal(Program.Success, Pack(forward));
        Assert.Equal(Program.Success, Run("pack", "--spec", reversed, "--out", second));

        Assert.Equal(Sha256(OutputPath), Sha256(second));
        Assert.Equal(System.IO.File.ReadAllBytes(OutputPath), System.IO.File.ReadAllBytes(second));
    }

    [Fact]
    public void APatcherOutsideTheModIdFolderIsRefused()
    {
        var patcher = WriteInput("Other.Preloader.dll", 100, seed: 7);
        var spec = WriteSpec(Spec(File(patcher, "other-mod/Other.Preloader.dll", "patchers")));

        AssertRefused(Pack(spec), "folder named exactly like the mod ID");
    }

    [Fact]
    public void APatcherDirectlyInThePatchersFolderIsRefused()
    {
        var patcher = WriteInput("Loose.Preloader.dll", 100, seed: 8);
        var spec = WriteSpec(Spec(File(patcher, "Loose.Preloader.dll", "patchers")));

        AssertRefused(Pack(spec), "folder named exactly like the mod ID");
    }

    [Fact]
    public void MoreThanSixteenPatchersAreRefused()
    {
        var files = Enumerable.Range(0, PackageLimits.MaxPatcherFiles + 1)
            .Select(i => File(WriteInput($"Patcher{i}.dll", 10, seed: i), $"{ModId}/Patcher{i}.dll", "patchers"))
            .ToArray();
        var spec = WriteSpec(Spec(files));

        AssertRefused(Pack(spec), $"more than {PackageLimits.MaxPatcherFiles} files use the patchers root");
    }

    [Fact]
    public void SixteenPatchersAreAccepted()
    {
        var files = Enumerable.Range(0, PackageLimits.MaxPatcherFiles)
            .Select(i => File(WriteInput($"Patcher{i}.dll", 10, seed: i), $"{ModId}/Patcher{i}.dll", "patchers"))
            .ToArray();
        var spec = WriteSpec(Spec(files));

        Assert.Equal(Program.Success, Pack(spec));
        Assert.Equal(PackageLimits.MaxPatcherFiles, Inspect(OutputPath).Files.Count);
    }

    [Fact]
    public void ANonDllUnderPatchersIsRefused()
    {
        var notice = WriteInput("LICENSE.txt", 100, seed: 9);
        var spec = WriteSpec(Spec(File(notice, ModId + "/LICENSE.txt", "patchers")));

        AssertRefused(Pack(spec), "must name a .dll file under the patchers root");
    }

    [Theory]
    [InlineData("../Escape.dll")]
    [InlineData("ExampleCoop/../../Escape.dll")]
    [InlineData("ExampleCoop/./Example.dll")]
    public void ADotComponentInADestinationIsRefused(string destination)
    {
        var plugin = WriteInput("Example.dll", 100, seed: 10);
        var spec = WriteSpec(Spec(File(plugin, destination)));

        AssertRefused(Pack(spec), "must not contain '.' or '..' components");
    }

    [Fact]
    public void DuplicateDestinationsIgnoringCaseAreRefused()
    {
        var first = WriteInput("A.dll", 100, seed: 11);
        var second = WriteInput("B.dll", 100, seed: 12);
        var spec = WriteSpec(Spec(File(first, "ExampleCoop/Example.dll"), File(second, "examplecoop/EXAMPLE.dll")));

        AssertRefused(Pack(spec), "duplicates");
    }

    [Fact]
    public void ADuplicateDestinationInTheOtherRootIsAccepted()
    {
        var first = WriteInput("A.dll", 100, seed: 13);
        var second = WriteInput("B.dll", 100, seed: 14);
        var spec = WriteSpec(Spec(File(first, ModId + "/Same.dll"), File(second, ModId + "/Same.dll", "patchers")));

        Assert.Equal(Program.Success, Pack(spec));
        Assert.Equal(2, Inspect(OutputPath).Files.Count);
    }

    [Fact]
    public void AFileAboveTheDefaultPerFileLimitIsRefusedBeforeItIsRead()
    {
        var large = Path.Combine(_input, "Large.dll");
        using (var stream = new FileStream(large, FileMode.CreateNew))
        {
            stream.SetLength(PackageLimits.MaxEntryBytes + 1);
        }

        var spec = WriteSpec(Spec(File(large, "ExampleCoop/Large.dll")));

        AssertRefused(Pack(spec), $"exceeds the {PackageLimits.MaxEntryBytes}-byte per-file limit");
    }

    [Fact]
    public void InputsAboveThePackageLimitAreRefused()
    {
        var limits = PackageInspectionLimits.Default with { MaxPackageBytes = 1000 };
        var first = WriteInput("A.dll", 600, seed: 15);
        var second = WriteInput("B.dll", 600, seed: 16);
        var spec = WriteSpec(Spec(File(first, "ExampleCoop/A.dll"), File(second, "ExampleCoop/B.dll")));

        AssertRefused(Run(limits, "pack", "--spec", spec, "--out", OutputPath), "exceed the 1000-byte package limit");
    }

    [Fact]
    public void AnInspectorRefusalDeletesThePackage()
    {
        // The input fits the 2,000-byte limit, but the ZIP headers and umod.json push the package over it,
        // which only the inspector measures.
        var limits = PackageInspectionLimits.Default with { MaxPackageBytes = 2000 };
        var plugin = WriteInput("Example.dll", 1900, seed: 17);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        AssertRefused(Run(limits, "pack", "--spec", spec, "--out", OutputPath), "package inspector refuses the package");
        Assert.Contains("exceeds the 2000-byte limit", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnInspectorRefusalWithForceKeepsTheExistingFile()
    {
        var limits = PackageInspectionLimits.Default with { MaxPackageBytes = 2000 };
        var plugin = WriteInput("Example.dll", 1900, seed: 18);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));
        byte[] previous = [1, 2, 3];
        System.IO.File.WriteAllBytes(OutputPath, previous);

        Assert.Equal(Program.Failure, Run(limits, "pack", "--spec", spec, "--out", OutputPath, "--force"));

        Assert.Equal(previous, System.IO.File.ReadAllBytes(OutputPath));
        Assert.Equal([OutputPath], Directory.GetFiles(_outputDirectory));
    }

    [Fact]
    public void AnExistingOutputIsReplacedOnlyWithForce()
    {
        var plugin = WriteInput("Example.dll", 100, seed: 19);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));
        System.IO.File.WriteAllBytes(OutputPath, [1, 2, 3]);

        Assert.Equal(Program.Failure, Pack(spec));
        Assert.Contains("--force", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal([1, 2, 3], System.IO.File.ReadAllBytes(OutputPath));

        Assert.Equal(Program.Success, Run("pack", "--spec", spec, "--out", OutputPath, "--force"));
        Assert.Equal(1, Inspect(OutputPath).SchemaVersion);
    }

    [Fact]
    public void APatchersPackageWithoutTheBepInExRequirementIsRefused()
    {
        var patcher = WriteInput("ExampleCoop.Preloader.dll", 100, seed: 20);
        var spec = Spec(File(patcher, ModId + "/ExampleCoop.Preloader.dll", "patchers"));
        spec.Remove("requirements");

        AssertRefused(Pack(WriteSpec(spec)), "must declare the bepinex requirement");
    }

    [Theory]
    [InlineData("BepInEx")]
    [InlineData(".git")]
    public void AnOutputInsideAGameFolderOrAnotherRepositoryIsRefused(string marker)
    {
        var protectedFolder = Path.Combine(_root, "protected");
        Directory.CreateDirectory(Path.Combine(protectedFolder, marker));
        var nested = Directory.CreateDirectory(Path.Combine(protectedFolder, "nested")).FullName;
        var plugin = WriteInput("Example.dll", 100, seed: 21);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        var output = Path.Combine(nested, "example.umod");
        Assert.Equal(Program.Failure, Run("pack", "--spec", spec, "--out", output));
        Assert.Empty(Directory.GetFiles(nested));
    }

    [Fact]
    public void AnOutputInsideTheLauncherRepositoryIsAllowed()
    {
        var repository = Path.Combine(_root, "launcher-repo");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        System.IO.File.WriteAllText(Path.Combine(repository, OutputLocation.LauncherSolutionName), string.Empty);
        var artifacts = Directory.CreateDirectory(Path.Combine(repository, "artifacts")).FullName;
        var plugin = WriteInput("Example.dll", 100, seed: 22);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        Assert.Equal(Program.Success, Run("pack", "--spec", spec, "--out", Path.Combine(artifacts, "example.umod")));
    }

    [Theory]
    [InlineData("{\"modId\":\"example-coop\",\"version\":\"1.2.3\",\"games\":[],\"files\":[],\"schemaVersion\":2}", "unknown property 'schemaVersion'")]
    [InlineData("{\"modId\":\"example-coop\",\"modId\":\"x\",\"version\":\"1.2.3\",\"games\":[],\"files\":[]}", "duplicate property 'modId'")]
    [InlineData("{\"modId\":\"example-coop\",\"version\":\"1.2.3\",\"games\":[],\"files\":[],}", "not valid JSON")]
    [InlineData("{\"modId\":\"example-coop\",\"version\":\"1.2.3\",\"games\":[],\"files\":[]}", "lists no files")]
    public void AnInvalidSpecIsRefused(string json, string message)
    {
        var spec = Path.Combine(_input, "spec.json");
        System.IO.File.WriteAllText(spec, json);

        AssertRefused(Pack(spec), message);
    }

    [Fact]
    public void AnInvalidManifestValueIsRefusedByTheLaunchersReader()
    {
        var plugin = WriteInput("Example.dll", 100, seed: 23);
        var spec = Spec(File(plugin, "ExampleCoop/Example.dll"));
        spec["modId"] = "Example Coop";

        AssertRefused(Pack(WriteSpec(spec)), "manifest reader refuses the package: $.modId");
    }

    // L1: where inputs may come from.

    [Fact]
    public void ARelativeInputOutsideTheSpecFolderIsRefused()
    {
        WriteOutside("Outside.dll");
        var spec = WriteSpec(Spec(File("../elsewhere/Outside.dll", "ExampleCoop/Outside.dll")));

        AssertRefused(Pack(spec), "$.files[0].path resolves outside the pack spec's folder");
        Assert.Contains("--allow-outside-inputs", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAbsoluteInputOutsideTheSpecFolderIsRefused()
    {
        var outside = WriteOutside("Outside.dll");
        var spec = WriteSpec(Spec(File(outside, "ExampleCoop/Outside.dll")));

        AssertRefused(Pack(spec), "resolves outside the pack spec's folder");
    }

    [Fact]
    public void AnInputReachedThroughAJunctionOutOfTheSpecFolderIsRefused()
    {
        WriteOutside("Outside.dll");
        PackerTestLinks.CreateJunction(Path.Combine(_input, "linked"), Path.Combine(_root, "elsewhere"));
        var spec = WriteSpec(Spec(File("linked/Outside.dll", "ExampleCoop/Outside.dll")));

        AssertRefused(Pack(spec), "resolves through a link or junction to a file outside the pack spec's folder");
    }

    [Fact]
    public void AnInputOutsideTheSpecFolderIsPackedOnlyWithTheOption()
    {
        var outside = WriteOutside("Outside.dll");
        PackerTestLinks.CreateJunction(Path.Combine(_input, "linked"), Path.Combine(_root, "elsewhere"));
        var spec = WriteSpec(Spec(
            File("../elsewhere/Outside.dll", "ExampleCoop/Outside.dll"),
            File("linked/Outside.dll", "ExampleCoop/Linked.dll")));

        Assert.Equal(Program.Success, Run("pack", "--spec", spec, "--out", OutputPath, "--allow-outside-inputs"));

        Assert.Equal(2, Inspect(OutputPath).Files.Count);
        // An input outside the folder is printed with its full final path (the junction resolved).
        var printed = _output.ToString();
        Assert.Contains($"input: plugins/ExampleCoop/Linked.dll <- {outside}", printed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"input: plugins/ExampleCoop/Outside.dll <- {outside}", printed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"\\server\share\Example.dll", "is a UNC or network path")]
    [InlineData("//server/share/Example.dll", "is a UNC or network path")]
    [InlineData(@"\\localhost\C$\Example.dll", "is a UNC or network path")]
    [InlineData(@"\\.\C:\Example.dll", "is a device path")]
    [InlineData(@"\\?\C:\Example.dll", "is a device path")]
    [InlineData("//?/C:/Example.dll", "is a device path")]
    [InlineData(@"\??\C:\Example.dll", "is a device path")]
    [InlineData("Example.dll:hidden", "contains a colon beyond the drive letter")]
    [InlineData("Example.dll::$DATA", "contains a colon beyond the drive letter")]
    [InlineData(@"C:\folder\Example.dll:hidden:$DATA", "contains a colon beyond the drive letter")]
    [InlineData("C:Example.dll", "is drive-relative")]
    public void UncDeviceAndStreamPathsAreRefusedEvenWithTheOption(string path, string message)
    {
        WriteInput("Example.dll", 100, seed: 30);
        var spec = WriteSpec(Spec(File(path, "ExampleCoop/Example.dll")));

        AssertRefused(Run("pack", "--spec", spec, "--out", OutputPath, "--allow-outside-inputs"), "$.files[0].path " + message);
    }

    [Fact]
    public void AnAlternateDataStreamOfAnInputFileIsNeverRead()
    {
        var plugin = WriteInput("Example.dll", 100, seed: 31);
        System.IO.File.WriteAllBytes(plugin + ":hidden", [1, 2, 3]);
        var spec = WriteSpec(Spec(File("Example.dll:hidden", "ExampleCoop/Example.dll")));

        AssertRefused(Pack(spec), "alternate data stream");
    }

    // q96: no link is followed before it is checked, so a symbolic link to a network share never connects.
    // 127.0.0.1 keeps any accidental follow on loopback; the walk refuses the link before any open of it.

    private const string RemoteFile = @"\\127.0.0.1\nonexistent\x.dll";
    private const string RemoteFolder = @"\\127.0.0.1\nonexistent";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASymbolicLinkToANetworkFileIsRefusedBeforeItIsFollowed(bool allowOutside)
    {
        var link = Path.Combine(_input, "Remote.dll");
        PackerTestLinks.CreateSymbolicLinkOrSkip(link, RemoteFile, directory: false);
        var spec = WriteSpec(Spec(File("Remote.dll", "ExampleCoop/Remote.dll")));

        AssertRefused(
            allowOutside ? Run("pack", "--spec", spec, "--out", OutputPath, AllowOutside) : Pack(spec),
            $"$.files[0].path passes through a symbolic link ({link}); symbolic links are refused");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASymbolicFolderLinkToANetworkShareIsRefusedBeforeItIsFollowed(bool allowOutside)
    {
        var link = Path.Combine(_input, "remote");
        PackerTestLinks.CreateSymbolicLinkOrSkip(link, RemoteFolder, directory: true);
        var spec = WriteSpec(Spec(File("remote/x.dll", "ExampleCoop/x.dll")));

        AssertRefused(
            allowOutside ? Run("pack", "--spec", spec, "--out", OutputPath, AllowOutside) : Pack(spec),
            $"$.files[0].path passes through a symbolic link ({link}); symbolic links are refused");
    }

    [Fact]
    public void ASymbolicLinkToALocalFileInsideTheFolderIsRefusedToo()
    {
        WriteInput("Example.dll", 100, seed: 40);
        var link = Path.Combine(_input, "Alias.dll");
        PackerTestLinks.CreateSymbolicLinkOrSkip(link, Path.Combine(_input, "Example.dll"), directory: false);
        var spec = WriteSpec(Spec(File("Alias.dll", "ExampleCoop/Alias.dll")));

        AssertRefused(Pack(spec), $"passes through a symbolic link ({link})");
    }

    [Fact]
    public void AJunctionWhoseTargetPassesThroughASymbolicLinkIsRefused()
    {
        // The junction itself is local; its target path runs through a symbolic link to a network share, which
        // following the junction would reach. The target is walked before the junction is followed.
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var symbolic = Path.Combine(elsewhere, "share");
        PackerTestLinks.CreateSymbolicLinkOrSkip(symbolic, RemoteFolder, directory: true);
        PackerTestLinks.CreateJunction(Path.Combine(_input, "linked"), Path.Combine(symbolic, "sub"));
        var spec = WriteSpec(Spec(File("linked/x.dll", "ExampleCoop/x.dll")));

        AssertRefused(
            Run("pack", "--spec", spec, "--out", OutputPath, AllowOutside),
            $"$.files[0].path passes through a symbolic link ({symbolic})");
    }

    [Fact]
    public void AnOutsideInputBelowASymbolicLinkAboveTheSpecFolderIsRefusedWithTheOption()
    {
        var outside = WriteOutside("Outside.dll");
        var link = Path.Combine(_root, "elsewhere-link");
        PackerTestLinks.CreateSymbolicLinkOrSkip(link, Path.GetDirectoryName(outside)!, directory: true);
        var spec = WriteSpec(Spec(File(Path.Combine(link, "Outside.dll"), "ExampleCoop/Outside.dll")));

        AssertRefused(
            Run("pack", "--spec", spec, "--out", OutputPath, AllowOutside),
            $"$.files[0].path passes through a symbolic link ({link})");
    }

    [Fact]
    public void AnInputBelowALocalJunctionInsideTheFolderIsStillPacked()
    {
        var real = Directory.CreateDirectory(Path.Combine(_input, "real")).FullName;
        System.IO.File.WriteAllBytes(Path.Combine(real, "Example.dll"), [1, 2, 3]);
        PackerTestLinks.CreateJunction(Path.Combine(_input, "alias"), real);
        var spec = WriteSpec(Spec(File("alias/Example.dll", "ExampleCoop/Example.dll")));

        Assert.Equal(Program.Success, Pack(spec));

        Assert.Single(Inspect(OutputPath).Files);
        Assert.Contains($"input: plugins/ExampleCoop/Example.dll <- {Path.Combine("real", "Example.dll")}", _output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"\??\C:\target", @"\\?\C:\target", 7)]
    [InlineData(@"\??\c:\", @"\\?\c:\", 7)]
    [InlineData(@"\??\C:\a\b c\d.e", @"\\?\C:\a\b c\d.e", 7)]
    [InlineData(@"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\folder", @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\folder", 49)]
    public void AJunctionToALocalDriveOrVolumeIsWalked(string substituteName, string path, int rootLength)
    {
        var target = InputLocation.JunctionTarget(substituteName);

        Assert.NotNull(target);
        Assert.Equal(path, target.Value.Path);
        Assert.Equal(rootLength, target.Value.RootLength);
        Assert.True(target.Value.Path[..target.Value.RootLength].EndsWith('\\'));
    }

    [Theory]
    [InlineData(@"\??\UNC\127.0.0.1\nonexistent\folder")]
    [InlineData(@"\??\GLOBALROOT\Device\Mup\127.0.0.1\nonexistent")]
    [InlineData(@"\Device\HarddiskVolume1\folder")]
    [InlineData(@"\??\C:\folder:stream")]
    [InlineData(@"\??\C:folder")]
    [InlineData(@"\??\Volume{not-a-guid-at-all-not-a-guid-at-all-x}\folder")]
    [InlineData(@"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}")]
    [InlineData(@"C:\folder")]
    // q99: the kernel follows the raw name, Win32 would normalize it; any target where the two can differ is refused.
    [InlineData(@"\??\C:\a.\b")]
    [InlineData(@"\??\C:\a \b")]
    [InlineData(@"\??\C:\x\..\b")]
    [InlineData(@"\??\C:\x\.\b")]
    [InlineData(@"\??\C:/b")]
    [InlineData(@"\??\C:\a/b")]
    [InlineData(@"\??\C:\a\\b")]
    [InlineData("\\??\\C:\\a\0b")]
    [InlineData(@"\??\C:\a.")]
    [InlineData(@"\??\C:\a ")]
    [InlineData(@"\??\C:\..")]
    [InlineData(@"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\a.\b")]
    [InlineData(@"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\x\..\b")]
    [InlineData(@"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\a\\b")]
    [InlineData(@"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\a/b")]
    public void AJunctionToANetworkOrDevicePathIsRefused(string substituteName)
    {
        Assert.Null(InputLocation.JunctionTarget(substituteName));
    }

    // q99 Medium 1: junctions whose raw targets Windows would normalize into another folder. Each decoy that the
    // normalized path names holds a file, so a walk of the normalized path would pass; the raw name is what the
    // kernel would follow, and none of these targets may be followed at all.

    public static TheoryData<string, string> RawJunctionTargets => new()
    {
        { @"a.\b", @"a\b" },
        { @"a \b", @"a\b" },
        { @"x\..\b", @"b" },
        { "/b", @"b" }
    };

    [Theory]
    [MemberData(nameof(RawJunctionTargets))]
    public void AJunctionWithARawTargetThatWin32WouldNormalizeIsRefusedBeforeItIsFollowed(string rawSuffix, string normalizedSuffix)
    {
        var raw = Directory.CreateDirectory(Path.Combine(_input, "raw")).FullName;
        var normalized = Directory.CreateDirectory(Path.Combine(raw, normalizedSuffix)).FullName;
        System.IO.File.WriteAllBytes(Path.Combine(normalized, "x.dll"), [1, 1, 1]);
        Directory.CreateDirectory(Path.Combine(raw, "x"));

        // The raw folder itself exists too where NTFS allows its name, holding a different file.
        string? rawFolder = null;
        if (!rawSuffix.Contains("..", StringComparison.Ordinal) && !rawSuffix.Contains('/', StringComparison.Ordinal))
        {
            rawFolder = @"\\?\" + raw + "\\" + rawSuffix;
            Directory.CreateDirectory(rawFolder);
            System.IO.File.WriteAllBytes(rawFolder + @"\x.dll", [9, 9, 9]);
        }

        var link = Directory.CreateDirectory(Path.Combine(_input, "linked")).FullName;
        try
        {
            PackerTestLinks.SetRawJunctionTarget(link, @"\??\" + raw + (rawSuffix.StartsWith('/') ? string.Empty : "\\") + rawSuffix);
            var spec = WriteSpec(Spec(File("linked/x.dll", "ExampleCoop/x.dll")));

            AssertRefused(
                Run("pack", "--spec", spec, "--out", OutputPath, AllowOutside),
                $"$.files[0].path passes through a junction ({link}) whose target is not a plain path to a folder on a local drive or volume.");
            Assert.DoesNotContain("input:", _output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            // The raw folder is removed even when removing the junction fails (q100 L4).
            try
            {
                Directory.Delete(link);
            }
            finally
            {
                if (rawFolder is not null)
                {
                    Directory.Delete(@"\\?\" + raw + "\\" + rawSuffix.Split('\\')[0], recursive: true);
                }
            }
        }
    }

    // q99 Low-Medium 2: a junction retargeted after its target was read changes nothing, because the walk goes on
    // below the handle of the target it checked and opens the input relative to that handle, never by name.

    [Fact]
    public void AJunctionRetargetedAfterItsTargetWasReadIsNotFollowedToTheNewTarget()
    {
        var real = Directory.CreateDirectory(Path.Combine(_input, "real")).FullName;
        System.IO.File.WriteAllBytes(Path.Combine(real, "Example.dll"), [1, 2, 3]);
        var other = Directory.CreateDirectory(Path.Combine(_input, "other")).FullName;
        System.IO.File.WriteAllBytes(Path.Combine(other, "Example.dll"), [6, 6, 6, 6]);
        var alias = Path.Combine(_input, "alias");
        PackerTestLinks.CreateJunction(alias, real);
        var spec = WriteSpec(Spec(File("alias/Example.dll", "ExampleCoop/Example.dll")));
        var retargeted = 0;
        var packer = new UmodPacker
        {
            AfterJunctionRead = path =>
            {
                Assert.Equal(alias, path);
                PackerTestLinks.SetRawJunctionTarget(alias, @"\??\" + other);
                retargeted++;
            }
        };

        Assert.Equal(Program.Success, Run(packer, "pack", "--spec", spec, "--out", OutputPath));

        Assert.Equal(1, retargeted);
        Assert.Equal(other, new DirectoryInfo(alias).LinkTarget);
        Assert.Contains($"input: plugins/ExampleCoop/Example.dll <- {Path.Combine("real", "Example.dll")}", _output.ToString(), StringComparison.Ordinal);
        using var archive = ZipFile.OpenRead(OutputPath);
        using var entry = new MemoryStream();
        archive.GetEntry("plugins/ExampleCoop/Example.dll")!.Open().CopyTo(entry);
        Assert.Equal(new byte[] { 1, 2, 3 }, entry.ToArray());
    }

    // q100 L1: a data reparse point (cloud placeholder, deduplication) is reopened through the handle that was
    // checked, never by name again. A tag swapped for a symbolic link to a network share in between is not followed:
    // Windows cannot reparse an empty relative name, so the reopen fails with ERROR_INVALID_REPARSE_DATA. A reopen by
    // name would follow the link to the share and fail with a network error instead. 127.0.0.1 keeps such a follow on
    // loopback; the test never connects to it.

    private const uint DataReparseTag = 0x80000013; // IO_REPARSE_TAG_DEDUP; non-surrogate, holds the file's own data.
    private const int InvalidReparseDataError = 4392;

    [Fact]
    public void ADataReparsePointSwappedForASymbolicLinkBeforeTheReopenIsNotFollowed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Reparse points are a Windows feature.");
        var probe = Path.Combine(_root, "symlink-probe");
        System.IO.File.WriteAllBytes(probe, []);
        Assert.SkipUnless(
            PackerTestLinks.TrySetSymbolicLinkReparsePoint(probe, @"\??\UNC\127.0.0.1\nonexistent\x.dll"),
            "Writing a symbolic link reparse point needs Developer Mode or administrator rights.");
        PackerTestLinks.DeleteReparsePoint(probe, NativeFile.ReparseTagSymlink);

        // NTFS takes a symbolic link reparse point only on an empty file.
        var input = Path.Combine(_input, "Cloud.dll");
        System.IO.File.WriteAllBytes(input, []);
        PackerTestLinks.SetDataReparsePoint(input, DataReparseTag);
        var spec = WriteSpec(Spec(File("Cloud.dll", "ExampleCoop/Cloud.dll")));
        var swapped = 0;
        var packer = new UmodPacker
        {
            BeforeDataReopen = path =>
            {
                Assert.Equal(input, path);
                PackerTestLinks.DeleteReparsePoint(input, DataReparseTag);
                Assert.True(PackerTestLinks.TrySetSymbolicLinkReparsePoint(input, @"\??\UNC\127.0.0.1\nonexistent\x.dll"));
                swapped++;
            }
        };

        // The test folder's recursive delete removes the link without following it.
        AssertRefused(
            Run(packer, "pack", "--spec", spec, "--out", OutputPath),
            $"$.files[0].path changed while it was opened ({input}): its reparse point was replaced "
            + $"({Marshal.GetPInvokeErrorMessage(InvalidReparseDataError)}); pack again.");
        Assert.Equal(1, swapped);
        Assert.Equal(@"\\127.0.0.1\nonexistent\x.dll", new FileInfo(input).LinkTarget);
        Assert.DoesNotContain("input:", _output.ToString(), StringComparison.Ordinal);
    }

    // q100 L2: when reading the reopened handle's identity throws, that handle is closed at once, not left to the
    // finalizer: the input can be opened for writing with no sharing right after the refusal.

    [Fact]
    public void AReopenedInputIsClosedWhenItsIdentityCannotBeRead()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Reparse points are a Windows feature.");
        var input = WriteInput("Data.dll", 100, seed: 60);
        PackerTestLinks.SetDataReparsePoint(input, DataReparseTag);
        var spec = WriteSpec(Spec(File("Data.dll", "ExampleCoop/Data.dll")));
        var reads = 0;
        var packer = new UmodPacker
        {
            // No filter handles the test tag, so the tag is removed before the reopen; the reopen then succeeds and
            // the injected reader throws on the reopened handle.
            BeforeDataReopen = _ => PackerTestLinks.DeleteReparsePoint(input, DataReparseTag),
            ReadInputIdentity = _ =>
            {
                reads++;
                throw new IOException("injected identity failure");
            }
        };

        AssertRefused(
            Run(packer, "pack", "--spec", spec, "--out", OutputPath),
            "$.files[0].path) cannot be read: injected identity failure");
        Assert.Equal(1, reads);
        using var exclusive = new FileStream(input, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(100, exclusive.Length);
    }

    // q100 L3: only fixed and removable drives count as local, matching the volume-device rule (an optical drive
    // stands for \Device\CdRom0, a RAM disk for a driver-specific device).

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    [InlineData(3u, true)]
    [InlineData(4u, false)]
    [InlineData(5u, false)]
    [InlineData(6u, false)]
    public void OnlyFixedAndRemovableDrivesAreLocal(uint driveType, bool local)
    {
        Assert.Equal(local, NativeFile.IsLocalDriveType(driveType));
    }

    // q100 L4: a drive letter left behind by a killed test host is removed; other letters are not.

    [Fact]
    public void AStaleTestDriveIsRemovedAndOtherDrivesAreKept()
    {
        var other = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "cryostation-packer-other-" + Guid.NewGuid().ToString("N"))).FullName;
        var stale = PackerTestLinks.DefineTemporaryDrive(_input);
        string? kept = null;
        try
        {
            kept = PackerTestLinks.DefineTemporaryDrive(other);

            var removed = PackerTestLinks.RemoveStaleTemporaryDrives(StaleDrivePrefix);

            Assert.Contains(stale, removed);
            Assert.DoesNotContain(kept, removed);
            Assert.Null(PackerTestLinks.Definition(stale));
            Assert.Equal(@"\??\" + other, PackerTestLinks.Definition(kept));
        }
        finally
        {
            try
            {
                if (kept is not null)
                {
                    PackerTestLinks.RemoveTemporaryDrive(kept);
                }
            }
            finally
            {
                if (PackerTestLinks.Definition(stale) is not null)
                {
                    PackerTestLinks.RemoveTemporaryDrive(stale);
                }

                Directory.Delete(other);
            }
        }
    }

    // q99 Low 3: a drive letter must stand for a volume device; a subst drive is a folder that would be followed
    // without being walked.

    [Theory]
    [InlineData(@"\Device\HarddiskVolume3", true)]
    [InlineData(@"\Device\HarddiskVolume12", true)]
    [InlineData(@"\Device\VeraCryptVolumeV", true)]
    [InlineData(@"\??\C:\folder", false)]
    [InlineData(@"\??\UNC\127.0.0.1\nonexistent", false)]
    [InlineData(@"\Device\LanmanRedirector\;Z:0000000000012345\127.0.0.1\nonexistent", false)]
    [InlineData(@"\Device\Mup\127.0.0.1\nonexistent", false)]
    [InlineData(@"\Device\HarddiskVolume3\folder", false)]
    [InlineData(@"\Device\CdRom0", false)]
    [InlineData(@"\Device\", false)]
    [InlineData(@"C:\folder", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAVolumeDeviceCountsAsALocalDrive(string? target, bool volume)
    {
        Assert.Equal(volume, InputLocation.IsVolumeDevice(target));
    }

    [Fact]
    public void TheSystemDriveStandsForAVolumeDevice()
    {
        var drive = Path.GetPathRoot(_root)![..2];
        Assert.True(InputLocation.IsVolumeDevice(NativeFile.DosDeviceTarget(drive)), NativeFile.DosDeviceTarget(drive));
    }

    [Fact]
    public void AnInputOnASubstDriveIsRefused()
    {
        WriteInput("Example.dll", 100, seed: 50);
        var drive = PackerTestLinks.DefineTemporaryDrive(_input);
        try
        {
            var spec = WriteSpec(Spec(File(drive + @"\Example.dll", "ExampleCoop/Example.dll")));

            AssertRefused(
                Run("pack", "--spec", spec, "--out", OutputPath, AllowOutside),
                $"$.files[0].path is on {drive}\\, which is not a local volume but stands for \\??\\{_input}");
        }
        finally
        {
            PackerTestLinks.RemoveTemporaryDrive(drive);
        }
    }

    [Fact]
    public void AnOutputOnASubstDriveIsRefused()
    {
        WriteInput("Example.dll", 100, seed: 51);
        var spec = WriteSpec(Spec(File("Example.dll", "ExampleCoop/Example.dll")));
        var drive = PackerTestLinks.DefineTemporaryDrive(_outputDirectory);
        try
        {
            AssertRefused(
                Run("pack", "--spec", spec, "--out", drive + @"\example.umod"),
                $"The output folder is on {drive}\\, which is not a local volume");
        }
        finally
        {
            PackerTestLinks.RemoveTemporaryDrive(drive);
        }
    }

    [Fact]
    public void AJunctionToASubstDriveIsRefused()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        System.IO.File.WriteAllBytes(Path.Combine(elsewhere, "x.dll"), [7, 7, 7]);
        var link = Directory.CreateDirectory(Path.Combine(_input, "linked")).FullName;
        var drive = PackerTestLinks.DefineTemporaryDrive(elsewhere);
        try
        {
            PackerTestLinks.SetRawJunctionTarget(link, @"\??\" + drive + "\\");
            var spec = WriteSpec(Spec(File("linked/x.dll", "ExampleCoop/x.dll")));

            AssertRefused(
                Run("pack", "--spec", spec, "--out", OutputPath, AllowOutside),
                $"$.files[0].path is on {drive}\\, which is not a local volume");
        }
        finally
        {
            PackerTestLinks.RemoveTemporaryDrive(drive);
        }
    }

    // q96 Info 3: a spec at a drive root. Writing into a real drive root is not done in tests; the folder rules
    // are pure functions, so they are checked directly.

    [Theory]
    [InlineData(@"C:\Example.dll", @"C:\", true)]
    [InlineData(@"C:\bin\Example.dll", @"C:\", true)]
    [InlineData(@"C:\", @"C:\", false)]
    [InlineData(@"D:\Example.dll", @"C:\", false)]
    [InlineData(@"C:\spec\Example.dll", @"C:\spec", true)]
    [InlineData(@"C:\spec\Example.dll", @"C:\spec\", true)]
    [InlineData(@"C:\spec-other\Example.dll", @"C:\spec", false)]
    [InlineData(@"C:\spec", @"C:\spec", false)]
    public void ContainmentWorksForADriveRootAndForAFolder(string path, string folder, bool inside)
    {
        Assert.Equal(inside, InputLocation.IsInside(path, folder));
    }

    [Fact]
    public void TheWalkFromADriveRootCoversEveryComponent()
    {
        Assert.Equal(@"C:\", InputLocation.WithSeparator(@"C:\"));
        Assert.Equal(@"C:\spec\", InputLocation.WithSeparator(@"C:\spec"));
        Assert.Equal(
            ["bin", "Example.dll"],
            InputLocation.Names(@"C:\bin\Example.dll", InputLocation.WithSeparator(@"C:\").Length));
        Assert.Equal(
            ["bin", "Example.dll"],
            InputLocation.Names(@"C:\spec\bin\Example.dll", InputLocation.WithSeparator(@"C:\spec").Length));
        Assert.Equal(["t"], InputLocation.Names(@"C:\t\", 3));
        Assert.Empty(InputLocation.Names(@"C:\", 3));
    }

    // q96 Low 2: UNC and device output paths are refused on their text, before anything is created.

    [Theory]
    [InlineData(@"\\127.0.0.1\nonexistent\example.umod", "The output path resolves to a UNC or network path")]
    [InlineData("//127.0.0.1/nonexistent/example.umod", "The output path resolves to a UNC or network path")]
    [InlineData(@"\\?\{out}", "The output path resolves to a device path")]
    [InlineData(@"\\.\{out}", "The output path resolves to a device path")]
    [InlineData(@"{out}:stream.umod", "The output path contains a colon beyond the drive letter")]
    public void UncAndDeviceOutputPathsAreRefusedBeforeAPartialFileIsCreated(string output, string message)
    {
        var plugin = WriteInput("Example.dll", 100, seed: 41);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        AssertRefused(Run("pack", "--spec", spec, "--out", output.Replace("{out}", OutputPath, StringComparison.Ordinal)), message);

        Assert.Empty(Directory.GetFileSystemEntries(_outputDirectory));
    }

    // q96 lead decision: the output path is walked like an input before any link is followed.

    [Fact]
    public void AnOutputFolderThatIsASymbolicLinkToANetworkShareIsRefusedWithoutFollowingIt()
    {
        var link = Path.Combine(_root, "remote-out");
        PackerTestLinks.CreateSymbolicLinkOrSkip(link, RemoteFolder, directory: true);
        var plugin = WriteInput("Example.dll", 100, seed: 42);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        AssertRefused(
            Run("pack", "--spec", spec, "--out", Path.Combine(link, "example.umod")),
            $"The output folder passes through a symbolic link ({link}); symbolic links are refused");
    }

    [Fact]
    public void AnOutputFolderThatIsASymbolicLinkToALocalFolderIsRefused()
    {
        var link = Path.Combine(_root, "out-link");
        PackerTestLinks.CreateSymbolicLinkOrSkip(link, _outputDirectory, directory: true);
        var plugin = WriteInput("Example.dll", 100, seed: 43);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        AssertRefused(
            Run("pack", "--spec", spec, "--out", Path.Combine(link, "example.umod")),
            $"The output folder passes through a symbolic link ({link})");
    }

    [Fact]
    public void AnExistingOutputFileThatIsASymbolicLinkIsRefusedWithForce()
    {
        var target = Path.Combine(_root, "elsewhere-target.umod");
        System.IO.File.WriteAllBytes(target, [1, 2, 3]);
        PackerTestLinks.CreateSymbolicLinkOrSkip(OutputPath, target, directory: false);
        var plugin = WriteInput("Example.dll", 100, seed: 44);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        Assert.Equal(Program.Failure, Run("pack", "--spec", spec, "--out", OutputPath, "--force"));

        Assert.Contains($"The output path passes through a symbolic link ({OutputPath})", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal([1, 2, 3], System.IO.File.ReadAllBytes(target));
        Assert.Equal([OutputPath], Directory.GetFiles(_outputDirectory));
    }

    [Fact]
    public void AnOutputFolderReachedThroughAJunctionToALocalFolderStillWorks()
    {
        var link = Path.Combine(_root, "out-junction");
        PackerTestLinks.CreateJunction(link, _outputDirectory);
        var plugin = WriteInput("Example.dll", 100, seed: 45);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        Assert.Equal(Program.Success, Run("pack", "--spec", spec, "--out", Path.Combine(link, "example.umod")));

        Assert.Single(Inspect(OutputPath).Files);
        AssertPrintedDigest(OutputPath);
    }

    // q96 Info 4: when the partial file cannot be deleted through its handle, the fallback closes the stream
    // before the handle, so neither the fallback nor the later close throws and the original error survives.

    [Fact]
    public void TheCleanupFallbackClosesTheStreamBeforeItsHandle()
    {
        var partial = Path.Combine(_outputDirectory, ".example.umod.test.partial");
        // A handle without delete access: marking the file for deletion through it fails, which forces the
        // fallback; the stream still holds unflushed bytes.
        var handle = System.IO.File.OpenHandle(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var stream = new FileStream(handle, FileAccess.ReadWrite, 4096);
        stream.Write([1, 2, 3]);

        var cleanup = Record.Exception(() =>
        {
            UmodPacker.DeletePartial(handle, stream, partial, _output);
            UmodPacker.CloseQuietly(stream);
            handle.Dispose();
        });

        Assert.Null(cleanup);
        Assert.True(handle.IsClosed);
        Assert.False(System.IO.File.Exists(partial));
        Assert.DoesNotContain("warning", _output.ToString(), StringComparison.Ordinal);
    }

    private const string AllowOutside = "--allow-outside-inputs";

    // L2: the partial package between inspection and the digest.

    [Fact]
    public void ThePartialPackageCannotBeOpenedByAnotherHandle()
    {
        var plugin = WriteInput("Example.dll", 100, seed: 32);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));
        Exception? readRefusal = null;
        Exception? writeRefusal = null;
        var packer = new UmodPacker
        {
            AfterInspection = (path, _) =>
            {
                readRefusal = Record.Exception(
                    () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose());
                writeRefusal = Record.Exception(
                    () => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose());
            }
        };

        Assert.Equal(Program.Success, Run(packer, "pack", "--spec", spec, "--out", OutputPath));

        Assert.IsType<IOException>(readRefusal);
        Assert.IsType<IOException>(writeRefusal);
        AssertPrintedDigest(OutputPath);
    }

    [Fact]
    public void AChangeToThePartialPackageAfterInspectionFailsAndKeepsTheExistingOutput()
    {
        var plugin = WriteInput("Example.dll", 100, seed: 33);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));
        byte[] previous = [1, 2, 3];
        System.IO.File.WriteAllBytes(OutputPath, previous);
        var packer = new UmodPacker
        {
            // Stands in for anything that could change the bytes between the inspector and the digest.
            AfterInspection = (_, stream) =>
            {
                stream.Seek(-1, SeekOrigin.End);
                stream.WriteByte(0x5A);
            }
        };

        Assert.Equal(Program.Failure, Run(packer, "pack", "--spec", spec, "--out", OutputPath, "--force"));

        Assert.Contains("changed after it was written", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal(previous, System.IO.File.ReadAllBytes(OutputPath));
        Assert.Equal([OutputPath], Directory.GetFiles(_outputDirectory));
        Assert.DoesNotContain("sha256:", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AChangeAfterTheMoveIsReportedAndNoDigestIsPrinted()
    {
        var plugin = WriteInput("Example.dll", 100, seed: 34);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));
        var packer = new UmodPacker
        {
            AfterMove = path =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                stream.Seek(-1, SeekOrigin.End);
                stream.WriteByte(0x5A);
            }
        };

        Assert.Equal(Program.Failure, Run(packer, "pack", "--spec", spec, "--out", OutputPath));

        var error = _error.ToString();
        Assert.Contains($"The package was moved to {OutputPath}, but re-reading it gave a different SHA-256", error, StringComparison.Ordinal);
        Assert.Contains("Do not publish this file", error, StringComparison.Ordinal);
        Assert.DoesNotContain("sha256:", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnreadablePackageAfterTheMoveIsReported()
    {
        var plugin = WriteInput("Example.dll", 100, seed: 35);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));
        FileStream? blocker = null;
        var packer = new UmodPacker
        {
            AfterMove = path => blocker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
        };

        try
        {
            Assert.Equal(Program.Failure, Run(packer, "pack", "--spec", spec, "--out", OutputPath));
        }
        finally
        {
            blocker?.Dispose();
        }

        Assert.Contains("but it could not be re-read to confirm its SHA-256", _error.ToString(), StringComparison.Ordinal);
    }

    // L3: the output location.

    [Fact]
    public void AnOutputFolderReachedThroughAJunctionIntoAGameFolderIsRefused()
    {
        var game = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(game, "BepInEx"));
        var inside = Directory.CreateDirectory(Path.Combine(game, "sub")).FullName;
        var link = Path.Combine(_root, "harmless-looking");
        PackerTestLinks.CreateJunction(link, inside);
        var plugin = WriteInput("Example.dll", 100, seed: 36);
        var spec = WriteSpec(Spec(File(plugin, "ExampleCoop/Example.dll")));

        Assert.Equal(Program.Failure, Run("pack", "--spec", spec, "--out", Path.Combine(link, "example.umod")));

        Assert.Contains("inside a game folder", _error.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(inside));
    }

    [Fact]
    public void AnInputThatIsTheOutputThroughAHardLinkIsRefusedWithForce()
    {
        byte[] previous = [1, 2, 3];
        System.IO.File.WriteAllBytes(OutputPath, previous);
        PackerTestLinks.CreateHardLink(Path.Combine(_input, "Alias.dll"), OutputPath);
        var spec = WriteSpec(Spec(File("Alias.dll", "ExampleCoop/Alias.dll")));

        Assert.Equal(Program.Failure, Run("pack", "--spec", spec, "--out", OutputPath, "--force"));

        Assert.Contains("The output file is also one of the input files.", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal(previous, System.IO.File.ReadAllBytes(OutputPath));
        Assert.Equal([OutputPath], Directory.GetFiles(_outputDirectory));
    }

    [Fact]
    public void AnInputThatIsTheOutputThroughAJunctionIsRefusedWithForce()
    {
        byte[] previous = [1, 2, 3];
        System.IO.File.WriteAllBytes(OutputPath, previous);
        PackerTestLinks.CreateJunction(Path.Combine(_input, "out-alias"), _outputDirectory);
        var spec = WriteSpec(Spec(File("out-alias/EXAMPLE.UMOD", "ExampleCoop/Alias.dll")));

        Assert.Equal(
            Program.Failure,
            Run("pack", "--spec", spec, "--out", OutputPath, "--force", "--allow-outside-inputs"));

        Assert.Contains("The output file is also one of the input files.", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal(previous, System.IO.File.ReadAllBytes(OutputPath));
    }

    // L4: the bytes are reproducible for one OS and .NET version; this pins them for Windows.

    [Fact]
    public void TheZipHeadersOfATinyPackageArePinnedOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The pinned headers are the Windows ones (\"version made by\" names the OS).");
        System.IO.File.WriteAllBytes(Path.Combine(_input, "A.dll"), "x"u8.ToArray());
        var spec = Spec(File("A.dll", "A/A.dll"));
        spec.Remove("requirements");
        spec.Remove("dependencies");

        Assert.Equal(Program.Success, Pack(WriteSpec(spec)));

        var headers = ZipHeaders(System.IO.File.ReadAllBytes(OutputPath));
        Assert.Equal(PinnedHeaders, headers);
        Assert.Equal(665, new FileInfo(OutputPath).Length);
        Assert.Equal("a8aa3a8e3da381fdc0b3f9223c2c219921b31abd43519fe5ba992c8ddbafddbe", Sha256(OutputPath));
    }

    private int Pack(string specPath) => Run("pack", "--spec", specPath, "--out", OutputPath);

    private int Run(UmodPacker packer, params string[] args) =>
        Program.Run(args, _output, _error, packer, TestContext.Current.CancellationToken);

    private int Run(params string[] args) => Run(PackageInspectionLimits.Default, args);

    private int Run(PackageInspectionLimits limits, params string[] args) =>
        Program.Run(args, _output, _error, limits, TestContext.Current.CancellationToken);

    private void AssertRefused(int exitCode, string message)
    {
        Assert.Equal(Program.Failure, exitCode);
        Assert.Contains(message, _error.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_outputDirectory));
    }

    private void AssertPrintedDigest(string package)
    {
        var printed = _output.ToString();
        Assert.Contains($"sha256: {Sha256(package)}", printed, StringComparison.Ordinal);
        Assert.Contains($"sizeBytes: {new FileInfo(package).Length}", printed, StringComparison.Ordinal);
        Assert.Contains("accepted by the launcher's UmodPackageInspector", printed, StringComparison.Ordinal);
    }

    /// <summary>Neither the input folder nor any absolute or backslash path ends up in the package.</summary>
    private void AssertNoLocalPaths(string package)
    {
        var bytes = System.IO.File.ReadAllBytes(package);
        var text = Encoding.Latin1.GetString(bytes);
        Assert.DoesNotContain(_root, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_root.Replace('\\', '/'), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("input", ReadManifestText(package), StringComparison.Ordinal);
        Assert.DoesNotContain("\\", ReadManifestText(package), StringComparison.Ordinal);
    }

    private static void AssertArchiveShape(string package, string[] expectedEntries)
    {
        using var archive = ZipFile.OpenRead(package);
        Assert.Equal(expectedEntries, archive.Entries.Select(entry => entry.FullName));
        Assert.All(archive.Entries, entry =>
        {
            Assert.False(entry.FullName.EndsWith('/'));
            Assert.Equal(entry.Length, entry.CompressedLength);
            Assert.Equal(0, entry.ExternalAttributes);
            Assert.Equal(new DateTime(1980, 1, 1, 0, 0, 0), entry.LastWriteTime.DateTime);
        });
    }

    private static UmodManifest Inspect(string package)
    {
        using var stream = System.IO.File.OpenRead(package);
        return new UmodPackageInspector().Inspect(stream, ModId, Version, TestContext.Current.CancellationToken);
    }

    private static string ReadManifestText(string package)
    {
        using var archive = ZipFile.OpenRead(package);
        using var reader = new StreamReader(archive.GetEntry("umod.json")!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// The headers System.IO.Compression (.NET 10, Windows) writes for the tiny package: version needed 2.0
    /// (<c>1400</c>), no flags, method 0 (stored), DOS time 0 and date <c>2100</c> (1980-01-01), CRC-32, equal
    /// sizes, no extra field; the central headers add "version made by" <c>1400</c> (2.0, host 0 = MS-DOS/Windows),
    /// no comment, disk 0, internal and external attributes 0 and the local header offset.
    /// A different OS or .NET version may legitimately change these bytes (docs/MOD_FORMAT.md).
    /// </summary>
    private static readonly string[] PinnedHeaders =
    [
        "504B030414000000000000002100F1D55679BA010000BA01000009000000756D6F642E6A736F6E",
        "504B0304140000000000000021008316DC8C01000000010000000F000000706C7567696E732F412F412E646C6C",
        "504B0102140014000000000000002100F1D55679BA010000BA010000090000000000000000000000000000000000756D6F642E6A736F6E",
        "504B01021400140000000000000021008316DC8C01000000010000000F00000000000000000000000000E1010000706C7567696E732F412F412E646C6C",
        "504B05060000000002000200740000000F0200000000"
    ];

    /// <summary>
    /// The raw local headers (in file order), central directory headers and end-of-central-directory record,
    /// each as hex, found by walking the central directory.
    /// </summary>
    private static string[] ZipHeaders(byte[] zip)
    {
        var end = zip.Length - 22;
        Assert.Equal(0x06054B50u, BitConverter.ToUInt32(zip, end));
        int entries = BitConverter.ToUInt16(zip, end + 10);
        var centralOffset = (int)BitConverter.ToUInt32(zip, end + 16);
        var locals = new List<string>();
        var centrals = new List<string>();
        var position = centralOffset;
        for (var i = 0; i < entries; i++)
        {
            Assert.Equal(0x02014B50u, BitConverter.ToUInt32(zip, position));
            var centralLength = 46 + BitConverter.ToUInt16(zip, position + 28) + BitConverter.ToUInt16(zip, position + 30)
                + BitConverter.ToUInt16(zip, position + 32);
            centrals.Add(Convert.ToHexString(zip, position, centralLength));
            var local = (int)BitConverter.ToUInt32(zip, position + 42);
            Assert.Equal(0x04034B50u, BitConverter.ToUInt32(zip, local));
            var localLength = 30 + BitConverter.ToUInt16(zip, local + 26) + BitConverter.ToUInt16(zip, local + 28);
            locals.Add(Convert.ToHexString(zip, local, localLength));
            position += centralLength;
        }

        return [.. locals, .. centrals, Convert.ToHexString(zip, end, 22)];
    }

    private static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(System.IO.File.ReadAllBytes(path)));

    private string WriteOutside(string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var path = Path.Combine(folder, name);
        System.IO.File.WriteAllBytes(path, [7, 7, 7]);
        return path;
    }

    private string WriteInput(string name, int length, int seed)
    {
        var path = Path.Combine(_input, name);
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        System.IO.File.WriteAllBytes(path, bytes);
        return path;
    }

    private static JsonObject File(string path, string destination, string? root = null)
    {
        var file = new JsonObject { ["path"] = path, ["destination"] = destination };
        if (root is not null)
        {
            file["root"] = root;
        }

        return file;
    }

    private static JsonObject Spec(params JsonObject[] files) => new()
    {
        ["modId"] = ModId,
        ["version"] = Version,
        ["games"] = new JsonArray(new JsonObject { ["gameId"] = "example-game", ["versionConstraint"] = "*" }),
        ["dependencies"] = new JsonArray(),
        ["requirements"] = new JsonArray(new JsonObject { ["id"] = "bepinex", ["versionConstraint"] = ">=5.4.21 <6.0.0" }),
        ["files"] = new JsonArray(files.Cast<JsonNode>().ToArray())
    };

    private string WriteSpec(JsonObject spec, string name = "spec.json")
    {
        var path = Path.Combine(_input, name);
        System.IO.File.WriteAllText(path, spec.ToJsonString());
        return path;
    }
}
