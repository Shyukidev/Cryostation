using System.Security.Cryptography;
using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.GameLibrary;
using Launcher.Infrastructure.Launching;
using Launcher.Infrastructure.Tests.Launching;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// ADR 0014: a PS2 game is registered by the disc image the user chose; the image's folder is the
/// game's root. Fake images of a few bytes only; their content is never read by the launcher.
/// </summary>
public sealed class DiscImageRegistrationTests : IDisposable
{
    private const string GameId = "shadow-tower-abyss";
    private readonly TemporaryDirectory _directory = new();
    private readonly GamePathValidator _validator = new();

    public DiscImageRegistrationTests()
    {
        ImageFolder = Directory.CreateDirectory(Path.Combine(_directory.Path, "PS2 [EN] ü")).FullName;
        Image = Path.Combine(ImageFolder, "Shadow Tower Abyss (Translated).chd");
        File.WriteAllBytes(Image, [1, 2, 3]);
    }

    private string ImageFolder { get; }

    private string Image { get; }

    private string DatabasePath => Path.Combine(_directory.Path, "data", "launcher.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Dispose();
    }

    [Fact]
    public void ChoosingTheImageRegistersItWithItsFolderAsRootAndPersistsIt()
    {
        var hash = SHA256.HashData(File.ReadAllBytes(Image));
        using (var repository = new SqliteManualGamePathRepository(DatabasePath))
        {
            var saved = CreateService(repository).RegisterManualDiscImage(GameId, Image);

            Assert.True(saved.Succeeded);
            Assert.Equal(ImageFolder, saved.Installation!.RootPath);
            Assert.Equal(Image, saved.Installation.DiscImagePath);
            Assert.Null(saved.Installation.ExecutablePath);
            Assert.Equal(new ManualGamePath(GameId, ImageFolder, null, Image), Assert.Single(repository.GetAll()));
        }

        using (var repository = new SqliteManualGamePathRepository(DatabasePath))
        {
            var installation = Assert.Single(CreateService(repository).GetSnapshot().Installations);
            Assert.Equal((GameId, ImageFolder, Image, true), (installation.GameId, installation.RootPath, installation.DiscImagePath, installation.IsAvailable));

            // The image disappears: the registration stays and is unavailable.
            File.Move(Image, Image + ".away");
            Assert.False(Assert.Single(CreateService(repository).GetSnapshot().Installations).IsAvailable);
            File.Move(Image + ".away", Image);
            Assert.True(CreateService(repository).RemoveManualRegistration(GameId).Succeeded);
        }

        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(Image)));
    }

    [Fact]
    public void AnImageReplacesAnOldFolderOnlyRegistrationAndAFolderReplacesTheImage()
    {
        var oldFolder = Directory.CreateDirectory(Path.Combine(_directory.Path, "Old STA folder")).FullName;
        using var repository = new SqliteManualGamePathRepository(DatabasePath);
        var service = CreateService(repository);
        Assert.True(service.RegisterManualDirectory(GameId, oldFolder).Succeeded);
        var folderOnly = Assert.Single(service.GetSnapshot().Installations);
        Assert.Null(folderOnly.DiscImagePath);
        Assert.True(folderOnly.IsAvailable);

        Assert.True(service.RegisterManualDiscImage(GameId, Image).Succeeded);
        Assert.Equal(new ManualGamePath(GameId, ImageFolder, null, Image), Assert.Single(repository.GetAll()));

        Assert.True(service.RegisterManualDirectory(GameId, oldFolder).Succeeded);
        Assert.Equal(new ManualGamePath(GameId, oldFolder, null, null), Assert.Single(repository.GetAll()));
    }

    [Fact]
    public void OnlyAPs2GameIsRegisteredByImageAndAPs2GameNeverByExecutable()
    {
        Assert.Equal(GamePathOperationError.DiscImageNotSupported, _validator.ValidateDiscImage(Image, "skul").Error);
        Assert.Equal(GamePathOperationError.DiscImageNotSupported, _validator.ValidateDiscImage(Image, "inscryption").Error);
        Assert.Equal(GamePathOperationError.UnknownGame, _validator.ValidateDiscImage(Image, "unknown-game").Error);
        var executable = Path.Combine(ImageFolder, "pcsx2-qt.exe");
        File.WriteAllBytes(executable, [0x4D, 0x5A]);
        Assert.Equal(GamePathOperationError.ExecutableNotSupported, _validator.ValidateExecutable(executable, GameId).Error);
    }

    [Theory]
    [InlineData(@"\\server\share\game.chd")]
    [InlineData(@"\\?\C:\PS2\game.chd")]
    [InlineData(@"C:\PS2\..\game.chd")]
    [InlineData(@"C:\PS2\game.chd:stream")]
    [InlineData(@"C:\PS2\game.chd.")]
    [InlineData(@"C:\PS2\NUL.chd")]
    [InlineData("relative.chd")]
    [InlineData(@"C:\PS2\game.cue")]
    [InlineData(@"C:\PS2\game.bin")]
    [InlineData(@"C:\PS2\game.elf")]
    [InlineData(@"C:\PS2\game.iso.gz")]
    public void PathsThatBreakTheImageRulesAreRejected(string path)
    {
        Assert.Equal(GamePathOperationError.InvalidDiscImage, _validator.ValidateDiscImage(path, GameId).Error);
    }

    [Fact]
    public void MissingEmptyDirectoryAndLinkImagesAreRejected()
    {
        Assert.Equal(GamePathOperationError.EmptyPath, _validator.ValidateDiscImage(" ", GameId).Error);
        Assert.Equal(GamePathOperationError.DiscImageNotFound, _validator.ValidateDiscImage(Path.Combine(ImageFolder, "missing.chd"), GameId).Error);

        var empty = Path.Combine(ImageFolder, "empty.iso");
        File.WriteAllBytes(empty, []);
        Assert.Equal(GamePathOperationError.DiscImageNotFound, _validator.ValidateDiscImage(empty, GameId).Error);

        var directory = Directory.CreateDirectory(Path.Combine(ImageFolder, "folder.chd")).FullName;
        Assert.Equal(GamePathOperationError.DiscImageNotFound, _validator.ValidateDiscImage(directory, GameId).Error);

        var link = Path.Combine(ImageFolder, "link.chd");
        if (FileSystemLinks.TryCreateFileLink(link, Image))
        {
            Assert.Equal(GamePathOperationError.DiscImageNotFound, _validator.ValidateDiscImage(link, GameId).Error);
        }
    }

    [Fact]
    public void ARejectedImageIsNeverSaved()
    {
        using var repository = new SqliteManualGamePathRepository(DatabasePath);
        var service = CreateService(repository);

        Assert.False(service.RegisterManualDiscImage(GameId, Path.Combine(ImageFolder, "missing.chd")).Succeeded);
        Assert.False(service.RegisterManualDiscImage("skul", Image).Succeeded);
        Assert.Empty(repository.GetAll());
        Assert.Throws<ArgumentException>(() => repository.Save(GameId, ImageFolder, Path.Combine(ImageFolder, "x.exe"), Image));
    }

    [Theory]
    [InlineData("skul", "'C:\\Games\\Skul'", "NULL", "'C:\\Games\\Skul\\game.chd'")]
    [InlineData("shadow-tower-abyss", "'C:\\PS2'", "'C:\\PS2\\x.exe'", "'C:\\PS2\\game.chd'")]
    [InlineData("shadow-tower-abyss", "'C:\\PS2'", "NULL", "'\\\\server\\share\\game.chd'")]
    [InlineData("shadow-tower-abyss", "'C:\\PS2'", "NULL", "'C:\\PS2\\game.cue'")]
    [InlineData("shadow-tower-abyss", "'C:\\PS2'", "NULL", "'-C:\\PS2\\game.chd'")]
    // q58 I3: a PS2 game never has an executable, also without an image.
    [InlineData("shadow-tower-abyss", "'C:\\PS2'", "'C:\\PS2\\pcsx2-qt.exe'", "NULL")]
    // q58 I4: the root of an image registration is the image's folder.
    [InlineData("shadow-tower-abyss", "'C:\\Other'", "NULL", "'C:\\PS2\\game.chd'")]
    [InlineData("shadow-tower-abyss", "'C:\\'", "NULL", "'C:\\PS2\\game.chd'")]
    [InlineData("shadow-tower-abyss", "'C:\\PS2\\Sub'", "NULL", "'C:\\PS2\\game.chd'")]
    // q64 N1: the root of an image registration is never a drive root.
    [InlineData("shadow-tower-abyss", "'C:\\'", "NULL", "'C:\\game.chd'")]
    [InlineData("shadow-tower-abyss", "'d:\\'", "NULL", "'d:\\Shadow Tower Abyss.iso'")]
    public void AStoredImageThatBreaksTheRulesIsReportedAsInvalidData(string gameId, string rootSql, string executableSql, string imageSql)
    {
        using (new SqliteManualGamePathRepository(DatabasePath))
        {
        }

        using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO manual_game_paths VALUES ('{gameId}', {rootSql}, {executableSql}, {imageSql});";
            command.ExecuteNonQuery();
        }

        using var repository = new SqliteManualGamePathRepository(DatabasePath);
        Assert.Throws<InvalidDataException>(() => CreateService(repository).GetSnapshot());
    }

    [Fact]
    public void AStoredImageWhoseFolderIsTheRootIsAccepted()
    {
        using (new SqliteManualGamePathRepository(DatabasePath))
        {
        }

        using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO manual_game_paths VALUES ('shadow-tower-abyss', $root, NULL, $image);";
            command.Parameters.AddWithValue("$root", ImageFolder.ToUpperInvariant());
            command.Parameters.AddWithValue("$image", Image);
            command.ExecuteNonQuery();
        }

        using var repository = new SqliteManualGamePathRepository(DatabasePath);
        var installation = Assert.Single(CreateService(repository).GetSnapshot().Installations);
        Assert.Equal(Image, installation.DiscImagePath);
        Assert.True(installation.IsAvailable);
    }

    // q58 I1: registration applies the launch's drive rule; the snapshot does not touch such a drive.

    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.CDRom)]
    [InlineData(DriveType.Ram)]
    [InlineData(DriveType.Unknown)]
    [InlineData(DriveType.NoRootDirectory)]
    public void AnImageOnADriveThatIsNotFixedIsRefusedAtRegistrationAndNeverSaved(DriveType driveType)
    {
        var validator = Validator(_ => driveType);
        Assert.Equal(GamePathOperationError.DiscImageNotOnFixedDrive, validator.ValidateDiscImage(Image, GameId).Error);

        using var repository = new SqliteManualGamePathRepository(DatabasePath);
        var service = CreateService(repository, validator);
        Assert.Equal(GamePathOperationError.DiscImageNotOnFixedDrive, service.RegisterManualDiscImage(GameId, Image).Error);
        Assert.Empty(repository.GetAll());
    }

    [Fact]
    public void TheDriveRuleAsksOnlyForTheDriveRoot()
    {
        var asked = new List<string>();
        var validator = Validator(root =>
        {
            asked.Add(root);
            return DriveType.Fixed;
        });

        Assert.True(validator.ValidateDiscImage(Image, GameId).Succeeded);

        // The typed path's drive before the file is opened, then the final path's drive (q64 L-A),
        // then the open handle's volume, which the fake places on that same drive (q71 Low 1).
        Assert.Equal(3, asked.Count);
        Assert.All(asked, root => Assert.Equal(Image[..3], root, ignoreCase: true));
    }

    [Fact]
    public void ASavedImageOnADriveThatIsNoLongerFixedIsUnavailableWithoutBeingTouched()
    {
        using var repository = new SqliteManualGamePathRepository(DatabasePath);
        Assert.True(CreateService(repository).RegisterManualDiscImage(GameId, Image).Succeeded);

        var asked = 0;
        var networkDrive = Validator(_ =>
        {
            asked++;
            return DriveType.Network;
        });
        var installation = Assert.Single(CreateService(repository, networkDrive).GetSnapshot().Installations);

        // The file exists, but the drive is not fixed: unavailable, and only the drive type was asked.
        Assert.True(File.Exists(Image));
        Assert.False(installation.IsAvailable);
        Assert.Equal(Image, installation.DiscImagePath);
        Assert.Equal(1, asked);
    }

    // q64 L-A: the registration opens the image like the planner and checks where it really is.

    [Fact]
    public void AnImageWhoseFinalPathHasNoDriveLetterIsRefusedAndNeverSaved()
    {
        // A folder link to a network share, or a volume mounted without a drive letter: the
        // final path is UNC or a volume GUID path, which the planner refuses too.
        var probed = new List<string>();
        var validator = Validator(_ => DriveType.Fixed, path =>
        {
            probed.Add(path);
            return new DiscImageProbeResult(true, null, false);
        });

        Assert.Equal(GamePathOperationError.DiscImageNotOnFixedDrive, validator.ValidateDiscImage(Image, GameId).Error);
        Assert.Equal([Image], probed);
        AssertNeverSaved(validator, GamePathOperationError.DiscImageNotOnFixedDrive);
    }

    [Fact]
    public void AnImageTheProbeFindsOffAFixedVolumeIsRefused()
    {
        // The typed drive is fixed; a folder link or mount point on it leads to a volume that is not.
        // The probe answered that from its open handle (q71 Low 1); the validator follows it.
        const string finalPath = @"Q:\Linked Images\Shadow Tower Abyss.chd";
        var asked = new List<string>();
        var validator = Validator(
            root =>
            {
                asked.Add(root);
                return DriveType.Fixed;
            },
            _ => new DiscImageProbeResult(true, finalPath, IsOnFixedVolume: false));

        Assert.Equal(GamePathOperationError.DiscImageNotOnFixedDrive, validator.ValidateDiscImage(Image, GameId).Error);
        Assert.Equal([Image[..3]], asked);
        AssertNeverSaved(validator, GamePathOperationError.DiscImageNotOnFixedDrive);
    }

    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.CDRom)]
    [InlineData(DriveType.Unknown)]
    public void AnImageOnADriveLetterThatIsNotFixedIsRefusedByTheRealProbe(DriveType imageDriveType)
    {
        // The typed-path pre-check answers "fixed"; the probe's rule then finds the opened file's
        // drive letter and volume of another type.
        var typed = 0;
        var volumes = FakeVolumeQueries.DriveLettersOnly(_ => imageDriveType);
        var validator = new GamePathValidator(
            _ =>
            {
                typed++;
                return DriveType.Fixed;
            },
            new FixedVolumeRule(volumes));

        Assert.Equal(GamePathOperationError.DiscImageNotOnFixedDrive, validator.ValidateDiscImage(Image, GameId).Error);
        Assert.Equal(1, typed);
        Assert.Equal([Image[..3]], volumes.DriveTypeRequests);
        AssertNeverSaved(validator, GamePathOperationError.DiscImageNotOnFixedDrive);
    }

    // q69 Low 1: a volume mounted into a folder of a fixed drive has no drive letter of its own, so
    // the final path's drive letter says nothing about it. The volume's own type decides, read from
    // the probe's open handle (q71 Low 1).

    [Theory]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.CDRom)]
    [InlineData(DriveType.Unknown)]
    public void AnImageOnAVolumeMountedIntoAFolderThatIsNotFixedIsRefusedAndNeverSaved(DriveType mountedType)
    {
        var volumes = MountedAtImageFolder(mountedType);
        var validator = new GamePathValidator(_ => DriveType.Fixed, new FixedVolumeRule(volumes));

        Assert.Equal(GamePathOperationError.DiscImageNotOnFixedDrive, validator.ValidateDiscImage(Image, GameId).Error);
        Assert.Equal([MountedVolume], volumes.DriveTypeRequests.Skip(1));
        Assert.Equal([Image], volumes.HandleVolumeRequests, StringComparer.OrdinalIgnoreCase);
        AssertNeverSaved(validator, GamePathOperationError.DiscImageNotOnFixedDrive);
    }

    [Fact]
    public void AnImageOnAFixedVolumeMountedIntoAFolderIsRegistered()
    {
        var volumes = MountedAtImageFolder(DriveType.Fixed);
        var validator = new GamePathValidator(_ => DriveType.Fixed, new FixedVolumeRule(volumes));

        var result = validator.ValidateDiscImage(Image, GameId);

        Assert.True(result.Succeeded);
        Assert.Equal(Image, result.Installation!.DiscImagePath);
        Assert.Single(volumes.HandleVolumeRequests);
    }

    [Theory]
    [InlineData(@"Q:\Linked Images\game.cue")]
    [InlineData(@"Q:\Linked Images\..\game.chd")]
    [InlineData(@"Q:\Linked Images\game.chd:stream")]
    [InlineData(@"Q:\Linked Images\NUL.chd")]
    public void AnImageWhoseFinalPathBreaksTheImageRulesIsRefused(string finalPath)
    {
        var validator = Validator(_ => DriveType.Fixed, _ => new DiscImageProbeResult(true, finalPath, true));

        Assert.Equal(GamePathOperationError.InvalidDiscImage, validator.ValidateDiscImage(Image, GameId).Error);
        AssertNeverSaved(validator, GamePathOperationError.InvalidDiscImage);
    }

    [Fact]
    public void AnImageWhoseFinalPathIsTooLongForTheLaunchIsRefused()
    {
        var finalPath = @"Q:\" + new string('a', DiscImagePathRules.MaxPathLength) + ".chd";
        var validator = Validator(_ => DriveType.Fixed, _ => new DiscImageProbeResult(true, finalPath, true));

        Assert.Equal(GamePathOperationError.InvalidDiscImage, validator.ValidateDiscImage(Image, GameId).Error);
    }

    [Fact]
    public void AnImageTheProbeCannotOpenAsARegularFileIsNotFound()
    {
        var validator = Validator(_ => DriveType.Fixed, _ => DiscImageProbeResult.Missing);

        Assert.Equal(GamePathOperationError.DiscImageNotFound, validator.ValidateDiscImage(Image, GameId).Error);
    }

    [Fact]
    public void AnImageReachedThroughAFolderLinkOnAFixedDriveIsRegisteredWithTheChosenPath()
    {
        var linkFolder = Path.Combine(_directory.Path, "Linked PS2");
        if (!FileSystemLinks.TryCreateDirectoryLink(linkFolder, ImageFolder))
        {
            return;
        }

        var linkedImage = Path.Combine(linkFolder, Path.GetFileName(Image));
        Assert.Equal(Image, DiscImageFileProbe.Probe(linkedImage, FixedVolumeRule.Windows).FinalPath, ignoreCase: true);

        var result = _validator.ValidateDiscImage(linkedImage, GameId);

        Assert.True(result.Succeeded);
        Assert.Equal(linkFolder, result.Installation!.RootPath);
        Assert.Equal(linkedImage, result.Installation.DiscImagePath);
    }

    [Fact]
    public void TheProbeReportsAMissingFileADirectoryAnEmptyFileAndAFileLinkAsNotARegularFile()
    {
        Assert.False(DiscImageFileProbe.Probe(Path.Combine(ImageFolder, "missing.chd"), FixedVolumeRule.Windows).IsRegularNonEmptyFile);
        Assert.False(DiscImageFileProbe.Probe(ImageFolder, FixedVolumeRule.Windows).IsRegularNonEmptyFile);
        var empty = Path.Combine(ImageFolder, "empty.iso");
        File.WriteAllBytes(empty, []);
        Assert.False(DiscImageFileProbe.Probe(empty, FixedVolumeRule.Windows).IsRegularNonEmptyFile);
        var link = Path.Combine(ImageFolder, "probe-link.chd");
        if (FileSystemLinks.TryCreateFileLink(link, Image))
        {
            Assert.False(DiscImageFileProbe.Probe(link, FixedVolumeRule.Windows).IsRegularNonEmptyFile);
        }

        var image = DiscImageFileProbe.Probe(Image, FixedVolumeRule.Windows);
        Assert.True(image.IsRegularNonEmptyFile);
        Assert.Equal(Image, image.FinalPath, ignoreCase: true);

        // Real queries on the open handle: the test image lies on the repository's fixed drive.
        Assert.True(image.IsOnFixedVolume);
    }

    [Fact]
    public void TheProbeDoesNotHoldTheImage()
    {
        Assert.True(DiscImageFileProbe.Probe(Image, FixedVolumeRule.Windows).IsRegularNonEmptyFile);

        File.Move(Image, Image + ".moved");
        File.Move(Image + ".moved", Image);
        Assert.True(Directory.Exists(ImageFolder));
    }

    // q64 N1: the image's folder becomes the root, so an image directly in a drive root is refused.

    [Theory]
    [InlineData(@"C:\Shadow Tower Abyss.chd")]
    [InlineData(@"d:\game.iso")]
    public void AnImageDirectlyInADriveRootIsRefusedBeforeItIsTouched(string path)
    {
        var touched = 0;
        var validator = Validator(
            _ =>
            {
                touched++;
                return DriveType.Fixed;
            },
            _ =>
            {
                touched++;
                return new DiscImageProbeResult(true, path, true);
            });

        Assert.Equal(GamePathOperationError.DiscImageInDriveRoot, validator.ValidateDiscImage(path, GameId).Error);

        using var repository = new SqliteManualGamePathRepository(DatabasePath);
        Assert.Equal(GamePathOperationError.DiscImageInDriveRoot, CreateService(repository, validator).RegisterManualDiscImage(GameId, path).Error);
        Assert.Empty(repository.GetAll());
        Assert.Equal(0, touched);
    }

    [Theory]
    [InlineData(@"C:\game.chd", true)]
    [InlineData(@"C:\PS2\game.chd", false)]
    [InlineData(@"C:\PS2\Sub\game.chd", false)]
    public void TheDriveRootRuleLooksOnlyAtTheImagesFolder(string path, bool inDriveRoot)
    {
        Assert.Equal(inDriveRoot, GamePathValidator.IsInDriveRoot(path));
    }

    private const string MountedVolume = @"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000bb02}\";

    /// <summary>
    /// Files in the image's folder lie, by their open handle, on another volume of the given type;
    /// every drive letter is fixed (scripted).
    /// </summary>
    private FakeVolumeQueries MountedAtImageFolder(DriveType mountedType)
    {
        var mountPoint = ImageFolder + @"\";
        return new FakeVolumeQueries
        {
            HandleVolumes = path => path is not null && path.StartsWith(mountPoint, StringComparison.OrdinalIgnoreCase)
                ? MountedVolume + path[mountPoint.Length..]
                : FakeVolumeQueries.LetterVolumePath(path),
            DriveTypes = root => root == MountedVolume ? mountedType : DriveType.Fixed
        };
    }

    /// <summary>
    /// A validator with the given drive types and probe. Without a probe, the real probe opens the
    /// image and every file lies on its drive letter's own volume, so the handle's check asks
    /// <paramref name="driveType"/> for its drive root too.
    /// </summary>
    private static GamePathValidator Validator(Func<string, DriveType> driveType, Func<string, DiscImageProbeResult>? probe = null) =>
        probe is null
            ? new(driveType, new FixedVolumeRule(FakeVolumeQueries.DriveLettersOnly(root => driveType(root))))
            : new(driveType, probe);

    private void AssertNeverSaved(GamePathValidator validator, GamePathOperationError expected)
    {
        using var repository = new SqliteManualGamePathRepository(DatabasePath);
        Assert.Equal(expected, CreateService(repository, validator).RegisterManualDiscImage(GameId, Image).Error);
        Assert.Empty(repository.GetAll());
    }

    private static GameInstallationService CreateService(IManualGamePathRepository repository, GamePathValidator? validator = null) =>
        new(repository, new EmptySteamInstallationDiscovery(), validator ?? new GamePathValidator(), NullLogger<GameInstallationService>.Instance);
}
