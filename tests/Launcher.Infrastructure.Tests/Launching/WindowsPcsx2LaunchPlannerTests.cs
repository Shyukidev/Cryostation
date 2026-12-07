using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// The PCSX2 plan of ADR 0014 against temporary folders only: an empty file named
/// <c>pcsx2-qt.exe</c> stands in for PCSX2 and a few bytes named <c>.chd</c>/<c>.iso</c> stand in
/// for a disc image. Nothing is started; the planner only opens files and never reads an image.
/// </summary>
public sealed class WindowsPcsx2LaunchPlannerTests : IDisposable
{
    private const string GameId = "shadow-tower-abyss";
    private readonly TemporaryDirectory _directory = new();
    private readonly WindowsPcsx2LaunchPlanner _planner = new();

    public WindowsPcsx2LaunchPlannerTests()
    {
        EmulatorFolder = Directory.CreateDirectory(Path.Combine(_directory.Path, "PCSX2 ü")).FullName;
        Emulator = Path.Combine(EmulatorFolder, "pcsx2-qt.exe");
        File.WriteAllBytes(Emulator, [0x4D, 0x5A]);
        ImageFolder = Directory.CreateDirectory(Path.Combine(_directory.Path, "PS2 Images [EN] ✓")).FullName;
        Image = FakeImage("Shadow Tower Abyss (Translated) ü.chd");
    }

    private string EmulatorFolder { get; }

    private string Emulator { get; }

    private string ImageFolder { get; }

