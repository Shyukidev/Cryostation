using System.Text;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Tests.Installations;

public sealed class WindowsInstallationFileSystemTests : IDisposable
{
    private readonly TemporaryDirectory temporary = new();
    private readonly WindowsInstallationFileSystem fileSystem = new();

    public void Dispose() => temporary.Dispose();

    [Theory]
    [InlineData(@"relative\path")]
    [InlineData(@"\\server\share\game")]
    [InlineData(@"\\?\C:\game")]
    [InlineData(@"\\.\C:\game")]
    public void OpenRootRejectsPathsOutsideLocalDrives(string path)
    {
        var exception = Assert.Throws<InstallationFileSystemException>(() => fileSystem.OpenRoot(path));

        Assert.Equal(FileSystemErrorKind.UnsupportedLocation, exception.Kind);
    }

    [Fact]
    public void OpenRootRejectsMissingDirectoriesFilesAndJunctions()
    {
        var file = Path.Combine(temporary.Path, "file.txt");
        File.WriteAllText(file, "x");
        var target = Directory.CreateDirectory(Path.Combine(temporary.Path, "target")).FullName;
        var junction = Path.Combine(temporary.Path, "junction");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(junction, target));

        Assert.Equal(
            FileSystemErrorKind.NotFound,
            Assert.Throws<InstallationFileSystemException>(() => fileSystem.OpenRoot(Path.Combine(temporary.Path, "missing"))).Kind);
        Assert.Equal(FileSystemErrorKind.WrongKind, Assert.Throws<InstallationFileSystemException>(() => fileSystem.OpenRoot(file)).Kind);
        Assert.Equal(FileSystemErrorKind.ReparsePoint, Assert.Throws<InstallationFileSystemException>(() => fileSystem.OpenRoot(junction)).Kind);
    }

    [Fact]
    public void ListNamesReturnsTheChildNamesBoundedAndChangesNothing()
    {
        var root = Directory.CreateDirectory(Path.Combine(temporary.Path, "listed")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "folder"));
        File.WriteAllText(Path.Combine(root, "a.dll"), "a");
        File.WriteAllText(Path.Combine(root, "\u00fcml\u00e4ut-name.DLL"), "b");
        // Enough long names to need more than one 64 KiB listing buffer.
        var many = Enumerable.Range(0, 400).Select(index => $"{index:D4}-{new string('x', 200)}.txt").ToList();
        foreach (var name in many)
        {
            File.WriteAllText(Path.Combine(root, name), string.Empty);
        }

        var before = Directory.EnumerateFileSystemEntries(root).Select(entry => (entry, File.GetLastWriteTimeUtc(entry))).ToList();
        using var directory = fileSystem.OpenRoot(root);

        var names = directory.ListNames(1000);

        Assert.Equal(
            many.Concat(["a.dll", "folder", "\u00fcml\u00e4ut-name.DLL"]).Order(StringComparer.Ordinal),
            names.Order(StringComparer.Ordinal));
        // At most one more than the bound, so a caller can tell that the bound was exceeded.
        Assert.Equal(11, directory.ListNames(10).Count);
        Assert.Single(directory.ListNames(0));
        using (var empty = fileSystem.OpenRoot(Directory.CreateDirectory(Path.Combine(temporary.Path, "empty")).FullName))
        {
            Assert.Empty(empty.ListNames(5));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => directory.ListNames(-1));
        Assert.Equal(before, Directory.EnumerateFileSystemEntries(root).Select(entry => (entry, File.GetLastWriteTimeUtc(entry))).ToList());
    }

    /// <summary>One FILE_FULL_DIR_INFO record: NextEntryOffset at 0, FileNameLength at 60, FileName at 68.</summary>
    private static void WriteRecord(byte[] buffer, int offset, uint next, string name, uint? nameBytes = null)
    {
        BitConverter.TryWriteBytes(buffer.AsSpan(offset), next);
        BitConverter.TryWriteBytes(buffer.AsSpan(offset + 60), nameBytes ?? (uint)(name.Length * 2));
        Encoding.Unicode.GetBytes(name).CopyTo(buffer, offset + 68);
    }

    [Fact]
    public void AWellFormedListingBufferYieldsItsNamesWithoutDotEntriesAndBounded()
    {
        var buffer = new byte[1024];
        WriteRecord(buffer, 0, 72, ".");
        WriteRecord(buffer, 72, 72, "..");
        WriteRecord(buffer, 144, 80, "a.dll");
        WriteRecord(buffer, 224, 0, "folder");

        Assert.Equal(["a.dll", "folder"], WindowsSecureDirectory.ParseFullDirectoryBuffer(buffer, 10));
        // At most one more than the bound.
        Assert.Equal(["a.dll", "folder"], WindowsSecureDirectory.ParseFullDirectoryBuffer(buffer, 1));
        Assert.Equal(["a.dll"], WindowsSecureDirectory.ParseFullDirectoryBuffer(buffer, 0));
    }

    [Theory]
    [InlineData("backward offset")]
    [InlineData("cycle of dot entries")]
    [InlineData("zero-length name")]
    [InlineData("odd name length")]
    [InlineData("offset past end")]
    [InlineData("header past end")]
    [InlineData("misaligned offset")]
    [InlineData("offset inside own name")]
    [InlineData("name past end")]
    public void AMalformedListingBufferThrowsAndNeverLoopsOrReadsOutside(string shape)
    {
        var buffer = new byte[512];
        switch (shape)
        {
            case "backward offset":
                WriteRecord(buffer, 0, 72, "a");
                WriteRecord(buffer, 72, unchecked((uint)-144), "b");
                break;
            case "cycle of dot entries":
                // The second record links back to the first: read naively, it never ends and yields nothing.
                WriteRecord(buffer, 0, 72, ".");
                WriteRecord(buffer, 72, unchecked((uint)-72), "..");
                break;
            case "zero-length name":
                WriteRecord(buffer, 0, 0, string.Empty);
                break;
            case "odd name length":
                WriteRecord(buffer, 0, 0, "ab", nameBytes: 3);
                break;
            case "offset past end":
                WriteRecord(buffer, 0, 520, "a");
                break;
            case "header past end":
                // The next record would start 8 bytes before the end, so its header cannot fit.
                WriteRecord(buffer, 0, 504, "a");
                break;
            case "misaligned offset":
                WriteRecord(buffer, 0, 76, "a");
                WriteRecord(buffer, 76, 0, "b");
                break;
            case "offset inside own name":
                // The link points into the record's own name, where a well-formed record is forged.
                WriteRecord(buffer, 0, 72, new string('a', 100));
                WriteRecord(buffer, 72, 0, "X");
                break;
            default:
                WriteRecord(buffer, 0, 0, "a", nameBytes: 1000);
                break;
        }

        var exception = Assert.Throws<InstallationFileSystemException>(() => WindowsSecureDirectory.ParseFullDirectoryBuffer(buffer, 100));
        Assert.Equal(FileSystemErrorKind.Other, exception.Kind);
    }

    [Fact]
    public void IsCaseSensitiveReadsTheFolderFlagAndChangesNothing()
    {
        var plain = Directory.CreateDirectory(Path.Combine(temporary.Path, "plain")).FullName;
        var sensitive = Directory.CreateDirectory(Path.Combine(temporary.Path, "sensitive")).FullName;
        using (var directory = fileSystem.OpenRoot(plain))
        {
            Assert.False(directory.IsCaseSensitive());
        }

        Assert.SkipUnless(
            FileSystemLinks.TryEnableCaseSensitivity(sensitive),
            "Per-directory case sensitivity cannot be turned on here without installing a Windows feature.");
        File.WriteAllText(Path.Combine(sensitive, "a.dll"), "a");
        File.WriteAllText(Path.Combine(sensitive, "A.dll"), "b");

        using var opened = fileSystem.OpenRoot(sensitive);

        Assert.True(opened.IsCaseSensitive());
        Assert.Equal(["A.dll", "a.dll"], opened.ListNames(10).Order(StringComparer.Ordinal));
        Assert.Equal("a", File.ReadAllText(Path.Combine(sensitive, "a.dll")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(sensitive, "A.dll")));
    }

    [Fact]
    public void OpenRootRecordsTheHeldAncestorIdentitiesFromTheVolumeRoot()
    {
        var nested = Directory.CreateDirectory(Path.Combine(temporary.Path, "a", "b")).FullName;
        var chain = new List<string>();
        for (var parent = Path.GetDirectoryName(nested); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            chain.Insert(0, parent);
        }

        var expected = chain.Select(path =>
        {
            using var directory = fileSystem.OpenRoot(path);
            return directory.Id;
        }).ToList();

        using var root = fileSystem.OpenRoot(nested);
        using var volume = fileSystem.OpenRoot(chain[0]);

        Assert.Equal(expected, root.AncestorIds);
        Assert.DoesNotContain(root.Id, root.AncestorIds);
        Assert.Empty(volume.AncestorIds);
    }

    [Fact]
    public void VolumeRootGuardAcceptsTheActualVolumeRoot()
    {
        using var root = fileSystem.OpenRoot(Path.GetPathRoot(temporary.Path)!);

        NativeFileSystem.RequireVolumeRoot(Assert.IsType<WindowsSecureDirectory>(root).Handle);

        Assert.Empty(root.AncestorIds);
    }

    [Fact]
    public void VolumeRootGuardRejectsASubdirectoryHandleWithoutChangingIt()
    {
        var sentinel = Path.Combine(temporary.Path, "sentinel.txt");
        File.WriteAllText(sentinel, "unchanged");
        using var root = fileSystem.OpenRoot(temporary.Path);

        var exception = Assert.Throws<InstallationFileSystemException>(() =>
            NativeFileSystem.RequireVolumeRoot(Assert.IsType<WindowsSecureDirectory>(root).Handle));

        Assert.Equal(FileSystemErrorKind.UnsupportedLocation, exception.Kind);
        Assert.DoesNotContain(temporary.Path, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("unchanged", File.ReadAllText(sentinel));
        Assert.Equal([sentinel], Directory.EnumerateFileSystemEntries(temporary.Path));
    }

    [Fact]
    public void VolumeRootGuardFailsClosedWhenTheHandleCannotBeQueried()
    {
        using var handle = new SafeFileHandle(nint.Zero, ownsHandle: false);

        var exception = Assert.Throws<InstallationFileSystemException>(() => NativeFileSystem.RequireVolumeRoot(handle));

        Assert.NotEqual(0, exception.NativeError);
    }

    [Fact]
    public void InspectDescribesEntriesWithoutFollowingThem()
    {
        File.WriteAllText(Path.Combine(temporary.Path, "plugin.dll"), "12345");
        Directory.CreateDirectory(Path.Combine(temporary.Path, "folder"));
        var target = Directory.CreateDirectory(Path.Combine(temporary.Path, "target")).FullName;
        File.WriteAllText(Path.Combine(target, "inside.txt"), "x");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(Path.Combine(temporary.Path, "junction"), target));

        using var root = fileSystem.OpenRoot(temporary.Path);
        var file = root.Inspect("PLUGIN.DLL");
        var folder = root.Inspect("folder");
        var junction = root.Inspect("junction");

        Assert.NotNull(file);
        Assert.Equal(FileSystemEntryKind.File, file.Kind);
        Assert.Equal(5, file.Length);
        Assert.Equal(1, file.LinkCount);
        Assert.False(file.IsReparsePoint);
        Assert.NotNull(folder);
        Assert.Equal(FileSystemEntryKind.Directory, folder.Kind);
        Assert.NotNull(junction);
        Assert.True(junction.IsReparsePoint);
        Assert.NotEqual(root.Inspect("target")!.Id, junction.Id);
        Assert.Null(root.Inspect("missing.dll"));
        using var opened = root.OpenFile("plugin.dll");
        Assert.Equal(file.Id, opened.Describe().Id);
    }

    [Fact]
    public void AFileOpenedForReadCanBeReadButNeitherWrittenMovedNorDeletedThroughItsHandle()
    {
        File.WriteAllText(Path.Combine(temporary.Path, "plugin.dll"), "content");
        Directory.CreateDirectory(Path.Combine(temporary.Path, "elsewhere"));
        using var root = fileSystem.OpenRoot(temporary.Path);
        using var elsewhere = root.OpenDirectory("elsewhere");
        var buffer = new byte[16];

        using (var file = root.OpenFileForRead("plugin.dll"))
        {
            Assert.Equal(root.Inspect("plugin.dll")!.Id, file.Describe().Id);
            Assert.Equal(7, file.Read(buffer, 0));
            Assert.Equal("content", System.Text.Encoding.UTF8.GetString(buffer, 0, 7));

            // The handle has read access only.
            Assert.ThrowsAny<Exception>(() => file.Write("changed"u8, 0));
            Assert.ThrowsAny<Exception>(() => file.Delete());
            Assert.ThrowsAny<Exception>(() => file.MoveTo(elsewhere, "plugin.dll"));

            // While it is open others may read the file, but not write to it.
            Assert.Equal("content", File.ReadAllText(Path.Combine(temporary.Path, "plugin.dll")));
            Assert.Throws<IOException>(() => File.AppendAllText(Path.Combine(temporary.Path, "plugin.dll"), "more"));
        }

        Assert.Equal("content", File.ReadAllText(Path.Combine(temporary.Path, "plugin.dll")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(temporary.Path, "elsewhere")));

        // Like every open: no link, no folder, no missing file.
        Directory.CreateDirectory(Path.Combine(temporary.Path, "folder"));
        Assert.Equal(FileSystemErrorKind.WrongKind, Assert.Throws<InstallationFileSystemException>(() => root.OpenFileForRead("folder")).Kind);
        Assert.Equal(FileSystemErrorKind.NotFound, Assert.Throws<InstallationFileSystemException>(() => root.OpenFileForRead("missing.dll")).Kind);
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(Path.Combine(temporary.Path, "link"), Path.Combine(temporary.Path, "folder")));
        Assert.Contains(
            Assert.Throws<InstallationFileSystemException>(() => root.OpenFileForRead("link")).Kind,
            new[] { FileSystemErrorKind.WrongKind, FileSystemErrorKind.ReparsePoint });
    }

    [Fact]
    public void OpeningThroughAJunctionIsRefusedAndLeavesTheTargetUnchanged()
    {
        var target = Directory.CreateDirectory(Path.Combine(temporary.Path, "outside")).FullName;
        File.WriteAllText(Path.Combine(target, "victim.dll"), "original");
        Directory.CreateDirectory(Path.Combine(temporary.Path, "game"));
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(Path.Combine(temporary.Path, "game", "plugins"), target));

        using var root = fileSystem.OpenRoot(Path.Combine(temporary.Path, "game"));

        Assert.Equal(FileSystemErrorKind.ReparsePoint, Assert.Throws<InstallationFileSystemException>(() => root.OpenDirectory("plugins")).Kind);
        Assert.Contains(
            Assert.Throws<InstallationFileSystemException>(() => root.OpenFile("plugins")).Kind,
            new[] { FileSystemErrorKind.WrongKind, FileSystemErrorKind.ReparsePoint });
        Assert.Equal(FileSystemErrorKind.AlreadyExists, Assert.Throws<InstallationFileSystemException>(() => root.CreateDirectory("plugins")).Kind);
        Assert.Contains(
            Assert.Throws<InstallationFileSystemException>(() => root.CreateFile("plugins")).Kind,
            new[] { FileSystemErrorKind.WrongKind, FileSystemErrorKind.AlreadyExists });
        Assert.Equal("original", File.ReadAllText(Path.Combine(target, "victim.dll")));
        Assert.Single(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public void FileSymbolicLinksAreReportedAndNotOpened()
    {
        var target = Path.Combine(temporary.Path, "target.dll");
        File.WriteAllText(target, "original");
        if (!FileSystemLinks.TryCreateFileLink(Path.Combine(temporary.Path, "link.dll"), target))
        {
            Assert.Skip("File symbolic links need Developer Mode or administrator rights here.");
        }

        using var root = fileSystem.OpenRoot(temporary.Path);

        Assert.True(root.Inspect("link.dll")!.IsReparsePoint);
        Assert.Equal(FileSystemErrorKind.ReparsePoint, Assert.Throws<InstallationFileSystemException>(() => root.OpenFile("link.dll")).Kind);
        Assert.Equal("original", File.ReadAllText(target));
    }

    [Fact]
    public void HardLinksShareIdentityAndReportTheirLinkCount()
    {
        var original = Path.Combine(temporary.Path, "original.dll");
        File.WriteAllText(original, "content");
        Assert.True(FileSystemLinks.TryCreateHardLink(Path.Combine(temporary.Path, "alias.dll"), original));

        using var root = fileSystem.OpenRoot(temporary.Path);
        var first = root.Inspect("original.dll")!;
        var second = root.Inspect("alias.dll")!;

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, first.LinkCount);
        using var file = root.OpenFile("alias.dll");
        Assert.Equal(2, file.Describe().LinkCount);
    }

    /// <summary>
    /// ADR 0013 section 4 step 5: a repair batch places a released absent file again and relies on
    /// the placing move as the proof that nothing appeared there; the move must never replace an
    /// existing entry of the exact name, whatever its kind, and must leave both sides untouched.
    /// </summary>
    [Fact]
    public void AMoveNeverReplacesAnExistingFileOrDirectoryOfTheExactName()
    {
        var destination = Directory.CreateDirectory(Path.Combine(temporary.Path, "destination")).FullName;
        Directory.CreateDirectory(Path.Combine(temporary.Path, "staging"));
        File.WriteAllText(Path.Combine(destination, "readme.txt"), "appeared");
        Directory.CreateDirectory(Path.Combine(destination, "folder"));
        File.WriteAllText(Path.Combine(destination, "folder", "inside.txt"), "kept");
        File.WriteAllText(Path.Combine(destination, "file-not-folder"), "a file");

        using var root = fileSystem.OpenRoot(temporary.Path);
        using var staging = root.OpenDirectory("staging");
        using var target = root.OpenDirectory("destination");
        var before = target.Inspect("readme.txt")!.Id;
        var staged = staging.CreateFile("s1.stage");
        try
        {
            staged.Write(Encoding.UTF8.GetBytes("staged"), 0);
            staged.Flush();
            var stagedId = staged.Describe().Id;

            foreach (var name in new[] { "readme.txt", "folder" })
            {
                Assert.Equal(
                    FileSystemErrorKind.AlreadyExists,
                    Assert.Throws<InstallationFileSystemException>(() => staged.MoveTo(target, name)).Kind);
            }

            Assert.Equal(stagedId, staging.Inspect("s1.stage")!.Id);
            Assert.Equal(before, target.Inspect("readme.txt")!.Id);
        }
        finally
        {
            staged.Dispose();
        }

        var directory = staging.CreateDirectoryForMove("d1.dir");
        try
        {
            foreach (var name in new[] { "folder", "file-not-folder" })
            {
                Assert.Equal(
                    FileSystemErrorKind.AlreadyExists,
                    Assert.Throws<InstallationFileSystemException>(() => directory.MoveTo(target, name)).Kind);
            }
        }
        finally
        {
            directory.Dispose();
        }

        Assert.Equal("appeared", File.ReadAllText(Path.Combine(destination, "readme.txt")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(destination, "folder", "inside.txt")));
        Assert.Equal("a file", File.ReadAllText(Path.Combine(destination, "file-not-folder")));
        Assert.True(File.Exists(Path.Combine(temporary.Path, "staging", "s1.stage")));
        Assert.True(Directory.Exists(Path.Combine(temporary.Path, "staging", "d1.dir")));
    }

    [Fact]
    public void CreatedFilesRoundTripAndMovesNeverReplace()
    {
        Directory.CreateDirectory(Path.Combine(temporary.Path, "source"));
        var destination = Directory.CreateDirectory(Path.Combine(temporary.Path, "destination")).FullName;
        File.WriteAllText(Path.Combine(destination, "taken.dll"), "existing");
        var payload = Encoding.UTF8.GetBytes("payload");

        using var root = fileSystem.OpenRoot(temporary.Path);
        using var sourceDirectory = root.OpenDirectory("source");
        using var destinationDirectory = root.OpenDirectory("destination");
        var file = sourceDirectory.CreateFile("staged.bin");
        try
        {
            file.Write(payload, 0);
            file.Flush();
            var id = file.Describe().Id;
            var buffer = new byte[16];

            Assert.Equal(payload.Length, file.Read(buffer, 0));
            Assert.Equal(
                FileSystemErrorKind.AlreadyExists,
                Assert.Throws<InstallationFileSystemException>(() => sourceDirectory.CreateFile("staged.bin")).Kind);
            Assert.Equal(
                FileSystemErrorKind.AlreadyExists,
                Assert.Throws<InstallationFileSystemException>(() => file.MoveTo(destinationDirectory, "TAKEN.dll")).Kind);
            Assert.Equal("existing", File.ReadAllText(Path.Combine(destination, "taken.dll")));

            file.MoveTo(destinationDirectory, "placed.dll");

            Assert.Equal(id, file.Describe().Id);
            Assert.Null(sourceDirectory.Inspect("staged.bin"));
            Assert.Equal(id, destinationDirectory.Inspect("placed.dll")!.Id);
        }
        finally
        {
            file.Dispose();
        }

        Assert.Equal("payload", File.ReadAllText(Path.Combine(destination, "placed.dll")));
    }

    [Fact]
    public void HeldDirectoriesCannotBeRenamedDeletedOrSwapped()
    {
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(Path.Combine(game, "BepInEx", "plugins"));

        var root = fileSystem.OpenRoot(game);
        var bepInEx = root.OpenDirectory("BepInEx");
        var plugins = bepInEx.OpenDirectory("plugins");

        AssertBlocked(() => Directory.Move(Path.Combine(game, "BepInEx"), Path.Combine(game, "moved")));
        AssertBlocked(() => Directory.Move(Path.Combine(game, "BepInEx", "plugins"), Path.Combine(game, "moved")));
        AssertBlocked(() => Directory.Move(game, Path.Combine(temporary.Path, "moved")));
        AssertBlocked(() => Directory.Delete(Path.Combine(game, "BepInEx", "plugins")));

        using (var file = plugins.CreateFile("plugin.dll"))
        {
            file.Write("x"u8, 0);
        }

        Assert.True(File.Exists(Path.Combine(game, "BepInEx", "plugins", "plugin.dll")));

        plugins.Dispose();
        bepInEx.Dispose();
        root.Dispose();
        Directory.Move(Path.Combine(game, "BepInEx"), Path.Combine(game, "moved"));
        Assert.True(File.Exists(Path.Combine(game, "moved", "plugins", "plugin.dll")));
    }

    [Fact]
    public void RenamingAnAncestorOfTheRootCannotRedirectHandleRelativeOperations()
    {
        var parent = Directory.CreateDirectory(Path.Combine(temporary.Path, "library")).FullName;
        var game = Directory.CreateDirectory(Path.Combine(parent, "game")).FullName;
        var decoy = Directory.CreateDirectory(Path.Combine(temporary.Path, "decoy", "game")).FullName;

        using var root = fileSystem.OpenRoot(game);
        bool swapped;
        try
        {
            Directory.Move(parent, Path.Combine(temporary.Path, "library-moved"));
            swapped = FileSystemLinks.TryCreateDirectoryLink(parent, Path.GetDirectoryName(decoy)!);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            swapped = false;
        }

        using (var file = root.CreateFile("plugin.dll"))
        {
            file.Write("x"u8, 0);
        }

        Assert.Empty(Directory.GetFileSystemEntries(decoy));
        var actual = swapped
            ? Path.Combine(temporary.Path, "library-moved", "game", "plugin.dll")
            : Path.Combine(game, "plugin.dll");
        Assert.True(File.Exists(actual));
    }

    [Fact]
    public void OpenFilesBlockConcurrentWritesRenamesAndDeletes()
    {
        var path = Path.Combine(temporary.Path, "plugin.dll");
        File.WriteAllText(path, "original");

        using (var root = fileSystem.OpenRoot(temporary.Path))
        using (root.OpenFile("plugin.dll"))
        {
            AssertBlocked(() => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose());
            AssertBlocked(() => File.Move(path, path + ".moved"));
            AssertBlocked(() => File.Delete(path));
            Assert.Equal(FileSystemErrorKind.InUse, Assert.Throws<InstallationFileSystemException>(() => root.OpenFile("plugin.dll")).Kind);
        }

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var root = fileSystem.OpenRoot(temporary.Path))
        {
            Assert.Equal(FileSystemErrorKind.InUse, Assert.Throws<InstallationFileSystemException>(() => root.OpenFile("plugin.dll")).Kind);
        }

        Assert.Equal("original", File.ReadAllText(path));
    }

    [Fact]
    public void DeleteRemovesOnlyTheOpenedFileEvenWhenReadOnly()
    {
        var path = Path.Combine(temporary.Path, "backup.bak");
        File.WriteAllText(path, "x");
        File.SetAttributes(path, FileAttributes.ReadOnly);

        using var root = fileSystem.OpenRoot(temporary.Path);
        using (var file = root.OpenFile("backup.bak"))
        {
            file.Delete();
        }

        Assert.False(File.Exists(path));
        Assert.Null(root.Inspect("backup.bak"));
    }

    [Fact]
    public void RemoveEmptyDirectoryChecksIdentityContentAndKind()
    {
        Directory.CreateDirectory(Path.Combine(temporary.Path, "empty"));
        Directory.CreateDirectory(Path.Combine(temporary.Path, "full"));
        File.WriteAllText(Path.Combine(temporary.Path, "full", "keep.txt"), "x");
        Directory.CreateDirectory(Path.Combine(temporary.Path, "replaced"));
        File.WriteAllText(Path.Combine(temporary.Path, "file"), "x");
        var target = Directory.CreateDirectory(Path.Combine(temporary.Path, "target")).FullName;
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(Path.Combine(temporary.Path, "junction"), target));

        using var root = fileSystem.OpenRoot(temporary.Path);
        var empty = root.Inspect("empty")!.Id;
        var full = root.Inspect("full")!.Id;
        var replaced = root.Inspect("replaced")!.Id;
        var junction = root.Inspect("junction")!.Id;
        Directory.Delete(Path.Combine(temporary.Path, "replaced"));
        Directory.CreateDirectory(Path.Combine(temporary.Path, "replaced"));

        Assert.Equal(DirectoryRemovalResult.NotEmpty, root.RemoveEmptyDirectory("full", full));
        Assert.Equal(DirectoryRemovalResult.Changed, root.RemoveEmptyDirectory("replaced", replaced));
        Assert.Equal(DirectoryRemovalResult.Changed, root.RemoveEmptyDirectory("junction", junction));
        Assert.Equal(DirectoryRemovalResult.Changed, root.RemoveEmptyDirectory("file", empty));
        Assert.Equal(DirectoryRemovalResult.Missing, root.RemoveEmptyDirectory("missing", empty));
        Assert.Equal(DirectoryRemovalResult.Removed, root.RemoveEmptyDirectory("empty", empty));

        Assert.False(Directory.Exists(Path.Combine(temporary.Path, "empty")));
        Assert.True(File.Exists(Path.Combine(temporary.Path, "full", "keep.txt")));
        Assert.True(Directory.Exists(Path.Combine(temporary.Path, "replaced")));
        Assert.True(Directory.Exists(Path.Combine(temporary.Path, "junction")));
        Assert.True(Directory.Exists(target));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"a\b")]
    [InlineData("a/b")]
    [InlineData("file.dll:stream")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData(" leading")]
    [InlineData("wild*")]
    [InlineData("control\u0001")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("Aux.txt")]
    [InlineData("PRN.tar.gz")]
    [InlineData("com1")]
    [InlineData("COM9.log")]
    [InlineData("LPT1")]
    [InlineData("lpt9.dll")]
    [InlineData("CONIN$")]
    [InlineData("conout$.x")]
    [InlineData("CLOCK$")]
    [InlineData("COM¹")]
    [InlineData("NUL .txt")]
    public void NamesMustBeSingleValidComponents(string name)
    {
        using var root = fileSystem.OpenRoot(temporary.Path);

        Assert.Equal(FileSystemErrorKind.InvalidName, Assert.Throws<InstallationFileSystemException>(() => root.Inspect(name)).Kind);
        Assert.Equal(FileSystemErrorKind.InvalidName, Assert.Throws<InstallationFileSystemException>(() => root.CreateFile(name)).Kind);
        Assert.Empty(Directory.GetFileSystemEntries(temporary.Path));
    }

    [Theory]
    [InlineData("CONFIG")]
    [InlineData("console.txt")]
    [InlineData("NULL")]
    [InlineData("COM10")]
    [InlineData("LPT")]
    [InlineData("auxiliary.dll")]
    [InlineData("my.CON")]
    public void NamesThatOnlyResembleADeviceAreAccepted(string name)
    {
        using var root = fileSystem.OpenRoot(temporary.Path);

        root.CreateFile(name).Dispose();

        Assert.True(File.Exists(Path.Combine(temporary.Path, name)));
    }

    private static void AssertBlocked(Action action)
    {
        var exception = Record.Exception(action);
        Assert.True(
            exception is IOException or UnauthorizedAccessException,
            $"Expected the operation to be blocked, but it {(exception is null ? "succeeded" : "threw " + exception.GetType().Name)}.");
    }
}
