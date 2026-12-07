using Launcher.Infrastructure;
using Launcher.Infrastructure.Launching;
using Microsoft.Win32.SafeHandles;
using static Launcher.Infrastructure.Launching.LaunchingNativeMethods;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// q69 Low 1 and q71 Low 1: a final path that starts with a fixed drive letter can still lie on a
/// removable, virtual or network-backed volume mounted into a folder of that drive, and a path-based
/// question asked after the open could be answered for a volume remounted in between. The rule reads
/// the volume from the held handle. The Windows queries are replaced by <see cref="FakeVolumeQueries"/>,
/// except in the real-system test; the handle is always a real open file (this test assembly).
/// </summary>
public sealed class FixedVolumeRuleTests : IDisposable
{
    private const string HandleVolume = @"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aa01}\";
    private const string FinalPath = @"C:\Mounts\USB\PS2\Shadow Tower Abyss.chd";

    private readonly SafeFileHandle _handle = OpenOwnAssembly();

    public void Dispose() => _handle.Dispose();

    [Fact]
    public void AFileWhoseHandleLiesOnAFixedVolumeOfAFixedDriveLetterIsAllowed()
    {
        var queries = OnHandleVolume(DriveType.Fixed);

        Assert.True(new FixedVolumeRule(queries).IsOnFixedVolume(_handle, FinalPath));

        Assert.Single(queries.HandleVolumeRequests);
        Assert.Equal([@"C:\", HandleVolume], queries.DriveTypeRequests);
    }

    [Theory]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.CDRom)]
    [InlineData(DriveType.Ram)]
    [InlineData(DriveType.Unknown)]
    [InlineData(DriveType.NoRootDirectory)]
    public void AFileWhoseHandleLiesOnAVolumeThatIsNotFixedIsRefusedThoughItsPathLooksFixed(DriveType handleVolumeType)
    {
        // Everything a path-based check would ask (the drive letter, any mount point on the path)
        // answers "fixed"; only the volume read from the open handle is not. This is the case of a
        // volume mounted into C:\Mounts\USB, or remounted there between the open and the check.
        var queries = OnHandleVolume(handleVolumeType);

        Assert.False(new FixedVolumeRule(queries).IsOnFixedVolume(_handle, FinalPath));

        Assert.Equal([@"C:\", HandleVolume], queries.DriveTypeRequests);
    }

    [Theory]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Unknown)]
    public void AFileWhoseDriveLetterIsNotFixedIsRefusedBeforeTheHandleIsAsked(DriveType driveLetterType)
    {
        var queries = OnHandleVolume(DriveType.Fixed);
        queries.DriveTypes = root => root == HandleVolume ? DriveType.Fixed : driveLetterType;

        Assert.False(new FixedVolumeRule(queries).IsOnFixedVolume(_handle, @"D:\PS2\game.chd"));

        Assert.Empty(queries.HandleVolumeRequests);
        Assert.Equal([@"D:\"], queries.DriveTypeRequests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\PS2\game.chd")]
    [InlineData(@"\\server\share\PS2\game.chd")]
    [InlineData(@"\\?\UNC\server\share\PS2\game.chd")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume7\PS2\game.chd")]
    [InlineData(@"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aa01}")]
    [InlineData(@"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aa01}PS2\game.chd")]
    [InlineData(@"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aa0}\PS2\game.chd")]
    [InlineData(@"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aaZZ}\PS2\game.chd")]
    public void AHandleVolumePathThatIsMissingOrNotAVolumeGuidPathIsRefused(string? volumePath)
    {
        // Every type query answers "fixed": only the shape of the handle's volume path refuses it.
        var queries = new FakeVolumeQueries { HandleVolumes = _ => volumePath, DriveTypes = _ => DriveType.Fixed };

        Assert.False(new FixedVolumeRule(queries).IsOnFixedVolume(_handle, FinalPath));
        Assert.Equal([@"C:\"], queries.DriveTypeRequests);
    }

    [Theory]
    [InlineData(@"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aa01}\PS2\game.chd", @"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aa01}\")]
    [InlineData(@"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aa01}\", @"\\?\Volume{0b1c2d3e-0000-4000-8000-00000000aa01}\")]
    [InlineData(@"\\?\volume{0B1C2D3E-0000-4000-8000-00000000AA01}\game.chd", @"\\?\volume{0B1C2D3E-0000-4000-8000-00000000AA01}\")]
    public void TheVolumeRootIsTheGuidPathUpToTheSeparatorAfterTheGuid(string volumePath, string root)
    {
        Assert.Equal(root, FixedVolumeRule.GetVolumeRoot(volumePath));
    }

    [Theory]
    [InlineData(@"\\server\share\game.chd")]
    [InlineData(@"\\?\C:\PS2\game.chd")]
    [InlineData(@"C:")]
    [InlineData(@"C:PS2\game.chd")]
    [InlineData(@"1:\PS2\game.chd")]
    public void AFinalPathThatIsNotADriveLetterPathIsRefusedWithoutAQuery(string path)
    {
        var queries = new FakeVolumeQueries();

        Assert.False(new FixedVolumeRule(queries).IsOnFixedVolume(_handle, path));
        Assert.Empty(queries.HandleVolumeRequests);
        Assert.Empty(queries.DriveTypeRequests);
    }

    [Fact]
    public void AClosedHandleIsRefusedWithoutAQuery()
    {
        var queries = new FakeVolumeQueries();
        var closed = OpenOwnAssembly();
        closed.Dispose();

        Assert.False(new FixedVolumeRule(queries).IsOnFixedVolume(closed, FinalPath));
        Assert.Empty(queries.HandleVolumeRequests);
        Assert.Empty(queries.DriveTypeRequests);
    }

    [Fact]
    public void AQueryThatFailsRefusesTheFile()
    {
        var queries = new FakeVolumeQueries { HandleVolumes = _ => throw new IOException("The device is not ready.") };

        Assert.False(new FixedVolumeRule(queries).IsOnFixedVolume(_handle, FinalPath));
    }

    /// <summary>Real Windows queries: an ordinary file of the test build, on the repository's drive, passes.</summary>
    [Fact]
    public void AnOrdinaryFileOnTheRepositorysDrivePassesTheRealRule()
    {
        var finalPath = LaunchFileSystem.GetFinalPath(_handle);
        Assert.NotNull(finalPath);
        Assert.Equal(DriveType.Fixed, new DriveInfo(finalPath[..3]).DriveType);

        Assert.True(FixedVolumeRule.Windows.IsOnFixedVolume(_handle, finalPath));
    }

    [Fact]
    public void APathThatFitsTheFirstBufferIsReadInOnePass()
    {
        var calls = 0;

        var path = FinalPathQuery.Read(buffer =>
        {
            calls++;
            HandleVolume.CopyTo(buffer);
            return (uint)HandleVolume.Length;
        });

        Assert.Equal(HandleVolume, path);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ALongerPathGrowsTheBufferToTheRequestedSize()
    {
        var longPath = HandleVolume + new string('a', 900) + @"\image.chd";
        var sizes = new List<int>();

        var path = FinalPathQuery.Read(buffer =>
        {
            sizes.Add(buffer.Length);
            if (buffer.Length <= longPath.Length)
            {
                return (uint)longPath.Length + 1; // the size it needs, with the terminator
            }

            longPath.CopyTo(buffer);
            return (uint)longPath.Length;
        });

        Assert.Equal(longPath, path);
        Assert.Equal([512, longPath.Length + 2], sizes);
    }

    [Fact]
    public void APathThatKeepsGrowingIsGivenUpAfterThreePasses()
    {
        // q75: a rename race could make every call ask for a bigger buffer; the loop must end.
        var calls = 0;

        var path = FinalPathQuery.Read(buffer =>
        {
            calls++;
            return (uint)buffer.Length + 100;
        });

        Assert.Null(path);
        Assert.Equal(FinalPathQuery.MaxPasses, calls);
        Assert.Equal(3, FinalPathQuery.MaxPasses);
    }

    [Fact]
    public void TheLongestAcceptedAnswerOnTheFirstPassIsReadOnTheSecond()
    {
        // q104: 32,768 = a 32,767-character path plus the terminator, the largest size accepted.
        var longest = HandleVolume + new string('b', 32_767 - HandleVolume.Length);
        var sizes = new List<int>();

        var path = FinalPathQuery.Read(buffer =>
        {
            sizes.Add(buffer.Length);
            if (buffer.Length < FinalPathQuery.MaxLength)
            {
                return FinalPathQuery.MaxLength;
            }

            longest.CopyTo(buffer);
            return (uint)longest.Length;
        });

        Assert.Equal(longest, path);
        Assert.Equal([512, 32_769], sizes);
    }

    [Fact]
    public void AnAnswerEqualToTheBufferSizeIsTreatedAsTooSmall()
    {
        // q104: the tightest "too small" answer (the path fills the buffer with no room for the
        // terminator) must not be returned as a truncated path.
        var path512 = HandleVolume + new string('c', 511 - HandleVolume.Length);
        var calls = 0;

        var path = FinalPathQuery.Read(buffer =>
        {
            calls++;
            if (buffer.Length == 512)
            {
                return 512;
            }

            path512.CopyTo(buffer);
            return (uint)path512.Length;
        });

        Assert.Equal(path512, path);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(32_769u)]
    public void AFailedOrOverlongAnswerGivesNoPath(uint answer)
    {
        Assert.Null(FinalPathQuery.Read(_ => answer));
    }

    private static FakeVolumeQueries OnHandleVolume(DriveType handleVolumeType) => new()
    {
        HandleVolumes = _ => HandleVolume + @"PS2\Shadow Tower Abyss.chd",
        DriveTypes = root => root == HandleVolume ? handleVolumeType : DriveType.Fixed
    };

    private static SafeFileHandle OpenOwnAssembly()
    {
        var handle = LaunchFileSystem.Open(
            typeof(FixedVolumeRuleTests).Assembly.Location,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            0,
            out _);
        Assert.False(handle.IsInvalid);
        return handle;
    }
}

/// <summary>
/// Scripted volume queries. By default every open file lies on a volume of its own drive letter
/// (one made-up volume GUID per letter) and every drive and volume is fixed; tests replace the
/// answers and read back what was asked. <see cref="HandleVolumes"/> receives the handle's real
/// drive-letter final path (null if it has none), so a fake can place files by folder.
/// </summary>
internal sealed class FakeVolumeQueries : IVolumeQueries
{
    private const string LetterVolumePrefix = @"\\?\Volume{00000000-0000-4000-8000-0000000000";

    public Func<string?, string?> HandleVolumes { get; set; } = LetterVolumePath;

    public Func<string, DriveType> DriveTypes { get; set; } = _ => DriveType.Fixed;

    /// <summary>The handles' drive-letter final paths, in the order they were asked.</summary>
    public List<string?> HandleVolumeRequests { get; } = [];

    public List<string> DriveTypeRequests { get; } = [];

    /// <summary>
    /// Every file lies on its drive letter's own volume, and both the letter and that volume have the
    /// type <paramref name="driveType"/> gives for the letter's root.
    /// </summary>
    public static FakeVolumeQueries DriveLettersOnly(Func<string, DriveType> driveType) => new()
    {
        DriveTypes = root => driveType(LetterRootOf(root))
    };

    /// <summary>The made-up volume GUID path for a drive-letter path's own volume.</summary>
    public static string? LetterVolumePath(string? drivePath) =>
        drivePath is { Length: >= 3 } && char.IsAsciiLetter(drivePath[0])
            ? $"{LetterVolumePrefix}{(int)char.ToUpperInvariant(drivePath[0]):x2}}}\\{drivePath[3..]}"
            : null;

    public string? GetVolumeGuidPath(SafeFileHandle handle)
    {
        var finalPath = LaunchFileSystem.GetFinalPath(handle);
        HandleVolumeRequests.Add(finalPath);
        return HandleVolumes(finalPath);
    }

    public DriveType GetDriveType(string rootPathName)
    {
        DriveTypeRequests.Add(rootPathName);
        return DriveTypes(rootPathName);
    }

    /// <summary>Maps a made-up letter volume root back to its <c>X:\</c> root; other roots are returned as they are.</summary>
    private static string LetterRootOf(string root) =>
        root.StartsWith(LetterVolumePrefix, StringComparison.Ordinal) && root.Length == LetterVolumePrefix.Length + 4
            ? $"{(char)Convert.ToInt32(root.Substring(LetterVolumePrefix.Length, 2), 16)}:\\"
            : root;
}