    private string Image { get; }

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void TheChosenPcsx2IsPlannedWithTheImageLastAfterTheEndOfOptionsAndBothAreHeldUntilDisposed()
    {
        var plan = _planner.Plan(Installation(), Profile());

        Assert.Equal(Emulator, plan.ExecutablePath);
        Assert.Equal(Emulator, plan.ResolvedExecutablePath, ignoreCase: true);
        Assert.Equal(EmulatorFolder, plan.WorkingDirectory, ignoreCase: true);
        Assert.Equal(["-batch", "--"], plan.Arguments.Take(2));
        Assert.Equal(Image, plan.Arguments[^1], ignoreCase: true);

        // PCSX2 is held without write or delete sharing, its folder without delete sharing.
        Assert.ThrowsAny<IOException>(() => File.OpenWrite(Emulator).Dispose());
        Assert.ThrowsAny<IOException>(() => File.Delete(Emulator));
        Assert.ThrowsAny<IOException>(() => Directory.Move(EmulatorFolder, EmulatorFolder + " moved"));

        // The image is held with read sharing only: others may read it, nobody may write, move or delete it.
        File.OpenRead(Image).Dispose();
        Assert.ThrowsAny<IOException>(() => new FileStream(Image, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        Assert.ThrowsAny<IOException>(() => File.Delete(Image));
        Assert.ThrowsAny<IOException>(() => File.Move(Image, Image + ".moved"));

        plan.Dispose();
        File.OpenWrite(Emulator).Dispose();
        new FileStream(Image, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose();
        Directory.Move(EmulatorFolder, EmulatorFolder + " moved");
    }

    [Theory]
    [InlineData(false, false, new[] { "--" })]
    [InlineData(false, true, new[] { "-batch", "--" })]
    [InlineData(true, false, new[] { "-fullscreen", "--" })]
    [InlineData(true, true, new[] { "-fullscreen", "-batch", "--" })]
    public void TheProcessGetsExactlyTheTogglesTheEndOfOptionsAndTheImageWithoutAShell(bool fullscreen, bool exitWithGame, string[] options)
    {
        using var plan = _planner.Plan(Installation(), Profile(fullscreen, exitWithGame));

        var start = WindowsGameProcessLauncher.CreateStartInfo(plan);

        Assert.False(start.UseShellExecute);
        Assert.Equal(string.Empty, start.Verb);
        Assert.Equal(string.Empty, start.Arguments);
        Assert.Equal(plan.ResolvedExecutablePath, start.FileName);
        Assert.Equal(options.Length + 1, start.ArgumentList.Count);
        Assert.Equal(options, start.ArgumentList.Take(options.Length));
        Assert.Equal(Image, start.ArgumentList[^1], ignoreCase: true);
    }

    [Fact]
    public void AnIsoImageAndAnImageWithASecondHardLinkAreAllowed()
    {
        var iso = FakeImage("Original.ISO");
        using (var plan = _planner.Plan(Installation(iso), Profile()))
        {
            Assert.Equal(iso, plan.Arguments[^1], ignoreCase: true);
        }

        var link = Path.Combine(_directory.Path, "second link.chd");
        Assert.True(FileSystemLinks.TryCreateHardLink(link, Image), "A hard link could not be created here.");
        using var linked = _planner.Plan(Installation(), Profile());
        Assert.Equal(Image, linked.Arguments[^1], ignoreCase: true);
    }

    [Fact]
    public void MissingConfigurationIsReportedBeforeAnyFileIsOpened()
    {
        Assert.Equal(GameLaunchError.DiscImageNotConfigured, Refusal(Installation(image: null, useImage: false), Profile()));
        Assert.Equal(GameLaunchError.EmulatorNotConfigured, Refusal(Installation(), Profile(emulator: null, useEmulator: false)));
        Assert.Equal(GameLaunchError.GameNotAvailable, Refusal(Installation(available: false), Profile()));
    }

    [Fact]
    public void OnlyAPcsx2ProfileOfAGameThatAllowsItIsPlanned()
    {
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, Refusal(Installation(), new GameLaunchProfile(GameId)));
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, Refusal(Installation(), new GameLaunchProfile(GameId, method: LaunchMethod.Steam)));
        Assert.Equal(
            GameLaunchError.LaunchMethodNotSupported,
            Refusal(new GameInstallation("skul", ImageFolder, GameInstallationOrigin.Manual, true, discImagePath: Image), new GameLaunchProfile("skul", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator)));
        Assert.Equal(
            GameLaunchError.LaunchMethodNotSupported,
            Refusal(Installation(), new GameLaunchProfile("inscryption", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator)));
        Assert.Equal(
            GameLaunchError.InvalidProfile,
            Refusal(Installation(), new GameLaunchProfile(GameId, ["-nogui"], method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator)));
        Assert.Equal(
            GameLaunchError.InvalidProfile,
            Refusal(Installation(), new GameLaunchProfile(GameId, allowMultipleInstances: true, method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator)));
    }

    [Fact]
    public void AProgramWithAnotherNameIsRefusedEvenIfItIsAnExe()
    {
        var other = Path.Combine(EmulatorFolder, "pcsx2.exe");
        File.WriteAllBytes(other, [0x4D, 0x5A]);
        var cmd = Path.Combine(EmulatorFolder, "cmd.exe");
        File.WriteAllBytes(cmd, [0x4D, 0x5A]);

        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Refusal(Installation(), Profile(emulator: other)));
        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Refusal(Installation(), Profile(emulator: cmd)));
        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Refusal(Installation(), Profile(emulator: @"\\server\share\pcsx2-qt.exe")));
        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Refusal(Installation(), Profile(emulator: EmulatorFolder + @"\..\PCSX2 ü\pcsx2-qt.exe")));
    }

    [Fact]
    public void AMissingProgramOrFolderIsReportedAsNotFound()
    {
        Assert.Equal(GameLaunchError.EmulatorNotFound, Refusal(Installation(), Profile(emulator: Path.Combine(ImageFolder, "pcsx2-qt.exe"))));
        Assert.Equal(GameLaunchError.EmulatorNotFound, Refusal(Installation(), Profile(emulator: Path.Combine(_directory.Path, "Missing", "pcsx2-qt.exe"))));
    }

    [Fact]
    public void AProgramWithASecondHardLinkIsRefused()
    {
        var outside = Path.Combine(_directory.Path, "outside.exe");
        Assert.True(FileSystemLinks.TryCreateHardLink(outside, Emulator), "A hard link could not be created here.");

        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Refusal(Installation(), Profile()));

        File.Delete(outside);
        using var plan = _planner.Plan(Installation(), Profile());
        Assert.Equal(Emulator, plan.ResolvedExecutablePath, ignoreCase: true);
    }

    [Fact]
    public void AProgramInUseWithoutReadSharingIsReportedAsBusy()
    {
        using (new FileStream(Emulator, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(GameLaunchError.Pcsx2Busy, Refusal(Installation(), Profile()));
        }

        using var plan = _planner.Plan(Installation(), Profile());
        Assert.NotNull(plan);
    }

    [Fact]
    public void AFolderNamedLikeTheProgramOrAProgramLinkIsRefused()
    {
        var folderInstead = Directory.CreateDirectory(Path.Combine(_directory.Path, "Folder", "pcsx2-qt.exe")).FullName;
        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Refusal(Installation(), Profile(emulator: folderInstead)));

        var linkFolder = Directory.CreateDirectory(Path.Combine(_directory.Path, "Link")).FullName;
        var link = Path.Combine(linkFolder, "pcsx2-qt.exe");
        if (FileSystemLinks.TryCreateFileLink(link, Emulator))
        {
            Assert.Equal(GameLaunchError.EmulatorNotAllowed, Refusal(Installation(), Profile(emulator: link)));
        }

        var junction = Path.Combine(_directory.Path, "Junction");
        Directory.CreateDirectory(junction);
        var junctionProgram = Path.Combine(junction, "pcsx2-qt.exe");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(junctionProgram, EmulatorFolder), "A junction could not be created here.");
        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Refusal(Installation(), Profile(emulator: junctionProgram)));
    }

    [Fact]
    public void AJunctionOnTheWayIsResolvedAndTheFinalPathsAreUsed()
    {
        var emulatorLink = Path.Combine(_directory.Path, "PCSX2 via junction");
        var imageLink = Path.Combine(_directory.Path, "Images via junction");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(emulatorLink, EmulatorFolder), "A junction could not be created here.");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(imageLink, ImageFolder), "A junction could not be created here.");
        var linkedImage = Path.Combine(imageLink, Path.GetFileName(Image));

        using var plan = _planner.Plan(Installation(linkedImage), Profile(emulator: Path.Combine(emulatorLink, "pcsx2-qt.exe")));

        Assert.Equal(Emulator, plan.ResolvedExecutablePath, ignoreCase: true);
        Assert.Equal(EmulatorFolder, plan.WorkingDirectory, ignoreCase: true);
        Assert.Equal(Image, plan.Arguments[^1], ignoreCase: true);
        Assert.DoesNotContain(plan.Arguments, argument => argument.Contains("via junction", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEmptyImageIsNotAllowed()
    {
        var empty = Path.Combine(ImageFolder, "empty.iso");
        File.WriteAllBytes(empty, []);
        Assert.Equal(GameLaunchError.DiscImageNotAllowed, Refusal(Installation(empty), Profile()));
    }

    [Fact]
    public void AnImageThatIsADirectoryOrALinkIsNotAllowed()
    {
        var directory = Directory.CreateDirectory(Path.Combine(ImageFolder, "x.chd")).FullName;
        Assert.Equal(GameLaunchError.DiscImageNotAllowed, Refusal(Installation(directory), Profile()));

        var junction = Path.Combine(ImageFolder, "junction.chd");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(junction, _directory.Path), "A junction could not be created here.");
        Assert.Equal(GameLaunchError.DiscImageNotAllowed, Refusal(Installation(junction), Profile()));

        var symbolicLink = Path.Combine(ImageFolder, "link.chd");
        if (FileSystemLinks.TryCreateFileLink(symbolicLink, Image))
        {
            Assert.Equal(GameLaunchError.DiscImageNotAllowed, Refusal(Installation(symbolicLink), Profile()));
        }
    }

    [Fact]
    public void AMissingImageOrImageFolderIsReportedAsNotFound()
    {
        Assert.Equal(GameLaunchError.DiscImageNotFound, Refusal(Installation(Path.Combine(ImageFolder, "missing.chd")), Profile()));
        Assert.Equal(GameLaunchError.DiscImageNotFound, Refusal(Installation(Path.Combine(_directory.Path, "Missing", "game.chd")), Profile()));
    }

    [Fact]
    public void AnImageSomeoneIsWritingIsReportedAsInUse()
    {
        using (new FileStream(Image, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            Assert.Equal(GameLaunchError.DiscImageInUse, Refusal(Installation(), Profile()));
        }

        // A reader that shares reading does not block the launch.
        using var reader = new FileStream(Image, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var plan = _planner.Plan(Installation(), Profile());
        Assert.NotNull(plan);
    }

    [Theory]
    [InlineData(@"\\server\share\game.chd", GameLaunchError.InvalidDiscImagePath)]
    [InlineData(@"\\?\C:\PS2\game.chd", GameLaunchError.InvalidDiscImagePath)]
    [InlineData(@"C:\PS2\..\game.chd", GameLaunchError.InvalidDiscImagePath)]
    [InlineData(@"C:\PS2\game.chd:stream", GameLaunchError.InvalidDiscImagePath)]
    [InlineData(@"C:\PS2\game.chd.", GameLaunchError.InvalidDiscImagePath)]
    [InlineData(@"C:\PS2\game.cue", GameLaunchError.UnsupportedDiscImageType)]
    [InlineData(@"C:\PS2\game.bin", GameLaunchError.UnsupportedDiscImageType)]
    [InlineData(@"C:\PS2\game.elf", GameLaunchError.UnsupportedDiscImageType)]
    public void ImagePathsThatBreakTheRulesAreRefusedBeforeAnythingIsOpened(string image, GameLaunchError expected)
    {
        Assert.Equal(expected, Refusal(Installation(image), Profile()));
    }

    [Fact]
    public void AnImageFileOfAnotherTypeIsRefusedEvenWhenItExists()
    {
        var cue = Path.Combine(ImageFolder, "game.cue");
        File.WriteAllText(cue, "FILE \"game.bin\" BINARY");

        Assert.Equal(GameLaunchError.UnsupportedDiscImageType, Refusal(Installation(cue), Profile()));
    }

    [Fact]
    public void ARefusedPlanReleasesEverythingItOpened()
    {
        var empty = Path.Combine(ImageFolder, "empty.chd");
        File.WriteAllBytes(empty, []);

        Assert.Equal(GameLaunchError.DiscImageNotAllowed, Refusal(Installation(empty), Profile()));

        File.OpenWrite(Emulator).Dispose();
        File.OpenWrite(empty).Dispose();
        Directory.Move(EmulatorFolder, EmulatorFolder + " moved");
    }

    // q69 Low 1: a volume mounted into a folder (no drive letter of its own) is judged by its own type.
    // q71 Low 1: that volume is read from the held handle; the path's drive letter stays fixed here.

    [Theory]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.CDRom)]
    [InlineData(DriveType.Unknown)]
    public void AnImageOnAVolumeMountedIntoAFolderThatIsNotFixedIsRefusedAndReleased(DriveType mountedType)
    {
        var volumes = MountedAt(mountedType, ImageFolder);
        var planner = new WindowsPcsx2LaunchPlanner(new FixedVolumeRule(volumes));

        var error = Assert.Throws<GameLaunchException>(() => planner.Plan(Installation(), Profile()).Dispose()).Error;

        Assert.Equal(GameLaunchError.DiscImageNotAllowed, error);
        Assert.Contains(MountedVolumeName, volumes.DriveTypeRequests);
        Assert.Contains(Image, volumes.HandleVolumeRequests, StringComparer.OrdinalIgnoreCase);
        File.OpenWrite(Image).Dispose();
        File.OpenWrite(Emulator).Dispose();
    }

    [Theory]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Unknown)]
    public void Pcsx2OnAVolumeMountedIntoAFolderThatIsNotFixedIsRefusedAndReleased(DriveType mountedType)
    {
        var volumes = MountedAt(mountedType, EmulatorFolder);
        var planner = new WindowsPcsx2LaunchPlanner(new FixedVolumeRule(volumes));

        var error = Assert.Throws<GameLaunchException>(() => planner.Plan(Installation(), Profile()).Dispose()).Error;

        Assert.Equal(GameLaunchError.EmulatorNotAllowed, error);
        Assert.Equal([Emulator], volumes.HandleVolumeRequests, StringComparer.OrdinalIgnoreCase);
        File.OpenWrite(Emulator).Dispose();
        File.OpenWrite(Image).Dispose();
    }

    [Fact]
    public void ImageAndPcsx2OnFixedVolumesMountedIntoFoldersArePlanned()
    {
        var volumes = MountedAt(DriveType.Fixed, ImageFolder, EmulatorFolder);
        var planner = new WindowsPcsx2LaunchPlanner(new FixedVolumeRule(volumes));

        using var plan = planner.Plan(Installation(), Profile());

        Assert.Equal(Image, plan.Arguments[^1], ignoreCase: true);
        Assert.Equal(2, volumes.DriveTypeRequests.Count(root => root == MountedVolumeName));
        Assert.Equal([Emulator, Image], volumes.HandleVolumeRequests, StringComparer.OrdinalIgnoreCase);
    }

    private const string MountedVolumeName = @"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000cc03}\";

    /// <summary>
    /// Files in each folder lie, by their open handle, on another volume of the given type, while
    /// their drive letter stays fixed (scripted queries).
    /// </summary>
    private static FakeVolumeQueries MountedAt(DriveType mountedType, params string[] folders)
    {
        var mountPoints = folders.Select(folder => folder + @"\").ToArray();
        return new FakeVolumeQueries
        {
            HandleVolumes = path => path is not null && mountPoints.FirstOrDefault(point => path.StartsWith(point, StringComparison.OrdinalIgnoreCase)) is { } point
                ? MountedVolumeName + path[point.Length..]
                : FakeVolumeQueries.LetterVolumePath(path),
            DriveTypes = root => root == MountedVolumeName ? mountedType : DriveType.Fixed
        };
    }

    private string FakeImage(string name)
    {
        var path = Path.Combine(ImageFolder, name);
        File.WriteAllBytes(path, [0x01, 0x02, 0x03, 0x04]);
        return path;
    }

    private GameInstallation Installation(string? image = null, bool useImage = true, bool available = true) =>
        new(GameId, ImageFolder, GameInstallationOrigin.Manual, available, discImagePath: useImage ? image ?? Image : null);

    private GameLaunchProfile Profile(bool fullscreen = false, bool exitWithGame = true, string? emulator = null, bool useEmulator = true) =>
        new(GameId, method: LaunchMethod.Pcsx2, emulatorExecutablePath: useEmulator ? emulator ?? Emulator : null, startFullscreen: fullscreen, exitWithGame: exitWithGame);

    private GameLaunchError Refusal(GameInstallation installation, GameLaunchProfile profile) =>
        Assert.Throws<GameLaunchException>(() => _planner.Plan(installation, profile).Dispose()).Error;
}
